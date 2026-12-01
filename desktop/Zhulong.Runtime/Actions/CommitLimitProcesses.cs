using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Zhulong.Runtime.Actions;

internal readonly record struct CommitLimitCandidate(string Name, int Pid, long Created, string? Path, long? PrivateBytes);

// 每轮只遍历一份进程名快照，只有命中名单才查询进程；创建时间、映像和提交来自同一只读句柄。
internal static class CommitLimitProcesses
{
    [InlineArray(260)]
    struct WideName { ushort first; }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessEntry
    {
        internal uint Size, Usage, Pid;
        internal nuint Heap;
        internal uint Module, Threads, Parent;
        internal int Priority;
        internal uint Flags;
        internal WideName Image;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryCounters
    {
        internal uint Size, PageFaults;
        internal nuint PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool,
            PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    internal static List<CommitLimitCandidate> Read(HashSet<string> names, Func<int, long, string?> knownImage)
    {
        var found = new List<CommitLimitCandidate>();
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        var lookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
        var more = Process32FirstW(snapshot, ref entry);
        while (more)
        {
            ReadOnlySpan<ushort> buffer = entry.Image;
            var image = MemoryMarshal.Cast<ushort, char>(buffer);
            var end = image.IndexOf('\0');
            if (entry.Pid <= int.MaxValue && end > 0 && lookup.TryGetValue(image[..end], out var name))
                found.Add(Inspect(name, (int)entry.Pid, knownImage));
            more = Process32NextW(snapshot, ref entry);
        }
        var error = Marshal.GetLastWin32Error();
        if (error != 18) throw new Win32Exception(error);
        return found;
    }

    static CommitLimitCandidate Inspect(string name, int pid, Func<int, long, string?> knownImage)
    {
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid || !GetProcessTimes(process, out var created, out _, out _, out _))
            return new(name, pid, 0, null, null);
        var ticks = DateTime.FromFileTimeUtc(created).Ticks;
        var image = knownImage(pid, ticks) ?? ImagePath(process);
        var size = (uint)Marshal.SizeOf<MemoryCounters>();
        long? bytes = K32GetProcessMemoryInfo(process, out var memory, size) ? checked((long)memory.PrivateUsage) : null;
        return new(name, pid, ticks, image, bytes);
    }

    static string? ImagePath(SafeProcessHandle process)
    {
        for (var capacity = 512; capacity <= 32768; capacity *= 2)
        {
            var path = new StringBuilder(capacity);
            var length = (uint)capacity;
            if (QueryFullProcessImageNameW(process, 0, path, ref length)) return path.ToString();
            if (Marshal.GetLastWin32Error() != 122) break;
        }
        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool K32GetProcessMemoryInfo(SafeProcessHandle process, out MemoryCounters counters, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref uint length);
}
