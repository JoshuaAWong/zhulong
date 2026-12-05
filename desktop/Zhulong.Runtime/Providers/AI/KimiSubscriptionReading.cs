namespace Zhulong.Runtime.Providers.AI;

public sealed record KimiSubscriptionWindow(double? UsedPercent, DateTimeOffset? ResetsAt)
{
    internal double? ValidPercent => UsedPercent is >= 0 and <= 100 ? UsedPercent : null;
    internal bool IsComplete(DateTimeOffset now) => ValidPercent.HasValue && ResetsAt > now;
}

public sealed record KimiSubscriptionReading(string State, double? UsedPercent = null, DateTimeOffset? ResetsAt = null,
    KimiSubscriptionWindow? FiveHour = null, KimiSubscriptionWindow? Week = null)
{
    KimiSubscriptionWindow Month => new(UsedPercent, ResetsAt);

    public bool IsComplete(DateTimeOffset now) => State == "ok" && Month.IsComplete(now) &&
        FiveHour?.IsComplete(now) == true && Week?.IsComplete(now) == true;

    internal static bool HasCompleteApiWindows(IReadOnlyList<ProviderQuotaWindow> windows, DateTimeOffset now)
    {
        bool Complete(string name) => windows.Any(w => w.Name == name && w.UsedPercent is >= 0 and <= 100 && w.ResetsAt > now);
        return Complete("monthTotal") && Complete("limit5h") && Complete("limit7d");
    }

    internal ProviderAccountReading Merge(ProviderAccountReading account)
    {
        if (State != "ok") return account;
        var now = DateTimeOffset.UtcNow;
        var windows = account.Windows.ToList();
        MergeWindow("limit5h", 300, FiveHour);
        MergeWindow("limit7d", 10080, Week);
        MergeWindow("monthTotal", null, Month);
        return windows.Count == 0 ? account : account with { State = "ok", Windows = windows };

        void MergeWindow(string name, long? minutes, KimiSubscriptionWindow? page)
        {
            if (page is null || page.ValidPercent is null && page.ResetsAt is null) return;
            var index = windows.FindIndex(w => w.Name == name);
            var api = index >= 0 ? windows[index] : null;
            var apiCurrent = api is not null && (api.ResetsAt is null || api.ResetsAt > now);
            if (page.ResetsAt <= now && apiCurrent) return;
            // 跨过重置时刻或已知周期不同，不能用另一个周期的比例填空。
            var samePeriod = apiCurrent && (page.ResetsAt is not { } pageEnd || api!.ResetsAt is not { } apiEnd ||
                pageEnd.ToUnixTimeSeconds() / 60 == apiEnd.ToUnixTimeSeconds() / 60);
            var apiPercent = samePeriod && page.ValidPercent is null ? api!.UsedPercent : null;
            var apiReset = samePeriod && page.ResetsAt is null ? api!.ResetsAt : null;
            var source = apiPercent.HasValue || apiReset.HasValue ? "kimi_subscription_page_and_api" : "kimi_subscription_page";
            var window = new ProviderQuotaWindow(name, page.ValidPercent ?? apiPercent, page.ResetsAt ?? apiReset, minutes, Source: source);
            if (index >= 0) windows[index] = window;
            else windows.Add(window);
        }
    }
}

public sealed record KimiSubscriptionTarget(string Id, string Label, string Identity);
