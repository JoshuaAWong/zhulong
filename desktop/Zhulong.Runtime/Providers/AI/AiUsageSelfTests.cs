using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Zhulong.Runtime.Application;

namespace Zhulong.Runtime.Providers.AI;

public static class AiUsageSelfTests
{
    public static int Run(string directory) => RunAsync(directory).GetAwaiter().GetResult();

    static async Task TestAccountIsolationAsync(string directory, Action<bool, string> check)
    {
        var primary = Path.Combine(directory, "kimi-primary");
        var secondary = AiAccountProfiles.SecondaryKimiHome(directory);
        Directory.CreateDirectory(primary); Directory.CreateDirectory(secondary);
        foreach (var cli in new[] { primary, secondary })
        {
            var credentials = Directory.CreateDirectory(Path.Combine(cli, "credentials"));
            File.WriteAllText(Path.Combine(credentials.FullName, "kimi-code.json"), "{}", Encoding.UTF8);
        }
        var now = DateTimeOffset.UtcNow;
        var primaryRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        long elapsed = 0;
        var token = CancellationToken.None;
        string? secondIdentity = "fixture-b";
        var secondState = "ok";
        await using var source = new AdditionalAiUsage(directory, primary, Path.Combine(directory, "missing-zcode.db"), async (home, cancellation) =>
        {
            calls.Add(home);
            var first = home == primary;
            if (first) await primaryRelease.Task.WaitAsync(cancellation);
            if (calls.Count <= 2) elapsed += first ? 20_000 : 1_000;
            var id = first ? "fixture-a" : secondIdentity;
            var profile = JsonSerializer.SerializeToElement(new { userInfo = new { userId = id } });
            var reset = first ? now : now.AddHours(1);
            var usage = JsonSerializer.SerializeToElement(new { kind = first || secondState == "ok" ? "ok" : "error", quota = new { usages = new
            {
                limit5h = new { usedRatio = first ? .125 : .375, resetAt = reset.AddHours(2) },
                limit7d = new { usedRatio = .25, resetAt = reset.AddDays(3) },
                monthTotal = new { resetAt = reset.AddDays(18) },
                monthCode = new { usedRatio = 0, resetAt = reset.AddDays(-1) }
            } } });
            return KimiAccountClient.ParseReading(profile, usage, null);
        }, monotonicMilliseconds: () => elapsed);
        JsonElement Rows() => JsonSerializer.SerializeToElement(source.Report(kimiOnly: true))[0].GetProperty("accounts");
        var a = source.RefreshAccountAsync("kimi-primary", token, onlyIfDue: true);
        var b = source.RefreshAccountAsync("kimi-secondary", token, onlyIfDue: true);
        var repeat = source.RefreshAccountAsync("kimi-secondary", token);
        var pending = Rows();
        var repeatWaited = !repeat.IsCompleted;
        primaryRelease.SetResult();
        await Task.WhenAll(a, b, repeat);
        var rows = Rows();
        check(rows[0].GetProperty("next_poll_ms").GetInt64() == 39_000 && rows[1].GetProperty("next_poll_ms").GetInt64() == 59_000,
            "两账号耗时 20 秒和 1 秒后，应分别对齐各自请求开始的一分钟周期");
        check(pending[0].GetProperty("refreshing").GetBoolean() && pending[1].GetProperty("refreshing").GetBoolean() &&
            repeatWaited && calls.SequenceEqual([primary, secondary]), "两张 Kimi 卡同时刷新时都须完成，重复点击同卡只查询一次并等待读取结果");
        for (var i = 0; i < 2; i++)
        {
            var windows = rows[i].GetProperty("windows").EnumerateArray().ToDictionary(w => w.GetProperty("name").GetString()!);
            var reset = now.AddHours(i);
            check(windows.Count == 4 && windows["limit5h"].GetProperty("remaining_percent").GetDouble() == (i == 0 ? 87.5 : 62.5) &&
                windows["limit5h"].GetProperty("resets_at").GetDateTimeOffset() == reset.AddHours(2) &&
                windows["limit7d"].GetProperty("resets_at").GetDateTimeOffset() == reset.AddDays(3) &&
                windows["monthTotal"].GetProperty("resets_at").GetDateTimeOffset() == reset.AddDays(18) &&
                windows["monthCode"].GetProperty("resets_at").GetDateTimeOffset() == reset.AddDays(-1),
                "五小时、周和两类月额度必须分别保留各账号的实际重置时间");
            check(windows["monthTotal"].GetProperty("remaining_percent").ValueKind == JsonValueKind.Null &&
                windows["monthCode"].GetProperty("status").GetString() == "awaiting_refresh" &&
                windows["monthCode"].GetProperty("remaining_percent").ValueKind == JsonValueKind.Null,
                "缺少数值或已到重置时间不能推算剩余额度");
        }
        check(!rows.GetRawText().Contains("fixture-a") && !rows.GetRawText().Contains("fixture-b"), "账号身份不得发送至面板");
        elapsed = 59_999;
        await source.RefreshAccountAsync("kimi-primary", token, onlyIfDue: true);
        check(calls.Count == 2, "另一窗口恢复可见时，距成功不足一分钟应复用同账号快照");
        secondState = "error";
        await source.RefreshAccountAsync("kimi-secondary", token);
        elapsed = 60_000;
        await source.RefreshAccountAsync("kimi-primary", token, onlyIfDue: true);
        await source.RefreshAccountAsync("kimi-secondary", token, onlyIfDue: true);
        check(calls.SequenceEqual([primary, secondary, secondary, primary]), "满一分钟可自动更新；手动刷新应即时查询，失败后也按账号限频");
        var stale = Rows()[1];
        var staleWindows = stale.GetProperty("windows").EnumerateArray().ToDictionary(window => window.GetProperty("name").GetString()!);
        check(stale.GetProperty("state").GetString() == "stale" && stale.GetProperty("fetched_at").GetDateTimeOffset() == rows[1].GetProperty("fetched_at").GetDateTimeOffset() &&
            staleWindows["limit5h"].GetProperty("remaining_percent").GetDouble() == 62.5 &&
            staleWindows["limit7d"].GetProperty("remaining_percent").GetDouble() == 75 &&
            staleWindows["limit7d"].GetProperty("retained").GetBoolean() &&
            staleWindows["monthCode"].GetProperty("remaining_percent").ValueKind == JsonValueKind.Null,
            "整账号刷新失败时保留未重置窗口的历史额度，已重置的短周期不使用旧余额");
        secondIdentity = null;
        await source.RefreshAccountAsync("kimi-secondary", token);
        check(Rows()[1].GetProperty("windows").GetArrayLength() == 0, "重新读取未确认身份时不得沿用旧 Kimi 额度");
        secondIdentity = "fixture-a";
        secondState = "ok";
        await source.RefreshAccountAsync("kimi-secondary", token);
        check(Rows()[1].GetProperty("state").GetString() == "duplicate_account" && Rows()[1].GetProperty("windows").ValueKind == JsonValueKind.Null,
            "重复登录必须提示且不得重复展示额度");
        var stopping = new AdditionalAiUsage(directory, primary, readKimi: async (_, cancellation) =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            return new("unavailable", null, null, []);
        });
        var inFlight = stopping.RefreshAccountAsync("kimi-primary", token);
        var queued = stopping.RefreshAccountAsync("kimi-secondary", token);
        var joined = stopping.RefreshAccountAsync("kimi-secondary", token);
        await stopping.DisposeAsync();
        try { await Task.WhenAll(inFlight, queued, joined); } catch (OperationCanceledException) { }
        check(inFlight.IsCanceled && queued.IsCanceled && joined.IsCanceled, "退出须取消在途、排队和等待同一结果的账号查询");
    }

    static async Task TestMonthlySubscriptionAsync(string directory, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(directory, "primary")).FullName;
        var credential = Path.Combine(Directory.CreateDirectory(Path.Combine(home, "credentials")).FullName, "kimi-code.json");
        File.WriteAllText(credential, "{}", Encoding.UTF8);
        var identity = "first-account";
        var reset = DateTimeOffset.UtcNow.AddDays(13);
        var webCalls = 0;
        bool officialMonth = false, pageFailure = false;
        await using var source = new AdditionalAiUsage(directory, home, readKimi: (_, _) =>
        {
            var windows = new List<ProviderQuotaWindow> { new("limit5h", 10, reset.AddDays(-12)), new("limit7d", 5, reset.AddDays(-10)) };
            if (officialMonth) windows.Add(new("monthTotal", 15, reset));
            return Task.FromResult(new ProviderAccountReading("ok", identity, null, windows));
        }, readSubscription: (id, subject, _) =>
        {
            webCalls++;
            if (pageFailure) throw new IOException("测试订阅页读取中断");
            return Task.FromResult(id == "kimi-primary" && subject == "first-account" ?
                new KimiSubscriptionReading("ok", 30.66, reset) : new("not_paired"));
        });
        async Task<JsonElement> Refresh()
        {
            await source.RefreshAccountAsync("kimi-primary", CancellationToken.None);
            return JsonSerializer.SerializeToElement(source.Report(kimiOnly: true))[0].GetProperty("accounts")[0];
        }
        var monthly = (await Refresh()).GetProperty("windows")[2];
        check(source.GetKnownKimiCliLabel(identity) == AiAccountProfiles.Load(directory).KimiPrimary &&
            source.GetKnownKimiCliLabel("different-account") is null, "新增账号只提示已经确认的同一 CLI 身份");
        File.SetLastWriteTimeUtc(credential, DateTime.UtcNow.AddMinutes(-5));
        check(source.GetKnownKimiCliLabel(identity) is null, "CLI 登录文件变更后旧身份不能阻止新增账号");
        check(monthly.GetProperty("name").GetString() == "monthTotal" && monthly.GetProperty("source").GetString() == "kimi_subscription_page" &&
            monthly.GetProperty("remaining_percent").GetDouble() == 69.34 && monthly.GetProperty("resets_at").GetDateTimeOffset() == reset,
            "订阅页月度总使用量应换算为剩余额度，并保留该页的重置时间");
        officialMonth = true;
        check((await Refresh()).GetProperty("windows")[2].GetProperty("used_percent").GetDouble() == 15 && webCalls == 1,
            "官方额度接口完整时无需再加载订阅页");
        officialMonth = false;
        identity = "second-account";
        check((await Refresh()).GetProperty("windows").GetArrayLength() == 2 && source.SubscriptionTarget("kimi-primary")?.Identity == identity,
            "同一 CLI 目录更换账号后须重新关联订阅页");
        pageFailure = true;
        var failed = await Refresh();
        check(failed.GetProperty("windows").GetArrayLength() == 2 && failed.GetProperty("subscription_state").GetString() == "unavailable",
            "订阅页单独故障时周、五小时额度仍可用");
    }

    public static async Task<int> RunAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }
        var exact = JsonNode.Parse("""
            {"report":{"totals":{"total_tokens":9223372036854775807,"input_tokens":9007199254740991,"output_tokens":null}},
             "windows":[{"unit":"Token","used_units":9007199254740993},{"unit":"credits","used_units":9007199254740993}]}
            """)!;
        RuntimeHost.PreserveTokenPrecision(exact);
        var totals = exact["report"]!["totals"]!;
        Check(totals["total_tokens"]!.GetValue<long>() == long.MaxValue && totals["total_tokens_exact"]!.GetValue<string>() == "9223372036854775807" &&
            totals["input_tokens_exact"] is null && totals["output_tokens_exact"] is null &&
            exact["windows"]![0]!["used_units_exact"]!.GetValue<string>() == "9007199254740993" &&
            exact["windows"]![1]!["used_units_exact"] is null, "仅为超出浏览器安全整数范围的 Token 增加精确数字");
        var test = Path.GetFullPath(Path.Combine(directory, "ai-" + Guid.NewGuid().ToString("N")));
        var home = Path.Combine(test, "codex");
        var logs = Path.Combine(home, "sessions");
        var now = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(logs);
        string Line(string type, object payload, int seconds = 0) => JsonSerializer.Serialize(new
        { timestamp = now.AddSeconds(seconds).ToString("O"), type, payload }) + "\n";
        var meta = Line("session_meta", new { id = "runtime-fixture" });
        object Usage(int input, int output) => new { input_tokens = input, output_tokens = output, total_tokens = input + output };
        string Count(int input, int output, int totalInput, int totalOutput, int seconds) => Line("event_msg", new
        {
            type = "token_count", info = new { last_token_usage = Usage(input, output), total_token_usage = Usage(totalInput, totalOutput) }
        }, seconds);
        var bad = Path.Combine(logs, "bad.jsonl");
        var normal = Path.Combine(logs, "normal.jsonl");
        File.WriteAllText(bad, meta + new string('x', 4 * 1024 * 1024 + 1024) + "\n", new UTF8Encoding(false));
        File.WriteAllText(normal, meta + Count(10, 2, 10, 2, 1), new UTF8Encoding(false));
        var target = Path.Combine(test, "ai.db");
        await using (var service = new AiUsageService(target, home))
        {
            using (var first = JsonDocument.Parse(await service.RefreshAsync()))
            {
                Check(!string.IsNullOrWhiteSpace(first.RootElement.GetProperty("error").GetString()), "超限来源须产生可见错误");
                Check(!first.RootElement.GetProperty("scanning").GetBoolean(), "异常后刷新锁必须释放");
                Check(first.RootElement.GetProperty("bytes_read").GetInt64() <= 16 * 1024 * 1024, "每轮来源读取应受预算约束");
            }
            using (var second = JsonDocument.Parse(await service.RefreshAsync()))
            {
                Check(second.RootElement.GetProperty("error").ValueKind == JsonValueKind.Null, "后续来源应恢复正常扫描");
                Check(second.RootElement.GetProperty("report").GetProperty("totals").GetProperty("total_tokens").GetInt64() == 12, "坏来源不能阻止正常请求计账");
                Check(second.RootElement.GetProperty("report").GetProperty("tool").GetString() == "codex", "工具与模型维度应分开");
            }
            using (var connection = Open(target))
            {
                using var cursor = connection.CreateCommand();
                cursor.CommandText = "SELECT offset FROM source_cursors WHERE path=$path";
                cursor.Parameters.AddWithValue("$path", bad);
                Check(Convert.ToInt64(cursor.ExecuteScalar()) == Encoding.UTF8.GetByteCount(meta), "超限行不能推进已提交游标");
            }
            File.Delete(bad);
            using (var unchanged = JsonDocument.Parse(await service.RefreshAsync()))
                Check(unchanged.RootElement.GetProperty("bytes_read").GetInt64() == 0, "无变化来源不得重读日志内容");
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                var rejected = false;
                try { await service.RefreshAsync(canceled.Token); } catch (OperationCanceledException) { rejected = true; }
                Check(rejected, "显式取消必须生效");
            }
            File.AppendAllText(normal, Count(10, 2, 20, 4, 2), new UTF8Encoding(false));
            using (var connection = Open(target)) Execute(connection,
                "CREATE TRIGGER fixture_abort BEFORE INSERT ON usage_records BEGIN SELECT RAISE(ABORT,'fixture failure'); END");
            using (var failure = JsonDocument.Parse(await service.RefreshAsync()))
                Check(failure.RootElement.GetProperty("error").ValueKind == JsonValueKind.String, "必须实际触发写入失败");
            using (var connection = Open(target))
            {
                Check(Scalar(connection, "SELECT SUM(total_tokens) FROM usage_records") == 12, "写入失败应回滚用量");
                Execute(connection, "DROP TRIGGER fixture_abort");
            }
            for (var i = 0; i < 3; i++) await service.RefreshAsync();
            using (var recovered = JsonDocument.Parse(await service.ReportAsync()))
                Check(recovered.RootElement.GetProperty("report").GetProperty("totals").GetProperty("total_tokens").GetInt64() == 24,
                    "异常和取消后重试不得漏计或重复");
            await service.StopAsync();
        }

        await using (var absent = new AiUsageService(Path.Combine(test, "absent.db"), Path.Combine(test, "missing")))
        using (var missing = JsonDocument.Parse(await absent.RefreshAsync()))
        {
            Check(missing.RootElement.GetProperty("source_state").GetString() == "not_observed", "来源缺失应为未观察");
            Check(missing.RootElement.GetProperty("report").ValueKind == JsonValueKind.Null, "来源缺失不能伪装成零用量");
        }

        await using (var lazy = new AiUsageService(Path.Combine(test, "on-demand.db"), home))
        {
            await lazy.ScanAsync(CancellationToken.None);
            var overview = JsonSerializer.SerializeToElement(await lazy.OverviewAsync(CancellationToken.None));
            Check(overview.GetProperty("totals").GetProperty("total_tokens_exact").GetString() == "24",
                "总览可独立得到已提交的精确累计");
            using var before = JsonDocument.Parse(lazy.Query());
            Check(before.RootElement.GetProperty("report").ValueKind == JsonValueKind.Null,
                "后台记账和首页汇总均不得构建详细报表");
            var concurrent = await Task.WhenAll(lazy.ReportAsync(), lazy.ReportAsync());
            foreach (var details in concurrent)
            {
                using var actual = JsonDocument.Parse(details);
                Check(actual.RootElement.GetProperty("report").GetProperty("totals").GetProperty("total_tokens").GetInt64() == 24,
                    "并发首次打开账本须取得相同已提交明细");
            }
        }

        var emptyHome = Path.Combine(test, "empty-source");
        await using (var empty = new AiUsageService(Path.Combine(test, "empty-source.db"), emptyHome))
        {
            await empty.RefreshAsync();
            var before = JsonSerializer.SerializeToElement(await empty.OverviewAsync(CancellationToken.None));
            Check(before.GetProperty("totals").GetProperty("total_tokens").ValueKind == JsonValueKind.Null, "未见来源时首页用量应未知");
            var emptySessionDirectory = Directory.CreateDirectory(Path.Combine(emptyHome, "sessions"));
            File.WriteAllText(Path.Combine(emptySessionDirectory.FullName, "empty.jsonl"), "", new UTF8Encoding(false));
            await empty.ScanAsync(CancellationToken.None);
            var after = JsonSerializer.SerializeToElement(await empty.OverviewAsync(CancellationToken.None));
            using var detail = JsonDocument.Parse(await empty.ReportAsync());
            Check(after.GetProperty("totals").GetProperty("total_tokens").GetInt64() == 0 &&
                detail.RootElement.GetProperty("report").GetProperty("source_count").GetInt64() == 1,
                "空日志也会提交来源游标，应同时刷新总览和明细");
        }

        var sourcePath = Path.Combine(test, "state.sqlite");
        using (var source = Open(sourcePath))
        using (var store = new UsageStore(Path.Combine(test, "snapshots.db")))
        {
            Execute(source, "PRAGMA journal_mode=WAL;CREATE TABLE threads(id TEXT PRIMARY KEY,tokens_used INTEGER NOT NULL,updated_at INTEGER NOT NULL);CREATE INDEX thread_updated ON threads(updated_at,id)");
            var epoch = now.ToUnixTimeSeconds();
            for (var i = 0; i < 400; i++) Execute(source,
                $"INSERT INTO threads VALUES('t{i:D3}',{i * 10},{epoch + i})");
            Check(File.Exists(sourcePath + "-wal"), "夹具必须保留活跃 WAL");
            var first = CodexSessionSnapshots.ReadBatchInto(store, sourcePath);
            Check(first.Rows == 256 && first.HasMore, "元数据读取须按256行分页");
            var second = CodexSessionSnapshots.ReadBatchInto(store, sourcePath);
            Check(second.Rows == 144 && !second.HasMore, "元数据分页应继续而非重头扫描");
            Check(Scalar(store.Connection, "SELECT COUNT(*) FROM session_snapshots") == 400, "分页元数据应完整保存");
            Check(Scalar(store.Connection, "SELECT total_tokens FROM session_snapshots WHERE session_id='t000'") == 0, "零累计快照必须原样保留");
            Execute(source, $"UPDATE threads SET tokens_used=999,updated_at={epoch + 400} WHERE id='t000'");
            var next = CodexSessionSnapshots.ReadBatchInto(store, sourcePath);
            Check(next.Rows <= 3, "后续元数据只读水位变化与重叠秒");
            Check(Scalar(store.Connection, "SELECT total_tokens FROM session_snapshots WHERE session_id='t000'") == 999, "快照应覆盖而非累计相加");
            Check(Scalar(store.Connection, "SELECT COUNT(*) FROM usage_records") == 0, "状态快照不能贡献请求用量");
            Check(Scalar(source, "SELECT COUNT(*) FROM threads") == 400, "来源表不得被修改");

            using var cancel = new CancellationTokenSource();
            Execute(store.Connection, "DELETE FROM metadata_sync;DELETE FROM session_snapshots");
            store.Connection.CreateFunction("fixture_cancel", () => { cancel.Cancel(); return 0; });
            Execute(store.Connection, "CREATE TRIGGER fixture_cancel_trigger BEFORE INSERT ON session_snapshots WHEN NEW.session_id='t003' BEGIN SELECT fixture_cancel(); END");
            var canceled = false;
            try { CodexSessionSnapshots.ReadBatchInto(store, sourcePath, 256, cancel.Token); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled, "必须在元数据批次中途真实触发取消");
            Check(Scalar(store.Connection, "SELECT COUNT(*) FROM session_snapshots") == 0, "取消必须回滚已写快照");
            Check(Scalar(store.Connection, "SELECT COUNT(*) FROM metadata_sync") == 0, "取消必须回滚同步游标");
            Execute(store.Connection, "DROP TRIGGER fixture_cancel_trigger");
            Check(CodexSessionSnapshots.ReadBatchInto(store, sourcePath).Rows == 256, "取消后必须可从同一批次重试");
        }
        await CheckStableFileMetadataAsync(test, now, Check);
        await CheckAccountAsync(test, home, now, Check);
        assertions += await ZCodeSelfTests.RunAsync(directory);
        assertions += KimiUsageSelfTests.Run(Path.Combine(directory, "kimi-usage"));
        await TestAccountIsolationAsync(Path.Combine(directory, "profile-isolation"), Check);
        await TestMonthlySubscriptionAsync(Path.Combine(directory, "monthly-subscription"), Check);
        await CheckKimiWebAccountsAsync(test, Check);
        CheckGlmProfile(test, Check);
        await CheckDeepSeekWalletAsync(test, Check);
        return assertions;
    }

    static async Task CheckKimiWebAccountsAsync(string directory, Action<bool, string> check)
    {
        var data = Path.Combine(directory, "kimi-web");
        Directory.CreateDirectory(data);
        var handler = new KimiWebHttp();
        using var http = new HttpClient(handler);
        var client = new KimiWebClient(http);
        var token = CancellationToken.None;
        var reset = DateTimeOffset.UtcNow.AddHours(4);
        string? reservedId = null;
        async Task<KimiWebAccount> Bind(bool domestic, string label, string login, string user, string? replace = null,
            Func<string, string?>? existingCli = null)
        {
            var host = domestic ? "kimi.com" : "kimi.ai";
            var auth = $"https://auth.{host}/api/oauth";
            handler.Reply(HttpMethod.Post, auth + "/device_authorization", new
            {
                device_code = "device-" + login, user_code = "TEST-CODE",
                verification_uri_complete = $"https://auth.{host}/activate", expires_in = 1800, interval = 1
            }, form: "client_id=17e5f671-d194-4dfb-9706-5516cb48c098");
            if (login == "first")
                handler.Reply(HttpMethod.Post, auth + "/token", new { error = "authorization_pending" },
                    form: "device_code=device-first", status: HttpStatusCode.BadRequest);
            handler.Reply(HttpMethod.Post, auth + "/token", new
            {
                access_token = "access-" + login, refresh_token = "refresh-" + login, expires_in = 900
            }, form: "device_code=device-" + login);
            handler.Reply(HttpMethod.Get, $"https://api.{host}/coding/v1/me", new
            {
                user_id = user, region = domestic ? "REGION_CN" : "REGION_GLOBAL", user_level_name = "Allegro"
            }, bearer: "access-" + login);
            var flow = await client.StartAsync(domestic, token);
            reservedId = flow.AccountId;
            var result = await KimiWebAccounts.BindAsync(client, data, flow, label, replace, token, existingCli);
            check(result.Id == (replace ?? flow.AccountId), "新增绑定应保留授权窗口的账号 ID，重新授权须保留原 ID");
            check(!string.IsNullOrWhiteSpace(result.VerifiedIdentity) && !JsonSerializer.Serialize(result).Contains(result.VerifiedIdentity) &&
                KimiWebAccounts.Load(data).All(account => account.VerifiedIdentity is null), "授权身份仅传给本机网页配对步骤，不序列化或从列表下发");
            return result with { VerifiedIdentity = null };
        }
        try
        {
            var existingCliIdentity = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("kimi-code:REGION_CN:fixture-cli")));
            string? CliLabel(string identity) => identity == existingCliIdentity ? "本机工作号" : null;
            var first = await Bind(true, "初始备注", "first", "fixture-kimi-user-first", existingCli: CliLabel);
            var second = await Bind(false, "国际额度", "second", "fixture-kimi-user-second", existingCli: CliLabel);
            check(first.Id != second.Id && !first.LinkedExistingCli && !second.LinkedExistingCli && KimiWebAccounts.Load(data).SequenceEqual([first, second]),
                "两个 Kimi 网页授权须带独立本地账号和备注");
            var original = KimiWebAccounts.LoadEntries(data)[0];
            await KimiWebAccounts.RenameAsync(data, first.Id, "  国际额度  ", token);
            first = first with { Label = second.Label };
            check(KimiWebAccounts.LoadEntries(data)[0] == (original with { Label = second.Label }) &&
                KimiWebAccounts.Load(data).SequenceEqual([first, second]) && AiAccountProfiles.ReadKey(data, first.Id, out _) == "refresh-first",
                "备注可以同名；修改备注后原有绑定、授权版本和凭据必须保留");
            var blocked = false;
            try { await Bind(true, "重复", "duplicate", "fixture-kimi-user-first"); }
            catch (KimiWebAuthException error) when (error.State == "duplicate_account") { blocked = error.Message.Contains(first.Label); }
            check(blocked && KimiWebAccounts.Load(data).SequenceEqual([first, second]),
                "同一 Kimi 用户即使换发凭据也不得重复绑定");
            var claimed = await Bind(true, "  ", "claim", "fixture-cli", existingCli: CliLabel);
            check(claimed.LinkedExistingCli && claimed.Label == "本机工作号" && AiAccountProfiles.ReadKey(data, claimed.Id, out _) == "refresh-claim",
                "已有本机账号首次添加网页来源应直接关联，并沿用本机备注");
            const string domesticQuota = "https://api.kimi.com/coding/v1/usages";
            handler.Reply(HttpMethod.Get, domesticQuota, new { usages = new { limit_5h = new { used_ratio = .25 } } }, bearer: "access-claim");
            var claimedReading = await KimiWebAccounts.ReadAsync(client, data, claimed.Id, token);
            check(claimedReading.Reading.Identity == existingCliIdentity && claimedReading.Reading.Windows.Single().UsedPercent == 25,
                "网页来源必须能用新授权独立读取同一账号额度");
            blocked = false;
            try { await Bind(true, "新的备注", "duplicate-cli", "fixture-cli", existingCli: CliLabel); }
            catch (KimiWebAuthException error) when (error.State == "duplicate_account") { blocked = error.Message.Contains("本机工作号"); }
            check(blocked && reservedId is not null && AiAccountProfiles.ReadKey(data, reservedId, out _) is null &&
                KimiWebAccounts.Load(data).Count == 3, "网页来源已关联后再次绑定不得增加记录或凭据");
            await KimiWebAccounts.RemoveAsync(data, claimed.Id, token);
            var named = await Bind(true, "  家用账号  ", "named", "fixture-cli", existingCli: CliLabel);
            check(named.LinkedExistingCli && named.Label == "家用账号", "关联本机账号时手填备注优先于原备注");
            await KimiWebAccounts.RemoveAsync(data, named.Id, token);
            var mismatch = false;
            try { await Bind(true, "错误切换", "mismatch", "fixture-kimi-other-user", first.Id); }
            catch (KimiWebAuthException error) when (error.State == "account_mismatch") { mismatch = true; }
            check(mismatch && AiAccountProfiles.ReadKey(data, first.Id, out _) == "refresh-first",
                "重新授权到其他账号时须保留原凭据");

            handler.Reply(HttpMethod.Get, domesticQuota, new { }, bearer: "access-first", status: HttpStatusCode.Unauthorized);
            handler.Reply(HttpMethod.Post, "https://auth.kimi.com/api/oauth/token", new
            {
                access_token = "access-next", refresh_token = "refresh-rotated", expires_in = 900
            }, form: "refresh_token=refresh-first");
            handler.Reply(HttpMethod.Get, domesticQuota, new
            {
                usages = new {
                    limit_5h = new { used_ratio = "0.125", reset_time = reset.ToString("O") },
                    limit_month_total = new { used_ratio = 0.5, reset_time = reset.AddDays(10) },
                    limit_month_code = new { reset_time = reset.AddDays(11) }
                }
            }, bearer: "access-next");
            handler.Reply(HttpMethod.Get, "https://api.kimi.ai/coding/v1/usages", new
            {
                usages = new { limit_7d = new { used_ratio = .47, reset_time = reset.AddDays(2) } }
            }, bearer: "access-second");
            var a = await KimiWebAccounts.ReadAsync(client, data, first.Id, token);
            var b = await KimiWebAccounts.ReadAsync(client, data, second.Id, token);
            check(a.Reading.State == "ok" && a.Reading.Windows.Count == 3 &&
                a.Reading.Windows.Single(w => w.Name == "limit5h") is { UsedPercent: 12.5 } window && window.ResetsAt == reset &&
                a.Reading.Windows.Single(w => w.Name == "monthTotal") is { UsedPercent: 50 } month && month.ResetsAt == reset.AddDays(10) &&
                a.Reading.Windows.Single(w => w.Name == "monthCode") is { UsedPercent: null } code && code.ResetsAt == reset.AddDays(11) &&
                b.Reading.State == "ok" && b.Reading.Windows.Single() is { Name: "limit7d", UsedPercent: 47 } week &&
                week.ResetsAt == reset.AddDays(2) && handler.Remaining == 0,
                "Kimi 两账号必须分别查询额度，缓存令牌失效后须用该账号的新令牌重试");
            check(AiAccountProfiles.ReadKey(data, first.Id, out _) == "refresh-rotated" &&
                AiAccountProfiles.ReadKey(data, second.Id, out _) == "refresh-second",
                "续期必须更新相应凭据且不改另一账户");
            await CheckWebSubscriptionOrderAsync(data, first.Id, a.Reading.Identity!, client, handler, reset, check);
            var metadata = File.ReadAllText(Path.Combine(data, "kimi-web-accounts.json"), Encoding.UTF8);
            check(!metadata.Contains("refresh-", StringComparison.Ordinal) && !metadata.Contains("access-", StringComparison.Ordinal) &&
                !metadata.Contains("fixture-kimi-user", StringComparison.Ordinal), "账号元数据不得保存明文身份或令牌");

            var cliHome = Path.Combine(data, "fixture-cli");
            var credentialDirectory = Directory.CreateDirectory(Path.Combine(cliHome, "credentials"));
            var credential = Path.Combine(credentialDirectory.FullName, "kimi-code.json");
            File.WriteAllText(credential, "{}", Encoding.UTF8);
            string? cliIdentity = "different-cli-account";
            await using var source = new AdditionalAiUsage(data, cliHome, Path.Combine(data, "missing-zcode"),
                readKimi: (_, _) => Task.FromResult(new ProviderAccountReading("ok", cliIdentity, null, [new("limit5h", 25, reset)])), kimiWebClient: client);
            JsonElement CliRow() => JsonSerializer.SerializeToElement(source.Report(kimiOnly: true))[0].GetProperty("accounts")[0];
            await source.RefreshAccountAsync("kimi-primary", token);
            check(CliRow().GetProperty("cli_configured").GetBoolean() && CliRow().GetProperty("windows").GetArrayLength() == 1 &&
                CliRow().GetProperty("duplicate_of").ValueKind == JsonValueKind.Null, "不同身份的主 CLI 和网页账号各保留自身额度");
            cliIdentity = a.Reading.Identity;
            await source.RefreshAccountAsync("kimi-primary", token);
            check(CliRow().GetProperty("state").GetString() == "duplicate_account" && CliRow().GetProperty("duplicate_of").GetString() == first.Id &&
                CliRow().GetProperty("windows").ValueKind == JsonValueKind.Null, "CLI 与已绑定网页同号时额度归并到网页卡");
            File.SetLastWriteTimeUtc(credential, File.GetLastWriteTimeUtc(credential).AddMinutes(1));
            check(CliRow().GetProperty("state").GetString() == "not_checked" && CliRow().GetProperty("duplicate_of").ValueKind == JsonValueKind.Null,
                "CLI 目录换号后，旧身份不能继续将新账号隐藏为重复");
            cliIdentity = null;
            await source.RefreshAccountAsync("kimi-primary", token);
            check(CliRow().GetProperty("duplicate_of").ValueKind == JsonValueKind.Null, "身份未知时不得判定 CLI 与网页重复");
            var panel = JsonSerializer.SerializeToElement(source.Report())[0].GetProperty("accounts");
            check(panel.EnumerateArray().Any(row => row.GetProperty("id").GetString() == first.Id &&
                row.GetProperty("label").GetString() == first.Label && row.GetProperty("source").GetString() == "kimi_web_oauth") &&
                !panel.GetRawText().Contains(a.Reading.Identity!, StringComparison.Ordinal) &&
                !panel.GetRawText().Contains("refresh-", StringComparison.Ordinal) &&
                !panel.GetRawText().Contains("access-", StringComparison.Ordinal), "面板须显示授权账号但不下发其身份或令牌");
            JsonElement BoundAccount() => JsonSerializer.SerializeToElement(source.Report(kimiOnly: true))[0].GetProperty("accounts")
                .EnumerateArray().Single(row => row.GetProperty("id").GetString() == first.Id);
            handler.Reply(HttpMethod.Get, domesticQuota, new { usages = new { limit_month_total = new { used_ratio = .5, reset_time = reset } } }, bearer: "access-next");
            await source.RefreshAccountAsync(first.Id, token);
            var fetched = BoundAccount().GetProperty("fetched_at").GetDateTimeOffset();
            var savedRevision = KimiWebAccounts.LoadEntries(data).Single(entry => entry.Id == first.Id).Revision;
            check(KimiMonthlyQuotaCache.Read(data, first.Id, Guid.NewGuid()) is null,
                "保存的月额度只允许相同授权版本恢复");
            await using (var restarted = new AdditionalAiUsage(data, kimiWebClient: client))
            {
                var rows = JsonSerializer.SerializeToElement(restarted.Report(kimiOnly: true))[0].GetProperty("accounts");
                var restored = rows.EnumerateArray().Single(row => row.GetProperty("id").GetString() == first.Id);
                var restoredMonth = restored.GetProperty("windows")[0];
                var other = rows.EnumerateArray().Single(row => row.GetProperty("id").GetString() == second.Id);
                check(restoredMonth.GetProperty("retained").GetBoolean() && restoredMonth.GetProperty("remaining_percent").GetDouble() == 50 &&
                    restoredMonth.GetProperty("resets_at").GetDateTimeOffset() == reset &&
                    restoredMonth.GetProperty("fetched_at").GetDateTimeOffset() == fetched &&
                    restored.GetProperty("next_poll_ms").GetInt64() == 0 &&
                    other.GetProperty("windows").ValueKind == JsonValueKind.Null,
                    "重启后只恢复对应账号的原月额度、重置和读取时间，并立即允许自动刷新");
                handler.Reply(HttpMethod.Get, domesticQuota, new { usages = new { limit_7d = new { used_ratio = .25 } } }, bearer: "access-next");
                await restarted.RefreshAccountAsync(first.Id, token, onlyIfDue: true);
                rows = JsonSerializer.SerializeToElement(restarted.Report(kimiOnly: true))[0].GetProperty("accounts");
                var refreshed = rows.EnumerateArray().Single(row => row.GetProperty("id").GetString() == first.Id);
                check(refreshed.GetProperty("windows").EnumerateArray().Any(window => window.GetProperty("name").GetString() == "monthTotal" &&
                    window.GetProperty("fetched_at").GetDateTimeOffset() == fetched && window.GetProperty("retained").GetBoolean()) &&
                    refreshed.GetProperty("windows").EnumerateArray().Any(window => window.GetProperty("name").GetString() == "limit7d" &&
                    window.GetProperty("remaining_percent").GetDouble() == 75),
                    "重启后首次刷新只拿到周额度时，继续保留从磁盘恢复的月度读数");
            }
            handler.Reply(HttpMethod.Get, domesticQuota, new { }, bearer: "access-next", status: HttpStatusCode.ServiceUnavailable);
            await source.RefreshAccountAsync(first.Id, token);
            var old = BoundAccount();
            check(old.GetProperty("state").GetString() == "stale" && old.GetProperty("fetched_at").GetDateTimeOffset() == fetched &&
                old.GetProperty("windows")[0].GetProperty("resets_at").GetDateTimeOffset() == reset, "网页账号暂不可用时应保留原绑定最后成功的周期时间");
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pageResult = new TaskCompletionSource<KimiSubscriptionReading>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var changing = new AdditionalAiUsage(data, kimiWebClient: client, readSubscription: (_, _, ct) =>
            {
                opened.TrySetResult();
                return pageResult.Task.WaitAsync(ct);
            });
            JsonElement ChangingRows() => JsonSerializer.SerializeToElement(changing.Report(kimiOnly: true))[0].GetProperty("accounts");
            using (var cancel = new CancellationTokenSource())
            {
                var cancelled = changing.RefreshAccountAsync(first.Id, cancel.Token);
                await opened.Task;
                cancel.Cancel();
                try { await cancelled; } catch (OperationCanceledException) { }
                check(cancelled.IsCanceled, "取消页面读取不再回退到额度接口");
            }
            opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var obsolete = changing.RefreshAccountAsync(first.Id, token);
            await opened.Task;
            await Bind(true, first.Label, "rebound", "fixture-kimi-user-first", first.Id);
            pageResult.SetResult(new("ok", 50, reset));
            await obsolete;
            check(ChangingRows().EnumerateArray().Single(row => row.GetProperty("id").GetString() == first.Id).GetProperty("state").GetString() == "not_checked",
                "旧绑定的在途订阅页不得覆盖重新授权记录或查询新凭据");
            var allPeriods = new KimiSubscriptionReading("ok", 21, reset, new(32, reset), new(43, reset));
            pageResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
            pageResult.SetResult(allPeriods);
            await changing.RefreshAccountAsync(first.Id, token, onlyIfDue: true);
            check(ChangingRows().EnumerateArray().Single(row => row.GetProperty("id").GetString() == first.Id).GetProperty("windows").GetArrayLength() == 3,
                "新绑定首次可见时不能沿用旧绑定的分钟冷却");
            handler.Reply(HttpMethod.Get, domesticQuota, new { }, bearer: "access-rebound", status: HttpStatusCode.ServiceUnavailable);
            await source.RefreshAccountAsync(first.Id, token);
            check(BoundAccount().GetProperty("windows").GetArrayLength() == 0, "重新绑定后的失败不能沿用旧授权的快照");
            await CheckBoundKimiPollingAsync(data, first.Id, second.Id, client, handler, reset, check);
            opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
            pageResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var removed = changing.RefreshAccountAsync(first.Id, token);
            await opened.Task;
            await KimiWebAccounts.RemoveAsync(data, first.Id, token);
            pageResult.SetResult(allPeriods);
            await removed;
            check(!ChangingRows().EnumerateArray().Any(row => row.GetProperty("id").GetString() == first.Id) &&
                KimiMonthlyQuotaCache.Read(data, first.Id, savedRevision) is null &&
                !File.Exists(Path.Combine(data, "cache", "kimi-monthly-quotas", first.Id + ".json")),
                "删除账号清理持久月额度，原订阅页稍后返回也不能恢复它");
            check(KimiWebAccounts.Load(data).SequenceEqual([second]) && AiAccountProfiles.ReadKey(data, first.Id, out _) is null,
                "移除账号须同步删除其凭据");
        }
        finally
        {
            foreach (var account in KimiWebAccounts.Load(data))
                await KimiWebAccounts.RemoveAsync(data, account.Id, token);
        }
    }

    static async Task CheckBoundKimiPollingAsync(string data, string first, string second, KimiWebClient client,
        KimiWebHttp handler, DateTimeOffset reset, Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<KimiSubscriptionReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        var page = new KimiSubscriptionReading("ok", 20, reset.AddDays(8), new(5, reset), new(25, reset.AddDays(2)));
        var calls = new List<string>();
        var notifications = 0;
        long elapsed = 0;
        await using var source = new AdditionalAiUsage(data, kimiWebClient: client, monotonicMilliseconds: () => elapsed,
            readSubscription: (id, _, cancellation) =>
            {
                calls.Add(id);
                if (id == first && elapsed == 0)
                {
                    opened.TrySetResult();
                    return release.Task.WaitAsync(cancellation);
                }
                return Task.FromResult(id == first ? new KimiSubscriptionReading("timeout") : page);
            });
        Task Poll() => source.RefreshBoundKimiAsync(() => notifications++, token);
        var run = Poll();
        await opened.Task.WaitAsync(token);
        var manual = source.RefreshAccountAsync(first, token);
        var otherProvider = await source.RefreshAccountAsync("deepseek", token);
        check(otherProvider && !manual.IsCompleted, "后台 Kimi 网页读取不阻塞其他平台，同账号的手动读取等待在途结果");
        release.SetResult(page);
        await run;
        check(!await manual && calls.SequenceEqual([first, second]) && notifications == 2,
            "没有页面发起请求也会更新两个绑定，手动重叠不会发出额外请求");
        elapsed = 59_999;
        await Poll();
        check(calls.Count == 2 && notifications == 2, "一分钟内不再请求，不发布重复额度");
        elapsed = 60_000;
        handler.Reply(HttpMethod.Get, "https://api.kimi.com/coding/v1/usages", new { },
            bearer: "access-rebound", status: HttpStatusCode.TooManyRequests);
        await Poll();
        var rows = JsonSerializer.SerializeToElement(source.Report(kimiOnly: true))[0].GetProperty("accounts").EnumerateArray();
        var bound = rows.Where(row => row.GetProperty("source").GetString() == "kimi_web_oauth").ToArray();
        check(calls.SequenceEqual([first, second, first, second]) && notifications == 4 && handler.Remaining == 0 &&
            bound[0].GetProperty("subscription_state").GetString() == "timeout" &&
            bound[0].GetProperty("windows").EnumerateArray().Any(window => window.GetProperty("name").GetString() == "monthTotal" &&
                window.GetProperty("retained").GetBoolean() && window.GetProperty("remaining_percent").GetDouble() == 80) &&
            bound[1].GetProperty("windows").GetArrayLength() == 3,
            "单账号订阅页超时及接口频率限制保留其上次读数，同轮其他账号照常更新");
    }

    static async Task CheckWebSubscriptionOrderAsync(string data, string id, string identity, KimiWebClient client,
        KimiWebHttp handler, DateTimeOffset reset, Action<bool, string> check)
    {
        const string quota = "https://api.kimi.com/coding/v1/usages";
        var calls = 0;
        var page = new KimiSubscriptionReading("ok", 40, reset.AddDays(8), new(0, reset), new(35, reset.AddDays(2)));
        await using var service = new AdditionalAiUsage(data, kimiWebClient: client, readSubscription: (source, subject, token) =>
        {
            if (source != id || subject != identity) throw new InvalidOperationException("订阅页必须限定到实际绑定身份");
            calls++;
            return Task.FromResult(page);
        });
        JsonElement Row() => JsonSerializer.SerializeToElement(service.Report(kimiOnly: true))[0].GetProperty("accounts")
            .EnumerateArray().Single(row => row.GetProperty("id").GetString() == id);
        async Task<Dictionary<string, JsonElement>> Read(bool due = false)
        {
            await service.RefreshAccountAsync(id, CancellationToken.None, due);
            return Row().GetProperty("windows").EnumerateArray().ToDictionary(w => w.GetProperty("name").GetString()!);
        }
        var windows = await Read();
        await Read(true);
        check(calls == 1 && windows.Count == 3 && windows.Values.All(w => w.GetProperty("source").GetString() == "kimi_subscription_page") &&
            windows["limit5h"].GetProperty("remaining_percent").GetDouble() == 100, "完整订阅页只访问一次，随后自动读取不访问任一上游，真实零用量保留");
        var originalMonth = windows["monthTotal"];
        page = new("unavailable");
        handler.Reply(HttpMethod.Get, quota, new { usages = new {
            limit_5h = new { used_ratio = .11, reset_time = reset },
            limit_7d = new { used_ratio = .27, reset_time = reset.AddDays(2) }
        } }, bearer: "access-next");
        windows = await Read();
        var retainedMonth = windows["monthTotal"];
        var shortWindowTime = Row().GetProperty("fetched_at").GetDateTimeOffset();
        check(retainedMonth.GetProperty("retained").GetBoolean() && retainedMonth.GetProperty("status").GetString() == "stale" &&
            retainedMonth.GetProperty("remaining_percent").GetDouble() == 60 &&
            retainedMonth.GetProperty("resets_at").GetDateTimeOffset() == originalMonth.GetProperty("resets_at").GetDateTimeOffset() &&
            retainedMonth.GetProperty("fetched_at").GetDateTimeOffset() == originalMonth.GetProperty("fetched_at").GetDateTimeOffset() &&
            windows["limit5h"].GetProperty("remaining_percent").GetDouble() == 89 &&
            windows["limit7d"].GetProperty("remaining_percent").GetDouble() == 73 &&
            windows["limit5h"].GetProperty("fetched_at").GetDateTimeOffset() == shortWindowTime &&
            windows["limit7d"].GetProperty("fetched_at").GetDateTimeOffset() == shortWindowTime &&
            !windows["limit7d"].GetProperty("retained").GetBoolean(),
            "订阅页失败时保留完整的旧月额度及原更新时间，周和五小时使用本轮接口读数");
        page = new("ok", null, reset.AddDays(9), new(0, reset), new(35, reset.AddDays(2)));
        handler.Reply(HttpMethod.Get, quota, new { usages = new { limit_7d = new { used_ratio = .27 } } }, bearer: "access-next");
        windows = await Read();
        check(windows["monthTotal"].GetProperty("retained").GetBoolean() &&
            windows["monthTotal"].GetProperty("fetched_at").GetDateTimeOffset() == originalMonth.GetProperty("fetched_at").GetDateTimeOffset() &&
            windows["monthTotal"].GetProperty("resets_at").GetDateTimeOffset() == originalMonth.GetProperty("resets_at").GetDateTimeOffset() &&
            windows["monthTotal"].GetProperty("remaining_percent").GetDouble() == 60,
            "后续读取只有新重置时间时保留原月额度和重置时间，不能拼接两个周期");
        var monthMinute = DateTimeOffset.FromUnixTimeSeconds(reset.AddDays(8).ToUnixTimeSeconds() / 60 * 60);
        page = new("ok", null, monthMinute, new(0, null), new(99, reset.AddDays(-1)));
        handler.Reply(HttpMethod.Get, quota, new { usages = new {
            limit_month_total = new { used_ratio = .25, reset_time = monthMinute.AddSeconds(42) },
            limit_5h = new { used_ratio = .9, reset_time = reset },
            limit_7d = new { used_ratio = .75, reset_time = reset.AddDays(2) },
            limit_month_code = new { used_ratio = .5 }
        } }, bearer: "access-next");
        windows = await Read();
        check(windows.Count == 4 && windows["monthTotal"].GetProperty("used_percent").GetDouble() == 25 &&
            !windows["monthTotal"].GetProperty("retained").GetBoolean() &&
            windows["monthTotal"].GetProperty("fetched_at").GetDateTimeOffset() >= originalMonth.GetProperty("fetched_at").GetDateTimeOffset() &&
            windows["monthTotal"].GetProperty("source").GetString() == "kimi_subscription_page_and_api" &&
            windows["limit5h"].GetProperty("used_percent").GetDouble() == 0 && windows["limit5h"].GetProperty("resets_at").GetDateTimeOffset() == reset &&
            windows["limit7d"].GetProperty("used_percent").GetDouble() == 75 && windows["limit7d"].GetProperty("source").ValueKind == JsonValueKind.Null,
            "逐字段补齐重置或比例，保留网页真实零、官方月代码窗口，过期的旧周窗口让位于有效新周期");
        page = new("account_mismatch", 70, reset, new(80, reset), new(90, reset));
        handler.Reply(HttpMethod.Get, quota, new { usages = new { limit_7d = new { used_ratio = .5 } } }, bearer: "access-next");
        windows = await Read();
        check(windows.Count == 1 && windows["limit7d"].GetProperty("used_percent").GetDouble() == 50 &&
            Row().GetProperty("subscription_state").GetString() == "account_mismatch", "配对页面不可用或身份不符时保留正式接口拥有的窗口");
        page = new("ok", null, reset.AddDays(8), new(100, reset.AddDays(-1)), null);
        handler.Reply(HttpMethod.Get, quota, new { }, bearer: "access-next", status: HttpStatusCode.ServiceUnavailable);
        windows = await Read();
        check(windows.Count == 2 && windows["monthTotal"].GetProperty("remaining_percent").ValueKind == JsonValueKind.Null &&
            windows["limit5h"].GetProperty("status").GetString() == "awaiting_refresh" && windows["limit5h"].GetProperty("remaining_percent").ValueKind == JsonValueKind.Null,
            "接口故障时保留页面实际字段，未给比例或已过期的窗口不能显示为新余额");
    }

    // 按协议校验域名、凭据位置和请求顺序，测试不连接外网。
    sealed class KimiWebHttp : HttpMessageHandler
    {
        readonly Queue<(HttpMethod Method, string Url, HttpStatusCode Status, string Body, string? Form, string? Bearer)> replies = new();

        public int Remaining => replies.Count;
        public void Reply(HttpMethod method, string url, object response, string? form = null, string? bearer = null,
            HttpStatusCode status = HttpStatusCode.OK) =>
            replies.Enqueue((method, url, status, JsonSerializer.Serialize(response), form, bearer));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var reply = replies.Dequeue();
            var form = request.Content is { } content ? await content.ReadAsStringAsync(token) : null;
            if (request.Method != reply.Method || request.RequestUri?.AbsoluteUri != reply.Url ||
                request.Headers.Authorization?.Parameter != reply.Bearer ||
                reply.Form is { } expected && (form is null || !form.Split('&').Contains(expected)))
                throw new InvalidOperationException("Kimi 请求域名、令牌或表单字段不符合预期。");
            return new(reply.Status) { Content = new StringContent(reply.Body, Encoding.UTF8, "application/json") };
        }
    }

    static void CheckGlmProfile(string directory, Action<bool, string> check)
    {
        var data = Path.Combine(directory, "glm-profile");
        Directory.CreateDirectory(data);
        var profilePath = Path.Combine(data, "ai-profiles.json");
        File.WriteAllText(profilePath, """{"KimiPrimary":"原 CLI 账号","Glm":"原 GLM 配置","GlmDomestic":false}""", Encoding.UTF8);
        var initial = AiAccountProfiles.Load(data);
        check(initial.KimiPrimary == "原 CLI 账号" && initial.Glm == "原 GLM 配置" && !initial.GlmDomestic &&
            initial.DeepSeek == new AiAccountPreferences().DeepSeek, "旧账户设置读入时沿用原字段，新增别名取默认值");
        AiAccountProfiles.RenameKimiCli(data, "kimi-secondary", " 备用账号 ");
        AiAccountProfiles.RenameKimiCli(data, "kimi-primary", "主账号");
        check(AiAccountProfiles.Load(data) == (initial with { KimiPrimary = "主账号", KimiSecondary = "备用账号" }) &&
            AiAccountProfiles.HasKimiSource(data, "kimi-secondary") && !AiAccountProfiles.HasKimiSource(data, "kimi-web-" + Guid.NewGuid().ToString("N")),
            "按卡片 ID 保存 CLI 备注须保留另一来源和其他提供商配置，已删除网页账号不能定位到备注");
        const string key = "fixture-glm-key";
        try
        {
            AiAccountProfiles.Save(data, initial, key, false);
            var (saved, savedKey) = AiAccountProfiles.ReadGlmProfile(data);
            check(savedKey == key && saved.GlmKeyRevision.HasValue &&
                !File.ReadAllText(profilePath, Encoding.UTF8).Contains(key, StringComparison.Ordinal),
                "新增 GLM 配置时凭据只保存在 Windows 凭据管理器");
            AiAccountProfiles.Save(data, saved with { Glm = "新别名", GlmDomestic = true }, null, false);
            var (changed, retainedKey) = AiAccountProfiles.ReadGlmProfile(data);
            check(changed.KimiPrimary == initial.KimiPrimary && changed.Glm == "新别名" && changed.GlmDomestic &&
                retainedKey == key && changed.GlmKeyRevision == saved.GlmKeyRevision,
                "修改 GLM 别名与地区时保存新信息并保留原凭据和 CLI 设置");

            var blocked = false;
            using (File.Open(profilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { AiAccountProfiles.Save(data, changed with { Glm = "未落盘别名" }, "unsaved-fixture-key", false); }
                catch (IOException) { blocked = true; }
                catch (UnauthorizedAccessException) { blocked = true; }
            }
            check(blocked && AiAccountProfiles.ReadGlmProfile(data) == (changed, key),
                "账户文件无法替换时恢复旧凭据和元数据");
            AiAccountProfiles.Save(data, changed, null, true);
            check(!AiAccountProfiles.HasGlmKey(data), "删除 GLM 配置会移除对应凭据");
        }
        finally { AiAccountProfiles.SetKey(data, "GLM", null); }
    }

    static async Task CheckDeepSeekWalletAsync(string directory, Action<bool, string> check)
    {
        var data = Path.Combine(directory, "deepseek-wallet");
        Directory.CreateDirectory(data);
        const string key = "fixture-deepseek";
        const string body = """
            {"is_available":false,"balance_infos":[
              {"currency":"CNY","total_balance":"12.34","granted_balance":"0.00","topped_up_balance":"12.34"},
              {"currency":"USD","total_balance":-0.01,"topped_up_balance":"invalid"}]}
            """;
        using var http = new WalletHttp(body, key);
        using var client = new HttpClient(http);
        await using var source = new AdditionalAiUsage(data, Path.Combine(data, "kimi"), Path.Combine(data, "zcode.db"),
            readDeepSeek: (credential, token) => DeepSeekAccountClient.ReadAsync(client, credential, token));
        JsonElement Account() => JsonSerializer.SerializeToElement(source.Report()).EnumerateArray()
            .Single(provider => provider.GetProperty("tool").GetString() == "deepseek").GetProperty("accounts")[0];
        var token = CancellationToken.None;
        try
        {
            await source.RefreshAccountAsync("deepseek", token);
            check(Account().GetProperty("state").GetString() == "not_configured" && http.Calls == 0,
                "未配置 DeepSeek Key 时不能发送请求");

            AiAccountProfiles.SaveDeepSeekKey(data, key);
            check(AiAccountProfiles.HasDeepSeekKey(data) && !AiAccountProfiles.HasGlmKey(data) &&
                !File.Exists(Path.Combine(data, "ai-profiles.json")), "DeepSeek Key 必须独立存放在 Windows 凭据中");
            await source.RefreshAccountAsync("deepseek", token);
            var wallet = Account();
            var balances = wallet.GetProperty("balances");
            check(http.Calls == 1 && http.IsExpectedRequest && wallet.GetProperty("state").GetString() == "ok" &&
                wallet.GetProperty("fetched_at").GetDateTimeOffset() <= DateTimeOffset.UtcNow, "按需查询须调用固定的官方余额地址");
            check(!wallet.GetProperty("is_available").GetBoolean() && wallet.GetProperty("windows").GetArrayLength() == 0 &&
                balances.GetArrayLength() == 2 && balances[0].GetProperty("currency").GetString() == "CNY" &&
                balances[0].GetProperty("total_balance").GetDecimal() == 12.34m && balances[0].GetProperty("granted_balance").GetDecimal() == 0 &&
                balances[1].GetProperty("currency").GetString() == "USD" && balances[1].GetProperty("total_balance").GetDecimal() == -.01m &&
                balances[1].GetProperty("topped_up_balance").ValueKind == JsonValueKind.Null &&
                !wallet.GetRawText().Contains(key, StringComparison.Ordinal), "按币种保留余额、零值、未知值和可用状态，不产生套餐窗口或泄露凭据");

            AiAccountProfiles.SaveDeepSeekProfile(data, "测试钱包", null, false);
            check(Account().GetProperty("label").GetString() == "测试钱包" && Account().GetProperty("balances").GetArrayLength() == 2 &&
                http.Calls == 1 && !File.ReadAllText(Path.Combine(data, "ai-profiles.json"), Encoding.UTF8).Contains(key, StringComparison.Ordinal),
                "DeepSeek 编辑别名保留已读余额和凭据，账户元数据不包含密钥");

            http.Status = HttpStatusCode.ServiceUnavailable;
            await source.RefreshAccountAsync("deepseek", token);
            check(Account().GetProperty("state").GetString() == "stale" &&
                Account().GetProperty("fetched_at").GetDateTimeOffset() == wallet.GetProperty("fetched_at").GetDateTimeOffset(),
                "临时查询失败时显示同一密钥下的上次成功快照");
            AiAccountProfiles.SaveDeepSeekProfile(data, "测试钱包", "fixture-deepseek-new", false);
            check(Account().GetProperty("state").GetString() == "not_checked" && Account().GetProperty("balances").GetArrayLength() == 0,
                "更换密钥后隐藏之前的余额");
            http.Status = HttpStatusCode.Unauthorized;
            await source.RefreshAccountAsync("deepseek", token);
            check(Account().GetProperty("state").GetString() == "auth_rejected", "DeepSeek 认证失败需保留独立状态");
            AiAccountProfiles.SaveDeepSeekProfile(data, new AiAccountPreferences().DeepSeek, null, true);
            check(!AiAccountProfiles.HasDeepSeekKey(data) && Account().GetProperty("state").GetString() == "not_configured",
                "移除密钥后回到未配置状态");
        }
        finally { AiAccountProfiles.SaveDeepSeekKey(data, null); }

    }

    // 捕获请求形状，不连接任何外部地址。
    sealed class WalletHttp(string body, string expectedKey) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public int Calls { get; private set; }
        public bool IsExpectedRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            IsExpectedRequest = request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri == "https://api.deepseek.com/user/balance" &&
                request.Headers.Authorization?.Scheme == "Bearer" && request.Headers.Authorization?.Parameter == expectedKey;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(body) });
        }
    }

    static async Task CheckStableFileMetadataAsync(string test, DateTimeOffset now, Action<bool, string> check)
    {
        var home = Path.Combine(test, "stable-metadata");
        Directory.CreateDirectory(home);
        var path = Path.Combine(home, "state_5.sqlite");
        var target = Path.Combine(test, "stable-metadata-target.db");
        using var writer = Open(path);
        Execute(writer, "PRAGMA journal_mode=WAL;PRAGMA wal_autocheckpoint=0;CREATE TABLE threads(id TEXT PRIMARY KEY,tokens_used INTEGER NOT NULL,updated_at INTEGER NOT NULL);CREATE INDEX idx_threads_updated_at ON threads(updated_at DESC,id DESC)");
        Execute(writer, $"INSERT INTO threads VALUES('stable-counter',100,{now.ToUnixTimeSeconds()})");
        Execute(writer, "PRAGMA wal_checkpoint(RESTART);UPDATE threads SET tokens_used=101");
        await using var service = new AiUsageService(target, home);
        using (var initial = JsonDocument.Parse(await service.RefreshAsync()))
            check(initial.RootElement.GetProperty("report").GetProperty("metadata_sessions")[0].GetProperty("total_tokens").GetInt64() == 101, "元数据初次快照必须可用");
        using (var targetWriter = Open(target))
        {
            Execute(targetWriter, "CREATE TABLE fixture_meta_writes(count INTEGER);INSERT INTO fixture_meta_writes VALUES(0);CREATE TRIGGER fixture_meta_write AFTER UPDATE ON session_snapshots BEGIN UPDATE fixture_meta_writes SET count=count+1; END");
            await service.RefreshAsync();
            check(Scalar(targetWriter, "SELECT count FROM fixture_meta_writes") == 0, "没有外部提交时不能重导元数据");
        }
        var database = new FileInfo(path); var wal = new FileInfo(path + "-wal");
        var databaseLength = database.Length; var walLength = wal.Length;
        var databaseTime = database.LastWriteTimeUtc; var walTime = wal.LastWriteTimeUtc;
        using (var checkpoint = writer.CreateCommand())
        {
            checkpoint.CommandText = "PRAGMA wal_checkpoint(RESTART)";
            using var reader = checkpoint.ExecuteReader(); reader.Read();
            check(reader.GetInt64(0) == 0, "观察器不能持有长期读事务阻挡WAL重用");
        }
        using (var transaction = writer.BeginTransaction())
        using (var update = writer.CreateCommand())
        {
            update.Transaction = transaction; update.CommandText = "UPDATE threads SET tokens_used=202";
            update.ExecuteNonQuery(); transaction.Commit();
        }
        File.SetLastWriteTimeUtc(path, databaseTime); File.SetLastWriteTimeUtc(path + "-wal", walTime);
        database.Refresh(); wal.Refresh();
        check(database.Length == databaseLength && wal.Length == walLength && database.LastWriteTimeUtc == databaseTime && wal.LastWriteTimeUtc == walTime,
            "夹具必须保证DB/WAL长度和修改时间全部不变");
        using (var targetWriter = Open(target))
            Execute(targetWriter, "CREATE TRIGGER fixture_meta_abort BEFORE INSERT ON session_snapshots BEGIN SELECT RAISE(ABORT,'fixture metadata failure'); END");
        using (var failed = JsonDocument.Parse(await service.RefreshAsync()))
        {
            check(failed.RootElement.GetProperty("error").ValueKind == JsonValueKind.String, "必须真实触发元数据写入失败");
            check(failed.RootElement.GetProperty("report").GetProperty("metadata_sessions")[0].GetProperty("total_tokens").GetInt64() == 101, "失败应保留上次快照而非发布零值");
        }
        using (var targetWriter = Open(target)) Execute(targetWriter, "DROP TRIGGER fixture_meta_abort");
        using (var refreshed = JsonDocument.Parse(await service.RefreshAsync()))
            check(refreshed.RootElement.GetProperty("report").GetProperty("metadata_sessions")[0].GetProperty("total_tokens").GetInt64() == 202,
                "WAL外部提交即使文件签名相同也必须刷新元数据");
        await service.StopAsync();
        check(Scalar(writer, "SELECT tokens_used FROM threads") == 202, "观察和停止均不得改写源计数");
        writer.Dispose();
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        check(exclusive.CanRead, "Stop必须释放持久观察连接的源文件句柄");
    }

    static async Task CheckAccountAsync(string directory, string home, DateTimeOffset now, Action<bool, string> check)
    {
        using var quotaJson = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            rateLimitsByLimitId = new Dictionary<string, object>
            {
                ["codex"] = new { primary = new { usedPercent = 0, windowDurationMins = 10080, resetsAt = now.AddHours(1).ToUnixTimeSeconds() } },
                ["other"] = new { secondary = new { usedPercent = 80, resetsAt = now.AddHours(-1).ToUnixTimeSeconds() } }
            }
        }));
        using var usageJson = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            summary = new { lifetimeTokens = 123456L },
            dailyUsageBuckets = new[] { new { startDate = now.ToString("yyyy-MM-dd"), tokens = 0L } }
        }));
        var quota = CodexAccountClient.ParseQuota(quotaJson.RootElement, now);
        var usage = CodexAccountClient.ParseUsage(usageJson.RootElement, now);
        var reading = new CodexAccountReading("chatgpt", "pro", "ok", "ok", quota, usage);
        var called = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = new AiUsageService(Path.Combine(directory, "account.db"), home, async (_, token) =>
        {
            switch (++called)
            {
                case 1: return reading;
                case 2: return CodexAccountReading.Unavailable("timeout");
                case 3: return reading with { Usage = null, UsageStatus = "unsupported" };
                case 4: return new("api_key", null, "auth_unsupported", "auth_unsupported");
                default:
                    waiting.SetResult();
                    await Task.Delay(Timeout.Infinite, token);
                    return reading;
            }
        });
        var observed = new List<QuotaSnapshot>();
        service.QuotaCommitted += observed.Add;
        var sample = Path.Combine(Directory.CreateDirectory(Path.Combine(home, "sessions")).FullName, "quota.jsonl");
        string QuotaLine(double used, int seconds) => JsonSerializer.Serialize(new
        {
            type = "event_msg", timestamp = now.AddSeconds(seconds),
            payload = new { type = "token_count", rate_limits = new { limit_id = "fixture",
                secondary = new { used_percent = used, window_minutes = 10080, resets_at = now.AddDays(3).ToUnixTimeSeconds() } } }
        }) + "\n";
        File.WriteAllText(sample, QuotaLine(26, -5) + QuotaLine(48, -1), new UTF8Encoding(false));
        using (var scan = JsonDocument.Parse(await service.RefreshAsync()))
        {
            check(observed is [{ LimitId: "fixture", Secondary.UsedPercent: 48 }] &&
                scan.RootElement.GetProperty("report").GetProperty("quota").EnumerateArray()
                    .Any(row => row.GetProperty("limit_id").GetString() == "fixture" &&
                        row.GetProperty("secondary").GetProperty("used_percent").GetDouble() == 48),
                "挂件只接收同批最后提交的额度并与账本一致");
            check(called == 0 && scan.RootElement.GetProperty("account_quota").GetProperty("state").GetString() == "not_checked",
                "本地扫描不能启动账户查询");
            check(scan.RootElement.GetProperty("account_usage").GetProperty("lifetime_tokens").ValueKind == JsonValueKind.Null,
                "从未读取账户时 Token 用量必须未知");
        }
        File.AppendAllText(sample, QuotaLine(3, -10), new UTF8Encoding(false));
        await service.ScanAsync(CancellationToken.None);
        check(observed.Count == 1 && called == 0, "旧快照未入账时不覆盖挂件，额度订阅不得触发账户请求");
        using (var first = JsonDocument.Parse(await service.RefreshAccountAsync()))
        {
            var result = first.RootElement.GetProperty("account_quota");
            var windows = result.GetProperty("windows");
            var primary = windows[0].GetProperty("primary");
            var expired = windows[1].GetProperty("secondary");
            check(result.GetProperty("state").GetString() == "fresh" && windows.GetArrayLength() == 2, "套餐桶必须独立保留");
            check(primary.GetProperty("remaining_percent").GetDouble() == 100 &&
                primary.GetProperty("remaining_seconds").GetInt64() > 0, "实际零使用量应转换为全额剩余与重置倒计时");
            check(expired.GetProperty("status").GetString() == "awaiting_refresh" &&
                expired.GetProperty("remaining_percent").ValueKind == JsonValueKind.Null, "已重置窗口不得推断当前剩余");
            var tokens = first.RootElement.GetProperty("account_usage");
            check(tokens.GetProperty("lifetime_tokens").GetInt64() == 123456 &&
                tokens.GetProperty("daily_usage_buckets")[0].GetProperty("tokens").GetInt64() == 0, "账户总量与实际日用量零值均应保留");
        }
        await service.RefreshAccountAsync();
        using (var stale = JsonDocument.Parse(await service.ReportAsync()))
        {
            var result = stale.RootElement.GetProperty("account_quota");
            var primary = result.GetProperty("windows")[0].GetProperty("primary");
            check(result.GetProperty("state").GetString() == "stale" && result.GetProperty("attempt_status").GetString() == "timeout" &&
                primary.GetProperty("remaining_percent").ValueKind == JsonValueKind.Null, "刷新失败只保留可识别的历史快照");
        }
        using (var partial = JsonDocument.Parse(await service.RefreshAccountAsync()))
        {
            var result = partial.RootElement.GetProperty("account_usage");
            check(result.GetProperty("state").GetString() == "unsupported" &&
                result.GetProperty("lifetime_tokens").ValueKind == JsonValueKind.Null, "认证成功后的部分结果不能混入旧账户用量");
        }
        using (var unsupported = JsonDocument.Parse(await service.RefreshAccountAsync()))
        {
            var result = unsupported.RootElement.GetProperty("account_quota");
            check(result.GetProperty("auth_mode").GetString() == "api_key" &&
                result.GetProperty("windows").GetArrayLength() == 0 &&
                unsupported.RootElement.GetProperty("account_usage").GetProperty("lifetime_tokens").ValueKind == JsonValueKind.Null,
                "切换到 API key 必须清除先前订阅快照");
        }
        var pending = service.RefreshAccountAsync();
        await waiting.Task;
        using (var coalesced = JsonDocument.Parse(await service.RefreshAccountAsync()))
            check(called == 5 && coalesced.RootElement.GetProperty("account_quota").GetProperty("refreshing").GetBoolean(),
                "账户查询重复触发时只能有一个在途请求");
        await service.StopAsync();
        check(pending.IsCanceled, "退出必须取消并收束在途账户查询");
    }

    static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery();
    }

    static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand(); command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar());
    }
}
