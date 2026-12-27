using System.Diagnostics;
using System.Runtime.InteropServices;
using Actor = Zhulong.Runtime.Collectors.StallLedger.Actor;

namespace Zhulong.Runtime.Collectors;

// 只订阅进程/线程生命周期、硬缺页、Win32k 争用和工作集交换。不取调用栈，不落原始事件。
internal sealed class StallTrace() : RealtimeTrace("Zhulong-Stall")
{
    static readonly Guid Win32k = new("8c416c79-d49b-4f01-a467-e56d3aa8234c");
    static readonly Guid Memory = new("d1d93ef7-e1f2-4f45-9943-03d245fe6c00");
    static readonly Guid Process = new("3d6fa8d0-fe05-11d0-9dda-00c04fd7ba7c");
    static readonly Guid Thread = new("3d6fa8d1-fe05-11d0-9dda-00c04fd7ba7c");
    static readonly Guid PageFault = new("3d6fa8d3-fe05-11d0-9dda-00c04fd7ba7c");
    static readonly long MinimumHold = Stopwatch.Frequency * 15 / 1000;
    readonly StallLedger ledger = new();
    // 单个 ProcessTrace 消费线程按时间处理。不同生命周期使用不同 Actor，不按 PID 合并。
    readonly Dictionary<int, Actor> processes = new();
    readonly Dictionary<int, Actor> threads = new();
    bool ui, memory;
    volatile bool invalid;
    long started;

    internal void Start()
    {
        StartSession(0x2003);
        ui = Enable(Win32k, 0x10000000) == 0;
        memory = Enable(Memory, 0x80) == 0;
        started = Stopwatch.GetTimestamp();
    }

    internal void CheckHealth()
    {
        Inspect();
        if (invalid) throw new NotSupportedException("事件格式不符或身份表超限");
    }

    internal string Describe(long mark, long focus, double? gap)
    {
        CheckHealth();
        var partial = mark - started < 30 * Stopwatch.Frequency ? "取证范围 启动未满前窗，早期事件可能缺失。 " : "";
        return partial + ledger.Describe(mark, focus, gap, ui, memory);
    }

    Actor Identity(int pid) => processes.TryGetValue(pid, out var who) ? who : StallLedger.Unknown;

    protected override void OnRecord(ref Record e)
    {
        if (invalid || e.Data == 0 || e.Tick <= 0) return;
        try
        {
            if (e.Provider == Win32k)
            {
                if (e.Id is not (164 or 166 or 167)) return;
                if (e.Version != 0 || e.Length < 12) { invalid = true; return; }
                var duration = Marshal.ReadInt64(e.Data);
                if (duration >= MinimumHold && duration <= e.Tick)
                    ledger.Lock(e.Tick, duration, Identity(e.Pid), e.Id != 167);
            }
            else if (e.Provider == PageFault && e.Opcode == 32)
            {
                // 事件头常为 PID -1。x64 HardFault 的请求线程及实际读取字节数在载荷末尾。
                if (e.Version != 2 || e.Length != 40) { invalid = true; return; }
                var tid = Marshal.ReadInt32(e.Data, 32);
                ledger.Fault(e.Tick, threads.GetValueOrDefault(tid, StallLedger.Unknown), (uint)Marshal.ReadInt32(e.Data, 36));
            }
            else if (e.Provider == Thread && e.Opcode is 1 or 2 or 3 or 4)
            {
                if (e.Length < 8) { invalid = true; return; }
                var tid = Marshal.ReadInt32(e.Data, 4);
                if (e.Opcode is 2 or 4) threads.Remove(tid);
                else if (threads.Count >= 65536) invalid = true;
                else threads[tid] = Identity(Marshal.ReadInt32(e.Data));
            }
            else if (e.Provider == Process && e.Opcode is 1 or 2 or 3 or 4)
            {
                if (e.Version != 4 || e.Length < 40) { invalid = true; return; }
                var pid = Marshal.ReadInt32(e.Data, 8);
                if (e.Opcode is 2 or 4) processes.Remove(pid);
                else if (processes.Count >= 8192) invalid = true;
                else processes[pid] = new(pid, Image(e.Data, e.Length));
            }
            else if (e.Provider == Memory && e.Id == 5)
            {
                // 只记录成功的 WorkingSetOutSwap 结束事件，排除换入、失败和空操作。
                if (e.Version > 1 || e.Length < (e.Version == 0 ? 12 : 16)) { invalid = true; return; }
                if (Marshal.ReadInt32(e.Data, 4) != 0) return;
                var pages = e.Version == 0 ? (uint)Marshal.ReadInt32(e.Data, 8) : Marshal.ReadInt64(e.Data, 8);
                if (pages > 0) ledger.OutSwap(e.Tick, Identity(e.Pid), Identity(Marshal.ReadInt32(e.Data)), pages);
            }
        }
        catch (Exception) { invalid = true; } // 异常不能越过原生回调边界。
    }

    // Windows 11 x64 Process V4。跳过 SID，仅读映像短名，绝不继续读取后面的命令行。
    static string Image(nint data, int size)
    {
        var offset = 40;
        if (Marshal.ReadInt32(data, 36) != 0)
        {
            if (size < 60) return "未知映像";
            offset = 60 + Marshal.ReadByte(data, 53) * 4;
        }
        int n = 0;
        while (offset + n < size && n < 128 && Marshal.ReadByte(data, offset + n) != 0) n++;
        if (n == 0 || n == 128 || offset + n >= size) return "未知映像";
        return Path.GetFileName(Marshal.PtrToStringAnsi(data + offset, n)!).Replace('。', '·');
    }
}
