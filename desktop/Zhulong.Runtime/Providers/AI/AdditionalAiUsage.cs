using System.ComponentModel;
using System.Text.Json;

namespace Zhulong.Runtime.Providers.AI;

internal sealed class AdditionalAiUsage : IAsyncDisposable
{
    const string Primary = "kimi-primary", Secondary = "kimi-secondary", Glm = "glm", DeepSeek = "deepseek";
    readonly string directory, primaryHome, secondaryHome;
    readonly LocalUsage kimi, secondKimi, glm;
    readonly Func<string, CancellationToken, Task<ProviderAccountReading>> readKimi, readDeepSeek;
    readonly KimiWebClient? kimiWebClient;
    readonly Func<string, string, CancellationToken, Task<KimiSubscriptionReading>>? readSubscription;
    readonly Func<long> monotonicMilliseconds;
    readonly Dictionary<string, AccountSnapshot> accounts = new(StringComparer.Ordinal);
    readonly SemaphoreSlim localGate = new(1), accountGate = new(1), kimiAccountGate = new(1);
    readonly CancellationTokenSource stopping = new();
    readonly object gate = new();
    readonly Dictionary<string, TaskCompletionSource> refreshingAccounts = new(StringComparer.Ordinal);
    readonly bool sharedKimiHome;

    internal AdditionalAiUsage(string directory, string? kimiHome = null, string? zcodePath = null,
        Func<string, CancellationToken, Task<ProviderAccountReading>>? readKimi = null,
        Func<string, CancellationToken, Task<ProviderAccountReading>>? readDeepSeek = null, KimiWebClient? kimiWebClient = null,
        Func<long>? monotonicMilliseconds = null,
        Func<string, string, CancellationToken, Task<KimiSubscriptionReading>>? readSubscription = null)
    {
        this.directory = directory;
        this.readKimi = readKimi ?? KimiAccountClient.ReadAsync;
        this.readDeepSeek = readDeepSeek ?? DeepSeekAccountClient.ReadAsync;
        this.kimiWebClient = kimiWebClient;
        this.readSubscription = readSubscription;
        this.monotonicMilliseconds = monotonicMilliseconds ?? (() => Environment.TickCount64);
        primaryHome = kimiHome ?? AiAccountProfiles.DefaultKimiHome;
        secondaryHome = AiAccountProfiles.SecondaryKimiHome(directory);
        sharedKimiHome = string.Equals(Path.GetFullPath(primaryHome).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(secondaryHome).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        kimi = KimiLocal(primaryHome, "kimi-usage.db");
        secondKimi = KimiLocal(secondaryHome, "kimi-secondary-usage.db");
        zcodePath ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".zcode", "cli", "db", "db.sqlite");
        var source = new ZCodeScanner(zcodePath);
        glm = new(Path.Combine(directory, "glm-usage.db"), "zcode", "glm",
            () => File.Exists(zcodePath), (store, token) => source.ScanBatch(store, 4096, token));
        RestoreKimiMonths();
    }

    void RestoreKimiMonths()
    {
        try
        {
            foreach (var entry in KimiWebAccounts.LoadEntries(directory))
            {
                var month = KimiMonthlyQuotaCache.Read(directory, entry.Id, entry.Revision);
                if (month?.FetchedAt is not { } time) continue;
                var reading = new ProviderAccountReading("stale", entry.Identity, entry.PlanType, [month]);
                // 磁盘读数可立即显示，首次自动查询仍须立即开始。
                accounts[entry.Id] = new(reading, time, entry.Revision, null, null, monotonicMilliseconds() - 60_000, null, null);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
    }

    LocalUsage KimiLocal(string home, string database)
    {
        var source = new KimiSessionSource(home);
        return new(Path.Combine(directory, database), "kimi", "moonshot",
            () => Directory.Exists(Path.Combine(home, "sessions")), source.ScanBatch, source);
    }

    internal async Task RefreshLocalAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, cancellationToken);
        var token = linked.Token;
        if (!await localGate.WaitAsync(0, token).ConfigureAwait(false)) return;
        try
        {
            await Task.Run(() =>
            {
                kimi.Refresh(token);
                if (!sharedKimiHome) secondKimi.Refresh(token);
                glm.Refresh(token);
            }, token).ConfigureAwait(false);
        }
        finally { localGate.Release(); }
    }

