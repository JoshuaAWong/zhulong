using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;
using Zhulong.Runtime.Rules;

namespace Zhulong.Desktop;

internal sealed class MemoryNotifications
{
    const string ApplicationId = "Zhulong.Monitor";
    const string RegistryPath = @"Software\Classes\AppUserModelId\" + ApplicationId;
    const string Group = "memory-alert";
    static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    readonly ToastNotifier notifier;
    readonly Action<string> report;
    readonly Dictionary<string, ToastNotification> displayed = new();

    MemoryNotifications(ToastNotifier notifier, Action<string> report)
    {
        this.notifier = notifier;
        this.report = report;
    }

    internal static MemoryNotifications? Open(Action<string> report)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            key.SetValue("DisplayName", "烛龙", RegistryValueKind.String);
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "zhulong-next.ico");
            if (File.Exists(icon)) key.SetValue("IconUri", icon, RegistryValueKind.String);
            var transport = new MemoryNotifications(ToastNotificationManager.CreateToastNotifier(ApplicationId), report);
            transport.Clear();
            return transport;
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        {
            report("初始化失败 · " + error.Message);
            return null;
        }
    }

    internal void Apply(MemoryAlertNotice notice)
    {
        var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(notice.Key)).AsSpan(0, 8));
        Try(notice.Recovered ? "撤回" : "发送", () =>
        {
            if (notice.Recovered)
            {
                if (displayed.Remove(tag, out var previous))
                    try { notifier.Hide(previous); }
                    finally { ToastNotificationManager.History.Remove(tag, Group, ApplicationId); }
                else ToastNotificationManager.History.Remove(tag, Group, ApplicationId);
                return;
            }

            var expires = notice.Event.Timestamp.Add(Lifetime);
            if (expires <= DateTimeOffset.UtcNow) return;
            var content = new XElement("toast",
                new XElement("visual", new XElement("binding", new XAttribute("template", "ToastGeneric"),
                    new XElement("text", notice.Event.Title), new XElement("text", notice.Event.Text))));
            var xml = new XmlDocument();
            xml.LoadXml(content.ToString(SaveOptions.DisableFormatting));
            var toast = new ToastNotification(xml) { Tag = tag, Group = Group, ExpirationTime = expires };
            notifier.Show(toast);
            displayed[tag] = toast;
        });
    }

    internal void Clear() => Try("清理", () =>
    {
        try
        {
            foreach (var toast in displayed.Values) notifier.Hide(toast);
        }
        finally
        {
            displayed.Clear();
            ToastNotificationManager.History.RemoveGroup(Group, ApplicationId);
        }
    });

    internal static void Unregister(Action<string> report)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
            if (key is null) return;
            try { ToastNotificationManager.History.RemoveGroup(Group, ApplicationId); }
            finally { Registry.CurrentUser.DeleteSubKey(RegistryPath, throwOnMissingSubKey: false); }
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        { report("注销失败 · " + error.Message); }
    }

    void Try(string operation, Action run)
    {
        try { run(); }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        { report(operation + "失败 · " + error.Message); }
    }
}
