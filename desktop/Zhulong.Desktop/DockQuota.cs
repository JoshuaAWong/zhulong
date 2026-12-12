using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Zhulong.Desktop;

// 单独保存挂件偏好，避免触碰正在编辑的运行配置。账号只记账本 ID。
internal sealed record DockQuotaChoice(string? Platform = null, string? Account = null,
    string Period = "limit7d", bool Enabled = true, bool Pin = false)
{
    internal static DockQuotaChoice Load(string file)
    {
        try
        {
            if (File.Exists(file))
                return JsonSerializer.Deserialize<DockQuotaChoice>(File.ReadAllText(file, System.Text.Encoding.UTF8)) ?? new();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        return new();
    }

    internal void Save(string file)
    {
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(this), System.Text.Encoding.UTF8);
        File.Move(file + ".tmp", file, true);
    }

    internal (DockQuotaAccount? Account, DockQuotaPeriod? Window) Resolve(DockQuotaAccount[] accounts, DateTimeOffset now)
    {
        if (!Enabled) return default;
        (DockQuotaAccount?, DockQuotaPeriod?) fallback = default;
        foreach (var account in accounts)
        {
            if (Platform is not null && (account.Platform != Platform || account.Id != Account)) continue;
            var period = Array.Find(account.Periods, p => p.Key == Period);
            if (Platform is not null) return (account, period);
            if (period?.Used is null || period.Reset <= now) continue;
            if (!IsStale(period, now)) return (account, period);
            if (fallback.Item1 is null) fallback = (account, period);
        }
        return fallback;
    }

    internal static bool IsStale(DockQuotaPeriod window, DateTimeOffset now) =>
        window.Stale || now - window.Fetched > TimeSpan.FromMinutes(15);
}

internal sealed class DockQuota
{
    static readonly Brush Cyan = Brush(0x62defb), Amber = Brush(0xffc468);
    readonly DockQuotaLedger ledger;
    readonly MenuItem menu;
    readonly TextBlock label = new() { FontSize = 10, Foreground = Brushes.White, TextAlignment = TextAlignment.Center };
    readonly TextBlock amount = new() { FontSize = 14, FontWeight = FontWeights.Bold, TextAlignment = TextAlignment.Center };
    readonly ToolTip tip = new()
    {
        Background = Brush(0x1f2625), Foreground = Brushes.White, BorderBrush = Brush(0x526760),
        Padding = new Thickness(11, 7, 11, 7), FontSize = 12
    };
    readonly FrameworkElement readings;
    DockQuotaAccount[]? previous;
    (string? Platform, string? Id, string? Label, DockQuotaPeriod? Period) displayed;
    DateTimeOffset nextUpdate;
    bool detailsPending;

    internal readonly DockQuotaRing Ring;
    internal readonly Border Badge;
    internal DockQuotaChoice Choice { get; private set; }
    internal event Action<DockQuotaChoice>? Selected;

