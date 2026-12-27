using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Zhulong.Runtime.Collectors;

// 复用现场的 3 秒节拍。连续快照只用于识别受影响者，不能推断哪个进程调用了回收接口。
internal sealed class StallReclaim : IDisposable
{
    const int MiB = 1024 * 1024;
    internal readonly record struct Reading(long Created, long WorkingSet, long Commit, long Cpu, string Image);
    readonly record struct Drop(int Pid, string Image, long Bytes)
    {
        public override string ToString() => $"{Image} PID {Pid} 下降 {Bytes / (double)MiB:F0} MiB";
    }
    readonly record struct Interval(long From, long To, int Count, long Total, Drop First, Drop Second, string? Service);

    byte[] buffer = [];
    Dictionary<int, Reading> previous = [], current = [];
    readonly Queue<Interval> history = new(24);
    long last;

    internal void Sample(long tick)
    {
        current.Clear();
        Observe(tick, ReadSnapshot() ? current : null, SysMainPid);
    }

    // 接管本次快照，下一次采样复用原基线字典。失败和长间隔必须断开差分。
    internal void Observe(long tick, Dictionary<int, Reading>? snapshot, Func<int> sysMain)
    {
        if (snapshot == null) { previous.Clear(); return; }
        if (previous.Count > 0 && tick > last && tick - last <= 6 * Stopwatch.Frequency)
        {
            if (history.Count == 24) history.Dequeue();
            history.Enqueue(Compare(tick, snapshot, sysMain));
        }
        (last, previous, current) = (tick, snapshot, previous);
    }

    Interval Compare(long tick, Dictionary<int, Reading> snapshot, Func<int> sysMain)
    {
        int count = 0;
        long total = 0;
        Drop first = default, second = default;
        foreach (var (pid, value) in snapshot)
        {
            if (!previous.TryGetValue(pid, out var before) || before.Created != value.Created) continue;
            long drop = before.WorkingSet - value.WorkingSet;
            if (drop < 2 * MiB || Math.Abs(before.Commit - value.Commit) >= drop / 2) continue;
            count++;
            total += drop;
            var candidate = new Drop(pid, value.Image, drop);
            if (drop > first.Bytes) (first, second) = (candidate, first);
            else if (drop > second.Bytes) second = candidate;
        }
        string? service = null;
        if (count >= 2 && total >= 32 * MiB)
        {
            int pid = sysMain();
            if (pid > 0 && previous.TryGetValue(pid, out var old) && snapshot.TryGetValue(pid, out var host) &&
                old.Created == host.Created && host.Cpu >= old.Cpu)
                service = $"同期 SysMain 宿主 PID {pid} 消耗 CPU 时间 {(host.Cpu - old.Cpu) / 10000d:F0} ms，仅供对照。";
        }
        return new(last, tick, count, total, first, second, service);
    }

    internal string Describe(long trigger, double? gap, long? peakTick = null)
    {
        // 仅比较完整落在现场内的区间。优先显示与峰值重叠的变化，再比较同步变化的进程数。
        long radius = 30 * Stopwatch.Frequency;
        long focus = peakTick ?? trigger;
        long end = focus + (long)(gap.GetValueOrDefault() * Stopwatch.Frequency / 1000);
        var rows = history.Where(x => x.From >= trigger - radius && x.To <= trigger + radius).ToArray();
        if (rows.Length == 0) return "工作集缺少可比较的进程快照。";
        var peak = rows.Where(x => x.Total >= 32 * MiB)
            .OrderByDescending(x => x.From <= end && x.To >= focus)
            .ThenByDescending(x => x.Count).ThenByDescending(x => x.Total).FirstOrDefault();
        if (peak.Count == 0) return $"工作集在 {rows.Length} 个可比区间内未见合计达 32 MiB 的疑似回收。";
        string Offset(long tick) => ((tick - trigger) / (double)Stopwatch.Frequency)
            .ToString("+0.0;-0.0;0", CultureInfo.InvariantCulture);
        string top = peak.Count > 1 ? $"{peak.First}、{peak.Second}" : peak.First.ToString();
        return $"工作集收缩（相对标记 {Offset(peak.From)} 至 {Offset(peak.To)} 秒）" +
            $"涉及 {peak.Count} 个存活进程，合计下降 {peak.Total / (double)MiB:F0} MiB，受影响者有 {top}。" +
            $"{peak.Service}仅凭快照无法确定回收发起者。";
    }

