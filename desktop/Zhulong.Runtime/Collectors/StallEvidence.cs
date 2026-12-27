using System.ComponentModel;
using System.Diagnostics;

namespace Zhulong.Runtime.Collectors;

// 由实时读数的单一循环调用，停机时先完成现场再回收资源。只启动自己的会话，不接管同名会话。
internal sealed class StallEvidence : IDisposable
{
    readonly StallReclaim reclaim = new();
    StallTrace? trace;
    string? unavailable;
    long checkAt;
    readonly Queue<(long Tick, string Target)> trims = new();

    internal void Trimmed(long tick, string target)
    {
        lock (trims)
        {
            if (trims.Count == 64) trims.Dequeue();
            trims.Enqueue((tick, target));
        }
    }

    internal void Sample(long tick)
    {
        if (unavailable == null)
        {
            try
            {
                if (trace == null)
                {
                    trace = new();
                    trace.Start();
                }
                if (tick >= checkAt)
                {
                    trace.CheckHealth();
                    checkAt = tick + 30 * Stopwatch.Frequency;
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { Disable(e); }
        }
        try { reclaim.Sample(tick); }
        catch (Exception e) when (e is not OutOfMemoryException) { reclaim.Dispose(); }
    }

    internal string Describe(long mark, long focus, double? gap)
    {
        string? report = null;
        try { report = trace?.Describe(mark, focus, gap); }
        catch (Exception e) when (e is not OutOfMemoryException) { Disable(e); }
        string own;
        lock (trims)
            own = string.Join("、", trims.Where(x => Math.Abs(x.Tick - mark) <= 30 * Stopwatch.Frequency)
                .Select(x => x.Target).Distinct().Take(3));
        var known = own.Length == 0 ? "" : $" 工作集整理 烛龙已执行整理，目标 {own}。";
        return $"{report ?? unavailable ?? "进程取证 尚未启动。"} {reclaim.Describe(mark, gap, focus)}{known}";
    }

    void Disable(Exception error)
    {
        var reason = error switch
        {
            Win32Exception e => $"系统错误 {e.NativeErrorCode}",
            NotSupportedException => "不支持此事件格式或身份表超限",
            InvalidDataException => "事件丢失",
            _ => "跟踪不可用"
        };
        unavailable = $"进程取证 {reason}，本次不归属界面锁、硬缺页和换出事件。";
        CloseTrace();
    }

    void CloseTrace()
    {
        try { trace?.Dispose(); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        trace = null;
    }

    public void Dispose()
    {
        CloseTrace();
        reclaim.Dispose();
    }
}
