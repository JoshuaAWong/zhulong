using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Zhulong.Runtime.Providers.AI;

namespace Zhulong.Desktop;

internal sealed partial class KimiSubscriptionPages(string dataDirectory)
{
    const string QuotaPage = "https://www.kimi.com/settings/subscription?tab=quota";
    sealed record Session(bool Interactive, CancellationTokenSource Stop)
    {
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    readonly Dictionary<string, Session> inUse = new(StringComparer.Ordinal);
    readonly HashSet<string> removed = new(StringComparer.Ordinal);
    readonly Dictionary<string, (long Time, KimiSubscriptionReading Reading)> confirmedReadings = new(StringComparer.Ordinal);
    readonly string pairs = Path.Combine(dataDirectory, "kimi-subscription-pairs");

    // 目录槽位可以换登录；只有同一槽位的同一身份可复用上次确认的浏览器配置。
    static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    static string Prefix(string id) => "ks-" + Digest(id)[..24] + "-";
    string Profile(string id, string identity)
    {
        var login = Prefix(id) + "oauth";
        return Directory.Exists(Path.Combine(pairs, login)) ? login : Prefix(id) + Digest(identity)[..32];
    }
    string Marker(string profile, string identity) => Path.Combine(pairs, profile,
        profile.EndsWith("-oauth", StringComparison.Ordinal) ? "confirmed-" + Digest(identity)[..32] : "confirmed");
    public bool IsPaired(string id, string identity) => !string.IsNullOrWhiteSpace(identity) &&
        File.Exists(Marker(Profile(id, identity), identity));

    void RevokeConfirmations(string profile)
    {
        confirmedReadings.Remove(profile);
        var directory = Path.Combine(pairs, profile);
        if (Directory.Exists(directory))
            foreach (var marker in Directory.EnumerateFiles(directory, "confirmed*")) File.Delete(marker);
    }

    public Task<KimiSubscriptionReading> ConnectAsync(Window? owner, string id, string label, string identity, CancellationToken token) =>
        OpenAsync(owner, id, identity, label, token);

    public Task<KimiSubscriptionReading> ReadAsync(string id, string identity, CancellationToken token) =>
        OpenAsync(null, id, identity, null, token);

    internal async Task ForgetAsync(string id)
    {
        Application.Current.Dispatcher.VerifyAccess();
        removed.Add(id);
        var prefix = Prefix(id);
        var active = inUse.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(x => x.Value).ToArray();
        foreach (var session in active) session.Stop.Cancel();
        if (!Directory.Exists(pairs)) return;
        var owned = Directory.GetDirectories(pairs, prefix + "*").Select(Path.GetFileName).OfType<string>()
            .Where(p => p == prefix + "oauth" || p.Length == prefix.Length + 32 && p[prefix.Length..].All(char.IsAsciiHexDigit)).ToArray();
        foreach (var profile in owned) RevokeConfirmations(profile);
        await Task.WhenAll(active.Select(s => s.Finished.Task));
        foreach (var profile in owned)
        {
            if (!Directory.Exists(Path.Combine(pairs, profile))) continue;
            // WebView2 负责删除此命名配置的登录数据；不操作浏览器目录和其他账号。
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(dataDirectory, "cache", "WebView"));
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = profile;
            using var host = new HwndSource(new HwndSourceParameters("烛龙订阅配置清理") { Width = 1, Height = 1, WindowStyle = 0 });
            var controller = await env.CreateCoreWebView2ControllerAsync(host.Handle, options);
            try
            {
                var ownedProfile = controller.CoreWebView2.Profile;
                if (ownedProfile.ProfileName == profile) ownedProfile.Delete();
            }
            finally { controller.Close(); }
            Directory.Delete(Path.Combine(pairs, profile));
        }
    }

