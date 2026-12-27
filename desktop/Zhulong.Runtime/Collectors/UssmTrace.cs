using System.Runtime.InteropServices;

namespace Zhulong.Runtime.Collectors;

internal sealed class UssmTrace() : RealtimeTrace(Name)
{
    internal const string Name = "Zhulong-Ussm";
    static readonly Guid Pool = new("0268a8b6-74fd-4302-9dd0-6e8f1795c0cf");
    readonly object gate = new();
    List<UssmEvent> pending = [];
    volatile string? fault;

    internal void Start() => StartSession(0, pool: true);

    protected override void OnRecord(ref Record e)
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

}

internal readonly record struct UssmEvent(long Tick, long Address, long Size, int Pid, int Tid, bool Allocation);
