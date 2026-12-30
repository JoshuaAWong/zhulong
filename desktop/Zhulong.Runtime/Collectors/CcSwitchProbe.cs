using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Zhulong.Runtime.Actions;

namespace Zhulong.Runtime.Collectors;

internal sealed record CcSwitchSample(string State, int Pid = 0, long Born = 0, int Owner = 0, int Http = 0);

// 只有确认没有同名进程且端口空闲才返回 missing。无法核实的实例不能被忽略。
internal sealed class CcSwitchProbe
{
    internal const int Port = 15721;
    internal static readonly string Image = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), @"Programs\CC Switch\cc-switch.exe");
    static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(3) };
    readonly NativeProcessBoundary processes = new();

    internal static bool Missing()
    {
        var apps = Process.GetProcessesByName("cc-switch");
        try { return apps.Length == 0 && Listeners().Length == 0; }
        finally { foreach (var app in apps) app.Dispose(); }
    }

    static IPEndPoint[] Listeners() => IPGlobalProperties.GetIPGlobalProperties()
        .GetActiveTcpListeners().Where(row => row.Port == Port).ToArray();

    internal async Task<CcSwitchSample> ReadAsync(CancellationToken stop)
    {
        var apps = Process.GetProcessesByName("cc-switch");
        try
        {
            if (apps.Length == 0) return new(Listeners().Length == 0 ? "missing" : "occupied");
            using var me = Process.GetCurrentProcess();
            using var user = WindowsIdentity.GetCurrent();
            if (apps.Length != 1 || apps[0].SessionId != me.SessionId ||
                processes.Read(apps[0].Id) is not { UserSid: not null } app || user.User?.Value != app.UserSid ||
                !string.Equals(app.ExecutablePath, Image, StringComparison.OrdinalIgnoreCase))
                return new("other-instance");
            var endpoints = Listeners();
            int owner = endpoints.Length == 1 && endpoints[0].Address.Equals(IPAddress.Loopback) ? Owner() : 0;
            var sample = new CcSwitchSample("live-unhealthy", app.Pid,
                new DateTime(app.CreatedTicks, DateTimeKind.Utc).ToFileTimeUtc(), owner);
            if (owner != app.Pid) return sample;
            try
            {
                using var reply = await Client.GetAsync("http://127.0.0.1:15721/health",
                    HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
                return sample with { State = reply.StatusCode == HttpStatusCode.OK ? "healthy" : sample.State,
                    Http = (int)reply.StatusCode };
            }
            catch (HttpRequestException) { return sample; }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { return sample; }
        }
        finally { foreach (var app in apps) app.Dispose(); }
    }

    // IPv4 TCP_TABLE_OWNER_PID_LISTENER。网络序的端口位于低两字节，行末为属主 PID。
    static int Owner()
    {
        int bytes = 0;
        uint error = GetExtendedTcpTable(null, ref bytes, false, 2, 3, 0);
        if (error != 122) throw new Win32Exception((int)error);
        var table = new int[(bytes + 3) / 4];
        error = GetExtendedTcpTable(table, ref bytes, false, 2, 3, 0);
        if (error != 0) throw new Win32Exception((int)error);
        int owner = 0;
        for (int i = 0, row = 1; i < table[0]; i++, row += 6)
        {
            if (IPAddress.NetworkToHostOrder((short)table[row + 2]) != Port) continue;
            if (owner != 0 || table[row + 1] != 0x0100007f) return 0;
            owner = table[row + 5];
        }
        return owner;
    }

    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedTcpTable([Out] int[]? table, ref int bytes, bool sort, int family, int type, int reserved);
}
