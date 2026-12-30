using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace Zhulong.Runtime.Collectors;

// 只在连续缺失时查询应用程序错误。不读取消息正文或其它应用的事件。
internal static class CcSwitchCrash
{
    const string Query = "*[System[Provider[@Name='Application Error'] and EventID=1000 " +
        "and TimeCreated[timediff(@SystemTime) >= 0 and timediff(@SystemTime) <= 300000]] " +
        "and EventData[Data[@Name='AppName']='cc-switch.exe']]";

    internal static string? Find(CcSwitchSample expected)
    {
        var query = EvtQuery(0, "Application", Query, 0x201);
        if (query == 0) throw new Win32Exception();
        try
        {
            var buffer = new char[32768];
            for (int i = 0; i < 128; i++)
            {
                if (!EvtNext(query, 1, out var item, 1000, 0, out _))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 259) break;
                    throw new Win32Exception(error);
                }
                try
                {
                    if (!EvtRender(0, item, 1, buffer.Length * 2, buffer, out int size, out _))
                        throw new Win32Exception();
                    if (Match(new string(buffer, 0, size / 2 - 1), expected) is { } proof) return proof;
                }
                finally { EvtClose(item); }
            }
            return null;
        }
        finally { EvtClose(query); }
    }

    internal static string? Match(string xml, CcSwitchSample expected)
    {
        var root = XElement.Parse(xml);
        var ns = root.Name.Namespace;
        var data = root.Element(ns + "EventData");
        string? Field(string name) => data?.Elements(ns + "Data").FirstOrDefault(
            x => (string?)x.Attribute("Name") == name)?.Value;
        static long Number(string? text) => text?.StartsWith("0x", StringComparison.OrdinalIgnoreCase) == true
            ? Convert.ToInt64(text, 16) : long.Parse(text ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        if (!string.Equals(Field("AppPath"), CcSwitchProbe.Image, StringComparison.OrdinalIgnoreCase) ||
            expected.Pid <= 0 || expected.Born <= 0 || Number(Field("ProcessId")) != expected.Pid ||
            Number(Field("ProcessCreationTime")) != expected.Born) return null;
        var id = root.Element(ns + "System")?.Element(ns + "EventRecordID")?.Value;
        return $"事件 1000 #{id}，PID {expected.Pid}，异常 0x{Field("ExceptionCode")}";
    }

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern nint EvtQuery(nint session, string path, string query, int flags);
    [DllImport("wevtapi.dll", SetLastError = true)]
    static extern bool EvtNext(nint query, int count, out nint item, int timeout, int flags, out int returned);
    [DllImport("wevtapi.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool EvtRender(nint context, nint item, int flags, int size, [Out] char[] buffer, out int used, out int count);
    [DllImport("wevtapi.dll")]
    static extern bool EvtClose(nint handle);
}
