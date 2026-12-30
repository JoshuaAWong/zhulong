using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Zhulong.Desktop;

// 两个设置页编辑同一草稿，最终仍由中央验证与原子保存。
internal sealed partial class SettingsWindow : Window
{
    static readonly JsonSerializerOptions Format = new() { WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    readonly SettingsStore store;
    readonly string? openedHash;
    readonly Dictionary<string, TextBox> numbers = new();
    readonly CheckBox notifications = new(), pingEnabled = new(), automatic = new(), throttle = new(), memoryTrim = new();
    readonly CheckBox showDockAtStartup = new(), commitLimits = new(), completedTests = new();
    readonly ComboBox ccSwitch = new() { Width = 158, ItemsSource = new[] { "关闭", "仅监控", "监控并自动恢复" } };
    readonly TextBox pingHost = new() { Width = 160 };
    RuntimeSettings draft = new();
    int activeTab;
    bool changingTab;

    public SettingsWindow(string directory, IReadOnlyList<(string Group, string Label, Func<Task> Run)>? commands = null,
        string theme = "light")
    {
        store = new SettingsStore(directory);
        var bytes = File.Exists(store.PathName) ? File.ReadAllBytes(store.PathName) : null;
        openedHash = Hash(bytes);
        var original = bytes is null ? Serialize(draft) : Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        string? initialError = null;
        try { draft = Parse(original); }
        catch (Exception error) when (IsInputError(error)) { initialError = error.Message; }
        InitializeComponent();
        SetTheme(theme);
        minimize.Click += (_, _) => SystemCommands.MinimizeWindow(this);
        maximize.Click += (_, _) =>
        {
            if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
            else SystemCommands.MaximizeWindow(this);
        };
        close.Click += (_, _) => Close();
        editor.Text = original;
        basic.Content = BuildBasic(commands is { Count: > 0 });
        if (commands is { Count: > 0 })
            tabs.Items.Add(new TabItem { Header = "工具与维护", Content = BuildTools(commands) });
        FillBasic(draft);
        activeTab = initialError is null ? 0 : 1; tabs.SelectedIndex = activeTab;
        if (initialError is null) ShowStatus("白名单和路径策略可在高级页调整；切换页面会保留有效编辑。", false);
        else ShowStatus("当前设置需要修正：" + initialError, true);
        tabs.SelectionChanged += (_, args) =>
        {
            if (!ReferenceEquals(args.Source, tabs)) return;
            var editing = tabs.SelectedIndex is 0 or 1;
            footer.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
            if (editing) ChangeEditorPage();
        };
        reset.Click += (_, _) =>
        {
            draft = new RuntimeSettings(); FillBasic(draft); editor.Text = Serialize(draft);
            ShowStatus("默认值已放入编辑区，尚未保存。", false);
        };
        save.Click += (_, _) => Save();
    }

    // 与主面板 ink-layouts.css 使用相同色值，只更新本窗口的资源，保留输入和焦点。
    internal void SetTheme(string theme)
    {
        Brush Tone(uint day, uint night, Brush contrast)
        {
            if (SystemParameters.HighContrast) return contrast;
            var rgb = theme == "dark" ? night : day;
            return new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        }
        Resources["Paper"] = Tone(0xf6f7f2, 0x111f24, SystemColors.WindowBrush);
        Resources["Wash"] = Tone(0xe9eee7, 0x1a2b30, SystemColors.ControlBrush);
        Resources["Ink"] = Tone(0x273d37, 0xe0e8df, SystemColors.WindowTextBrush);
        Resources["Muted"] = Tone(0x586c63, 0xaabbae, SystemColors.WindowTextBrush);
        Resources["Line"] = Tone(0xd6dfd5, 0x2b3f42, SystemColors.WindowTextBrush);
        Resources["Jade"] = Tone(0x426e60, 0xa4c6b5, SystemColors.HighlightBrush);
        Resources["OnJade"] = Tone(0xf6f7f2, 0x111f24, SystemColors.HighlightTextBrush);
        Resources["Accent"] = Tone(0x854f47, 0xd7aaa0, SystemColors.WindowTextBrush);
    }

    ScrollViewer BuildBasic(bool hasTools)
    {
        var panel = new StackPanel { Margin = new Thickness(16, 0, 22, 16) };
        Section(panel, "采样与记录");
        Numeric(panel, "sample", "采样间隔（秒）", "5–300秒；数值越小，采集越频繁。");
        Numeric(panel, "retention", "记录保留（天）", "1–365天；清理新版过期采样与事件，主动导入的原始历史保留。");
        Toggle(panel, notifications, "显示系统提醒", hasTools ? "通知与采样独立；可在工具与维护中临时静音。" : "通知与采样独立。");
        Toggle(panel, showDockAtStartup, "启动时显示桌面贴边挂件", "托盘和挂件菜单中切换显示也会保存到此项。");
        Section(panel, "网络探测");
        Toggle(panel, pingEnabled, "探测网关与公网延迟", "低频发送ICMP探测；关闭后仍可统计本地网络速率。");
        Row(panel, "公网目标 IP", pingHost, "填写有效IP地址，例如223.5.5.5。");
        pingEnabled.Checked += (_, _) => pingHost.IsEnabled = true;
        pingEnabled.Unchecked += (_, _) => pingHost.IsEnabled = false;
        Section(panel, "受限处置");
        Toggle(panel, automatic, "自动执行白名单处置", "按显式策略结束泄漏进程或重启服务；保存时需要原生确认。");
        Row(panel, "CC Switch 守护", ccSwitch, "仅确认崩溃后启动原程序，不结束进程。工具与维护中可单独暂停恢复。");
        Toggle(panel, completedTests, "积压时关闭已完成的专用测试浏览器", "独立开关。仅接受原测试程序的完成确认，复核专用目录与最小化窗口后尝试一次正常关闭。WPS 等只提醒。");
        Toggle(panel, memoryTrim, "允许白名单内存整理", "仍需自动处置总开关、压力门槛与名单；只回收工作集，不降低提交额度。");
        Toggle(panel, throttle, "启用限流与错峰绑核", "独立开关；仅按已配置名单调整优先级与CPU核组。");
        Toggle(panel, commitLimits, "启用进程提交内存硬限", "核对进程名、路径与水位，Computer Use 自动识别版本目录。超限的新内存申请会失败。");
        var thresholds = new StackPanel { Margin = new Thickness(0, 8, 0, 4) };
        Numeric(thresholds, "commitEnter", "提交水位进入（%）", "达到此值并持续足够时间后提醒。");
        Numeric(thresholds, "commitExit", "提交水位解除（%）", "须低于进入水位，形成迟滞以避免反复提醒。");
        Numeric(thresholds, "commitSeconds", "水位持续时长（秒）", "默认90秒。");
        Numeric(thresholds, "cooldown", "同规则冷却（秒）", "默认600秒。");
        Numeric(thresholds, "cpuEnter", "整机 CPU 进入（%）", "达到此值并持续足够时间时提醒一次，默认70%。");
        Numeric(thresholds, "cpuExit", "整机 CPU 解除（%）", "连续两次采样不高于此值后撤回，默认60%。");
        Numeric(thresholds, "cpuSeconds", "整机 CPU 持续时长（秒）", "默认90秒。");
        Numeric(thresholds, "coreEnter", "单核饱和水位（%）", "最忙逻辑核的占用率，默认95%。");
        Numeric(thresholds, "coreAverage", "整机占用低于（%）", "与单核条件同时满足，默认70%。");
        Numeric(thresholds, "coreSeconds", "单核持续时长（秒）", "默认90秒。");
        Numeric(thresholds, "trimPressure", "整理压力门槛（%）", "物理内存达到此值才考虑自动整理，默认60%。");
        panel.Children.Add(new Expander { Header = "告警与整理门槛", Content = thresholds, Margin = new Thickness(0, 16, 0, 0) });
        return new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    static ScrollViewer BuildTools(IReadOnlyList<(string Group, string Label, Func<Task> Run)> commands)
    {
        var panel = new StackPanel { Margin = new Thickness(18, 12, 18, 18) };
        panel.Children.Add(Note("限流操作会立即更新配置。有未保存的编辑时，请先保存，再重新打开设置使用相应工具。"));
        foreach (var group in commands.GroupBy(command => command.Group))
        {
            Section(panel, group.Key);
            var actions = new WrapPanel();
            foreach (var command in group)
            {
                var button = new Button
                {
                    Content = command.Label, MinWidth = 132, MinHeight = 34,
                    Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(12, 5, 12, 5)
                };
                button.Click += async (_, _) =>
                {
                    button.IsEnabled = false;
                    try { await command.Run(); }
                    finally { button.IsEnabled = true; }
                };
                actions.Children.Add(button);
            }
            panel.Children.Add(actions);
        }
        return new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
    static TextBlock Note(string text)
    {
        var note = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 3, 0, 0) };
        note.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return note;
    }
    static void Section(Panel panel, string title)
    {
        var heading = new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 8) };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "Jade");
        panel.Children.Add(heading);
    }
    void Numeric(Panel panel, string key, string label, string note)
    {
        var input = new TextBox { Width = 128 };
        numbers[key] = input; Row(panel, label, input, note);
    }
    static void Row(Panel panel, string label, Control input, string note)
    {
        System.Windows.Automation.AutomationProperties.SetName(input, label);
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
        input.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(input, Dock.Right);
        row.Children.Add(input);
        row.Children.Add(Description(label, note)); panel.Children.Add(row);
    }
    static StackPanel Description(string label, string note)
    {
        var description = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        description.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        description.Children.Add(Note(note)); return description;
    }
    static void Toggle(Panel panel, CheckBox checkbox, string label, string note)
    {
        System.Windows.Automation.AutomationProperties.SetName(checkbox, label);
        checkbox.Content = Description(label, note);
        checkbox.Margin = new Thickness(0, 6, 0, 6);
        panel.Children.Add(checkbox);
    }

    void FillBasic(RuntimeSettings value)
    {
        void Set(string key, object number) => numbers[key].Text = Convert.ToString(number, CultureInfo.InvariantCulture) ?? "";
        Set("sample", value.SampleSeconds); Set("retention", value.RetentionDays);
        Set("commitEnter", value.Alerts.CommitEnter); Set("commitExit", value.Alerts.CommitExit);
        Set("commitSeconds", value.Alerts.CommitSeconds); Set("cooldown", value.Alerts.CooldownSeconds);
        Set("cpuEnter", value.Alerts.CpuEnter); Set("cpuExit", value.Alerts.CpuExit); Set("cpuSeconds", value.Alerts.CpuSeconds);
        Set("coreEnter", value.Alerts.SingleCoreEnter); Set("coreAverage", value.Alerts.SingleCoreAverageBelow);
        Set("coreSeconds", value.Alerts.SingleCoreSeconds); Set("trimPressure", value.TrimPressurePercent);
        notifications.IsChecked = value.Notifications; pingEnabled.IsChecked = value.PingEnabled; pingHost.Text = value.PingHost;
        pingHost.IsEnabled = value.PingEnabled; automatic.IsChecked = value.AutomaticActions;
        ccSwitch.SelectedIndex = (int)value.CcSwitch;
        completedTests.IsChecked = value.CompletedTestBrowserCleanup;
        throttle.IsChecked = value.ThrottleEnabled; memoryTrim.IsChecked = value.MemoryTrimEnabled;
        showDockAtStartup.IsChecked = value.ShowResourceDockOnStartup;
        commitLimits.IsChecked = value.CommitLimitsEnabled;
    }
    RuntimeSettings ReadBasic()
    {
        var value = Parse(Serialize(draft));
        int Integer(string key, string label) => int.TryParse(numbers[key].Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number : throw new ArgumentException(label + "须填写整数。");
        double Number(string key, string label) => double.TryParse(numbers[key].Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? number : throw new ArgumentException(label + "须填写有效数字。");
        value.SampleSeconds = Integer("sample", "采样间隔"); value.RetentionDays = Integer("retention", "记录保留天数");
        value.Notifications = notifications.IsChecked == true; value.PingEnabled = pingEnabled.IsChecked == true; value.PingHost = pingHost.Text.Trim();
        value.AutomaticActions = automatic.IsChecked == true; value.ThrottleEnabled = throttle.IsChecked == true; value.MemoryTrimEnabled = memoryTrim.IsChecked == true;
        value.CcSwitch = (CcSwitchMode)ccSwitch.SelectedIndex;
        value.CompletedTestBrowserCleanup = completedTests.IsChecked == true;
        value.ShowResourceDockOnStartup = showDockAtStartup.IsChecked == true;
        value.CommitLimitsEnabled = commitLimits.IsChecked == true;
        value.Alerts = new AlertPolicy(Number("commitEnter", "进入水位"), Number("commitExit", "解除水位"), Integer("commitSeconds", "水位持续时长"),
            Integer("cooldown", "规则冷却"), Number("coreEnter", "单核水位"), Number("coreAverage", "整机水位"), Integer("coreSeconds", "单核持续时长"),
            Number("cpuEnter", "整机CPU进入水位"), Number("cpuExit", "整机CPU解除水位"), Integer("cpuSeconds", "整机CPU持续时长"));
        value.TrimPressurePercent = Number("trimPressure", "整理压力门槛");
        SettingsStore.Validate(value); return value;
    }
    void ChangeEditorPage()
    {
        if (changingTab || tabs.SelectedIndex == activeTab) return;
        try
        {
            if (activeTab == 0) { draft = ReadBasic(); editor.Text = Serialize(draft); }
            else { var value = Parse(editor.Text); FillBasic(value); draft = value; }
            activeTab = tabs.SelectedIndex;
            ShowStatus("编辑已同步；保存后下次启动生效。", false);
        }
        catch (Exception error) when (IsInputError(error))
        {
            changingTab = true; tabs.SelectedIndex = activeTab; changingTab = false;
            ShowStatus(error.Message, true);
            if (activeTab == 1) editor.Focus();
        }
    }
    void Save()
    {
        try
        {
            var value = activeTab == 0 ? ReadBasic() : Parse(editor.Text);
            CheckUnchanged();
            if (value.CcSwitch == CcSwitchMode.Recover && MessageBox.Show(this,
                "确认崩溃后，烛龙将以当前用户权限启动固定安装目录的 CC Switch。请确保没有其他守护在自动恢复。是否保存？",
                "确认 CC Switch 恢复", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (value.AutomaticActions && MessageBox.Show(this,
                "启用自动处置后，新版可对显式白名单执行进程结束或服务重启。请核对高级页的路径、阈值与频次。是否保存？",
                "确认自动处置", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            if (value.CommitLimitsEnabled && value.CommitLimits.Count > 0 && MessageBox.Show(this,
                "启用提交内存硬限后，名单内进程的超额申请可能失败。请复核高级页的完整路径、启用水位和上限。是否保存？",
                "确认提交内存硬限", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            store.Save(value, CheckUnchanged);
            MessageBox.Show(this, "设置已保存；从托盘重启新版后生效。", "烛龙新版"); Close();
        }
        catch (Exception error) when (IsInputError(error) || error is IOException or UnauthorizedAccessException)
        { ShowStatus("设置未保存：" + error.Message, true); }
    }
    void CheckUnchanged()
    {
        var current = File.Exists(store.PathName) ? File.ReadAllBytes(store.PathName) : null;
        if (Hash(current) != openedHash) throw new IOException("设置文件已被其他操作修改。为保留新设置，请关闭并重新打开本窗口；当前编辑仍保留在这里，可先复制高级页内容。");
    }
    void ShowStatus(string text, bool error)
    {
        status.Text = error ? "请检查输入　" + text : text;
        status.SetResourceReference(TextBlock.ForegroundProperty, error ? "Accent" : "Muted");
        statusScroll.ScrollToTop();
    }
    internal static RuntimeSettings Parse(string json)
    {
        var value = JsonSerializer.Deserialize<RuntimeSettings>(json, Format) ?? throw new ArgumentException("设置不能为空。");
        SettingsStore.Validate(value); return value;
    }
    internal static string Serialize(RuntimeSettings value) => JsonSerializer.Serialize(value, Format);
    internal static int RunConversionTests()
    {
        var assertions = 0;
        void Check(bool condition, string reason) { assertions++; if (!condition) throw new InvalidOperationException(reason); }
        var original = new RuntimeSettings
        {
            SampleSeconds = 45, RetentionDays = 60, Notifications = false, PingEnabled = false, PingHost = "1.1.1.1", ShowResourceDockOnStartup = false,
            AutomaticActions = true, CompletedTestBrowserCleanup = true, ThrottleEnabled = true, MemoryTrimEnabled = true, TrimPressurePercent = 72,
            Alerts = new AlertPolicy(88, 75, 120, 900, 96, 65, 180, 82, 66, 150),
            WatchProcesses = [new("example.exe", 22, 120, 3, @"D:\工具\launcher")],
            TrimProcesses = [new("example.exe", 3, 600, 2, @"D:\工具\launcher")],
            RestartServiceRules = [new("ExampleService", ["example.exe"], 2)],
            CommitLimitsEnabled = true, CommitLimits = [new("example.exe", @"D:\工具\example.exe", 8, 16)]
        };
        var roundTrip = Parse(Serialize(original));
        Check(roundTrip.SampleSeconds == 45 && roundTrip.RetentionDays == 60, "基础数值未保留");
        Check(!roundTrip.Notifications && !roundTrip.PingEnabled && roundTrip.PingHost == "1.1.1.1", "通知网络设置未保留");
        Check(roundTrip.AutomaticActions && roundTrip.ThrottleEnabled && roundTrip.MemoryTrimEnabled &&
            roundTrip.CompletedTestBrowserCleanup && !new RuntimeSettings().CompletedTestBrowserCleanup, "开关未保留或测试清理被默认启用");
        Check(Parse("{}").ShowResourceDockOnStartup && !roundTrip.ShowResourceDockOnStartup, "旧配置默认显示挂件，已保存的隐藏状态应保留");
        var legacy = Parse("""{"Alerts":{"CooldownSeconds":3600,"SingleCoreAverageBelow":65}}""").Alerts;
        Check(legacy is { CpuEnter: 70, CpuExit: 60, CpuSeconds: 90, CooldownSeconds: 3600, SingleCoreAverageBelow: 65 },
            "旧配置保留既有阈值并采用整机CPU默认值");
        Check(roundTrip.Alerts == original.Alerts && roundTrip.TrimPressurePercent == 72, "告警或压力门槛丢失");
        Check(roundTrip.WatchProcesses[0].MaxCommitGb == 22 && roundTrip.WatchProcesses[0].PathContains == @"D:\工具\launcher", "高级路径策略丢失");
        Check(roundTrip.TrimProcesses[0].MinWorkingSetGb == 3 && roundTrip.TrimProcesses[0].MinAgeSeconds == 600, "整理独立策略丢失");
        Check(roundTrip.RestartServiceRules[0].TriggerProcesses.Single() == "example.exe", "服务触发策略丢失");
        Check(roundTrip.CommitLimitsEnabled && roundTrip.CommitLimits.Single() == original.CommitLimits.Single() &&
            !Parse("{}").CommitLimitsEnabled && Parse("{}").CommitLimits.Count == 0, "提交硬限配置应往返且兼容旧配置");
        foreach (var invalidLimit in new CommitLimitPolicy[] {
            new("example.exe", "relative/example.exe", 8, 16),
            new("example.exe", @"D:\工具\another.exe", 8, 16),
            new("example.exe", @"D:\工具\example.exe", 16, 16),
            new("MuMuNxDevice.exe", @"D:\工具\MuMuNxDevice.exe", 8, 16),
            new("MsMpEng.exe", @"D:\工具\MsMpEng.exe", 8, 16) })
        {
            var rejected = false;
            try { SettingsStore.Validate(new RuntimeSettings { CommitLimits = [invalidLimit] }); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, "无完整身份、阈值无效或特殊受保护的进程不得配置通用提交硬限");
        }
        roundTrip.SampleSeconds = 60;
        var edited = Parse(Serialize(roundTrip));
        Check(edited.SampleSeconds == 60 && edited.WatchProcesses[0].PathContains == @"D:\工具\launcher", "修改基础数值不应覆盖高级策略");
        Check(Parse("{}").CcSwitch == CcSwitchMode.Off && !Serialize(new()).Contains("CcSwitch"), "旧设置默认关闭且不写入额外字段");
        foreach (var mode in Enum.GetValues<CcSwitchMode>())
            Check(Parse(Serialize(new() { CcSwitch = mode })).CcSwitch == mode, "守护模式往返失败");
        var invalid = false; try { Parse("{"); } catch (JsonException) { invalid = true; }
        Check(invalid, "错误JSON应拒绝转换");
        invalid = false; try { Parse("{\"SampleSeconds\":0}"); } catch (ArgumentException) { invalid = true; }
        Check(invalid, "无效数值应交中央校验拒绝");
        invalid = false; try { Parse("{\"UnknownSetting\":true}"); } catch (JsonException) { invalid = true; }
        Check(invalid, "未知字段不能静默丢弃");
        return assertions;
    }
    static string? Hash(byte[]? bytes) => bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));
    static bool IsInputError(Exception error) => error is JsonException or ArgumentException or InvalidDataException;
}
