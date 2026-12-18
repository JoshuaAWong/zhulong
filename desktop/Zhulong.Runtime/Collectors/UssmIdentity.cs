using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Zhulong.Runtime.Collectors;

internal readonly record struct UssmActor(int Pid, int Tid, long? ProcessCreated, long? ThreadCreated, string? Image);

internal static class UssmIdentity
{
    const uint ProcessQueryLimitedInformation = 0x1000;
    const uint ThreadQueryLimitedInformation = 0x0800;

    internal static UssmActor Read(int pid, int tid, long eventFileTime)
    {
        // 事件和创建时间均用 UTC FILETIME。进程已退出或编号已复用时，不拿新进程补旧事件。
        var unknown = new UssmActor(pid, tid, null, null, null);
        if (pid <= 0 || eventFileTime <= 0) return unknown;
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process.IsInvalid || !GetProcessTimes(process, out var created, out _, out _, out _)
            || created <= 0 || created > eventFileTime) return unknown;

        var path = new char[1024];
        var length = path.Length;
        var image = QueryFullProcessImageNameW(process, 0, path, ref length)
            ? Path.GetFileName(path.AsSpan(0, length)).ToString() : null;
        var owner = new UssmActor(pid, tid, created, null, image);
        if (tid <= 0) return owner;
        using var thread = OpenThread(ThreadQueryLimitedInformation, false, tid);
        if (thread.IsInvalid || GetProcessIdOfThread(thread) != pid
            || !GetThreadTimes(thread, out var started, out _, out _, out _)
            || started < created || started > eventFileTime) return owner;
        return owner with { ThreadCreated = started };
    }

    internal static Dictionary<UssmActor, int>? Hidden(int budgetMilliseconds = 0)
    {
        // 先一次枚举当前桌面的顶层窗口，离开枚举回调后每个命中线程只查一次身份。
        var start = Environment.TickCount64;
        bool Expired() => budgetMilliseconds > 0 && Environment.TickCount64 - start >= budgetMilliseconds;
        var snapshot = DateTime.UtcNow.ToFileTimeUtc();
        var counts = new Dictionary<(int Pid, int Tid), int>();
        if (!EnumWindows((window, _) =>
        {
            if (Expired()) return false;
            if (IsWindowVisible(window) || !IsHungAppWindow(window)) return true;
            var tid = GetWindowThreadProcessId(window, out var pid);
            if (pid > 0 && tid > 0) counts[(pid, tid)] = counts.GetValueOrDefault((pid, tid)) + 1;
            return true;
        }, IntPtr.Zero)) return null;

        var result = new Dictionary<UssmActor, int>(counts.Count);
        foreach (var (key, count) in counts)
        {
            if (Expired()) return null;
            result.Add(Read(key.Pid, key.Tid, snapshot), count);
        }
        return Expired() ? null : result;
    }

    delegate bool WindowCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr window);
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("kernel32.dll")] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, [Out] char[] path, ref int size);
    [DllImport("kernel32.dll")] static extern SafeWaitHandle OpenThread(uint access, bool inherit, int tid);
    [DllImport("kernel32.dll")] static extern int GetProcessIdOfThread(SafeWaitHandle thread);
    [DllImport("kernel32.dll")] static extern bool GetThreadTimes(SafeWaitHandle thread, out long created, out long exited, out long kernel, out long user);
}