    // x64 SYSTEM_PROCESS_INFORMATION。首次按系统返回的长度分配，满载时最多保留 8 MiB。
    bool ReadSnapshot()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !OperatingSystem.IsWindows()) return false;
        var address = buffer.Length == 0 ? 0 : Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0);
        int status = NativeCounters.NtQuerySystemInformation(5, address, buffer.Length, out int size);
        if (status == unchecked((int)0xC0000004) && size > buffer.Length && size <= 8 * MiB)
        {
            buffer = GC.AllocateUninitializedArray<byte>(Math.Min(8 * MiB, size + 512 * 1024), pinned: true);
            address = Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0);
            status = NativeCounters.NtQuerySystemInformation(5, address, buffer.Length, out size);
        }
        if (status < 0 || size < 256 || size > buffer.Length) return false;
        var row = buffer.AsSpan(0, size);
        while (row.Length >= 256)
        {
            int next = BitConverter.ToInt32(row);
            long pid = BitConverter.ToInt64(row[80..]), created = BitConverter.ToInt64(row[32..]);
            if (pid is > 0 and <= int.MaxValue && created > 0)
            {
                string image = previous.TryGetValue((int)pid, out var old) && old.Created == created
                    ? old.Image : Image(row, address, size);
                current[(int)pid] = new(created, BitConverter.ToInt64(row[144..]), BitConverter.ToInt64(row[200..]),
                    BitConverter.ToInt64(row[40..]) + BitConverter.ToInt64(row[48..]), image);
            }
            if (next == 0) return current.Count > 0;
            if (next < 256 || next > row.Length) break;
            row = row[next..];
        }
        return false;
    }

    string Image(ReadOnlySpan<byte> row, nint address, int size)
    {
        int bytes = BitConverter.ToUInt16(row[56..]);
        long start = BitConverter.ToInt64(row[64..]) - address;
        return bytes > 0 && start >= 0 && start <= size - bytes
            ? Encoding.Unicode.GetString(buffer, (int)start, Math.Min(bytes, 128)).Replace('。', '·') : "未知进程";
    }

    // 只读服务状态，避免为取证申请启停权限。再用创建时间排除服务刚刚重启或 PID 复用。
    int SysMainPid()
    {
        var manager = OpenSCManagerW(0, 0, 1);
        if (manager == 0) return 0;
        nint service = 0;
        try
        {
            service = OpenServiceW(manager, "SysMain", 4);
            if (service == 0 || !QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _) ||
                status.State != 4 || !current.TryGetValue(status.Pid, out var host)) return 0;
            return UssmIdentity.Read(status.Pid, 0, DateTime.UtcNow.ToFileTimeUtc()).ProcessCreated == host.Created ? status.Pid : 0;
        }
        finally
        {
            if (service != 0) CloseServiceHandle(service);
            CloseServiceHandle(manager);
        }
    }

    public void Dispose()
    {
        buffer = [];
        previous.Clear();
        current.Clear();
        history.Clear();
    }

    [StructLayout(LayoutKind.Sequential)] struct ServiceStatus
    { public int Type, State, Controls, ExitCode, SpecificExitCode, Checkpoint, WaitHint, Pid, Flags; }
    [DllImport("advapi32.dll", ExactSpelling = true)] static extern nint OpenSCManagerW(nint machine, nint database, uint access);
    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern nint OpenServiceW(nint manager, string name, uint access);
    [DllImport("advapi32.dll")] static extern bool QueryServiceStatusEx(nint service, int level, out ServiceStatus status, int size, out int needed);
    [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(nint handle);
}
