using Zhulong.Core;

namespace Zhulong.Runtime.Collectors;

// 只用成功落库的连续样本。高位线是本机观察阈值，不能据此断定某个进程泄漏。
internal sealed class UssmPressure
{
    const int Window = 600, Growth = 10_000, High = 200_000;
    readonly Queue<(double Tick, uint Count)> history = new();
    (double Tick, UssmPool.Sample Value)? previous;
    double? highSince, quietSince;
    bool rising, growthReported, highReported;
    internal readonly record struct Reading(long? Net, uint? Freed, long? Growth, bool Elevated, string? Reason);

    internal void Reset()
    {
        history.Clear();
        previous = null;
        highSince = quietSince = null;
        rising = growthReported = highReported = false;
    }

    internal Reading Observe(UssmPool.Sample? sample, double tick, int seconds)
    {
        if (sample is not { } current) { Reset(); return default; }
        long? net = null;
        uint? freed = null;
        if (previous is { } last)
        {
            var gap = tick - last.Tick;
            if (gap <= 0 || gap > seconds * 1.6 || current.Allocated < last.Value.Allocated ||
                current.Freed < last.Value.Freed || current.Outstanding > current.Allocated)
                Reset();
            else
            {
                net = (long)current.Outstanding - last.Value.Outstanding;
                freed = current.Freed - last.Value.Freed;
            }
        }
        previous = (tick, current);
        if (current.Outstanding >= High) highSince ??= tick;
        else highSince = null;
        var sustained = tick - highSince >= Window;

        // 取距十分钟前最近的样本，容忍调度抖动，不把缺失当作零。
        var tolerance = Math.Min(18, seconds * .6);
        while (history.TryPeek(out var head) && tick - head.Tick > Window + tolerance) history.Dequeue();
        long? growth = null;
        var distance = double.PositiveInfinity;
        foreach (var point in history)
        {
            var delta = Math.Abs(tick - point.Tick - Window);
            if (delta > tolerance || delta >= distance) break;
            distance = delta;
            growth = (long)current.Outstanding - point.Count;
        }
        history.Enqueue((tick, current.Outstanding));
        if (history.Count > 256) history.Dequeue();

        var rapid = growth >= Growth && rising;
        rising = growth >= Growth;
        if (growth < Growth)
        {
            quietSince ??= tick;
            if (tick - quietSince >= Window) growthReported = false;
        }
        else quietSince = null;
        if (current.Outstanding < High) highReported = false;
        string? reason = null;
        if (rapid && !growthReported)
        {
            reason = $"连续两次十分钟净增至少 {Growth} 条，本次 +{growth} 条";
            growthReported = true;
            if (highSince.HasValue) highReported = true;
        }
        else if (sustained && !highReported && !rising)
        {
            reason = $"连续十分钟存量达到 {High} 条";
            highReported = true;
        }
        return new(net, freed, growth, rapid || sustained, reason);
    }
}

// 两次低频旁证只用于提醒。不会把候选 PID 交给任何处置动作。
internal sealed class UssmReview(string reason, uint count, double started)
{
    Dictionary<UssmActor, int>? first;
    double? observed;

    internal RuntimeEvent? Poll(double tick, DateTimeOffset now, Func<Dictionary<UssmActor, int>?> inspect)
    {
        if (tick - started > 120)
            return Notice(now, "复核已过期，未检查窗口。");
        if (observed is null)
        {
            observed = tick;
            first = inspect();
            return first is null ? Notice(now, "窗口复核不完整，未做归因。") : null;
        }
        if (tick - observed < 30) return null;
        if (first is null || inspect() is not { } second) return Notice(now, "窗口复核不完整，未做归因。");
        var matches = second.Keys.Where(a => a.Pid != Environment.ProcessId && a.ProcessCreated.HasValue &&
                a.ThreadCreated.HasValue && a.Image is not null && first.ContainsKey(a))
            .GroupBy(a => (a.Pid, a.Image))
            .Select(group => (group.Key.Pid, Image: group.Key.Image!,
                Count: group.Sum(actor => Math.Min(first[actor], second[actor]))))
            .OrderByDescending(row => IsOffice(row.Image)).ThenByDescending(row => row.Count).ToArray();
        if (matches.Length == 0) return Notice(now, "未见两次均命中的隐藏无响应线程。");
        var names = string.Join("、", matches.Take(6).Select(row => $"{row.Image}({row.Pid})×{row.Count}"));
        if (matches.Length > 6) names += $" 等 {matches.Length} 个进程";
        var advice = IsOffice(matches[0].Image) ? "请先保存 WPS 文档、核对同步，再自行确认是否退出。" : "请确认工作已保存，再决定是否退出。";
        return Notice(now, advice + $"两次命中隐藏无响应窗口的线程所属进程有 {names}。");
    }

    static bool IsOffice(string image) => image.StartsWith("wps", StringComparison.OrdinalIgnoreCase) ||
        image.ToLowerInvariant() is "et.exe" or "wpp.exe" or "kdocs.exe" or "ksolaunch.exe";

    RuntimeEvent Notice(DateTimeOffset now, string detail) => new(now, "Ussm 积压 · 待确认",
        $"{reason}，当时全机存量 {count} 条。{detail}窗口仅供排查，未自动关闭。", "warning", "alert");
}
