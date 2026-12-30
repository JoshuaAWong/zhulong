using System.Diagnostics;
using Zhulong.Core;
using Zhulong.Runtime.Actions;
using Zhulong.Runtime.Collectors;
using Zhulong.Runtime.Rules;

namespace Zhulong.Runtime.Application;

internal sealed record CcSwitchStatus(DateTimeOffset Time, string Mode, bool Paused, string State,
    int Pid, int Owner, int Http, bool Armed, string? Version, int? Restored, string Label);

// 调度由宿主负责。暂停只阻断恢复，继续观察；恢复后必须重新看到健康实例。
internal sealed class CcSwitchMonitor(string directory, CcSwitchMode mode, ActionCoordinator actions,
    Func<bool> paused, Action<RuntimeEvent> record,
    Func<string, DateTimeOffset, DateTimeOffset, int> count, Action<RuntimeEvent> notify)
{
    readonly CcSwitchProbe probe = new();
    readonly CcSwitchRecoveryPolicy policy = new();
    readonly string pauseFile = Path.Combine(directory, "cc-switch.paused");
    CcSwitchStatus? latest;
    int generation, observedGeneration;
    int? restored;
    DateTime localDay;
    const string RestoredTitle = "CC Switch · 本地代理已恢复";
    long versionBorn;
    string? version;
    internal CcSwitchStatus? Latest => Volatile.Read(ref latest);
    static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    bool Paused => paused() || File.Exists(pauseFile);
    internal void Invalidate() => Interlocked.Increment(ref generation);
    internal void SetPaused(bool value)
    {
        if (value) File.WriteAllText(pauseFile, DateTimeOffset.UtcNow.ToString("O"), System.Text.Encoding.UTF8);
        else File.Delete(pauseFile);
        Invalidate();
    }

    internal async Task TickAsync(CancellationToken stop)
    {
        int epoch = Volatile.Read(ref generation);
        if (epoch != observedGeneration) { policy.Reset(); observedGeneration = epoch; }
        bool Allowed() => mode == CcSwitchMode.Recover && !Paused && !stop.IsCancellationRequested &&
            epoch == Volatile.Read(ref generation);
        CcSwitchSample sample;
        string state;
        try
        {
            sample = await probe.ReadAsync(stop).ConfigureAwait(false);
            if (sample.Born != 0 && versionBorn != sample.Born)
            {
                version = FileVersionInfo.GetVersionInfo(CcSwitchProbe.Image).ProductVersion;
                versionBorn = sample.Born;
            }
            state = policy.Observe(sample, Now, Allowed(), CcSwitchCrash.Find, out var proof);
            var verification = policy.Verify(sample, Now);
            if (verification != null) state = verification;
            if (proof != null)
            {
                var result = await actions.RecoverCcSwitchAsync(proof, () => Allowed() && policy.Fresh(Now), stop)
                    .ConfigureAwait(false);
                state = result.Status;
                if (state == "ok") { policy.Launched(Now); state = "started"; }
                else if (state != "cooldown") policy.Reset();
            }

        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
        {
            policy.Interrupted();
            Publish(new("probe-error"), "probe-error");
            throw;
        }
        Publish(sample, state);
    }

    void Publish(CcSwitchSample sample, string state)
    {
        string label = state switch
        {
            "healthy" => "本地代理正常", "verified" => "本地代理已恢复", "started" => "已启动，等待验证",
            "missing" => "进程消失", "absent-unarmed" => "未运行，等待健康基线",
            "absent-no-crash" => "未发现匹配的崩溃记录", "expired" => "健康基线已过期",
            "live-unhealthy" => "端口或健康检查异常", "occupied" => "端口被占用",
            "other-instance" => "实例身份不符", "cooldown" => "恢复冷却中", "hour-limit" => "已达恢复上限",
            "verification-failed" => "启动后未恢复", "probe-error" => "探测失败",
            "cancelled" => "已取消恢复", _ => "恢复失败 · " + state
        };
        var now = DateTimeOffset.UtcNow;
        var today = now.LocalDateTime.Date;
        if (today != localDay)
        {
            localDay = today;
            try { restored = count(RestoredTitle, today, today.AddDays(1)); }
            catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException) { restored = null; }
        }
        if (state == "verified") restored++;
        var value = new CcSwitchStatus(now, mode.ToString(), Paused, state,
            sample.Pid, sample.Owner, sample.Http, policy.Fresh(Now) && !Paused, version, restored, label);
        var old = Interlocked.Exchange(ref latest, value);
        if (old != null && old.State == state && old.Paused == value.Paused && old.Pid == sample.Pid &&
            old.Owner == sample.Owner && old.Http == sample.Http) return;
        bool warn = state is not ("healthy" or "verified" or "started" or "absent-unarmed" or "cancelled");
        string modeText = value.Paused ? "恢复暂停" : mode == CcSwitchMode.Recover ? "自动恢复" : "仅监控";
        var item = new RuntimeEvent(value.Time, state == "verified" ? RestoredTitle : "CC Switch · " + label,
            $"{modeText}，PID {sample.Pid}，15721 属主 {sample.Owner}，HTTP {sample.Http}", warn ? "warning" : "info");
        record(item);
        if ((warn && old?.State != state) || state == "verified") notify(item);
    }
}
