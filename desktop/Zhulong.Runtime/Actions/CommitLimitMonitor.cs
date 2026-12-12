using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Zhulong.Core;

namespace Zhulong.Runtime.Actions;

public sealed record CommitLimitStatus(string Name, string? Instance, double MaxCommitGb, string State,
    int ProcessCount, int AppliedCount, double? TotalCommitGb, int? LargestPid, double? LargestCommitGb,
    int? GrowingPid, double? GrowthMiBPerSecond, IReadOnlyDictionary<string, int> States);

internal sealed class CommitLimitMonitor
{
    const double GiB = 1L << 30;
    readonly long enabledAt = DateTime.UtcNow.Ticks;
    readonly Action<RuntimeEvent> record;
    readonly CommitLimitPolicy[] policies;
    readonly CommitLimitPolicy? computerUse;
    readonly HashSet<string> names;
    readonly Dictionary<(int Pid, long Created), Tracked> tracked = [];
    CommitLimitStatus[] statuses;
    string?[] pathStates;
    string?[]? publishedEmptyPaths;
    Task<string?[]>? pathProbe;
    double nextPathProbe;

    sealed class Tracked
    {
        internal string? Image, Outcome;
        internal bool InstanceVerified, ReleaseReported;
        internal double NextIdentityCheck, NextApply, BaselineAt;
        internal long? BaselineBytes;
        internal double? GrowthRate;
        internal CommitLimitJob? Job;
    }

    internal CommitLimitMonitor(RuntimeSettings settings, Action<RuntimeEvent> record)
    {
        this.record = record;
        policies = settings.CommitLimits.Select(p => p with { ExecutablePath = Path.GetFullPath(p.ExecutablePath) }).ToArray();
        // 手动为多个版本分别配置过上限时，继续逐条精确匹配，避免一条规则覆盖另一条。
        var versions = policies.Where(p => IsComputerUseImage(p.ExecutablePath)).ToArray();
        if (versions.Length == 1) computerUse = versions[0];
        names = policies.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        pathStates = new string?[policies.Length];
        statuses = Empty(settings.CommitLimitsEnabled ? "warming" : "disabled");
    }

    internal IReadOnlyList<CommitLimitStatus> Statuses => Volatile.Read(ref statuses);

    static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static readonly string RuntimeRoot = Path.Combine(Local, @"OpenAI\Codex\runtimes\cua_node");
    const string ImageSuffix = @"\bin\node_modules\@oai\sky\bin\windows\codex-computer-use.exe";

    // 只允许当前用户固定布局中的单层运行时版本变化。配置和实际映像均须匹配。
    static bool IsComputerUseImage(string path)
    {
        const int versionLength = 16;
        var start = RuntimeRoot.Length + 1;
        return Local.Length != 0 && path.Length == start + versionLength + ImageSuffix.Length &&
            path.StartsWith(RuntimeRoot, StringComparison.OrdinalIgnoreCase) && path[start - 1] == '\\' &&
            path.EndsWith(ImageSuffix, StringComparison.OrdinalIgnoreCase) &&
            !path.AsSpan(start, versionLength).ContainsAnyExcept("0123456789abcdefABCDEF");
    }

    internal void Scan(bool allowNew)
    {
        var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        RefreshPathStates(now);
        List<CommitLimitCandidate> rows;
        try { rows = CommitLimitProcesses.Read(names, (pid, created) => tracked.GetValueOrDefault((pid, created))?.Image); }
        catch (Win32Exception)
        {
            // 不完整的快照不能证明任何进程退出；保留所有已挂载的Job。
            publishedEmptyPaths = null;
            Volatile.Write(ref statuses, Empty("unavailable"));
            return;
        }
        Observe(rows, now, allowNew, CommitLimitJob.TryApply);
    }

    // 路径可能位于休眠的磁盘上。后台至多一个检查，不阻塞PID扫描。
    void RefreshPathStates(double now)
    {
        if (pathProbe is { IsCompletedSuccessfully: true })
        {
            pathStates = pathProbe.Result;
            pathProbe = null;
        }
        if (pathProbe is not null || now < nextPathProbe) return;
        nextPathProbe = now + 60;
        pathProbe = Task.Run(() => policies.Select(PolicyPathState).ToArray());
    }

    internal string? PolicyPathState(CommitLimitPolicy policy) => policy == computerUse
        ? PathState(RuntimeRoot, directory: true) : PathState(policy.ExecutablePath);

