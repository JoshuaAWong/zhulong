using System.Runtime.InteropServices;
using Zhulong.Core;

namespace Zhulong.Runtime.Collectors;

// 系统池标签按全机汇总，不带分配进程身份。只读 Ussm 的分页池字段。
internal sealed class UssmPool
{
    internal const uint Tag = 0x6d737355;
    internal readonly record struct Sample(uint Allocated, uint Freed, uint Outstanding, ulong Bytes);
    readonly byte[] buffer = GC.AllocateUninitializedArray<byte>(512 * 1024, pinned: true);
    (Sample? Value, double Tick) saved, pending;

    internal Sample? Read()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return null;
        var address = Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0);
        var status = NativeCounters.NtQuerySystemInformation(0x16, address, buffer.Length, out var length);
        return status < 0 || length < 0 || length > buffer.Length ? null : Parse(buffer.AsSpan(0, length));
    }

    internal static Sample? Parse(ReadOnlySpan<byte> data)
    {
        // x64 的 SYSTEM_POOLTAG_INFORMATION 在计数后对齐到 8 字节，每个标签项 40 字节。
        const int header = 8, stride = 40;
        if (data.Length < header) return null;
        var count = BitConverter.ToUInt32(data);
        if (count > (data.Length - header) / stride) return null;
        for (var i = 0; i < count; i++)
        {
            var row = data.Slice(header + i * stride, stride);
            if (BitConverter.ToUInt32(row) != Tag) continue;
            var allocated = BitConverter.ToUInt32(row[4..]);
            var freed = BitConverter.ToUInt32(row[8..]);
            return new(allocated, freed, unchecked(allocated - freed), BitConverter.ToUInt64(row[16..]));
        }
        return null;
    }

    internal RuntimeEvent? BeginSave(Sample? sample, double tick, int sampleSeconds, DateTimeOffset time,
        Dictionary<string, MetricValue> metrics)
    {
        SystemMonitor.Put(metrics, time, "ussm_allocated", sample?.Allocated, "条");
        SystemMonitor.Put(metrics, time, "ussm_freed", sample?.Freed, "条");
        SystemMonitor.Put(metrics, time, "ussm_outstanding", sample?.Outstanding, "条");
        SystemMonitor.Put(metrics, time, "ussm_bytes", sample?.Bytes, "B");
        pending = (sample, tick);
        // 允许一次写库失败后补算。缺测、休眠长间隔和计数回退时重新起算。
        var elapsed = tick - saved.Tick;
        if (saved.Value is not { } before || sample is not { } current ||
            elapsed <= 0 || elapsed > sampleSeconds * 2.5 ||
            current.Allocated < before.Allocated || current.Freed < before.Freed)
        {
            saved = default;
            return null;
        }
        var allocated = current.Allocated - before.Allocated;
        var freed = current.Freed - before.Freed;
        var net = (long)allocated - freed;
        if (freed < 2000 && net < 2000) return null;
        return new(time, "Ussm 分页池变化",
            $"全机近 {elapsed:F1} 秒分配 {allocated} 条，释放 {freed} 条，净变化 {net:+0;-0;0} 条，" +
            $"未释放 {before.Outstanding} → {current.Outstanding} 条。池标签不含进程身份。", "info", "diagnostic");
    }

    internal void CompleteSave() => saved = pending;
}
