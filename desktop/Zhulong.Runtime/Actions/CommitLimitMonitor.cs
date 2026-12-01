using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Zhulong.Core;

namespace Zhulong.Runtime.Actions;

internal sealed class CommitLimitMonitor(RuntimeSettings settings, Action<RuntimeEvent> record)
{
    sealed class Attempt(string name, CommitLimitJob? job)
    {
        internal string Name { get; } = name;
        internal CommitLimitJob? Job { get; } = job;
        internal bool ReleaseReported;
    }

    const long GiB = 1L << 30;
    readonly long enabledAt = DateTime.UtcNow.Ticks;
    readonly Dictionary<(int Pid, long Created), Attempt> attempted = [];

    internal void Scan(bool allowNew)
    {
        var observed = new Dictionary<int, long?>();
        foreach (var group in settings.CommitLimits.GroupBy(policy => Path.GetFileNameWithoutExtension(policy.Name), StringComparer.OrdinalIgnoreCase))
        {
            var firstThreshold = group.Min(policy => policy.ApplyAtGb);
            foreach (var process in Process.GetProcessesByName(group.Key))
            {
                using (process)
                {
                    var pid = process.Id;
                    observed[pid] = null;
                    try
                    {
                        var created = process.StartTime.ToUniversalTime().Ticks;
                        observed[pid] = created;
                        var identity = (pid, created);
                        if (!allowNew || created < enabledAt || attempted.ContainsKey(identity)) continue;
                        var commit = process.PrivateMemorySize64 / (double)GiB;
                        if (commit < firstThreshold) continue;
                        var image = process.MainModule?.FileName;
                        var policy = group.FirstOrDefault(limit => commit >= limit.ApplyAtGb &&
                            string.Equals(image, Path.GetFullPath(limit.ExecutablePath), StringComparison.OrdinalIgnoreCase));
                        if (policy is null) continue;
                        if (policy.MuMuInstance is { } instance &&
                            !MuMuLimitIdentity.Matches(policy.ExecutablePath, instance, pid, created)) continue;
                        var result = CommitLimitJob.TryApply(pid, created, Path.GetFullPath(policy.ExecutablePath),
                            checked((ulong)Math.Ceiling(policy.MaxCommitGb * GiB)));
                        // 实例窗口位于前台时暂缓，下一轮再判断新启动的同一实例。
                        if (policy.MuMuInstance is not null && result.Status == "skipped:foreground") continue;
                        attempted[identity] = new Attempt(policy.Name, result.Job);
                        var target = policy.MuMuInstance is { } scoped
                            ? policy.Name + FormattableString.Invariant($" Android {scoped.AndroidVersion} #{scoped.Index}") : policy.Name;
                        var detail = string.Create(CultureInfo.InvariantCulture,
                            $"{target} · PID {pid} · 当前 {commit:F2} GiB · 上限 {policy.MaxCommitGb:F2} GiB · {result.Status}");
                        Record(detail, result.Job is null ? "warning" : "info");
                    }
                    catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
                    { /* 进程退出或权限不足时，没有足够的身份依据来设置限制。 */ }
                }
            }
        }

        foreach (var identity in attempted.Keys.ToArray())
            if (!observed.TryGetValue(identity.Pid, out var created) || created.HasValue && created != identity.Created)
                Release(identity);
    }

    internal void ReleaseAll()
    {
        foreach (var identity in attempted.Keys.ToArray()) Release(identity);
    }

    void Release((int Pid, long Created) identity)
    {
        var attempt = attempted[identity];
        var status = attempt.Job?.Release();
        if (status is null or "released") attempted.Remove(identity);
        else if (!attempt.ReleaseReported)
        {
            attempt.ReleaseReported = true;
            Record($"{attempt.Name} · PID {identity.Pid} · {status}", "warning");
        }
    }

    void Record(string text, string level) => record(new(DateTimeOffset.UtcNow, "进程提交内存硬限", text, level, "action"));
}