    async Task<KimiSubscriptionReading> OpenAsync(Window? owner, string id, string identity, string? label, CancellationToken token)
    {
        Application.Current.Dispatcher.VerifyAccess();
        token.ThrowIfCancellationRequested();
        var interactive = label is not null;
        if (removed.Contains(id) || string.IsNullOrWhiteSpace(identity) || !interactive && !IsPaired(id, identity)) return new("not_paired");
        var profile = Profile(id, identity);
        if (inUse.TryGetValue(profile, out var current))
        {
            if (!interactive || current.Interactive) return new("busy");
            await current.Finished.Task.WaitAsync(token);
            return await OpenAsync(owner, id, identity, label, token);
        }
        if (confirmedReadings.Remove(profile, out var recent) && !interactive &&
            Stopwatch.GetElapsedTime(recent.Time) < TimeSpan.FromSeconds(15)) return recent.Reading;
        var marker = Marker(profile, identity);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var session = new Session(interactive, lifetime);
        inUse.Add(profile, session);
        // 官网页面壳可能先就绪，再等十余秒才填入实际额度，须给稳定读数留出时间。
        if (!interactive) lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        using var view = new WebView2();
        var window = new Window { Width = 920, Height = 720, Title = "烛龙 · Kimi 官方订阅页", ShowInTaskbar = false };
        var closed = false;
        window.Closed += (_, _) => { closed = true; lifetime.Cancel(); };
        var result = new TaskCompletionSource<KimiSubscriptionReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        var check = new Button { Content = "确认账号并关联", Padding = new Thickness(12, 5, 12, 5), IsEnabled = false };
        var hint = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        KimiSubscriptionReading? lastStableReading = null;
        try
        {
            if (interactive)
            {
                Directory.CreateDirectory(Path.Combine(pairs, profile));
                window.Owner = owner;
                window.WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
                var shell = new DockPanel();
                var bar = new DockPanel { Margin = new Thickness(10) };
                DockPanel.SetDock(bar, Dock.Top);
                DockPanel.SetDock(check, Dock.Right);
                bar.Children.Add(check);
                var back = new Button { Content = "打开我的额度", Margin = new Thickness(4, 0, 8, 0) };
                back.Click += (_, _) => view.CoreWebView2?.Navigate(QuotaPage);
                DockPanel.SetDock(back, Dock.Right);
                bar.Children.Add(back);
                hint.Text = $"请登录「{label}」对应的 Kimi 账号，核对页面上的账号和总使用量后确认关联。";
                bar.Children.Add(hint);
                shell.Children.Add(bar);
                shell.Children.Add(view);
                window.Content = shell;
            }
            else
            {
                window.ShowActivated = false;
                window.WindowStyle = WindowStyle.None;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = window.Top = -32000;
                window.Opacity = 0;
                window.Content = view;
            }
            window.Show();
            var ct = lifetime.Token;
            var core = await OpenOfficialViewAsync(view, profile, interactive, ct);
            // 可见窗口允许重新登录；只有亲自核对后才重新启用这个配置。
            if (interactive) RevokeConfirmations(profile);
            core.Navigate(QuotaPage);
            if (!interactive)
            {
                // 官网额度可在图片等资源加载结束前就绪；从导航开始核验当前页面和稳定读数。
                KimiSubscriptionReading? previous = null;
                long? firstStableMonth = null;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var reading = await ProbeAsync(core, ct);
                    if (reading.State == "login_required") return reading;
                    if (reading.State == "ok")
                    {
                        var now = DateTimeOffset.UtcNow;
                        var stableMonth = HasMonth(reading, now) && previous?.State == "ok" &&
                            previous.UsedPercent == reading.UsedPercent && previous.ResetsAt == reading.ResetsAt;
                        // 短窗口先就绪时仍等月额度。短窗口变动不影响同一月额度的确认。
                        if (stableMonth)
                        {
                            lastStableReading = reading;
                            firstStableMonth ??= Stopwatch.GetTimestamp();
                            if (reading == previous && reading.IsComplete(now) ||
                                Stopwatch.GetElapsedTime(firstStableMonth.Value) >= TimeSpan.FromSeconds(3)) return reading;
                        }
                        else if (reading == previous && !HasMonth(lastStableReading, now))
                            lastStableReading = reading;
                    }
                    previous = reading;
                    await Task.Delay(850, ct);
                }
            }
            check.Click += async (_, _) =>
            {
                check.IsEnabled = false;
                try
                {
                    var reading = await ProbeAsync(core, ct);
                    if (reading.State == "ok") result.TrySetResult(reading);
                    else hint.Text = $"请核对「{label}」的账号，在「我的额度」显示总使用量和重置时间后再确认。";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception error) when (IsPageError(error)) { hint.Text = "暂未读到官方订阅页，请重新打开我的额度。"; }
                finally { if (!closed) check.IsEnabled = true; }
            };
            check.IsEnabled = true;
            var confirmed = await result.Task.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            File.WriteAllText(marker, "", Encoding.UTF8);
            confirmedReadings[profile] = (Stopwatch.GetTimestamp(), confirmed);
            return confirmed;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (interactive) return new("not_confirmed");
            if (closed || removed.Contains(id)) return new("unavailable");
            return lastStableReading ?? new("timeout");
        }
        catch (Exception error) when (IsPageError(error)) { return new("unavailable"); }
        finally
        {
            if (!closed) window.Close();
            inUse.Remove(profile);
            session.Finished.TrySetResult();
        }
    }

    static bool HasMonth(KimiSubscriptionReading? reading, DateTimeOffset now) =>
        reading is { UsedPercent: >= 0 and <= 100, ResetsAt: { } reset } && reset > now;

    static bool IsPageError(Exception error) => error is IOException or UnauthorizedAccessException or COMException or
        InvalidOperationException or JsonException or NotSupportedException;
    static bool Official(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && KimiDeviceAuthorization.IsOfficialUri(uri);

    static async Task<KimiSubscriptionReading> ProbeAsync(CoreWebView2 core, CancellationToken token)
    {
        var source = core.Source;
        if (Official(source) && Uri.TryCreate(source, UriKind.Absolute, out var location))
        {
            if (location.IdnHost is "auth.kimi.com" or "auth.kimi.ai" || location.Segments.Any(s => s.TrimEnd('/') is "login" or "signin"))
                return new("login_required");
            if (location.IdnHost == "www.kimi.com" && location.AbsolutePath == "/")
            {
                // 官网未登录时也会跳回首页，只返回登录控件和访客提示是否同时可见。
                const string guestHome = """
                    (() => {
                      if (location.origin !== "https://www.kimi.com" || location.pathname !== "/" || !/\bKimi\b/i.test(document.title)) return false;
                      const visibleText = (selector, text) => [...document.querySelectorAll(selector)].some(e =>
                        e.textContent?.trim() === text && e.innerText?.trim() === text && e.getClientRects().length &&
                        e.checkVisibility({checkOpacity:true,checkVisibilityCSS:true}));
                      return visibleText('button,[role="button"],a[href]', '登录') &&
                        visibleText('button,[role="button"],span,p,div', '登录以同步历史会话');
                    })()
                    """;
                var guest = await core.ExecuteScriptAsync(guestHome).WaitAsync(token);
                return new(guest == "true" && core.Source == source ? "login_required" : "unavailable");
            }
        }
        if (!SubscriptionUri(core.Source)) return new("unavailable");
        var json = await core.ExecuteScriptAsync(KimiSubscriptionText.Script).WaitAsync(token);
        if (!SubscriptionUri(core.Source)) return new("unavailable");
        return KimiSubscriptionText.Parse(json);
    }

    static bool SubscriptionUri(string url) => Official(url) && new Uri(url) is { IdnHost: "www.kimi.com",
        AbsolutePath: "/settings/subscription" or "/membership/subscription" } uri &&
        uri.Query.TrimStart('?').Split('&').Contains("tab=quota", StringComparer.Ordinal);
}
