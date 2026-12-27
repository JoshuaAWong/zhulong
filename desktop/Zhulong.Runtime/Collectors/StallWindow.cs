using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Zhulong.Core;

namespace Zhulong.Runtime.Collectors;

internal readonly record struct ForegroundId(int Pid, long? CreatedTicks, string? Name = null)
{
    internal static ForegroundId? Read(ForegroundId? previous)
    {
        if (GetWindowThreadProcessId(GetForegroundWindow(), out var pid) == 0 || pid <= 0) return null;
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid || !GetProcessTimes(process, out var created, out _, out _, out _)) return new(pid, null);
        var ticks = DateTime.FromFileTimeUtc(created).Ticks;
        if (previous is { } known && known.Pid == pid && known.CreatedTicks == ticks) return known;
        // 只在前台身份切换时查映像名，证据不包含窗口标题、命令行或路径。
        var image = new char[1024];
        var length = image.Length;
        var name = QueryFullProcessImageNameW(process, 0, image, ref length) ? Path.GetFileName(new string(image, 0, length)) : null;
        return new(pid, ticks, name);
    }
    public override string ToString() => CreatedTicks is { } ticks
        ? $"{Name} PID {Pid}（启动 {new DateTime(ticks, DateTimeKind.Utc).ToLocalTime():MM-dd HH:mm:ss}）".TrimStart() : $"PID {Pid}（身份未核实）";
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("kernel32.dll")] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, [Out] char[] name, ref int size);
}

internal sealed record StallPoint(long Tick, double? Cpu, double? Core, double? FreeGb, ForegroundId? Foreground,
    StallIo? Io, MetricValue? CpuTop = null, MetricValue? IoTop = null);

internal sealed class StallWindow(Func<long, long, double?, string>? evidence = null)
{
    internal const int FrameThresholdMs = 350;
    const int Radius = 30, CooldownSeconds = 300;
    readonly object gate = new();
    readonly Queue<StallPoint> points = new(24);
    // 每 500 ms 保留轮询峰值及首次长帧，保留手动标记前 30 秒，不受完整采样落库和清空的影响。
    readonly Queue<(long Tick, double Gap)> recent = new(128);
    (long Tick, double Gap)? peak;
    long lastTick;
    sealed record Marker(long Tick, DateTimeOffset Time, double? Gap);
    Marker? marker;
    RuntimeEvent? ready;
    long nextAutomatic;

    internal void Frame(long tick, DateTimeOffset time, double gap)
    {
        lock (gate)
        {
            if (recent.Count == 128) recent.Dequeue();
            recent.Enqueue((tick, gap));
            if (marker is { } active) Include(active, tick, gap);
            else if (gap >= FrameThresholdMs && tick >= nextAutomatic && ready is null) Begin(tick, time, gap);
        }
    }
    internal string Mark(long tick, DateTimeOffset time)
    {
        lock (gate)
        {
            if (marker is not null || ready is not null) return "已有一段卡顿记录正在采集或等待保存。";
            Begin(tick, time, null);
            return "已标记。约 30 秒后完成采集，随下一次完整采样保存到事件记录。";
        }
    }
    void Begin(long tick, DateTimeOffset time, double? gap)
    {
        marker = new(tick, time, gap);
        peak = null;
        foreach (var frame in recent) Include(marker, frame.Tick, frame.Gap);
        nextAutomatic = tick + CooldownSeconds * Stopwatch.Frequency;
    }
    void Include(Marker trigger, long tick, double gap)
    {
        if (Math.Abs(tick - trigger.Tick) <= Radius * Stopwatch.Frequency &&
            (peak is null || gap > peak.Value.Gap)) peak = (tick, gap);
    }
    internal void Observe(StallPoint point)
    {
        lock (gate)
        {
            if (lastTick != 0 && Stopwatch.GetElapsedTime(lastTick, point.Tick).TotalSeconds > 9)
                point = point with { Cpu = null, Core = null };
            lastTick = point.Tick;
            if (points.Count == 24) points.Dequeue();
            points.Enqueue(point);
            // 尾部帧要等呈现完成，ETW 也会延迟交付。多等一个读数周期，取值仍限制在原窗口。
            if (marker is not { } trigger || point.Tick < trigger.Tick + (Radius + 3) * Stopwatch.Frequency) return;
            ready = Describe(trigger, points);
            marker = null;
        }
    }
    internal RuntimeEvent? Ready { get { lock (gate) return ready; } }
    internal RuntimeEvent? Finish()
    {
        lock (gate)
        {
            if (marker is { } trigger) ready = Describe(trigger, points);
            marker = null;
            return ready;
        }
    }
    internal void Saved(RuntimeEvent item) { lock (gate) if (ReferenceEquals(item, ready)) ready = null; }

