using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace Zhulong.Runtime.Actions;

internal sealed class CommitLimitJob
{
    const uint Synchronize = 0x00100000, QueryProcess = 0x1000, SetQuota = 0x0100, TerminateRight = 0x0001;
    // Windows分配Job要求终止权限，烛龙只用此句柄分配Job。
    const uint ProcessRights = Synchronize | QueryProcess | SetQuota | TerminateRight;
    const uint ProcessMemory = 0x0100;
    const uint SilentBreakaway = 0x1000;
    const int ExtendedLimitInformation = 9;
    readonly JobHandle handle;

    CommitLimitJob(JobHandle handle) => this.handle = handle;

    internal static (CommitLimitJob? Job, string Status) TryApply(int pid, long expectedCreatedTicks,
        string expectedPath, ulong limitBytes)
    {
        if (pid <= 0 || pid == Environment.ProcessId)
            return (null, "skipped:protected_process");
        if (expectedCreatedTicks <= 0 || !Path.IsPathFullyQualified(expectedPath) || limitBytes == 0 ||
            (UIntPtr.Size == 4 && limitBytes > uint.MaxValue))
            return (null, "skipped:invalid_limit");
        if (SafetyPolicy.NameBlocked(Path.GetFileName(expectedPath)))
            return (null, "skipped:protected_process");
        // 长时间在前台的目标只读一次窗口PID，避免重试时重复申请句柄和Job。
        if (IsForeground(pid)) return (null, "skipped:foreground");

        using var process = OpenProcess(ProcessRights, false, pid);
        if (process.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            return (null, error is 87 or 1168 ? "skipped:process_gone" : $"degraded:open_process:{error}");
        }
        if (!GetProcessTimes(process, out var created, out _, out _, out _))
            return (null, Failure("read_identity"));
        if (DateTime.FromFileTimeUtc(created).Ticks != expectedCreatedTicks)
            return (null, "skipped:pid_reused");
        var image = new StringBuilder(32768);
        uint imageLength = (uint)image.Capacity;
        if (!QueryFullProcessImageName(process, 0, image, ref imageLength))
            return (null, Failure("read_image"));
        var actualPath = image.ToString();
        if (!string.Equals(expectedPath, actualPath, StringComparison.OrdinalIgnoreCase))
            return (null, "skipped:path_mismatch");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrEmpty(windows) || actualPath.StartsWith(
                Path.TrimEndingDirectorySeparator(windows) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return (null, "skipped:system_path");
        if (!IsOwnedByCurrentUser(process))
            return (null, "skipped:account_unverified");
        if (!ProcessIdToSessionId(pid, out var session) || session == 0 || session != CurrentSessionId())
            return (null, "skipped:session_unverified");

        var job = CreateJobObject(IntPtr.Zero, null);
        var bound = false;
        try
        {
            if (job.IsInvalid) return (null, Failure("create_job"));
            if (!Configure(job, limitBytes)) return (null, Failure("set_limit"));
            if (!IsProcessInJob(process, IntPtr.Zero, out var inJob)) return (null, Failure("query_job"));
            // 空Job允许系统在兼容情况下嵌套；既有Job的设置保持不变。
            if (IsForeground(pid)) return (null, "skipped:foreground");
            var wait = WaitForSingleObject(process, 0);
            if (wait == 0) return (null, "skipped:process_gone");
            if (wait != 258) return (null, Failure("query_process_state"));
            if (!AssignProcessToJobObject(job, process)) return (null, Failure("bind_job"));
            bound = true;
            return (new CommitLimitJob(job), inJob ? "applied:nested" : "applied");
        }
        finally
        {
            if (!bound) job.Dispose();
        }
    }

    internal string Release()
    {
        if (handle.IsClosed) return "released";
        // 存活进程无法解绑，只清除提交上限，仍允许后续子进程离开此Job。
        if (!Configure(handle, 0)) return Failure("clear_limit");
        handle.Dispose();
        return "released";
    }

    static bool IsOwnedByCurrentUser(SafeProcessHandle process)
    {
        if (!OpenProcessToken(process, 8, out var token)) { token?.Dispose(); return false; }
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        using (var current = WindowsIdentity.GetCurrent())
        {
            var user = identity.User?.Value;
            return user is not (null or "S-1-5-18" or "S-1-5-19" or "S-1-5-20") &&
                string.Equals(user, current.User?.Value, StringComparison.Ordinal);
        }
    }

    static bool IsForeground(int pid)
    {
        var window = GetForegroundWindow();
        return window != IntPtr.Zero && GetWindowThreadProcessId(window, out var foreground) != 0 && foreground == pid;
    }

    static uint CurrentSessionId() =>
        ProcessIdToSessionId(Environment.ProcessId, out var session) ? session : 0;

    static bool Configure(JobHandle job, ulong limitBytes)
    {
        var details = new ExtendedLimits
        {
            Basic = new BasicLimits { Flags = SilentBreakaway | (limitBytes > 0 ? ProcessMemory : 0) },
            ProcessMemoryLimit = new UIntPtr(limitBytes)
        };
        return SetInformationJobObject(job, ExtendedLimitInformation, ref details, (uint)Marshal.SizeOf<ExtendedLimits>());
    }

    static string Failure(string action) => $"degraded:{action}:{Marshal.GetLastWin32Error()}";

    sealed class JobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public JobHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long PerProcessUserTime, PerJobUserTime;
        public uint Flags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern JobHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool IsProcessInJob(SafeProcessHandle process, IntPtr job, out bool inJob);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(JobHandle job, int informationClass, ref ExtendedLimits limits, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(JobHandle job, SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ProcessIdToSessionId(int pid, out uint session);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
}
