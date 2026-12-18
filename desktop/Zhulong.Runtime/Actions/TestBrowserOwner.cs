using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Zhulong.Runtime.Actions;

// 只核对主动交回的一个直属子进程。专用目录名是随机凭据的摘要，命令行本身不能用来交回。
internal static class TestBrowserOwner
{
    internal readonly record struct Target(long RunnerCreated, long BrowserCreated, string Path, nint Window, int Thread);

    internal static Target? Verify(Process runner, Process browser, byte[] proof)
    {
        if (runner.HasExited || browser.HasExited || runner.SessionId != browser.SessionId ||
            !ProcessIdToSessionId(Environment.ProcessId, out var session) || session != browser.SessionId ||
            !DirectChild(browser.SafeHandle, runner.Id)) return null;
        var boundary = new NativeProcessBoundary();
        var owner = boundary.Read(runner.Id);
        var child = boundary.Read(browser.Id);
        if (owner is null || child is null || !Allowed(owner, child) ||
            owner.CreatedTicks != runner.StartTime.ToUniversalTime().Ticks ||
            child.CreatedTicks != browser.StartTime.ToUniversalTime().Ticks ||
            !Dedicated(Arguments(browser.SafeHandle), proof)) return null;
        var (window, thread) = Window(browser.Id);
        return window == 0 ? null : new(owner.CreatedTicks, child.CreatedTicks, child.ExecutablePath!, window, thread);
    }

    internal static bool Allowed(ProcessIdentity owner, ProcessIdentity child)
    {
        if (owner.Pid == Environment.ProcessId || child.Pid == Environment.ProcessId || owner.Pid == child.Pid ||
            owner.CreatedTicks <= 0 || child.CreatedTicks <= owner.CreatedTicks ||
            owner.UserSid is null || owner.UserSid != child.UserSid || child.ProtectionReason != null ||
            owner.ProtectionReason is not (null or "foreground") ||
            owner.Name.ToLowerInvariant() is not ("node.exe" or "python.exe")) return false;
        var relative = child.Name.ToLowerInvariant() switch
        {
            "chrome.exe" => @"Google\Chrome\Application\chrome.exe",
            "msedge.exe" => @"Microsoft\Edge\Application\msedge.exe",
            "360chromex.exe" => @"360ChromeX\Chrome\Application\360ChromeX.exe",
            _ => null
        };
        if (relative is null || child.ExecutablePath is null) return false;
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                     Environment.SpecialFolder.LocalApplicationData })
        {
            var root = Environment.GetFolderPath(folder);
            if (root.Length != 0 && Path.Combine(root, relative).Equals(child.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool Dedicated(string[] args, byte[] proof)
    {
        if (proof.Length != 32 || args.Length < 3) return false;
        var name = "ZhulongTest-" + Convert.ToHexStringLower(SHA256.HashData(proof));
        var expected = "--user-data-dir=" + Path.Combine(Path.GetTempPath(), name);
        var profile = false;
        foreach (var arg in args.Skip(1))
        {
            var key = arg.TrimStart('-', '/').Split('=', 2)[0].ToLowerInvariant();
            if (key is "type" or "profile-directory" or "restore-last-session" || arg == "--") return false;
            if (key != "user-data-dir") continue;
            if (profile || !expected.Equals(arg, StringComparison.OrdinalIgnoreCase)) return false;
            profile = true;
        }
        return profile && args.Contains("--enable-automation");
    }

    static bool DirectChild(SafeProcessHandle handle, int parent)
    {
        if (IntPtr.Size != 8) return false;
        var basic = new byte[48];
        return NtQueryInformationProcess(handle, 0, basic, basic.Length, out var size) == 0 &&
            size == basic.Length && BitConverter.ToInt64(basic, 40) == parent;
    }

    // 仅在直属关系已验证后读取启动参数。短暂留在内存，不落库也不向面板返回。
    static string[] Arguments(SafeProcessHandle process)
    {
        var data = GC.AllocateUninitializedArray<byte>(65552, pinned: true);
        if (NtQueryInformationProcess(process, 60, data, data.Length, out var size) != 0 ||
            size < 18 || size > data.Length) return [];
        var length = BitConverter.ToUInt16(data);
        var offset = BitConverter.ToInt64(data, 8) - Marshal.UnsafeAddrOfPinnedArrayElement(data, 0).ToInt64();
        if (length == 0 || length % 2 != 0 || offset < 16 || offset > size - length) return [];
        var argv = CommandLineToArgvW(Encoding.Unicode.GetString(data, (int)offset, length), out var count);
        if (argv == 0) return [];
        try
        {
            if (count is < 1 or > 256) return [];
            var args = new string[count];
            for (int i = 0; i < count; i++) args[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!;
            return args;
        }
        finally { LocalFree(argv); }
    }

    static (nint Handle, int Thread) Window(int pid)
    {
        // 只接受唯一且已最小化的正常窗口。没有窗口、存在弹窗或无响应都交回人工确认。
        (nint Handle, int Thread) result = default;
        var start = Environment.TickCount64;
        var complete = EnumWindows((hwnd, _) =>
        {
            if (Environment.TickCount64 - start >= 80) return false;
            if (!IsWindowVisible(hwnd)) return true;
            int thread = GetWindowThreadProcessId(hwnd, out var owner);
            if (owner != pid) return true;
            var name = new StringBuilder(96);
            if (thread == 0 || result.Handle != 0 || !IsIconic(hwnd) || IsHungAppWindow(hwnd) ||
                !IsWindowEnabled(hwnd) || GetClassNameW(hwnd, name, name.Capacity) == 0 ||
                name.ToString() != "Chrome_WidgetWin_1") return false;
            result = (hwnd, thread);
            return true;
        }, 0);
        return complete && Environment.TickCount64 - start < 80 ? result : default;
    }

    internal static bool RequestClose(Process runner, Process browser, Target target)
    {
        var hwnd = target.Window;
        return !runner.HasExited && !browser.HasExited && GetForegroundWindow() != hwnd &&
            IsWindowVisible(hwnd) && IsIconic(hwnd) && IsWindowEnabled(hwnd) && !IsHungAppWindow(hwnd) &&
            GetWindowThreadProcessId(hwnd, out var pid) == target.Thread && pid == browser.Id &&
            PostMessageW(hwnd, 0x0010, 0, 0);
    }

    delegate bool WindowCallback(nint window, nint parameter);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(SafeProcessHandle process, int type, [Out] byte[] data, int size, out int returned);
    [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(int pid, out int session);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern nint CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")] static extern nint LocalFree(nint data);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowCallback callback, nint parameter);
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern int GetClassNameW(nint hwnd, StringBuilder name, int count);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(nint hwnd);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);
}