    internal async Task RefreshBoundKimiAsync(Action refreshed, CancellationToken token)
    {
        foreach (var account in KimiWebAccounts.LoadEntries(directory))
        {
            token.ThrowIfCancellationRequested();
            if (await RefreshAccountAsync(account.Id, token, onlyIfDue: true, account.Revision).ConfigureAwait(false))
                refreshed();
        }
    }

    internal async Task<bool> RefreshAccountAsync(string id, CancellationToken cancellationToken, bool onlyIfDue = false, Guid? boundRevision = null)
    {
        var webKimi = KimiWebAccounts.IsAccountId(id);
        if (id is not (Primary or Secondary or Glm or DeepSeek) && !webKimi) throw new ArgumentException("未知的 AI 账户。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, cancellationToken);
        var token = linked.Token;
        var kimiAccount = webKimi || id is Primary or Secondary;
        var currentRevision = boundRevision;
        if (webKimi && onlyIfDue && currentRevision is null)
        {
            try { currentRevision = KimiWebAccounts.LoadEntries(directory).FirstOrDefault(entry => entry.Id == id)?.Revision; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
        TaskCompletionSource? pending;
        lock (gate)
        {
            if (!refreshingAccounts.TryGetValue(id, out pending))
            {
                if (onlyIfDue && accounts.TryGetValue(id, out var last) && (!webKimi || last.Revision == currentRevision) &&
                    monotonicMilliseconds() - last.AttemptedAt < 60_000) return false;
                refreshingAccounts.Add(id, new(TaskCreationOptions.RunContinuationsAsynchronously));
            }
        }
        if (pending is not null)
        {
            if (kimiAccount) await pending.Task.WaitAsync(token).ConfigureAwait(false);
            return false;
        }
        var providerGate = kimiAccount ? kimiAccountGate : accountGate;
        var entered = false;
        try
        {
            // Kimi 按账号串行读取，后台读订阅页期间其他平台仍可手动查询。
            var wait = kimiAccount ? Timeout.Infinite : 0;
            entered = await providerGate.WaitAsync(wait, token).ConfigureAwait(false);
            if (!entered) return false;
            var attemptedAt = monotonicMilliseconds();
            ProviderAccountReading result;
            AiAccountPreferences? preferences = null;
            string? walletKeyVersion = null;
            Guid? kimiRevision = null;
            DateTime? cliCredentialTime = null;
            string? subscriptionState = null;
            try
            {
                if (id == DeepSeek)
                {
                    var key = AiAccountProfiles.ReadDeepSeekKey(directory, out walletKeyVersion);
                    result = key is null ? new("not_configured", null, null, []) : await readDeepSeek(key, token).ConfigureAwait(false);
                }
                else if (id == Glm)
                {
                    (preferences, var key) = AiAccountProfiles.ReadGlmProfile(directory);
                    result = key is null ? new("not_configured", null, null, [])
                        : await ZCodeAccountClient.ReadAsync(key, preferences.GlmDomestic, token).ConfigureAwait(false);
                }
                else if (webKimi)
                    (result, kimiRevision, subscriptionState) = await ReadWebKimiAsync(id, token).ConfigureAwait(false);
                else if (id == Secondary && sharedKimiHome) result = new("duplicate_profile", null, null, []);
                else
                {
                    var home = id == Primary ? primaryHome : secondaryHome;
                    cliCredentialTime = KimiAccountClient.CredentialWriteTime(home);
                    result = Directory.Exists(home) ? await readKimi(home, token).ConfigureAwait(false)
                        : new("not_signed_in", null, null, []);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or Win32Exception)
            { result = new("unavailable", null, null, []); }
            if (readSubscription is not null && id is (Primary or Secondary) && result.Identity is { } identity && result.State is ("ok" or "unsupported") &&
                !KimiSubscriptionReading.HasCompleteApiWindows(result.Windows, DateTimeOffset.UtcNow))
            {
                var reading = await ReadSubscriptionAsync(id, identity, token).ConfigureAwait(false);
                result = reading.Merge(result);
                subscriptionState = reading.State;
            }
            token.ThrowIfCancellationRequested();
            ProviderQuotaWindow? freshMonth = null;
            lock (gate)
            {
                var now = DateTimeOffset.UtcNow;
                var snapshot = new AccountSnapshot(result, now, preferences?.GlmKeyRevision ?? kimiRevision, preferences?.GlmDomestic, walletKeyVersion, attemptedAt, subscriptionState, cliCredentialTime);
                accounts.TryGetValue(id, out var old);
                var sameKimiBinding = old is not null && result.Identity is not null && result.Identity == old.Reading.Identity &&
                    subscriptionState != "account_mismatch" &&
                    (webKimi ? kimiRevision.HasValue && old.Revision == kimiRevision : old.CliCredentialTime == cliCredentialTime);
                var temporaryFailure = result.State is "unavailable" or "timeout" || webKimi && result.State == "rate_limited";
                if (temporaryFailure && old is not null)
                {
                    var reusable = id switch
                    {
                        Glm => old.Revision == snapshot.Revision && old.Domestic == snapshot.Domestic && old.Reading.Windows.Count > 0,
                        DeepSeek => walletKeyVersion is not null && old.WalletKeyVersion == walletKeyVersion && old.Reading.Wallet is not null,
                        _ => sameKimiBinding && old.Reading.Windows.Count > 0
                    };
                    if (reusable) snapshot = old with { Reading = old.Reading with { State = "stale" }, AttemptedAt = snapshot.AttemptedAt, CliCredentialTime = cliCredentialTime, SubscriptionState = subscriptionState };
                }
                if (kimiAccount && result.Identity is not null)
                    snapshot = UpdateKimiMonth(snapshot, result, sameKimiBinding ? old : null, now);
                if (webKimi)
                    freshMonth = snapshot.Reading.Windows.FirstOrDefault(window => window.Name == "monthTotal" &&
                        !window.Retained && window.FetchedAt == now);
                accounts[id] = snapshot;
            }
            if (webKimi && kimiRevision is { } revision && (freshMonth is not null || subscriptionState == "account_mismatch"))
                await KimiWebAccounts.SaveMonthlyAsync(directory, id, revision, freshMonth, subscriptionState == "account_mismatch", token)
                    .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return true;
        }
        finally
        {
            lock (gate)
            {
                refreshingAccounts.Remove(id, out var completion);
                if (token.IsCancellationRequested) completion!.SetCanceled(token);
                else completion!.SetResult();
            }
            if (entered) providerGate.Release();
        }
    }

    static AccountSnapshot UpdateKimiMonth(AccountSnapshot snapshot, ProviderAccountReading current, AccountSnapshot? previous,
        DateTimeOffset now)
    {
        var fresh = current.Windows.FirstOrDefault(window => window.Name == "monthTotal" &&
            window.UsedPercent is >= 0 and <= 100 && window.ResetsAt > now);
        var saved = previous?.Reading.Windows.FirstOrDefault(window => window.Name == "monthTotal" && window.FetchedAt.HasValue);
        // 月用量和重置时间属于同一次完整读取，短窗口刷新不改变该时间。
        var pageFailed = snapshot.SubscriptionState is not (null or "ok") &&
            saved?.Source is "kimi_subscription_page" or "kimi_subscription_page_and_api";
        var month = saved is not null && (fresh is null || pageFailed)
            ? saved with { Retained = true }
            : fresh is not null ? fresh with { FetchedAt = now } : null;
        if (month is null) return snapshot;
        var windows = snapshot.Reading.Windows.Where(window => window.Name != "monthTotal").Append(month).ToArray();
        return snapshot with { Reading = snapshot.Reading with { Windows = windows } };
    }

    async Task<KimiSubscriptionReading> ReadSubscriptionAsync(string id, string identity, CancellationToken token)
    {
        try { return await readSubscription!(id, identity, token).ConfigureAwait(false); }
        catch (Exception error) when (!token.IsCancellationRequested && error is not (OutOfMemoryException or StackOverflowException))
        { return new("unavailable"); }
    }

    async Task<(ProviderAccountReading, Guid?, string?)> ReadWebKimiAsync(string id, CancellationToken token)
    {
        var entry = KimiWebAccounts.LoadEntries(directory).FirstOrDefault(row => row.Id == id);
        if (entry is null) return (new("not_configured", null, null, []), null, null);
        var page = readSubscription is null ? null : await ReadSubscriptionAsync(id, entry.Identity, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (page?.IsComplete(DateTimeOffset.UtcNow) == true)
        {
            // 页面读取期间允许删除或重新绑定；Report 只发布仍匹配当前版本的快照。
            return (page.Merge(new("ok", entry.Identity, entry.PlanType, [])), entry.Revision, page.State);
        }
        ProviderAccountReading official;
        Guid? revision;
        try
        {
            (official, revision) = await KimiWebAccounts.ReadAsync(directory, id, token, kimiWebClient, entry.Revision).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or Win32Exception)
        {
            official = new("unavailable", entry.Identity, entry.PlanType, []);
            revision = entry.Revision;
        }
        if (revision != entry.Revision || official.Identity != entry.Identity) return (official, revision, null);
        return (page?.Merge(official) ?? official, revision, page?.State);
    }

    internal string? GetKnownKimiCliLabel(string identity)
    {
        var primaryStamp = KimiAccountClient.CredentialWriteTime(primaryHome);
        var secondaryStamp = KimiAccountClient.CredentialWriteTime(secondaryHome);
        string? id;
        lock (gate)
        {
            bool Matches(string source, DateTime? stamp) => stamp.HasValue && accounts.TryGetValue(source, out var snapshot) &&
                snapshot.Reading.State is "ok" or "unsupported" && snapshot.Reading.Identity == identity &&
                snapshot.CliCredentialTime == stamp;
            id = Matches(Primary, primaryStamp) ? Primary : Matches(Secondary, secondaryStamp) ? Secondary : null;
        }
        if (id is null) return null;
        var labels = AiAccountProfiles.Load(directory);
        return id == Primary ? labels.KimiPrimary : labels.KimiSecondary;
    }

    internal KimiSubscriptionTarget? SubscriptionTarget(string id)
    {
        if (KimiWebAccounts.IsAccountId(id))
        {
            var entry = KimiWebAccounts.LoadEntries(directory).FirstOrDefault(item => item.Id == id);
            return entry is null ? null : new(id, entry.Label, entry.Identity);
        }
        if (id is not (Primary or Secondary)) return null;
        var preferences = AiAccountProfiles.Load(directory);
        var bound = KimiWebAccounts.LoadEntries(directory);
        var primaryStamp = KimiAccountClient.CredentialWriteTime(primaryHome);
        var stamp = id == Primary ? primaryStamp : KimiAccountClient.CredentialWriteTime(secondaryHome);
        lock (gate)
        {
            var snapshot = accounts.GetValueOrDefault(id);
            var primary = accounts.GetValueOrDefault(Primary);
            if (snapshot?.Reading.Identity is not { } identity || snapshot.CliCredentialTime != stamp || snapshot.Reading.State is not ("ok" or "unsupported") ||
                bound.Any(entry => entry.Identity == identity) || id == Secondary && (sharedKimiHome || primary?.CliCredentialTime == primaryStamp && identity == primary?.Reading.Identity)) return null;
            return new(id, id == Primary ? preferences.KimiPrimary : preferences.KimiSecondary, identity);
        }
    }

    internal object Report(bool kimiOnly = false)
    {
        AiAccountPreferences preferences;
        try { preferences = AiAccountProfiles.Load(directory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { preferences = new(); }
        KimiWebAccounts.Entry[] webKimi;
        try { webKimi = KimiWebAccounts.LoadEntries(directory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { webKimi = []; }
        string? walletKeyVersion = null, walletOverride = null, glmOverride = null;
        if (!kimiOnly)
        {
            try { walletKeyVersion = AiAccountProfiles.DeepSeekKeyVersion(directory); }
            catch (Win32Exception) { walletOverride = "unavailable"; }
            if (walletKeyVersion is null) walletOverride ??= "not_configured";
            try { if (!AiAccountProfiles.HasGlmKey(directory)) glmOverride = "not_configured"; }
            catch (Win32Exception) { glmOverride = "unavailable"; }
        }
        var primaryStamp = KimiAccountClient.CredentialWriteTime(primaryHome);
        var secondaryStamp = KimiAccountClient.CredentialWriteTime(secondaryHome);
        var now = DateTimeOffset.UtcNow;
        lock (gate)
        {
            var primary = accounts.GetValueOrDefault(Primary);
            var secondary = accounts.GetValueOrDefault(Secondary);
            // CLI 目录可以换号；凭据文件变化后重新核实身份，再决定是否归并额度。
            if (primary?.CliCredentialTime != primaryStamp) primary = null;
            if (secondary?.CliCredentialTime != secondaryStamp) secondary = null;
            var plan = accounts.GetValueOrDefault(Glm);
            if (plan is not null && (plan.Revision != preferences.GlmKeyRevision || plan.Domestic != preferences.GlmDomestic)) plan = null;
            var wallet = accounts.GetValueOrDefault(DeepSeek);
            if (wallet?.WalletKeyVersion != walletKeyVersion) wallet = null;
            var primaryWeb = primaryStamp.HasValue && primary?.Reading.Identity is { } primaryId ? webKimi.FirstOrDefault(e => e.Identity == primaryId)?.Id : null;
            var secondaryWeb = secondaryStamp.HasValue && secondary?.Reading.Identity is { } secondaryId ? webKimi.FirstOrDefault(e => e.Identity == secondaryId)?.Id : null;
            var sameCli = primaryStamp.HasValue && secondaryStamp.HasValue && primary?.Reading.Identity is { } identity && identity == secondary?.Reading.Identity;
            var secondaryMatch = secondaryWeb ?? (sameCli ? Primary : null);
            var (kimiState, kimiReport) = kimi.Snapshot;
            var (secondState, secondReport) = secondKimi.Snapshot;
            var (glmState, glmReport) = glm.Snapshot;
            var kimiUsage = new { tool = "kimi", state = kimiState, report = kimiReport, accounts = new[]
                {
                    Account(Primary, preferences.KimiPrimary, "kimi_local_api", primary, now, primaryWeb is null ? null : "duplicate_account", null,
                        cliConfigured: primaryStamp.HasValue, duplicateOf: primaryWeb),
                    Account(Secondary, preferences.KimiSecondary, "kimi_local_api", secondary, now,
                        sharedKimiHome ? "duplicate_profile" : secondaryMatch is null ? null : "duplicate_account",
                        sharedKimiHome ? null : secondReport, secondState, secondaryStamp.HasValue, secondaryMatch)
                }.Concat(webKimi.Select(entry =>
                {
                    var reading = accounts.GetValueOrDefault(entry.Id);
                    if (reading?.Revision != entry.Revision) reading = null;
                    return Account(entry.Id, entry.Label, "kimi_web_oauth", reading, now, null, null);
                })).ToArray() };
            if (kimiOnly) return new[] { kimiUsage };
            return new[]
            {
                kimiUsage,
                new { tool = "zcode", state = glmState, report = glmReport, accounts = new[]
                {
                    Account(Glm, preferences.Glm, "glm_official_plan", plan, now, glmOverride, null)
                } },
                new { tool = DeepSeek, state = AccountState(wallet, now, walletOverride), report = (JsonElement?)null, accounts = new[]
                {
                    Account(DeepSeek, preferences.DeepSeek, "deepseek_official_balance", wallet, now, walletOverride, null)
                } }
            };
        }
    }

    object Account(string id, string label, string source, AccountSnapshot? snapshot,
        DateTimeOffset now, string? overrideState, JsonElement? localReport, string? localState = null, bool? cliConfigured = null, string? duplicateOf = null)
    {
        var reading = snapshot?.Reading;
        var state = AccountState(snapshot, now, overrideState);
        var kimi = source is "kimi_web_oauth" or "kimi_local_api";
        long? nextPollMs = null;
        if (kimi)
            nextPollMs = (source != "kimi_web_oauth" || snapshot is not null) && accounts.TryGetValue(id, out var last)
                ? Math.Max(0, 60_000 - (monotonicMilliseconds() - last.AttemptedAt)) : 0;
        var wallet = overrideState is null ? reading?.Wallet : null;
        var windows = overrideState is null ? reading?.Windows.Select(window =>
        {
            var seconds = window.ResetsAt is { } reset ? Math.Max(0, Math.Ceiling((reset - now).TotalSeconds)) : (double?)null;
            // 已过重置的短周期等新读数，月度完整历史仍可查阅。
            var retained = window.Retained || kimi && (seconds == 0
                ? window.Name == "monthTotal" && window.FetchedAt.HasValue
                : state == "stale");
            var status = seconds == 0 ? "awaiting_refresh" : retained ? "stale" : state == "ok" ? "fresh" : state;
            return new
            {
                name = window.Name, used_percent = window.UsedPercent,
                remaining_percent = (status == "fresh" || retained) && window.UsedPercent is { } used ? Math.Clamp(100 - used, 0, 100) : (double?)null,
                resets_at = window.ResetsAt, remaining_seconds = seconds, window_minutes = window.WindowMinutes,
                total_units = window.TotalUnits, used_units = window.UsedUnits, unit = window.Unit, source = window.Source, status,
                fetched_at = window.FetchedAt ?? (kimi ? snapshot?.Time : null),
                retained
            };
        }).ToArray() : null;
        return new { id, label, state, source, cli_configured = cliConfigured, duplicate_of = duplicateOf, plan_type = overrideState is null ? reading?.PlanType : null,
            subscription_state = overrideState is null ? snapshot?.SubscriptionState : null,
            fetched_at = overrideState is null && (reading?.Windows.Count > 0 || wallet is not null) ? snapshot?.Time : null,
            account_tokens = overrideState is null ? reading?.AccountTokens : null, windows,
            is_available = wallet?.IsAvailable,
            balances = wallet?.Balances.Select(balance => new { currency = balance.Currency, total_balance = balance.Total,
                granted_balance = balance.Granted, topped_up_balance = balance.ToppedUp }).ToArray() ?? [],
            local_report = localReport, local_state = localState, refreshing = refreshingAccounts.ContainsKey(id), next_poll_ms = nextPollMs };
    }

    static string AccountState(AccountSnapshot? snapshot, DateTimeOffset now, string? overrideState)
    {
        var state = overrideState ?? snapshot?.Reading.State ?? "not_checked";
        return state == "ok" && snapshot is not null && now - snapshot.Time > TimeSpan.FromMinutes(15) ? "stale" : state;
    }

    public async ValueTask DisposeAsync()
    {
        stopping.Cancel();
        await localGate.WaitAsync().ConfigureAwait(false);
        await accountGate.WaitAsync().ConfigureAwait(false);
        await kimiAccountGate.WaitAsync().ConfigureAwait(false);
        kimi.Dispose();
        secondKimi.Dispose();
        glm.Dispose();
        localGate.Dispose();
        accountGate.Dispose();
        kimiAccountGate.Dispose();
        stopping.Dispose();
    }

    sealed record AccountSnapshot(ProviderAccountReading Reading, DateTimeOffset Time, Guid? Revision, bool? Domestic, string? WalletKeyVersion, long AttemptedAt, string? SubscriptionState, DateTime? CliCredentialTime);

    sealed class LocalUsage(string database, string tool, string provider, Func<bool> exists,
        Func<UsageStore, CancellationToken, ScanResult> scan, IDisposable? source = null) : IDisposable
    {
        UsageStore? store;
        DateOnly reportDay;
        SnapshotData snapshot = new("not_observed", null);

        internal (string State, JsonElement? Report) Snapshot
        {
            get { var value = Volatile.Read(ref snapshot); return (value.State, value.Report); }
        }

        internal void Refresh(CancellationToken token)
        {
            try
            {
                if (store is null && !exists() && !File.Exists(database)) return;
                store ??= new(database);
                var current = Volatile.Read(ref snapshot);
                var available = exists();
                var result = available ? scan(store, token) : null;
                var report = current.Report;
                var now = DateTimeOffset.Now;
                var day = DateOnly.FromDateTime(now.LocalDateTime);
                if (report is null || result?.EventsAdded > 0 || (tool == "kimi" && reportDay != day))
                {
                    using var document = JsonDocument.Parse(store.ReportJson(now, tool, provider));
                    report = document.RootElement.Clone();
                    reportDay = day;
                }
                var state = !available ? "source_missing" : result?.HasMore == true ? "scanning" : "local_sources";
                Volatile.Write(ref snapshot, new(state, report));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException or Microsoft.Data.Sqlite.SqliteException)
            {
                Volatile.Write(ref snapshot, Volatile.Read(ref snapshot) with { State = "partial" });
            }
        }

        public void Dispose() { source?.Dispose(); store?.Dispose(); }

        sealed record SnapshotData(string State, JsonElement? Report);
    }
}