    internal static string? PathState(string path, bool directory = false)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.Directory) == directory ? null : "path_missing"; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return "path_missing"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return "unavailable"; }
    }

    internal void Observe(IReadOnlyList<CommitLimitCandidate> rows, double now, bool allowNew,
        Func<int, long, string, ulong, (CommitLimitJob? Job, string Status)> apply)
    {
        // 日常没有名单内进程，沿用最新的只读结果；一分钟一次的路径检查会更换引用。
        if (rows.Count == 0 && tracked.Count == 0 && ReferenceEquals(publishedEmptyPaths, pathStates)) return;
        var next = new CommitLimitStatus[policies.Length];
        for (var i = 0; i < policies.Length; i++)
        {
            var policy = policies[i];
            var counts = new Dictionary<string, int>();
            int matched = 0;
            long total = 0;
            CommitLimitCandidate? largest = null;
            int? growingPid = null;
            double? rate = null;
            foreach (var row in rows)
            {
                if (!string.Equals(row.Name, policy.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var state = "unavailable";
                if (row.Created > 0 && row.Path is not null)
                {
                    var key = (row.Pid, row.Created);
                    if (!tracked.TryGetValue(key, out var target)) tracked[key] = target = new();
                    target.Image = row.Path;
                    if (!string.Equals(row.Path, policy.ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
                        !(policy == computerUse && IsComputerUseImage(row.Path)))
                        state = "path_mismatch";
                    else if (!VerifyInstance(policy, row, target, now)) state = "instance_unverified";
                    else
                    {
                        matched++;
                        if (row.PrivateBytes is { } bytes)
                        {
                            total += bytes;
                            if (largest is null || bytes > largest.Value.PrivateBytes) largest = row;
                            UpdateGrowth(target, bytes, now);
                            if (target.GrowthRate is { } growth && growth > (rate ?? 0))
                            { rate = growth; growingPid = row.Pid; }
                            state = Apply(policy, row, target, now, allowNew, apply);
                        }
                    }
                }
                counts[state] = counts.GetValueOrDefault(state) + 1;
            }
            var stateLabel = counts.Count switch { 0 => "not_running", 1 => counts.Keys.First(), _ => "mixed" };
            if (matched == 0 && pathStates[i] is { } pathState) stateLabel = pathState;
            double? sum = counts.ContainsKey("unavailable") || counts.ContainsKey("instance_unverified") ? null : total / GiB;
            next[i] = new(policy.Name, InstanceLabel(policy), policy.MaxCommitGb, stateLabel, matched,
                counts.GetValueOrDefault("applied"), sum, largest?.Pid, largest?.PrivateBytes / GiB, growingPid, rate, counts);
        }
        if (tracked.Count != 0)
        {
            var observed = rows.ToDictionary(row => row.Pid, row => row.Created);
            foreach (var key in tracked.Keys.ToArray())
                if (!observed.TryGetValue(key.Pid, out var created) || created != 0 && created != key.Created) Release(key);
        }
        Volatile.Write(ref statuses, next);
        publishedEmptyPaths = rows.Count == 0 ? pathStates : null;
    }

    static bool VerifyInstance(CommitLimitPolicy policy, CommitLimitCandidate row, Tracked target, double now)
    {
        if (policy.MuMuInstance is not { } instance || target.InstanceVerified) return true;
        if (now < target.NextIdentityCheck) return false;
        target.NextIdentityCheck = now + 5;
        return target.InstanceVerified = MuMuLimitIdentity.Matches(policy.ExecutablePath, instance, row.Pid, row.Created);
    }

    static void UpdateGrowth(Tracked target, long bytes, double now)
    {
        var elapsed = now - target.BaselineAt;
        if (target.BaselineBytes.HasValue && elapsed < 5 && elapsed >= 0) return;
        target.GrowthRate = target.BaselineBytes is { } previous && elapsed is >= 5 and <= 60 && bytes > previous
            ? (bytes - previous) / (1024d * 1024 * elapsed) : null;
        target.BaselineBytes = bytes;
        target.BaselineAt = now;
    }

    string Apply(CommitLimitPolicy policy, CommitLimitCandidate row, Tracked target, double now, bool allowNew,
        Func<int, long, string, ulong, (CommitLimitJob? Job, string Status)> apply)
    {
        if (target.Outcome is "applied" or "failed") return target.Outcome;
        if (row.Created < enabledAt) return "preexisting";
        if (!allowNew) return "paused";
        if (row.PrivateBytes / GiB < policy.ApplyAtGb) return "below_threshold";
        if (now < target.NextApply) return "foreground_wait";
        if (policy.MuMuInstance is { } instance && !MuMuLimitIdentity.Matches(policy.ExecutablePath, instance, row.Pid, row.Created))
        { target.InstanceVerified = false; return "instance_unverified"; }
        // Job 必须再次逐字核对这一 PID 刚刚通过筛选的真实映像路径。
        var result = apply(row.Pid, row.Created, row.Path!, checked((ulong)Math.Ceiling(policy.MaxCommitGb * GiB)));
        var previous = target.Outcome;
        target.Job = result.Job;
        target.Outcome = result.Job is not null ? "applied" : result.Status == "skipped:foreground" ? "foreground_wait" : "failed";
        if (target.Outcome == "foreground_wait") target.NextApply = now + 5;
        if (previous != target.Outcome)
        {
            var label = InstanceLabel(policy) is { } scope ? policy.Name + " " + scope : policy.Name;
            var detail = string.Create(CultureInfo.InvariantCulture,
                $"{label} · PID {row.Pid} · 当前 {row.PrivateBytes / GiB:F2} GiB · 上限 {policy.MaxCommitGb:F2} GiB · {result.Status}");
            Record(detail, target.Outcome == "failed" ? "warning" : "info");
        }
        return target.Outcome;
    }

    CommitLimitStatus[] Empty(string state) => policies.Select(p => new CommitLimitStatus(p.Name, InstanceLabel(p),
        p.MaxCommitGb, state, 0, 0, null, null, null, null, null, new Dictionary<string, int>())).ToArray();
    static string? InstanceLabel(CommitLimitPolicy p) => p.MuMuInstance is { } i
        ? FormattableString.Invariant($"Android {i.AndroidVersion} #{i.Index}") : null;

    internal void ReleaseAll()
    {
        foreach (var key in tracked.Keys.ToArray()) Release(key);
    }

    void Release((int Pid, long Created) key)
    {
        var target = tracked[key];
        var status = target.Job?.Release();
        if (status is null or "released") tracked.Remove(key);
        else if (!target.ReleaseReported)
        {
            target.ReleaseReported = true;
            Record($"{Path.GetFileName(target.Image)} · PID {key.Pid} · {status}", "warning");
        }
    }

    void Record(string text, string level) => record(new(DateTimeOffset.UtcNow, "进程提交内存硬限", text, level, "action"));
}
