using Zhulong.Core;

namespace Zhulong.Runtime.Rules;

public sealed record MemoryAlertNotice(string Key, RuntimeEvent Event, bool Recovered = false);

internal sealed class MemoryAlertLifecycle(RuntimeSettings settings)
{
    sealed class Activity(AlertDecision alert, double peak)
    {
        internal AlertDecision Alert = alert;
        internal double Peak = peak;
        internal int HealthySamples;
    }

    readonly Dictionary<string, Activity> active = new();
    internal IReadOnlyList<MemoryAlertNotice> Recoveries { get; private set; } = [];
    internal IReadOnlyList<MemoryAlertNotice> Current { get; private set; } = [];
    internal bool CpuActive => active.ContainsKey("cpu");
    internal IReadOnlySet<int> ProcessIds => active.Values.Select(value => value.Alert.Pid).OfType<int>().ToHashSet();

    internal static string? Key(AlertDecision alert) => alert switch
    {
        { Rule: "cpu_high" } => "cpu",
        { Rule: "commit_high" } => "commit",
        { Rule: "anomaly_leak" or "watch_commit", Pid: int pid, CreatedTicks: long created } =>
            FormattableString.Invariant($"{alert.Rule}:{pid}:{created}"),
        _ => null
    };

    internal void Observe(SystemSnapshot snapshot, double? cpu, IReadOnlyList<ProcessRow> rows, IReadOnlyList<ProcessRow> anomalies,
        IReadOnlyList<AlertDecision> decisions, Func<int, long, bool>? hasExited)
    {
        var readings = rows.ToDictionary(row => row.Pid);
        var abnormalPids = anomalies.Select(row => row.Pid).ToHashSet();
        foreach (var decision in decisions)
        {
            var key = Key(decision);
            if (key is null) continue;
            if (!active.TryGetValue(key, out var state)) active[key] = new Activity(decision, 0);
            else state.Alert = decision;
        }

        var recoveries = new List<MemoryAlertNotice>();
        var current = new List<MemoryAlertNotice>();
        foreach (var (key, state) in active)
        {
            var alert = state.Alert;
            var cpuAlert = alert.Rule == "cpu_high";
            var value = cpuAlert ? cpu : snapshot.CommitPercent;
            bool? healthy;
            bool exited = false;
            if (alert.Pid is int pid && alert.CreatedTicks is long created)
            {
                readings.TryGetValue(pid, out var row);
                exited = row?.CreatedTicks is long found && found != created ||
                         row is null && hasExited?.Invoke(pid, created) == true;
                value = row is { } && row.CreatedTicks == created ? row.CommitGb : null;
                healthy = value is null ? null : alert.Rule == "anomaly_leak"
                    ? !abnormalPids.Contains(pid)
                    : settings.WatchProcesses.FirstOrDefault(policy =>
                        Actions.SafetyPolicy.Normalize(policy.Name) == Actions.SafetyPolicy.Normalize(alert.Target ?? "")) is { } watch &&
                      value < watch.MaxCommitGb;
            }
            else healthy = value is double load ? load <= (cpuAlert ? settings.Alerts.CpuExit : settings.Alerts.CommitExit) : null;

            if (value is double observed) state.Peak = Math.Max(state.Peak, observed);
            state.HealthySamples = healthy == true ? state.HealthySamples + 1 : 0;
            var unit = alert.Pid.HasValue ? " GiB" : "%";
            if (exited || state.HealthySamples >= 2)
            {
                var cause = exited ? "进程已退出" : $"当前 {value:F1}{unit}";
                recoveries.Add(new(key, new(snapshot.Timestamp, "恢复 · " + alert.Title,
                    $"{alert.ProcessName}{(alert.ProcessName is null ? "" : " · ")}{cause}，峰值 {state.Peak:F1}{unit}。",
                    "info", "recovery", alert.ProcessName), true));
            }
            else if (healthy == false)
            {
                var text = cpuAlert ? RuleEngine.DescribeCpuSample(snapshot) + $"本轮峰值 {state.Peak:F1}%。"
                    : alert.Pid.HasValue ? $"{alert.ProcessName}仍处于异常状态，当前 {value:F1}{unit}，峰值 {state.Peak:F1}{unit}。"
                    : $"提交内存仍处于告警状态，当前 {value:F1}{unit}，峰值 {state.Peak:F1}{unit}。";
                current.Add(new(key, new(snapshot.Timestamp, alert.Title, text, alert.Level, "alert", alert.ProcessName)));
            }
        }

        foreach (var recovery in recoveries) active.Remove(recovery.Key);
        Recoveries = recoveries;
        Current = current;
    }
}
