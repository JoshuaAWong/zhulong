using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Zhulong.Runtime.Collectors;

internal readonly record struct StallDisk(int Number, double? ReadMs, double? WriteMs, uint Queue);
internal sealed record StallIo(long Tick, double? PagesInputPerSecond, StallDisk[] Disks);

// 由实时读数的既有节拍驱动。磁盘或性能计数器阻塞时最多占用一个后台任务。
internal sealed class StallIoSampler : IDisposable
{
    readonly NativeCounters.DiskPerformance?[] previous = new NativeCounters.DiskPerformance?[32];
    Task<StallIo?>? pending;
    long previousTick, retryAfter;
    IntPtr query, pages;
    bool triedPages;

    internal StallIo? Poll(uint disks, long now)
    {
        if (pending is { IsCompleted: false } || now < retryAfter) return null;
        StallIo? result = null;
        if (pending is not null)
        {
            result = pending.GetAwaiter().GetResult();
            if (result is null || Stopwatch.GetElapsedTime(result.Tick, now).TotalSeconds > 9)
            {
                // 慢设备恢复后先退让一分钟，旧读数不并入当前窗口。
                pending = null;
                retryAfter = now + 60 * Stopwatch.Frequency;
                return null;
            }
        }
        pending = Task.Run(() =>
        {
            try { return Read(disks); }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException)
            { return null; }
        });
        return result;
    }

    StallIo? Read(uint disks)
    {
        var started = Stopwatch.GetTimestamp();
        var consecutive = previousTick != 0 && Stopwatch.GetElapsedTime(previousTick, started).TotalSeconds <= 9;
        previousTick = started;
        double? rate;
        try { rate = ReadPages(); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        { rate = null; }
        var values = new List<StallDisk>(BitOperations.PopCount(disks));
        for (var number = 0; number < previous.Length; number++)
        {
            if ((disks & (1u << number)) == 0) { previous[number] = null; continue; }
            var current = NativeCounters.Disk(number);
            var prior = previous[number];
            previous[number] = current;
            if (current is not { } item) continue;
            double? read = null, write = null;
            if (consecutive && prior is { } last)
            {
                read = MeanMs(item.ReadTime, last.ReadTime, item.ReadCount, last.ReadCount);
                write = MeanMs(item.WriteTime, last.WriteTime, item.WriteCount, last.WriteCount);
            }
            values.Add(new(number, read, write, item.QueueDepth));
        }
        if (Stopwatch.GetElapsedTime(started).TotalSeconds > 3) return null;
        return new(started, consecutive ? rate : null, values.ToArray());
    }

    internal static double? MeanMs(long time, long previousTime, uint count, uint previousCount) =>
        time >= previousTime && count > previousCount
            ? (time - previousTime) / (double)TimeSpan.TicksPerMillisecond / (count - previousCount) : null;

    double? ReadPages()
    {
        if (!triedPages)
        {
            triedPages = true;
            if (PdhOpenQueryW(null, UIntPtr.Zero, out query) == 0)
                PdhAddEnglishCounterW(query, @"\Memory\Pages Input/sec", UIntPtr.Zero, out pages);
        }
        if (pages == IntPtr.Zero || PdhCollectQueryData(query) != 0 ||
            PdhGetFormattedCounterValue(pages, 0x200 | 0x8000, IntPtr.Zero, out var value) != 0 ||
            value.Status > 1 || !double.IsFinite(value.Number) || value.Number < 0) return null;
        return value.Number;
    }

    // 宿主先停采样循环。仍在系统调用中时，归还查询句柄由唯一在途任务完成后执行。
    public void Dispose()
    {
        if (pending is { IsCompleted: false } work)
            _ = work.ContinueWith(_ => Close(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        else Close();
    }
    void Close()
    {
        if (query != IntPtr.Zero) { PdhCloseQuery(query); query = IntPtr.Zero; }
    }

    [StructLayout(LayoutKind.Explicit)]
    struct Formatted { [FieldOffset(0)] public uint Status; [FieldOffset(8)] public double Number; }
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint PdhOpenQueryW(string? source, UIntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint PdhAddEnglishCounterW(IntPtr query, string path, UIntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out Formatted value);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);
}
