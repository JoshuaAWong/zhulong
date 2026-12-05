namespace Zhulong.Runtime.Providers.AI;

public sealed record KimiSubscriptionReading(string State, double? UsedPercent = null, DateTimeOffset? ResetsAt = null)
{
    internal ProviderAccountReading Merge(ProviderAccountReading account)
    {
        if (State != "ok" || UsedPercent is not (>= 0 and <= 100) || ResetsAt is null) return account;
        var monthly = new ProviderQuotaWindow("monthTotal", UsedPercent, ResetsAt, Source: "kimi_subscription_page");
        return account with { State = "ok", Windows = account.Windows.Where(window => window.Name != monthly.Name).Append(monthly).ToArray() };
    }
}

public sealed record KimiSubscriptionTarget(string Id, string Label, string Identity);
