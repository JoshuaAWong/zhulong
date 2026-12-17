using System.Diagnostics;

namespace Zhulong.Runtime.Collectors;

// 单消费者。地址只在本轮内存中作键，不写文件。释放执行者与已配对的分配者分别计数。
internal sealed class UssmLedger
{
    internal const int Threshold = 2000;
    static readonly long Window = 10 * Stopwatch.Frequency;
    internal readonly record struct Origin(long Tick, long Size, UssmActor Actor);
    internal readonly record struct Release(long Tick, UssmActor Actor, Origin? Source);
    readonly Dictionary<long, Origin> live = [];
    readonly Queue<Release> recent = new();
    internal long Allocated { get; private set; }
    internal long Freed { get; private set; }
    internal long Paired { get; private set; }
    internal int Outstanding => live.Count;
    internal int MaxInWindow { get; private set; }
    internal Burst? Active { get; private set; }

    internal sealed class Burst(long first, long trigger)
    {
        internal long First => first;
        internal long Trigger => trigger;
        internal long Last { get; private set; }
        internal int Count { get; private set; }
        internal int Unknown { get; private set; }
        internal int OlderThanMinute { get; private set; }
        internal Dictionary<UssmActor, int> Releasers { get; } = [];
        internal Dictionary<UssmActor, int> Allocators { get; } = [];
        internal void Add(Release item)
        {
            Last = item.Tick;
            Count++;
            Releasers[item.Actor] = Releasers.GetValueOrDefault(item.Actor) + 1;
            if (item.Source is not { } source) { Unknown++; return; }
            Allocators[source.Actor] = Allocators.GetValueOrDefault(source.Actor) + 1;
            if (item.Tick - source.Tick >= 60 * Stopwatch.Frequency) OlderThanMinute++;
        }
    }

    // 达线时回收窗口内的明细，继续合并随后 5 秒的释放。下一批重新计数，避免重复归因。
    internal Burst? Finish(long tick)
    {
        if (Active is not { } batch || tick - batch.Trigger <= 5 * Stopwatch.Frequency) return null;
        Active = null;
        return batch;
    }

    internal void Observe(UssmEvent item, UssmActor actor)
    {
        if (item.Address == 0 || item.Size <= 0) throw new InvalidDataException("Ussm 地址或大小无效");
        if (item.Allocation)
        {
            if (live.Count >= 300000 || !live.TryAdd(item.Address, new(item.Tick, item.Size, actor)))
                throw new InvalidDataException("Ussm 配对表超限或重复分配，停止归因");
            Allocated++;
            return;
        }
        Origin? origin = null;
        if (live.Remove(item.Address, out var source))
        {
            if (source.Size != item.Size || source.Tick > item.Tick)
                throw new InvalidDataException("Ussm 生命周期不一致");
            origin = source;
            Paired++;
        }
        Freed++;
        var release = new Release(item.Tick, actor, origin);
        if (Active != null) { Active.Add(release); return; }
        while (recent.TryPeek(out var old) && item.Tick - old.Tick > Window) recent.Dequeue();
        recent.Enqueue(release);
        MaxInWindow = Math.Max(MaxInWindow, recent.Count);
        if (recent.Count < Threshold) return;
        Active = new Burst(recent.Peek().Tick, item.Tick);
        while (recent.TryDequeue(out var part)) Active.Add(part);
    }

    internal Dictionary<UssmActor, int> Retained(long now)
    {
        var counts = new Dictionary<UssmActor, int>();
        foreach (var item in live.Values)
            if (now - item.Tick >= 60 * Stopwatch.Frequency)
                counts[item.Actor] = counts.GetValueOrDefault(item.Actor) + 1;
        return counts;
    }
}
