using System.Diagnostics;

namespace Zhulong.Runtime.Collectors;

// 单独保留稀疏的锁和换出事件。硬缺页按进程和 100 ms 时间段累计，突发读入不挤走界面证据。
internal sealed class StallLedger
{
    internal sealed class Actor(int pid, string name)
    {
        internal readonly int Pid = pid;
        public override string ToString() => Pid > 0 ? $"{name} PID {Pid}" : "进程未识别";
    }

    internal static readonly Actor Unknown = new(0, "");
    static readonly long Hz = Stopwatch.Frequency;
    static readonly long Slice = Hz / 10;
    readonly object gate = new();
    readonly Dictionary<Actor, long>[] reads = new Dictionary<Actor, long>[720];
    readonly long[] slots = new long[720];
    readonly Queue<Hold> locks = new();
    readonly Queue<Swap> swaps = new();
    long clipped;
    readonly record struct Hold(long End, long Duration, Actor Who, bool Wait);
    readonly record struct Swap(long Tick, Actor Sender, Actor Target, long Pages);

    internal void Fault(long tick, Actor actor, uint bytes)
    {
        var slot = tick / Slice;
        var index = (int)(slot % reads.Length);
        lock (gate)
        {
            var bin = reads[index] ??= new();
            if (slots[index] != slot)
            {
                if (slots[index] > slot) { clipped = Math.Max(clipped, tick); return; }
                bin.Clear();
                slots[index] = slot;
            }
            if (bin.Count >= 32 && !bin.ContainsKey(actor))
            {
                clipped = Math.Max(clipped, tick);
                actor = Unknown;
            }
            bin[actor] = bin.GetValueOrDefault(actor) + bytes;
        }
    }

    internal void Lock(long end, long duration, Actor actor, bool wait)
    {
        lock (gate)
        {
            if (locks.Count == 4096) clipped = Math.Max(clipped, locks.Dequeue().End);
            locks.Enqueue(new(end, duration, actor, wait));
        }
    }

    internal void OutSwap(long tick, Actor sender, Actor target, long pages)
    {
        lock (gate)
        {
            if (swaps.Count == 256) clipped = Math.Max(clipped, swaps.Dequeue().Tick);
            swaps.Enqueue(new(tick, sender, target, pages));
        }
    }

    static string Top(Dictionary<Actor, long> bytes)
    {
        if (bytes.Count == 0) return "未观测到读入";
        return string.Join("、", bytes.OrderByDescending(p => p.Value).ThenBy(p => p.Key.Pid).Take(3)
            .Select(p => $"{p.Key} {p.Value / 1024.0:F0} KiB"));
    }

    internal string Describe(long mark, long focus, double? gap, bool ui, bool memory)
    {
        var from = mark - 30 * Hz;
        var to = mark + 30 * Hz;
        var end = focus + (long)((gap ?? 0) * Hz / 1000);
        var near = new Dictionary<Actor, long>();
        var total = new Dictionary<Actor, long>();
        Hold[] held;
        Swap[] moved;
        bool limited;
        lock (gate)
        {
            limited = clipped != 0 && clipped >= from;
            held = locks.Where(l => l.End >= from && l.End - l.Duration <= to).ToArray();
            moved = swaps.Where(s => s.Tick >= from && s.Tick <= to).ToArray();
            for (int i = 0; i < slots.Length; i++)
            {
                var tick = slots[i] * Slice;
                if (reads[i] is not { } bin || tick < from || tick + Slice > to) continue;
                foreach (var (who, bytes) in bin)
                {
                    total[who] = total.GetValueOrDefault(who) + bytes;
                    if (tick + Slice > focus - Hz && tick <= end + Hz)
                        near[who] = near.GetValueOrDefault(who) + bytes;
                }
            }
        }

        string Offset(long tick) => $"{(tick - mark) * 1000.0 / Hz:+0;-0;0} ms";
        static string Ms(long duration) => $"{duration * 1000.0 / Hz:F1} ms";
        var pivot = gap.HasValue ? "峰值前后各约 1 秒（含停顿）" : "标记前后各约 1 秒";
        var lines = new List<string>();
        if (limited) lines.Add("取证范围 达到容量上限，部分事件缺失或合并。");
        // 优先展示与停顿实际重叠的持锁；只把同时段其他线程的等待列为旁证。
        long Overlap(Hold l) => Math.Max(0, Math.Min(l.End, end) - Math.Max(l.End - l.Duration, focus));
        var holder = held.Where(l => !l.Wait).OrderByDescending(Overlap).ThenByDescending(l => l.Duration).FirstOrDefault();
        if (!ui) lines.Add("界面锁 当前系统未提供界面锁事件。");
        else if (holder.Duration == 0) lines.Add("界面锁 未观测到至少 15 ms 的持锁。");
        else
        {
            var timed = Overlap(holder);
            var wait = held.Where(w => w.Wait && w.Who.Pid > 0 && w.Who.Pid != holder.Who.Pid &&
                w.End - w.Duration < holder.End && w.End > holder.End - holder.Duration &&
                Math.Abs(w.End - holder.End) <= Hz / 100).OrderByDescending(w => w.Duration).FirstOrDefault();
            var relation = gap == null ? "" : timed > 0 ? $"，与最大停顿重叠 {Ms(timed)}" : "，未与最大停顿重叠";
            var other = wait.Duration > 0 ? $"，同期 {wait.Who} 等待 {Ms(wait.Duration)}" : "";
            lines.Add($"界面锁 {holder.Who} 持锁 {Ms(holder.Duration)}（释放于标记 {Offset(holder.End)}）{relation}{other}。");
        }
        lines.Add($"硬缺页读入 {pivot}按读量 {Top(near)}。");
        lines.Add($"现场读入 前后 30 秒内按读量 {Top(total)}，含映射文件等，非分页文件专属。");
        if (!memory) lines.Add("工作集换出 系统未提供换出事件。");
        else if (moved.Length != 0)
        {
            var swap = moved.MaxBy(s => s.Pages);
            lines.Add($"工作集换出 观测到 {moved.Length} 次，最大一笔由 {swap.Sender} 记录，目标 {swap.Target}，处理 {swap.Pages} 页（标记 {Offset(swap.Tick)}），记录进程未必是发起者。");
        }
        else lines.Add("工作集换出 未捕获明确换出事件，无法据此识别回收发起者。");
        return string.Join(" ", lines);
    }
}