    internal DockQuota(DockQuotaLedger ledger, DockQuotaChoice choice, ZhulongContextMenu parent,
        FrameworkElement readings, double width, double height)
    {
        this.ledger = ledger;
        this.readings = readings;
        Choice = choice;
        Ring = new() { Width = width, Height = height, Visibility = Visibility.Collapsed };
        Badge = new Border
        {
            Width = 64, Height = 44, CornerRadius = new CornerRadius(8), Visibility = Visibility.Collapsed,
            Background = tip.Background, BorderBrush = tip.BorderBrush, BorderThickness = new Thickness(1),
            IsHitTestVisible = false, Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { label, amount } }
        };
        menu = parent.Add("额度追踪", null);
        parent.Opened += (_, _) => Populate(parent);
    }

    static SolidColorBrush Brush(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    static string Name(string? platform) => platform switch { "kimi" => "Kimi", "codex" => "Codex", "zcode" => "GLM", _ => "自动" };
    static string PeriodName(string key) => key switch
    {
        "limit5h" => "5 小时", "monthTotal" => "月度", "monthMcp" => "MCP 月度", _ => "7 天"
    };

    internal void Populate(ZhulongContextMenu parent)
    {
        var accounts = ledger.Accounts;
        var now = DateTimeOffset.UtcNow;
        var active = Choice.Enabled ? Choice : null;
        menu.Items.Clear();
        menu.Header = active is null ? "额度追踪 · 关闭" : $"额度追踪 · {Name(active.Platform)} {PeriodName(active.Period)}";
        void Option(string name, DockQuotaChoice value, bool selected, MenuItem group) =>
            parent.Add(name, () => { parent.IsOpen = false; Selected?.Invoke(value); }, selected, group);
        Option("自动选择 · 7 天", new(Pin: Choice.Pin), active is { Platform: null }, menu);
        menu.Items.Add(new Separator());
        foreach (var platform in new[] { "kimi", "codex", "zcode" })
        {
            var found = false;
            foreach (var account in accounts.Where(a => a.Platform == platform))
            {
                found = true;
                var current = active?.Platform == platform && active.Account == account.Id;
                var group = parent.Add($"{Name(platform)} · {account.Label}", null, current, menu);
                foreach (var period in new[] { "limit7d", "limit5h", "monthTotal", "monthMcp" })
                {
                    if (period == "monthTotal" && platform != "kimi" || period == "monthMcp" && platform != "zcode") continue;
                    var window = Array.Find(account.Periods, w => w.Key == period);
                    var available = window?.Used is { } used && !(window.Reset <= now)
                        ? $"{(DockQuotaChoice.IsStale(window, now) ? "上次" : "已用")} {used:0.#}%" : "待更新";
                    Option($"{PeriodName(period)}　{available}", new(platform, account.Id, period, Pin: Choice.Pin),
                        current && active!.Period == period, group);
                }
            }
            if (!found) parent.Add(Name(platform) + " · 暂无账本数据", null, parent: menu).IsEnabled = false;
        }
        parent.Add("DeepSeek · 仅余额", null, parent: menu).IsEnabled = false;
        menu.Items.Add(new Separator());
        Option("常显额度数字", Choice with { Pin = !Choice.Pin, Enabled = true }, Choice.Pin && Choice.Enabled, menu);
        Option(Choice.Enabled ? "关闭额度追踪" : "恢复额度追踪", Choice with { Enabled = !Choice.Enabled }, false, menu);
    }

    internal void Select(DockQuotaChoice value)
    {
        Choice = value;
        previous = null;
    }

    internal void Place(double left, double top, bool right)
    {
        Canvas.SetLeft(Ring, left);
        Canvas.SetTop(Ring, top);
        Canvas.SetLeft(Badge, right ? left - Badge.Width - 4 : left + Ring.Width + 4);
        Canvas.SetTop(Badge, top + (Ring.Height - Badge.Height) / 2);
        tip.Placement = right ? System.Windows.Controls.Primitives.PlacementMode.Left : System.Windows.Controls.Primitives.PlacementMode.Right;
    }

    internal void Refresh(DateTimeOffset now, bool compact = false)
    {
        if (!compact && detailsPending) previous = null;
        var accounts = ledger.Accounts;
        if (ReferenceEquals(accounts, previous) && now < nextUpdate) return;
        var (account, window) = Choice.Resolve(accounts, now);
        var current = (account?.Platform, account?.Id, account?.Label, window);
        var unchanged = previous is not null && displayed == current;
        previous = accounts;
        // 账本里其他账号变化时，选中的环和提示不需要重新绘制。
        if (unchanged && now < nextUpdate) return;
        displayed = current;
        detailsPending = compact;
        nextUpdate = compact ? DateTimeOffset.MaxValue : now.AddMinutes(1);
        var used = window?.Reset <= now ? null : window?.Used;
        var stale = window is not null && DockQuotaChoice.IsStale(window, now);
        if (!stale && window?.Fetched is { } fetched && fetched < nextUpdate.AddMinutes(-15))
            nextUpdate = fetched.AddMinutes(15);
        var minutes = Choice.Period switch { "limit7d" => 10080, "limit5h" => 300, "monthTotal" => 31 * 1440, _ => 0 };
        double? pace = null;
        if (used.HasValue && window?.Reset is { } reset)
        {
            if (reset < nextUpdate) nextUpdate = reset;
            if (!compact && minutes > 0) pace = Math.Clamp(100 - (reset - now).TotalMinutes / minutes * 100, 0, 100);
        }
        Ring.Set(used, pace, stale);
        if (compact) return;
        Ring.Visibility = used.HasValue ? Visibility.Visible : Visibility.Collapsed;
        Badge.Visibility = Choice.Enabled && Choice.Pin ? Visibility.Visible : Visibility.Collapsed;
        var provider = Name(account?.Platform ?? Choice.Platform);
        var period = PeriodName(Choice.Period);
        label.Text = provider + (Choice.Period switch { "limit7d" => " 7d", "limit5h" => " 5h", _ => " 月" });
        amount.Foreground = used >= 90 ? Amber : Cyan;
        amount.Text = used.HasValue ? $"{(stale ? "≈" : "")}{used:0.#}%" : "待更新";
        var heading = $"{provider} · {account?.Label ?? "等待账本数据"} · {period}";
        var detail = used.HasValue ? $"{(stale ? "上次读数 · " : "")}已用 {used:0.#}%　剩余 {100 - used:0.#}%"
            : "待更新 · 请在 AI 账本中查看额度";
        if (pace.HasValue) detail += $"\n匀速参考 {pace:0.#}%" + (Choice.Period == "monthTotal" ? "（31 天刻度）" : "");
        if (used.HasValue && window?.Reset is { } time) detail += $"\n重置于 {time.ToLocalTime():MM-dd HH:mm}";
        tip.Content = heading + "\n" + detail;
        readings.ToolTip = Choice.Enabled ? tip : null;
    }
}
