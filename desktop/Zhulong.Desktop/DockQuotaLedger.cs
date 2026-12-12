using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Zhulong.Runtime.Providers.AI;

namespace Zhulong.Desktop;

internal sealed record DockQuotaPeriod(string Key, double? Used, DateTimeOffset? Reset, DateTimeOffset? Fetched, bool Stale);
internal sealed record DockQuotaAccount(string Platform, string Id, string Label, DockQuotaPeriod[] Periods);

// 只保留账本已产出的额度字段。发布后不修改数组，挂件读取无需等待账本线程。
internal sealed class DockQuotaLedger
{
    readonly object gate = new();
    readonly List<(DateTimeOffset At, DockQuotaAccount Account)> local = [];
    DockQuotaAccount[] kimi = [], glm = [], official = [];
    volatile DockQuotaAccount[] accounts = [];
    internal DockQuotaAccount[] Accounts => accounts;

    internal void Publish(JsonElement report, bool kimiOnly)
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            kimi = [];
            if (!kimiOnly) glm = [];
            foreach (var provider in Rows(report, "provider_reports"))
            {
                var platform = Text(provider, "tool");
                if (platform == "kimi") kimi = ProviderAccounts(provider, platform, now);
                else if (!kimiOnly && platform == "zcode") glm = ProviderAccounts(provider, platform, now);
            }
            if (!kimiOnly)
            {
                var quota = Get(report, "account_quota");
                var fetched = Time(quota, "fetched_at");
                official = Rows(quota, "windows").Select(pool =>
                {
                    var id = Text(pool, "limit_id") ?? "codex";
                    return new DockQuotaAccount("codex", "official:" + id, "官方账号 · " + (Text(pool, "limit_name") ?? id),
                        CodexPeriods(pool, fetched, Text(quota, "state"), now));
                }).ToArray();
                foreach (var pool in Rows(Get(report, "report"), "quota"))
                {
                    if (Time(pool, "observed_at") is not { } at) continue;
                    // 账本按时间降序返回，后面的行不再可能进入最近五个额度池。
                    if (local.Count == 5 && at <= local[^1].At) break;
                    var id = "local:" + (Text(pool, "limit_id") ?? "codex");
                    if (IsNewer(id, at)) SetLocal(id, at, CodexPeriods(pool, at, Text(pool, "state"), now));
                }
            }
            Rebuild();
        }
    }

    internal void Invalidate(string? id)
    {
        lock (gate)
        {
            kimi = id is null ? [] : kimi.Where(a => a.Id != id).ToArray();
            glm = id is null ? [] : glm.Where(a => a.Id != id).ToArray();
            Rebuild();
        }
    }

    internal void ObserveLocal(QuotaSnapshot snapshot)
    {
        lock (gate)
        {
            var id = "local:" + snapshot.LimitId;
            if (!IsNewer(id, snapshot.ObservedAt)) return;
            var now = DateTimeOffset.UtcNow;
            var periods = new List<DockQuotaPeriod>(2);
            foreach (var window in new[] { snapshot.Primary, snapshot.Secondary })
                if (window is not null && Key(window.WindowMinutes) is { } key)
                    periods.Add(Period(key, window.UsedPercent, window.ResetsAt, snapshot.ObservedAt, "snapshot", now));
            SetLocal(id, snapshot.ObservedAt, periods.ToArray());
            Rebuild();
        }
    }

    // 本机日志没有可核实的账号标识。同一额度池只留最新一次完整快照，不拼接不同会话或周期。
    bool IsNewer(string id, DateTimeOffset at)
    {
        if (local.Count == 5 && at <= local[^1].At) return false;
        foreach (var row in local)
            if (row.Account.Id == id) return at > row.At;
        return true;
    }

    void SetLocal(string id, DateTimeOffset at, DockQuotaPeriod[] periods)
    {
        local.RemoveAll(row => row.Account.Id == id);
        local.Add((at, new("codex", id, "本机快照（账号未确认） · " + id[6..], periods)));
        local.Sort((a, b) => b.At.CompareTo(a.At));
        if (local.Count > 5) local.RemoveAt(5);
    }

    void Rebuild() => accounts = [.. kimi, .. glm, .. official, .. local.Select(row => row.Account)];

    static DockQuotaAccount[] ProviderAccounts(JsonElement provider, string platform, DateTimeOffset now)
    {
        var result = new List<DockQuotaAccount>();
        var cli = new List<DockQuotaAccount>();
        foreach (var account in Rows(provider, "accounts"))
        {
            var state = Text(account, "state");
            if (Text(account, "id") is not { Length: > 0 } id ||
                state is "duplicate_account" or "duplicate_profile" or "not_configured" or "not_signed_in") continue;
            var isCli = Text(account, "source") == "kimi_local_api";
            if (isCli && Get(account, "cli_configured").ValueKind == JsonValueKind.False) continue;
            var fetched = Time(account, "fetched_at");
            var periods = new List<DockQuotaPeriod>();
            foreach (var window in Rows(account, "windows"))
            {
                var key = Text(window, "name");
                if (key is "limit7d" or "limit5h" or "monthTotal" or "monthMcp")
                    periods.Add(ReadPeriod(key, window, fetched, state, now));
            }
            (isCli ? cli : result).Add(new(platform, id, Text(account, "label") ?? id, periods.ToArray()));
        }
        // 与账本一致，网页绑定优先，CLI 只补足剩余位置。
        result.AddRange(cli.Take(Math.Max(0, 2 - result.Count)));
        return result.ToArray();
    }

    static DockQuotaPeriod[] CodexPeriods(JsonElement pool, DateTimeOffset? fetched, string? state, DateTimeOffset now)
    {
        var periods = new List<DockQuotaPeriod>(2);
        foreach (var field in new[] { "primary", "secondary" })
        {
            var window = Get(pool, field);
            var minutes = Get(window, "window_minutes");
            if (minutes.ValueKind == JsonValueKind.Number && minutes.TryGetInt64(out var value) && Key(value) is { } key)
                periods.Add(ReadPeriod(key, window, fetched, state, now));
        }
        return periods.ToArray();
    }

    static string? Key(long? minutes) => minutes switch { 10080 => "limit7d", 300 => "limit5h", _ => null };

    static DockQuotaPeriod ReadPeriod(string key, JsonElement window, DateTimeOffset? fetched, string? state, DateTimeOffset now)
    {
        var percent = Get(window, "used_percent");
        var status = Text(window, "status") ?? state;
        if (Get(window, "retained").ValueKind == JsonValueKind.True && status != "awaiting_refresh") status = "stale";
        return Period(key, percent.ValueKind == JsonValueKind.Number && percent.TryGetDouble(out var used) ? used : null,
            Time(window, "resets_at"), Time(window, "fetched_at") ?? fetched, status, now);
    }

    static DockQuotaPeriod Period(string key, double? used, DateTimeOffset? reset, DateTimeOffset? fetched, string? status, DateTimeOffset now)
    {
        if (reset <= now || status is not (null or "ok" or "fresh" or "snapshot" or "stale") ||
            used is not (>= 0 and <= 100)) used = null;
        return new(key, used, reset, fetched, status == "stale" || now - fetched > TimeSpan.FromMinutes(15));
    }

    static JsonElement Get(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var field) ? field : default;
    static string? Text(JsonElement item, string key) =>
        Get(item, key) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
    static DateTimeOffset? Time(JsonElement item, string key) =>
        Get(item, key) is { ValueKind: JsonValueKind.String } field && field.TryGetDateTimeOffset(out var value) ? value : null;
    static IEnumerable<JsonElement> Rows(JsonElement item, string key) =>
        Get(item, key) is { ValueKind: JsonValueKind.Array } field ? field.EnumerateArray() : [];
}