    RuntimeEvent Describe(Marker trigger, IEnumerable<StallPoint> history)
    {
        double Offset(long tick) => (tick - trigger.Tick) / (double)Stopwatch.Frequency;
        static string F(double? value, string format = "F1") => value?.ToString(format, CultureInfo.InvariantCulture) ?? "—";
        var all = history.ToArray();
        var rows = all.Where(p => Math.Abs(Offset(p.Tick)) <= Radius).ToArray();
        var cause = trigger.Gap is { } gap ? $"交互桌面呈现间隔 {gap:F0} ms" : "手动标记";
        var text = new List<string> { $"{cause}。标记前后各 {Radius} 秒，实际 {rows.Length} 个读数。" };
        if (peak is { } longest)
        {
            var offset = F(Offset(longest.Tick) * 1000, "+0;-0;0");
            text.Add($"现场最大停顿 {F(longest.Gap, "F0")} ms（相对标记 {offset} ms）。");
        }
        if (rows.Length != 0)
        {
            var nearest = rows.MinBy(p => Math.Abs(Offset(p.Tick)))!;
            text.Add($"覆盖 {Offset(rows[0].Tick):+0;-0;0} 至 {Offset(rows[^1].Tick):+0;-0;0} 秒。最近读数（{Offset(nearest.Tick):+0;-0;0} 秒）CPU {F(nearest.Cpu)}%，最忙核 {F(nearest.Core)}%，可用物理内存 {F(nearest.FreeGb)} GiB，前台 {nearest.Foreground?.ToString() ?? "未知"}。");
            var earlier = rows.Reverse().Where(p => p.Tick < trigger.Tick && p.Foreground.HasValue && p.Foreground != nearest.Foreground)
                .DistinctBy(p => p.Foreground).Take(3).Select(p => $"{p.Foreground}（{Offset(p.Tick):+0;-0;0} 秒）").ToArray();
            if (earlier.Length != 0) text.Add($"标记前还出现过 {string.Join("、", earlier)}。");
            foreach (var phase in rows.GroupBy(p => p.Tick < trigger.Tick ? "标记前" : "标记后"))
                text.Add($"{phase.Key}峰值 CPU {F(phase.Max(p => p.Cpu))}%、最忙核 {F(phase.Max(p => p.Core))}%，最低可用内存 {F(phase.Min(p => p.FreeGb))} GiB。");
            var tops = rows.SelectMany(p => new[] { p.CpuTop, p.IoTop }).OfType<MetricValue>()
                .Where(v => v.Value.HasValue && v.SampledAt is { } at && Math.Abs((at - trigger.Time).TotalSeconds) <= Radius)
                .GroupBy(v => v.Name).Select(g => g.MinBy(v => Math.Abs((v.SampledAt!.Value - trigger.Time).TotalSeconds))!);
            foreach (var top in tops)
                text.Add($"{top.SampledAt!.Value.LocalDateTime:HH:mm:ss} 完整采样{(top.Name == "cpu_top_pct" ? " CPU" : " I/O")}首位 {top.Label} {F(top.Value)} {top.Unit}。");
        }
        var io = all.Select(p => p.Io).OfType<StallIo>().Where(p => Math.Abs(Offset(p.Tick)) <= Radius).ToArray();
        text.Add($"分页读入峰值 {F(io.Select(p => p.PagesInputPerSecond).Max())} 页/秒。");
        var disks = io.SelectMany(p => p.Disks).GroupBy(d => d.Number).OrderBy(g => g.Key);
        var diskText = string.Join("；", disks.Select(g => $"盘{g.Key} 读 {F(g.Max(d => d.ReadMs))} / 写 {F(g.Max(d => d.WriteMs))} ms，队列 {g.Max(d => d.Queue)}"));
        text.Add(diskText.Length == 0 ? "逐盘数据未取得。" : $"各采样区间平均耗时和瞬时队列的峰值：{diskText}。");
        try
        {
            if (evidence?.Invoke(trigger.Tick, peak?.Tick ?? trigger.Tick, peak?.Gap) is { Length: > 0 } detail) text.Add(detail);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        {
            text.Add("进程取证失败，保留原始采样。");
        }
        return new(trigger.Time, "卡顿现场", string.Join(" ", text), "info", "diagnostic");
    }
}
