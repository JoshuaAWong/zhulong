using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Windows;
using System.Windows.Controls;
using Zhulong.Runtime.Providers.AI;

namespace Zhulong.Desktop;

internal sealed partial class KimiSubscriptionPages
{
    async Task<CoreWebView2> OpenOfficialViewAsync(WebView2 view, string profile, bool interactive,
        CancellationToken token, Action? blocked = null)
    {
        var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(dataDirectory, "cache", "WebView")).WaitAsync(token);
        var options = environment.CreateCoreWebView2ControllerOptions();
        options.ProfileName = profile;
        await view.EnsureCoreWebView2Async(environment, options).WaitAsync(token);
        var core = view.CoreWebView2;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.NavigationStarting += (_, e) =>
        {
            if (Official(e.Uri)) return;
            e.Cancel = true;
            blocked?.Invoke();
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (interactive && Official(e.Uri)) core.Navigate(e.Uri);
            else if (interactive) blocked?.Invoke();
        };
        core.DownloadStarting += (_, e) => e.Cancel = true;
        return core;
    }

    internal async Task<KimiWebAccount> AuthorizeAsync(Window? owner, string id, KimiDeviceAuthorization flow,
        Func<CancellationToken, Task<KimiWebAccount>> bind, CancellationToken token)
    {
        Application.Current.Dispatcher.VerifyAccess();
        token.ThrowIfCancellationRequested();
        if (id != flow.AccountId || !KimiDeviceAuthorization.IsOfficialUri(flow.VerificationUri))
            throw new ArgumentException("Kimi 授权入口无效。");
        var profile = Prefix(id) + "oauth";
        var directory = Path.Combine(pairs, profile);
        if (removed.Contains(id) || inUse.ContainsKey(profile) || Directory.Exists(directory))
            throw new InvalidOperationException("本次授权已处理，请重新发起。");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var session = new Session(true, stop);
        using var view = new WebView2();
        var window = new Window { Title = "烛龙 · Kimi 官方账号授权", Width = 860, Height = 710, Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner };
        var bar = new DockPanel { Margin = new Thickness(10) };
        var code = new TextBox { Text = flow.UserCode, IsReadOnly = true, Padding = new Thickness(8, 4, 8, 4),
            VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(code, "Kimi 设备授权码");
        DockPanel.SetDock(code, Dock.Right);
        bar.Children.Add(code);
        const string instruction = "请在 Kimi 官方页面登录并确认授权。页面询问设备码时使用右侧代码。";
        var hint = new TextBlock { Text = instruction,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        bar.Children.Add(hint);
        var content = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        content.Children.Add(bar);
        content.Children.Add(view);
        window.Content = content;
        var closed = false;
        window.Closed += (_, _) => { closed = true; stop.Cancel(); };
        var bound = false;
        inUse.Add(profile, session);
        try
        {
            Directory.CreateDirectory(directory);
            window.Show();
            CoreWebView2 core;
            try
            {
                core = await OpenOfficialViewAsync(view, profile, true, stop.Token,
                    () => hint.Text = "页面请求打开非 Kimi 站点，已停止跳转。可在官方页选择其他登录方式。");
            }
            catch (Exception error) when (IsPageError(error))
            {
                stop.Token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("未能打开 Kimi 官方授权页，请检查 WebView2 后重试。", error);
            }
            core.NavigationCompleted += (_, e) =>
            {
                if (e.HttpStatusCode >= 400) hint.Text = $"Kimi 官方页面返回 HTTP {e.HttpStatusCode}。";
                else if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    hint.Text = $"Kimi 官方页面加载失败（{e.WebErrorStatus}）。";
                else if (e.IsSuccess) hint.Text = instruction;
            };
            core.Navigate(flow.VerificationUri.AbsoluteUri);
            // 认证结果仅信任正式设备授权轮询及账户身份校验。网页操作本身不能创建账号。
            var account = await bind(stop.Token);
            if (account.Id != id) throw new InvalidOperationException("授权账号与预留的账本记录不一致。");
            bound = true;
            // 本次授权独占新建的网页配置，账号身份已由同一次设备授权核实。
            if (!removed.Contains(id) && account.VerifiedIdentity is { Length: > 0 } identity)
            {
                try { File.WriteAllText(Marker(profile, identity), ""); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // 账号已保存，账本会为未关联的订阅页提供恢复入口。
                }
            }
            return account;
        }
        finally
        {
            if (!bound)
            {
                try
                {
                    if (view.CoreWebView2?.Profile is { } disposable && disposable.ProfileName == profile) disposable.Delete();
                    if (Directory.Exists(directory)) Directory.Delete(directory);
                }
                catch (Exception error) when (IsPageError(error)) { }
            }
            if (!closed) window.Close();
            inUse.Remove(profile);
            session.Finished.TrySetResult();
        }
    }
}
