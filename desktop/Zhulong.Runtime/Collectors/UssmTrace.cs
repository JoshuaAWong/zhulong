using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Zhulong.Runtime.Collectors;

// 仅 Windows 11 x64。按 Windows SDK 的 EVENT_TRACE_PROPERTIES / EVENT_TRACE_LOGFILEW /
// EVENT_RECORD 布局声明实际使用的字段。独立实时会话，不启用全池、栈、上下文切换或文件记录。
internal sealed class UssmTrace : IDisposable
{
    internal const string Name = "Zhulong-Ussm";
    static readonly Guid Pool = new("0268a8b6-74fd-4302-9dd0-6e8f1795c0cf");
    [StructLayout(LayoutKind.Explicit, Size = 2048)]
    struct Properties
    {
        [FieldOffset(0)] internal uint Size;
        [FieldOffset(24)] internal Guid Guid;
        [FieldOffset(40)] internal uint Clock;
        [FieldOffset(44)] internal uint Flags;
        [FieldOffset(48)] internal uint BufferKiB;
        [FieldOffset(52)] internal uint Minimum;
        [FieldOffset(56)] internal uint Maximum;
        [FieldOffset(64)] internal uint Mode;
        [FieldOffset(68)] internal uint FlushSeconds;
        [FieldOffset(72)] internal uint Extensions;
        [FieldOffset(512)] internal uint Header;
        [FieldOffset(516)] internal uint GroupHeader;
        [FieldOffset(524)] internal uint Group1;
        [FieldOffset(552)] internal uint FilterHeader;
        [FieldOffset(556)] internal uint PoolTag;
        [FieldOffset(80)] internal uint Buffers;
        [FieldOffset(88)] internal uint EventsLost;
        [FieldOffset(100)] internal uint RealTimeLost;
        [FieldOffset(116)] internal uint NameOffset;
    }
    [StructLayout(LayoutKind.Explicit, Size = 448)]
    struct LogFile
    {
        [FieldOffset(8)] internal nint Logger;
        [FieldOffset(28)] internal uint Mode;
        [FieldOffset(424)] internal nint Callback;
    }
    [StructLayout(LayoutKind.Explicit, Size = 112)]
    struct Record
    {
        [FieldOffset(8)] internal int Tid;
        [FieldOffset(12)] internal int Pid;
        [FieldOffset(16)] internal long Tick;
        [FieldOffset(24)] internal Guid Provider;
        [FieldOffset(45)] internal byte Opcode;
        [FieldOffset(86)] internal ushort Length;
        [FieldOffset(96)] internal nint Data;
    }
    delegate void Receive(ref Record record);
    readonly Receive receive;
    readonly object gate = new();
    List<UssmEvent> pending = [];
    volatile string? fault;
    ulong handle, reader = ulong.MaxValue;
    Task<uint>? worker;

    internal UssmTrace() => receive = OnRecord;

    internal void Start()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Ussm 追踪需要 Windows 11 x64");
        var p = new Properties { Size = 2048, Guid = Guid.NewGuid(), Clock = 1, Flags = 0x20000,
            BufferKiB = 64, Minimum = 16, Maximum = 128, Mode = 0x02000100, FlushSeconds = 1, NameOffset = 120,
            // TRACE_ENABLE_FLAG_EXT_HEADER，扩展区偏移 512，两个条目共 12 个 ULONG。
            // 第一项为 8 组 PERFINFO_GROUPMASK（只启用 PERF_POOL），第二项只含 Ussm。
            Extensions = 0x80FF0000 | 512, Header = (2 << 16) | 12,
            GroupHeader = (1 << 16) | 9, Group1 = 0x40, FilterHeader = (4 << 16) | 2, PoolTag = UssmPool.Tag };
        Check(StartTraceW(out var session, Name, ref p), "StartTrace");
        handle = session;
        var logger = Marshal.StringToHGlobalUni(Name);
        try
        {
            // 实时、原始 QPC 时间、EVENT_RECORD 回调。
            var log = new LogFile { Logger = logger, Mode = 0x10001100, Callback = Marshal.GetFunctionPointerForDelegate(receive) };
            reader = OpenTraceW(ref log);
            if (reader == ulong.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(logger); }
        worker = Task.Factory.StartNew(() => ProcessTrace([reader], 1, 0, 0), TaskCreationOptions.LongRunning);
    }

    void OnRecord(ref Record e)
    {
        if (fault != null || e.Provider != Pool || e.Opcode is not (32 or 34)) return;
        if (e.Length != 24 || e.Data == 0 || Marshal.ReadInt32(e.Data, 4) != UssmPool.Tag)
        {
            fault = "池标签或事件布局不符";
            return;
        }
        var entry = new UssmEvent(e.Tick, Marshal.ReadInt64(e.Data, 16), Marshal.ReadInt64(e.Data, 8),
            e.Pid, e.Tid, e.Opcode == 32);
        lock (gate)
        {
            if (pending.Count == 262144) fault = "实时队列超限";
            else pending.Add(entry);
        }
    }

    internal List<UssmEvent> Drain()
    {
        lock (gate)
        {
            if (fault != null) throw new InvalidDataException(fault);
            var result = pending;
            pending = [];
            return result;
        }
    }

    internal uint Inspect(bool stop = false)
    {
        if (!stop && worker?.IsCompleted == true)
            throw new InvalidOperationException($"ETW 意外结束 {worker.Result}");
        var p = new Properties { Size = 2048, NameOffset = 120 };
        Check(ControlTraceW(handle, null, ref p, stop ? 1u : 0u), stop ? "StopTrace" : "QueryTrace");
        if (stop)
        {
            handle = 0;
            if (worker != null && !worker.Wait(5000)) throw new TimeoutException("ETW 尾段未交付");
            if (worker != null) Check(worker.Result, "ProcessTrace");
        }
        if (p.EventsLost != 0 || p.RealTimeLost != 0)
            throw new InvalidDataException($"ETW 丢事件 {p.EventsLost}，丢缓冲 {p.RealTimeLost}，中断配对");
        return p.Buffers * p.BufferKiB;
    }

    public void Dispose()
    {
        try { if (handle != 0) Inspect(true); }
        finally
        {
            if (reader != ulong.MaxValue) CloseTrace(reader);
            GC.KeepAlive(receive);
        }
    }

    static void Check(uint code, string operation)
    {
        if (code != 0) throw new Win32Exception((int)code, $"{operation} ({code})");
    }
    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern uint StartTraceW(out ulong id, string name, ref Properties properties);
    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern uint ControlTraceW(ulong id, string? name, ref Properties properties, uint control);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] static extern ulong OpenTraceW(ref LogFile log);
    [DllImport("advapi32.dll")] static extern uint ProcessTrace(ulong[] handles, uint count, nint start, nint end);
    [DllImport("advapi32.dll")] static extern uint CloseTrace(ulong reader);
}

internal readonly record struct UssmEvent(long Tick, long Address, long Size, int Pid, int Tid, bool Allocation);
