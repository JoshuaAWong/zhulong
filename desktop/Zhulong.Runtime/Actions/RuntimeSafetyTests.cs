using System.Buffers.Binary;
using System.ComponentModel;
using Zhulong.Core;
using Zhulong.Runtime.Application;
using Zhulong.Runtime.Collectors;
using Zhulong.Runtime.Rules;
using Zhulong.Runtime.Storage;

namespace Zhulong.Runtime.Actions;

// 全部动作使用替身；不会终结、整理、限流或重启任何真实目标。
public static partial class RuntimeSafetyTests
{
    public static async Task<int> RunAsync()
    {
        var assertions = 0;
        void Check(bool value, string message) { assertions++; if (!value) throw new InvalidOperationException(message); }
        var now = DateTimeOffset.UtcNow;
        await CheckCcSwitchAsync(Check);
        CheckStallWindow(Check, now);
        CheckStallReclaim(Check);
        CheckStallEvidence(Check);
        var policy = new ProcessPolicy("fixture.exe", 15, 60, 2, "fixture-folder");
        RuntimeSettings Settings() => new() { WatchProcesses = [policy], TrimProcesses = [new("fixture.exe",PathContains:"fixture-folder")], AutoKill = [], ThrottleRules = [new("fixture.exe")], RestartServices = ["FixtureService"] };
        FakeProcesses Fake() => new(new ProcessIdentity(7654321, "fixture.exe", now.AddMinutes(-10).UtcTicks, 16, 3, "C:/fixture-folder/fixture.exe"));
        AlertDecision Decision(FakeProcesses p) => new("fixture", "测试", "测试", "warning", p.Value.Name, p.Value.Pid, p.Value.CreatedTicks);
        async Task<ActionResult> Kill(FakeProcesses p, RuntimeSettings? settings = null, Func<ActionResult, Task>? audit = null)
        {
            await using var coordinator = new ActionCoordinator(settings ?? Settings(), p, new FakeServices(), audit: audit, utcNow: () => now);
            return await coordinator.ExecuteAsync("kill_process", Decision(p), CancellationToken.None);
        }
        var fresh = Fake(); var result = await Kill(fresh);
        Check(result.Status == "killed" && fresh.Kills == 1, "合法白名单链应执行一次替身kill：" + result.Status + " " + result.Detail);
        var below = Fake(); below.Value = below.Value with { CommitGb = 14 };
        Check((await Kill(below)).Status == "skipped:commit_below_threshold" && below.Kills == 0, "重读水位回落必须拒绝");
        var young = Fake(); young.Value = young.Value with { CreatedTicks = now.AddSeconds(-30).UtcTicks };
        Check((await Kill(young)).Status == "skipped:too_young", "不足龄必须拒绝");
        var wrongPath = Fake(); wrongPath.Value = wrongPath.Value with { ExecutablePath = "C:/other/fixture.exe" };
        Check((await Kill(wrongPath)).Status == "skipped:path_mismatch", "路径不匹配必须拒绝");
        var noPath = Fake(); noPath.Value = noPath.Value with { ExecutablePath = null };
        Check((await Kill(noPath)).Status == "skipped:path_mismatch", "配置路径时读取不到路径必须fail-closed");
        var reused = Fake(); reused.ReuseOnRead = true;
        Check((await Kill(reused)).Status == "skipped:pid_reused" && reused.Kills == 0, "创建时间变化必须拒绝");
        var self = Fake(); self.SelfPid = self.Value.Pid;
        Check((await Kill(self)).Status == "blocked:self" && self.Kills == 0, "永不处理自身");
        var security = Fake(); security.Value = security.Value with { Name = "MsMpEng.exe" };
        var securitySettings = Settings(); securitySettings.WatchProcesses = [new("MsMpEng.exe", 0)];
        Check((await Kill(security, securitySettings)).Status == "blocked:protected_process" && security.FindCalls == 0, "安全软件先于枚举硬阻断");
        var notAllowed = Fake(); var empty = Settings(); empty.WatchProcesses = [];
        Check((await Kill(notAllowed, empty)).Status == "skipped:not_whitelisted", "非白名单拒绝");
        var alertFixture = Fake();
        var alertOnly = Settings();
        alertOnly.WatchProcesses = [policy with { AlertOnly = true }];
        Check((await Kill(alertFixture, alertOnly)).Status == "skipped:alert_only" && alertFixture.Kills == 0,
            "仅告警的水位名单禁止升级为终止动作");
        var automated = Fake();
        await using (var coordinator = new ActionCoordinator(Settings(), automated, new FakeServices(), utcNow: () => now))
            Check((await coordinator.ExecuteAsync("kill_process", Decision(automated), CancellationToken.None, automatic: true)).Status == "skipped:automatic_disabled" && automated.FindCalls == 0, "自动动作默认关闭");
        var capped = Fake(); double mono = 100;
        await using (var coordinator = new ActionCoordinator(Settings(), capped, new FakeServices(), monotonic: () => mono, utcNow: () => now))
        {
            await coordinator.ExecuteAsync("kill_process", Decision(capped), CancellationToken.None);
            await coordinator.ExecuteAsync("kill_process", Decision(capped), CancellationToken.None);
            Check((await coordinator.ExecuteAsync("kill_process", Decision(capped), CancellationToken.None)).Status == "degraded:frequency_cap" && capped.Kills == 2, "每目标十分钟封顶");
            mono += 601;
            Check((await coordinator.ExecuteAsync("kill_process", Decision(capped), CancellationToken.None)).Status == "killed", "单调窗口到期后恢复额度");
        }
        var audited = Fake();
        Check((await Kill(audited, audit: _ => throw new IOException("模拟事件库失败"))).Status == "degraded:audit_failed" && audited.Kills == 1, "动作后审计失败必须降级且不重复动作");
        var trimmed = Fake();
        await using (var coordinator = new ActionCoordinator(Settings(), trimmed, new FakeServices(), utcNow: () => now))
        {
            var outcome = await coordinator.ExecuteAsync("mem_trim", Decision(trimmed), CancellationToken.None);
            Check(outcome.Status == "trimmed" && outcome.PrivateWorkingSetReductionBytes == 1048576 && trimmed.Trims == 1,
                "工作集整理返回实测的专用工作集差值");
            Check((await coordinator.ExecuteAsync("mem_trim", Decision(trimmed), CancellationToken.None)).Status == "degraded:frequency_cap" &&
                trimmed.Trims == 1, "重复点击不能绕过工作集整理限频");
        }
        var manualOnly = Settings();
        manualOnly.AutomaticActions = true;
        manualOnly.TrimProcesses = [new("fixture.exe", PathContains: "fixture-folder", ManualMinWorkingSetMiB: 32)];
        var smallTarget = Fake();
        smallTarget.Value = smallTarget.Value with { WorkingSetGb = .10 };
        var manualTrim = Decision(smallTarget) with { Rule = "manual_trim" };
        await using (var coordinator = new ActionCoordinator(manualOnly, smallTarget, new FakeServices(), utcNow: () => now))
        {
            Check((await coordinator.ExecuteAsync("mem_trim", Decision(smallTarget), CancellationToken.None)).Status == "skipped:ws_below_threshold" &&
                (await coordinator.ExecuteAsync("mem_trim", manualTrim, CancellationToken.None, automatic: true)).Status == "skipped:ws_below_threshold",
                "确认规则建议和自动执行不得使用较低的手动工作集门槛");
            smallTarget.ReuseOnRead = true;
            Check((await coordinator.ExecuteAsync("mem_trim", manualTrim, CancellationToken.None)).Status == "skipped:pid_reused" && smallTarget.Trims == 0,
                "较低手动门槛不得跳过创建时间复核");
            smallTarget.ReuseOnRead = false;
            Check((await coordinator.ExecuteAsync("mem_trim", manualTrim, CancellationToken.None)).Status == "trimmed" && smallTarget.Trims == 1,
                "手动白名单可使用已配置的32MiB门槛");
            Check((await coordinator.ExecuteAsync("mem_trim", manualTrim, CancellationToken.None)).Status == "degraded:frequency_cap" && smallTarget.Trims == 1,
                "较低手动门槛继续使用同一频控");
        }
        SettingsStore.Validate(manualOnly);
        foreach (var invalidTrim in new[] { new TrimPolicy("fixture.exe", PathContains: " ", ManualMinWorkingSetMiB: 32),
                     new TrimPolicy("fixture.exe", PathContains: "fixture-folder", ManualMinWorkingSetMiB: 31),
                     new TrimPolicy("fixture.exe", PathContains: "fixture-folder", ManualMinWorkingSetMiB: 2049) })
        {
            manualOnly.TrimProcesses = [invalidTrim];
            var rejected = false;
            try { SettingsStore.Validate(manualOnly); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, "较低的手动门槛必须受路径与32–2048MiB取值范围约束");
        }
        ManualTrimCandidateTests.Check(Check);
        await CheckBackgroundTrimAsync(Check, now).ConfigureAwait(false);

        var throttled = Fake(); var throttleSettings = Settings(); throttleSettings.ThrottleEnabled = true;
        var original = throttled.Limits;
        await using (var coordinator = new ActionCoordinator(throttleSettings, throttled, new FakeServices(), utcNow: () => now))
        {
            var applied = await coordinator.ApplyThrottleAsync();
            Check(applied.Any(value => value.Status == "throttled") && throttled.Limits.Priority == 0x4000, "限流应保存并变更原属性");
            await coordinator.RestoreThrottleAsync();
            Check(throttled.Limits == original, "恢复原优先级和原亲和性，而非猜normal/all");
            await coordinator.ApplyThrottleAsync();
            throttled.Value = throttled.Value with { CreatedTicks = throttled.Value.CreatedTicks + 1 };
            var sets = throttled.Sets;
            Check((await coordinator.RestoreThrottleAsync()).Any(value => value.Status == "skipped:pid_reused") && throttled.Sets == sets, "恢复时PID复用不得变更新进程");
        }

        foreach(var mode in new[]{"tail","explicit"})
        {
            var target=Fake();var config=Settings();config.ThrottleEnabled=true;
            config.ThrottleRules=[new("fixture.exe",1,Mode:mode,CpuIndices:[0,2])];
            await using var coordinator=new ActionCoordinator(config,target,new FakeServices(),utcNow:()=>now);
            await coordinator.ApplyThrottleAsync();
            Check(target.Limits.Affinity==(mode=="tail"?0b1000UL:0b0101UL),"尾核与显式核号必须按配置施加："+mode);
            await coordinator.RestoreThrottleAsync();Check(target.Limits.Affinity==0b0011UL,"新限流口径仍恢复原值："+mode);
        }
        var services = new FakeServices(); var serviceSettings = Settings();
        var serviceDecision = new AlertDecision("fixture", "测试", "测试", "warning", Target: "FixtureService");
        mono = 0;
        await using (var coordinator = new ActionCoordinator(serviceSettings, Fake(), services, monotonic: () => mono,
            utcNow: () => now, delay: (duration, _) => { mono += duration.TotalSeconds; return Task.CompletedTask; }))
        {
            Check((await coordinator.ExecuteAsync("restart_service", serviceDecision, CancellationToken.None)).Status == "restarted" &&
                services.Opens == 1 && services.Stops == 1 && services.Starts == 1 && services.Closes == 1, "服务停止、启动复用同一会话并关闭");
            Check((await coordinator.ExecuteAsync("restart_service", serviceDecision, CancellationToken.None)).Status == "degraded:frequency_cap", "服务发起即限额");
        }
        foreach (var (code, status) in new[] { (5, "degraded:access_denied"), (1060, "skipped:service_not_found") })
        {
            services = new FakeServices { OpenError = code };
            await using var coordinator = new ActionCoordinator(serviceSettings, Fake(), services, utcNow: () => now);
            Check((await coordinator.ExecuteAsync("restart_service", serviceDecision, CancellationToken.None)).Status == status &&
                services.Opens == 1 && services.Stops == 0 && services.Starts == 0, "无法取得完整重启权限或服务不存在时不得启停");
        }
        services = new FakeServices { NeverStops = true }; mono = 0;
        await using (var coordinator = new ActionCoordinator(serviceSettings, Fake(), services, monotonic: () => mono,
            utcNow: () => now, delay: (duration, _) => { mono += duration.TotalSeconds; return Task.CompletedTask; }))
            Check((await coordinator.ExecuteAsync("restart_service", serviceDecision, CancellationToken.None)).Status == "degraded:stop_timeout" && services.Starts == 0, "停止超时不杀宿主或强启");
        using var cancellation = new CancellationTokenSource();
        services = new FakeServices { NeverStops = true, AfterStop = cancellation.Cancel }; mono = 0;
        await using (var coordinator = new ActionCoordinator(serviceSettings, Fake(), services, monotonic: () => mono,
            utcNow: () => now, delay: (duration, _) => { mono += duration.TotalSeconds; services.Current = ServiceState.Stopped; return Task.CompletedTask; }))
            Check((await coordinator.ExecuteAsync("restart_service", serviceDecision, cancellation.Token)).Status == "cancelled:restored_running" &&
                services.Current == ServiceState.Running && services.Opens == 1 && services.Closes == 1 && services.Starts == 1, "正在停止时取消必须等待并复用会话恢复");
        using var startCancellation = new CancellationTokenSource();
        services = new FakeServices(); mono = 0;
        services.AfterStart = () => { services.Current = ServiceState.StartPending; startCancellation.Cancel(); };
        await using (var coordinator = new ActionCoordinator(serviceSettings, Fake(), services, monotonic: () => mono,
            utcNow: () => now, delay: (duration, _) => { mono += duration.TotalSeconds; services.Current = ServiceState.Running; return Task.CompletedTask; }))
            Check((await coordinator.ExecuteAsync("restart_service", serviceDecision, startCancellation.Token)).Status == "cancelled:running" &&
                services.Current == ServiceState.Running && services.Opens == 1 && services.Closes == 1 && services.Starts == 1, "正在启动时取消须确认自然恢复，避免重复启动");

        var stateDirectory = Path.Combine(Path.GetTempPath(), "zhulong-safety-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDirectory);
        var trimDirectory = Path.Combine(stateDirectory, "manual-trim");
        var absent = "zhulong-fixture-" + Guid.NewGuid().ToString("N");
        var manualTrimSettings = new RuntimeSettings
        {
            AutomaticActions = false, MemoryTrimEnabled = false, TrimPressurePercent = 100,
            TrimProcesses = [new(absent + ".exe"), new(absent)], RestartServices = ["FixtureService"]
        };
        new SettingsStore(trimDirectory).Save(manualTrimSettings);
        using (var runtime = new RuntimeHost(trimDirectory))
        {
            var trimResults = await runtime.TrimWorkingSetsAsync();
            Check(trimResults is [{ Status: "skipped:process_gone", Action: "mem_trim" }],
                "指定名单入口不受自动整理开关和压力阈值限制，同名目标仅检查一次且仅提交工作集整理");
            var cold = await runtime.AccelerateMemoryAsync();
            Check(!cold.HasRecentSamples && cold.CandidateCount == 0 && cold.Results.Count == 0 &&
                cold.AvailableDeltaBytes is null && cold.CommitDeltaBytes is null,
                "手动加速冷启动时应等待连续活动样本，且不绕回名看名单或报告整机变化");
        }
        manualTrimSettings.TrimProcesses = [];
        new SettingsStore(trimDirectory).Save(manualTrimSettings);
        using (var runtime = new RuntimeHost(trimDirectory))
            Check((await runtime.TrimWorkingSetsAsync()).Count == 0, "没有工作集白名单时不得提交服务或其他处置");
        var invalid = Path.Combine(stateDirectory, "invalid.json");
        File.WriteAllText(invalid, "{", System.Text.Encoding.UTF8);
        var corruptTarget = Fake();
        await using (var coordinator = new ActionCoordinator(Settings(), corruptTarget, new FakeServices(), invalid, utcNow: () => now))
            Check((await coordinator.ExecuteAsync("kill_process", Decision(corruptTarget), CancellationToken.None)).Status == "degraded:accounting_unavailable" && corruptTarget.Kills == 0,
                "损坏历史不得重置额度后继续动作");
        Check(File.ReadAllText(invalid, System.Text.Encoding.UTF8) == "{", "损坏历史保留原件");
        var failingPath = Path.Combine(stateDirectory, "directory-not-file");
        Directory.CreateDirectory(failingPath);
        var accounting = Fake(); var oneAction = Settings(); oneAction.WatchProcesses = [policy with { MaxActionsPerTenMinutes = 1 }];
        await using (var coordinator = new ActionCoordinator(oneAction, accounting, new FakeServices(), failingPath, utcNow: () => now))
        {
            Check((await coordinator.ExecuteAsync("kill_process", Decision(accounting), CancellationToken.None)).Status == "degraded:accounting_failed" && accounting.Kills == 1,
                "动作后持久化失败明确降级");
            Check((await coordinator.ExecuteAsync("kill_process", Decision(accounting), CancellationToken.None)).Status == "degraded:frequency_cap" && accounting.Kills == 1,
                "记账失败仍由内存封顶，不能重复处置");
        }
        var cannotPersist = Fake();
        await using (var coordinator = new ActionCoordinator(throttleSettings, cannotPersist, new FakeServices(), failingPath, utcNow: () => now))
        {
            await coordinator.ApplyThrottleAsync(); await coordinator.ApplyThrottleAsync();
            Check(cannotPersist.Sets == 0, "不能持久化恢复信息时两次尝试都不改变属性");
        }
        var persistent = Fake(); var statePath = Path.Combine(stateDirectory, "persisted.json");
        await using (var firstCoordinator = new ActionCoordinator(throttleSettings, persistent, new FakeServices(), statePath, utcNow: () => now))
        {
            var initial = persistent.Limits;
            await firstCoordinator.ApplyThrottleAsync();
            await using (var recovered = new ActionCoordinator(throttleSettings, persistent, new FakeServices(), statePath, utcNow: () => now))
            {
                Check((await recovered.RestoreThrottleAsync()).Any(value => value.Status == "restored") && persistent.Limits == initial,
                    "重新读取持久化记录后恢复原属性");
            }
        }
        services = new FakeServices { NeverStarts = true }; mono = 0;
        await using (var coordinator = new ActionCoordinator(serviceSettings, Fake(), services, monotonic: () => mono,
            utcNow: () => now, delay: (duration, _) => { mono += duration.TotalSeconds; return Task.CompletedTask; }))
            Check((await coordinator.ExecuteAsync("restart_service", serviceDecision, CancellationToken.None)).Status == "degraded:start_failed" && services.Starts == 3,
                "服务启动失败经过限定三次尝试后降级");

        var auditEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAudit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var auditTarget = Fake();
        await using (var coordinator = new ActionCoordinator(Settings(), auditTarget, new FakeServices(),
            audit: async value => { if (value.Action == "kill_process") { auditEntered.TrySetResult(); await releaseAudit.Task.ConfigureAwait(false); } }, utcNow: () => now))
        {
            var execution = coordinator.ExecuteAsync("kill_process", Decision(auditTarget), CancellationToken.None);
            await auditEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stop = coordinator.StopAsync();
            await Task.Delay(50);
            try { Check(!stop.IsCompleted && auditTarget.Kills == 1, "实际动作完成但审计未结束时Stop不能提前释放"); }
            finally { releaseAudit.TrySetResult(); }
            Check((await execution).Status == "killed", "解除审计阻塞后返回真实结果");
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            var auditsBefore = auditTarget.Kills;
            Check((await coordinator.ExecuteAsync("kill_process", Decision(auditTarget), CancellationToken.None)).Status == "cancelled" && auditTarget.Kills == auditsBefore,
                "停止后未入gate请求不再执行或审计");
        }
        auditEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseAudit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlightThrottle = Fake();
        var originalLimits = inFlightThrottle.Limits;
        var throttleCoordinator = new ActionCoordinator(throttleSettings, inFlightThrottle, new FakeServices(),
            audit: async value => { if (value.Action == "throttle") { auditEntered.TrySetResult(); await releaseAudit.Task.ConfigureAwait(false); } }, utcNow: () => now);
        var applying = throttleCoordinator.ApplyThrottleAsync();
        await auditEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposing = throttleCoordinator.DisposeAsync().AsTask();
        await Task.Delay(50);
        try { Check(!disposing.IsCompleted, "限流审计未结束时Dispose不能越过在途屏障"); }
        finally { releaseAudit.TrySetResult(); }
        await applying;
        await disposing.WaitAsync(TimeSpan.FromSeconds(5));
        Check(inFlightThrottle.Limits == originalLimits, "在途审计结束后退出恢复原属性");

        SystemSnapshot Snapshot(double? commit, double? totalCpu = 20, double? core = 98, double processCommit = 10) =>
            new(now, commit, 20, 30, 60, 20, 32, totalCpu, [new(456, "growing.exe", 3, 1, processCommit, CreatedTicks: now.AddHours(-1).UtcTicks)],
                Metrics: new() { ["cpu_max_core"] = new("cpu_max_core", core, "%") });
        var engine = new RuleEngine(new RuntimeSettings { WatchProcesses = [] });
        Check(engine.Evaluate(Snapshot(86), 0).Count == 0 && engine.Evaluate(Snapshot(86), 89).Count == 0, "持续窗口未到90秒不触发");
        var at90 = engine.Evaluate(Snapshot(86) with
        {
            CommitGrowth = new("ready", 10, [new(456, "growing.exe", now.UtcTicks, 10, 1.25, 10, 8)])
        }, 90);
        Check(at90.Any(value => value.Rule == "commit_high") && at90.Any(value => value.Rule == "single_core_hot"), "提交和单核规则真实取到指标");
        var commitAlert = at90.Single(value => value.Rule == "commit_high");
        Check(commitAlert.Text.Contains("growing.exe") && commitAlert.Text.Contains("10 分钟") &&
            commitAlert.Text.Contains("距上限") && commitAlert.SuggestedAction is null,
            "提交告警展示采样证据和余量，不生成处置动作");
        Check(!engine.Evaluate(Snapshot(82), 120).Any(value => value.Rule == "commit_high"), "迟滞冷却中不重复");
        Check(engine.Evaluate(Snapshot(82), 690).Any(value => value.Rule == "commit_high"), "已触发后80到85保持高位迟滞");
        engine.Evaluate(Snapshot(80), 700);
        Check(!engine.Evaluate(Snapshot(86), 1300).Any(value => value.Rule == "commit_high") &&
            engine.Evaluate(Snapshot(86), 1390).Any(value => value.Rule == "commit_high"), "回落80后重新计满持续窗口");
        var growth = new RuleEngine(new RuntimeSettings { WatchProcesses = [] });
        growth.Evaluate(Snapshot(40, core: 10, processCommit: 5), 0);
        Check(growth.Evaluate(Snapshot(40, core: 10, processCommit: 10), 30).Any(value => value.Rule == "anomaly_leak"), "按创建身份识别增长，不能只按大小");
        var configured=new RuleEngine(new RuntimeSettings{WatchProcesses=[],Alerts=new(70,60,30,60,90,80,30)});
        Check(configured.Evaluate(Snapshot(75), 0).Count == 0, "配置水位仍遵循持续时长");
        var configuredAlert = configured.Evaluate(Snapshot(75), 30).Single(x => x.Rule == "commit_high");
        Check(configuredAlert.Text.Contains("70%") && configuredAlert.Text.Contains("60%") &&
            configuredAlert.Text.Contains("进程榜") && !configuredAlert.Text.Contains("growing.exe"),
            "自定义阈值真实生效，无增长数据时提供排查入口");
        var warningRules = new RuleEngine(new RuntimeSettings { WatchProcesses = [new("growing.exe", 8, AlertOnly: true)] });
        Check(warningRules.Evaluate(Snapshot(40, core: 10), 0).Single().SuggestedAction is null,
            "仅告警的进程水位事件不生成终止建议");
        CheckMemoryAlertRecovery(Check, Snapshot, now.UtcTicks);
        CheckCpuLoadAlert(Check, Snapshot(40, core: 10));
        CheckMuMuIdentity(Check, now);
        CheckLimitCoverage(Check);
        CheckDiskTemperatureFallback(Check, now);
        CheckGpuTemperatureModel(Check);
        CheckCommitGrowth(Check, now.UtcTicks);
        CheckCpuTemperature(Check, now);
        return assertions;
    }

    static void CheckCpuLoadAlert(Action<bool, string> check, SystemSnapshot sample)
    {
        var engine = new RuleEngine(new RuntimeSettings { WatchProcesses = [] });
        var rows = new List<ProcessRow> { new(11, "slow.exe", 1, 4), new(12, "test.exe", 1, 32),
            new(13, "render.exe", 1, 15), new(14, "missing.exe", 1, null), new(15, "small.exe", 1, 1) };
        IReadOnlyList<AlertDecision> At(double seconds, double? cpu) => engine.Evaluate(sample with { CpuPercent = cpu, ProcessMetrics = rows }, seconds);
        check(At(0,70).Count == 0 && At(30,80).Count == 0 && At(60,null).Count == 0 &&
            At(90,80).Count == 0 && At(3600,90).Count == 0, "短峰、缺测和睡眠间隔不累计为高负载");
        check(At(3630,70).Count == 0 && At(3660,80).Count == 0 && At(3690,82).Count == 0, "整机连续采样未满90秒不提醒");
        var notice = At(3720,85).Single();
        check(notice.Rule == "cpu_high" && notice.SuggestedAction is null && notice.Text.Contains($"{85:F1}%") &&
            notice.Text.IndexOf("test.exe", StringComparison.Ordinal) >= 0 && notice.Text.IndexOf("render.exe", StringComparison.Ordinal) > notice.Text.IndexOf("test.exe", StringComparison.Ordinal) &&
            notice.Text.Contains("slow.exe") && !notice.Text.Contains("small.exe") && !notice.Text.Contains("missing.exe"),
            "整机高载只提醒，正文保留当前整机与前三可读进程证据");
        var key = engine.CurrentMemoryAlerts.Single().Key;
        var repeats = 0;
        for (var at = 3750; at <= 4440; at += 30) repeats += At(at,95).Count;
        check(repeats == 0, "持续高载超过冷却期也不重复提醒");
        At(4470,65);
        check(engine.CurrentMemoryAlerts.Single().Key == key, "处于迟滞区仍使用同一活动通知");
        At(4500,60); At(4530,null); At(4560,59);
        check(engine.RecoveredMemoryAlerts.Count == 0, "缺测打断CPU恢复计数");
        At(4800,59); At(4830,60);
        check(engine.RecoveredMemoryAlerts.Count == 0, "休眠前后采样不得拼作两次低负载");
        At(4860,60);
        var recovery = engine.RecoveredMemoryAlerts.Single();
        check(recovery.Key == key && recovery.Recovered && recovery.Event.Text.Contains("95") && engine.CurrentMemoryAlerts.Count == 0,
            "连续两次回落后撤回同一条CPU通知并记录峰值");
        check(At(4890,75).Count == 0 && At(4920,75).Count == 0 && At(4950,75).Count == 0 && At(4980,75).Single().Rule == "cpu_high",
            "恢复后再次满足持续窗口才发出下一轮提醒");
    }

    static void CheckMemoryAlertRecovery(Action<bool, string> check,
        Func<double?, double?, double?, double, SystemSnapshot> snapshot, long ticks)
    {
        var settings = new RuntimeSettings { WatchProcesses = [], Alerts = new(85, 80, 0) };
        var engine = new RuleEngine(settings);
        SystemSnapshot Sample(double? commit, double processCommit = 10) => snapshot(commit, 20, 10, processCommit);

        engine.Evaluate(Sample(90), 0);
        var notice = engine.CurrentMemoryAlerts.Single();
        engine.Evaluate(Sample(94), 30);
        check(engine.CurrentMemoryAlerts.Single().Key == notice.Key, "一轮提交异常共用同一个通知编号");
        engine.Evaluate(Sample(80), 60);
        engine.Evaluate(Sample(null), 90);
        engine.Evaluate(Sample(80), 120);
        check(engine.RecoveredMemoryAlerts.Count == 0, "采集失败打断两次有效恢复确认");
        engine.Evaluate(Sample(79), 150);
        var recovery = engine.RecoveredMemoryAlerts.Single();
        check(recovery.Key == notice.Key && recovery.Recovered && recovery.Event.Text.Contains("94"),
            "提交水位恢复后撤回原通知并记录峰值");
        check(engine.Evaluate(Sample(90), 180).Any(alert => alert.Rule == "commit_high"),
            "恢复后新的异常不受上一轮告警冷却阻塞");

        var process = new RuleEngine(settings);
        process.Evaluate(Sample(40, 25), 0);
        var growing = process.CurrentMemoryAlerts.Single();
        check(process.MemoryAlertProcessIds.Contains(456), "活动异常进程必须进入后续采样");
        var missing = Sample(40) with { Processes = [] };
        process.Evaluate(missing, 30, (_, _) => false);
        check(process.RecoveredMemoryAlerts.Count == 0, "进程缺测但仍存活或身份未知时不撤回");
        process.Evaluate(missing, 60, (pid, started) => pid == 456 && started == ticks - TimeSpan.TicksPerHour);
        check(process.RecoveredMemoryAlerts.Single().Key == growing.Key && process.MemoryAlertProcessIds.Count == 0,
            "确认原进程退出后撤回");

        var reusedProcess = new RuleEngine(settings);
        reusedProcess.Evaluate(Sample(40, 26), 90);
        var reused = Sample(40) with { Processes = [new(456, "other.exe", 1, 0, 1, CreatedTicks: ticks)] };
        reusedProcess.Evaluate(reused, 120);
        check(reusedProcess.RecoveredMemoryAlerts.Single().Key == growing.Key, "PID 复用只结束旧进程的通知");

        var valueRecovered = new RuleEngine(settings);
        valueRecovered.Evaluate(Sample(40, 23), 0);
        valueRecovered.Evaluate(Sample(40, 7), 30);
        check(valueRecovered.RecoveredMemoryAlerts.Count == 0, "进程一次回落保留活动通知");
        valueRecovered.Evaluate(Sample(40, 7), 60);
        check(valueRecovered.RecoveredMemoryAlerts.Single().Recovered, "进程连续两次回落撤回通知");
    }

    static void CheckDiskTemperatureFallback(Action<bool, string> check, DateTimeOffset now)
    {
        var descriptor = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(4), (uint)descriptor.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(16), 40);
        "Fixture SSD"u8.CopyTo(descriptor.AsSpan(40));
        check(NativeDiskTemperature.ReadModel(descriptor) == "Fixture SSD", "设备描述符中的产品字段用于显示物理磁盘型号");
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(16), (uint)descriptor.Length);
        check(NativeDiskTemperature.ReadModel(descriptor) is null, "设备描述符中越界的产品字段保持未知");

        var native = new Dictionary<string, MetricValue>
        {
            ["disk_temp_c"] = new("disk_temp_c", 43, "°C", "PhysicalDrive1"),
            ["disk_1_temp_c"] = new("disk_1_temp_c", 43, "°C", "PhysicalDrive1"),
            ["disk_0_temp_c"] = new("disk_0_temp_c", null, "°C", "PhysicalDrive0", "unavailable") { HardwareModel = "Fixture SSD" },
        };
        var cool = StorageReliabilityTemperature.Supplement(native, new() { [0] = 38, [1] = 60, [9] = 70 }, now);
        check(cool.Count == 1 && cool["disk_0_temp_c"] is { Value: 38, Label: "PhysicalDrive0", State: "ok", HardwareModel: "Fixture SSD" },
            "备用盘温只补本轮存在的缺数盘，保留型号和更热的原生读数");
        var hot = StorageReliabilityTemperature.Supplement(native, new() { [0] = 48 }, now);
        check(hot["disk_temp_c"] is { Value: 48, Label: "PhysicalDrive0", HardwareModel: "Fixture SSD" },
            "备用盘温参与最高盘温、来源和型号计算");
        check(StorageReliabilityTemperature.Supplement(native, [], now).Count == 0, "备用接口缺数不发布空值覆盖正常读数");
    }

    static void CheckGpuTemperatureModel(Action<bool, string> check)
    {
        var metrics = SlowMetrics.ParseGpu("45.75, 58, 1024, 8192, NVIDIA Test GPU\r\n71, 99, 2048, 8192, NVIDIA Other GPU");
        check(metrics["gpu_temp"] is { Value: 45.75, Label: "NVIDIA首张显卡", HardwareModel: "NVIDIA Test GPU" } &&
            metrics["gpu_mem_used"].Value == 1, "显卡型号与首张显卡的读数使用同一行并保留显存单位");
        var unnamed = SlowMetrics.ParseGpu("45, N/A, 1024, 8192, [N/A]");
        check(unnamed["gpu_temp"] is { Value: 45, Label: "NVIDIA首张显卡", HardwareModel: null } &&
            unnamed["gpu_util"].Value is null, "显卡型号不可用时仍显示正常温度，缺数指标保持未知");
    }

    static void CheckLimitCoverage(Action<bool, string> check)
    {
        const long gib = 1L << 30;
        var path = Environment.ProcessPath!;
        var name = Path.GetFileName(path);
        var policy = new CommitLimitPolicy(name, path, 1, 4);
        var settings = new RuntimeSettings { CommitLimits = [policy] };
        var audit = new List<RuntimeEvent>();
        var monitor = new CommitLimitMonitor(settings, audit.Add);
        check(monitor.Statuses.Single().State == "disabled", "关闭时面板直接显示禁用，不需要枚举进程");
        settings.CommitLimitsEnabled = true;
        monitor = new CommitLimitMonitor(settings, audit.Add);
        var rows = CommitLimitProcesses.Read(new(StringComparer.OrdinalIgnoreCase) { name }, (_, _) => null);
        var self = rows.Single(row => row.Pid == Environment.ProcessId);
        check(self.Created > 0 && self.PrivateBytes > 0 && string.Equals(self.Path, path, StringComparison.OrdinalIgnoreCase),
            "原生名字快照应取得当前位宽进程的准确PID、创建时间、完整路径、私有提交");
        check(CommitLimitMonitor.PathState(path) is null &&
            CommitLimitMonitor.PathState(Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid().ToString("N"))) == "path_missing",
            "已升级移走的路径应显示失效");
        var created = DateTime.UtcNow.AddSeconds(1).Ticks;
        var first = new CommitLimitCandidate(name, 300, created, path, gib);
        var second = first with { Pid = 301, PrivateBytes = gib / 2 };
        var stranger = first with { Pid = 302, Path = path + ".other", PrivateBytes = 9 * gib };
        var calls = 0;
        (CommitLimitJob?, string) Apply(int pid, long ticks, string image, ulong bytes)
        { calls++; return (null, calls == 1 ? "skipped:foreground" : "degraded:fixture"); }
        monitor.Observe([first, second, stranger], 10, true, Apply);
        var row = monitor.Statuses.Single();
        check(row.State == "mixed" && row.ProcessCount == 2 && row.TotalCommitGb == 1.5 && row.LargestPid == 300 &&
            row.States["foreground_wait"] == 1 && row.States["path_mismatch"] == 1 && row.GrowingPid is null,
            "合计只含完整路径匹配，混合状态与首次不可比增长需明确");
        monitor.Observe([first, second], 11, true, Apply);
        check(calls == 1 && audit.Count == 1, "前台等待轮次不能重复申请或刷审计");
        monitor.Observe([first with { PrivateBytes = gib + (10L << 20) }, second], 15, true, Apply);
        row = monitor.Statuses.Single();
        check(calls == 2 && row.States["failed"] == 1 && row.GrowingPid == 300 && row.GrowthMiBPerSecond == 2,
            "前台等待期满重新核验，增长按同一身份的真实时间差计算");
        monitor.Observe([first with { Created = created + 1 }, second with { Path = null }], 16, false, Apply);
        row = monitor.Statuses.Single();
        check(row.States["paused"] == 1 && row.GrowingPid is null && row.TotalCommitGb is null &&
            row.ProcessCount == 1 && calls == 2, "PID复用不得继承增长/动作，未知读数不能冒充合计");
        monitor.Observe([first with { Created = created - TimeSpan.TicksPerDay }], 20, true, Apply);
        check(monitor.Statuses.Single().State == "preexisting" && calls == 2, "已运行目标可以统计但不处置");
        monitor.Observe([], 21, true, Apply);
        check(monitor.Statuses.Single() is { State: "not_running", TotalCommitGb: 0 }, "正常退出后清空当前用量");

        const string helper = "codex-computer-use.exe";
        var runtime = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"OpenAI\Codex\runtimes\cua_node");
        string Image(string version) => Path.Combine(runtime, version, @"bin\node_modules\@oai\sky\bin\windows", helper);
        var old = new CommitLimitPolicy(helper, Image("0123456789abcdef"), 0.001, 24);
        var current = new CommitLimitCandidate(helper, 400, created, Image("ABCDEF0198765432"), gib);
        settings.CommitLimits = [old];
        monitor = new CommitLimitMonitor(settings, audit.Add);
        check(monitor.PolicyPathState(old) == (Directory.Exists(runtime) ? null : "path_missing"),
            "旧版目录删除后只检查稳定的运行时根目录");
        var applied = new List<(int, long, string, ulong)>();
        monitor.Observe([current, current with { Pid = 401, Path = old.ExecutablePath },
            current with { Pid = 402, Path = Image("0123456789abcdeZ") },
            current with { Pid = 403, Path = Image(@"fake\0123456789abcdef") },
            current with { Pid = 404, Path = current.Path!.Replace("cua_node", "cua_fake") },
            current with { Pid = 405, Path = current.Path!.Replace("@oai", "@xxx") }],
            30, true, (pid, ticks, image, bytes) => { applied.Add((pid, ticks, image, bytes)); return (null, "degraded:fixture"); });
        check(applied.SequenceEqual([(400, created, current.Path!, 24UL << 30), (401, created, old.ExecutablePath, 24UL << 30)]) &&
            monitor.Statuses.Single().States["path_mismatch"] == 4,
            "Computer Use 新旧版本并行时按实际映像逐个核验 24 GiB，拒绝仿冒目录、版本和后缀");
        settings.CommitLimits = [old, old with { ExecutablePath = Image("1111111111111111") }];
        monitor = new CommitLimitMonitor(settings, audit.Add);
        monitor.Observe([current], 31, true, Apply);
        check(calls == 2 && monitor.Statuses.All(s => s.State == "path_mismatch"),
            "分别配置多个版本时不得猜测新版本上限");
    }

    static void CheckMuMuIdentity(Action<bool, string> check, DateTimeOffset now)
    {
        var root = Path.Combine(Path.GetTempPath(), "zhulong-mumu-test-" + Guid.NewGuid().ToString("N"));
        var image = Path.Combine(root, "nx_device", "15.0", "shell", "MuMuNxDevice.exe");
        var machine = Path.Combine(root, "vms", "MuMuPlayer-15.0-1");
        var config = Path.Combine(Directory.CreateDirectory(Path.Combine(machine, "configs")).FullName, "extra_config.json");
        var log = Path.Combine(Directory.CreateDirectory(Path.Combine(machine, "logs")).FullName, "VBox.log");
        var created = (now - DateTimeOffset.UnixEpoch).Ticks / 10;
        var scoped = new MuMuInstanceLimit(1, "15.0", created);
        const int pid = 12345;
        void WriteLog(DateTimeOffset logTime, int logPid) => File.WriteAllText(log, FormattableString.Invariant(
            $"00:00:00.000000 Log opened {logTime.UtcDateTime:yyyy-MM-ddTHH:mm:ss}.012345678Z\n00:00:00.000000 Process ID: {logPid}\n"),
            System.Text.Encoding.UTF8);
        try
        {
            File.WriteAllText(config, FormattableString.Invariant($"{{\"createTime\":{created}}}"), System.Text.Encoding.UTF8);
            WriteLog(now.AddSeconds(3), pid);
            SettingsStore.Validate(new RuntimeSettings { CommitLimits = [new("MuMuNxDevice.exe", image, 10, 32, scoped)] });
            check(MuMuLimitIdentity.Matches(image, scoped, pid, now.UtcTicks), "MuMu 仅在当前日志与稳定实例身份都匹配时通过");
            check(!MuMuLimitIdentity.Matches(image, scoped, pid + 1, now.UtcTicks), "同路径其他实例进程不得通过");
            check(!MuMuLimitIdentity.Matches(image, scoped with { CreatedTimestamp = created + 1 }, pid, now.UtcTicks),
                "复用实例序号不能绕过创建身份");
            check(!MuMuLimitIdentity.Matches(image, scoped with { Index = 2 }, pid, now.UtcTicks), "其他实例目录不得通过");
            check(!MuMuLimitIdentity.ValidPath(image, scoped with { AndroidVersion = "12.0" }), "Android 版本须匹配镜像路径");
            WriteLog(now.AddMinutes(-1), pid);
            check(!MuMuLimitIdentity.Matches(image, scoped, pid, now.UtcTicks), "旧日志即使 PID 相同也不得通过");
            WriteLog(now.AddMinutes(1), pid);
            check(!MuMuLimitIdentity.Matches(image, scoped, pid, now.UtcTicks), "超出本次启动时间窗的日志不得通过");
            File.Move(log, log + ".1");
            check(!MuMuLimitIdentity.Matches(image, scoped, pid, now.UtcTicks), "当前日志缺失时不得用轮转日志授权");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    static void CheckCpuTemperature(Action<bool, string> check, DateTimeOffset now)
    {
        // 按 Core Temp 公布的字节偏移构造数据，独立验证解析器的结构布局。
        var buffer = new byte[2686];
        check(CoreTempSensor.Decode(buffer) is null && CoreTempSensor.Decode(buffer.AsSpan(0, 2685)) is null,
            "尚未初始化或长度不足的 CPU 温度数据应视为未知");
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1536), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1540), 2);
        void Temperature(int index, float value) =>
            BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(1544 + index * sizeof(float)), value);

        Temperature(0, 45.5f);
        Temperature(1, float.NaN);
        Temperature(2, -1);
        Temperature(3, 67.25f);
        Temperature(4, 99);
        check(CoreTempSensor.Decode(buffer) == 67.25, "CPU 温度取已声明核心中的最高有效摄氏温度");

        buffer[2684] = 1;
        Temperature(0, 95);
        Temperature(3, 140);
        check(CoreTempSensor.Decode(buffer) == 60, "CPU 华氏绝对温度应转为摄氏温度");

        buffer[2685] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1024), 203);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1028), 194);
        Temperature(0, 18);
        Temperature(1, 36);
        Temperature(2, 0);
        Temperature(3, 18);
        check(CoreTempSensor.Decode(buffer) == 90, "华氏 TjMax 要转为绝对摄氏温度，零温差有效，每颗 CPU 使用自己的 TjMax");

        // 自测在会话内建立两组随机映射，普通用户无需全局映射创建权限。
        var sessionName = "ZhulongTemp-" + Guid.NewGuid().ToString("N");
        var globalName = sessionName + "-second";
        System.IO.MemoryMappedFiles.MemoryMappedFile Publish(string name, float temperature)
        {
            var payload = new byte[2686];
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(1536), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(1540), 1);
            BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(1544), temperature);
            var map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(name, payload.Length);
            using var writer = map.CreateViewAccessor();
            writer.WriteArray(0, payload, 0, payload.Length);
            return map;
        }
        check(CoreTempSensor.Read(sessionName, globalName) is null, "发布者缺席时不输出温度");
        using var globalOld = Publish(globalName, 50);
        check(CoreTempSensor.Read(sessionName, globalName) == 50, "可单独读取系统范围的旧温度布局");
        using var globalEx = Publish(globalName + "Ex", 55);
        check(CoreTempSensor.Read(sessionName, globalName) == 55, "同范围扩展映射优先");
        using var sessionOld = Publish(sessionName, 60);
        using (var invalid = Publish(sessionName + "Ex", float.NaN))
            check(CoreTempSensor.Read(sessionName, globalName) == 60, "会话扩展温度损坏时回退至会话旧映射");
        using var sessionEx = Publish(sessionName + "Ex", 65);
        check(CoreTempSensor.Read(sessionName, globalName) == 65, "会话扩展映射优先于所有回退来源");

        var driverChecks = 0;
        using var sharedSensor = new CpuTemperatureSensor(() => CoreTempSensor.Read(sessionName, globalName),
            () => { driverChecks++; return false; });
        var shared = sharedSensor.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
        check(shared.Value == 65 && shared.Label == CoreTempSensor.Source && driverChecks == 0,
            "共享温度有效时应保留真实来源并跳过驱动探测");
        using var noDriver = new CpuTemperatureSensor(() => null, () => false);
        check(noDriver.ReadAsync(CancellationToken.None).GetAwaiter().GetResult() is
            { Value: null, Label: null, State: "unavailable" }, "缺少共享源和驱动时保持未知");
        var boardChecks = 0;
        using var board = new CpuTemperatureSensor(() => null, () => { Interlocked.Increment(ref boardChecks); return false; });
        var boardReads = Task.WhenAll(board.ReadBoardAsync(CancellationToken.None),
            board.ReadBoardAsync(CancellationToken.None)).GetAwaiter().GetResult();
        check(boardChecks == 1 && boardReads.All(values => values is [{ Name: "board_status_temp_c", Value: null, State: "unavailable" }]) &&
            boardReads[0][0].SampledAt == boardReads[1][0].SampledAt, "多个温度页面应复用同一次主板探测，缺驱动时显示未知");
        var package = CpuTemperatureSensor.SelectPackage([("CCD1 (Tdie)", 92), ("Core (Tctl/Tdie)", 68.5f),
            ("CPU Package", 55), ("CPU Package", float.NaN), ("CPU Package", 165)]);
        check(package is { Value: 68.5, Label: "LibreHardwareMonitor · Core (Tctl/Tdie)", State: "ok" },
            "只取有效封装温度，多路取最热，并标明真实测点");
        check(CpuTemperatureSensor.SelectPackage([("CCD1 (Tdie)", 68), ("Core (Tctl/Tdie)", 0)]) is
            { Value: null, State: "unavailable" }, "驱动未读到封装温度时不能用零值或芯粒代替");

        using var slowMetrics = new SlowMetrics(new());
        check(slowMetrics.Snapshot(now)[CoreTempSensor.MetricName] is { Value: null, Unit: "°C", State: "not_sampled" },
            "慢采集没有提供 CPU 温度前应返回未知");
    }

    static void CheckCommitGrowth(Action<bool, string> check, long created)
    {
        ProcessRow Row(double commit, long? identity = null) => new(12, "fixture.exe", 1, null, commit, CreatedTicks: identity ?? created);
        var steady = new CommitGrowthTracker(30);
        var slow = new CommitGrowthTracker(30);
        var spike = new CommitGrowthTracker(30);
        CommitGrowthReport? longReading = null;
        for (var seconds = 0; seconds <= 3600; seconds += 30)
        {
            var observed = steady.Observe([Row(2 + 7.6 * seconds / 60 / 1024)], seconds);
            var slowReading = slow.Observe([Row(2 + 5d * seconds / 60 / 1024)], seconds);
            var spiked = spike.Observe([Row(seconds < 480 ? 2 : 3 + (seconds - 480) / 1024d / 60)], seconds);
            if (seconds == 0)
                check(observed.State == "warming" && observed.Rows.Count == 0, "缺少足够观察时长时先显示预热");
            if (seconds == 600)
                check(observed.Rows is [{ Minutes: >= 10, GrowthGb: > .07 }] && slowReading.Rows.Count == 0,
                    "约每分钟增加7.6MiB的趋势应进入短窗口，较慢变化继续积累");
            if (seconds == 3600)
            {
                longReading = observed;
                check(slowReading.Rows is [{ Minutes: >= 60, GrowthGb: > .28, IncreasingIntervals: >= 3 }],
                    "较慢趋势可凭60分钟分段证据出现");
                check(spiked.State == "ready" && spiked.Rows.Count == 0, "单次大幅跳变和少量漂移不作持续增长");
            }
        }
        check(longReading?.Rows is [{ Minutes: >= 60, GrowthGb: > .43 }], "同一进程只返回一条更充分的增长证据");
        var reused = steady.Observe([Row(8, created + 1)], 3630);
        check(reused.State == "warming" && reused.Rows.Count == 0, "PID复用不得继承前一实例的提交内存基线");
        check(steady.Observe([new(12, "fixture.exe", 1, null, 8)], 3660).State == "unavailable" &&
            steady.Observe([Row(9, created + 1)], 3690).Rows.Count == 0, "不可读实例身份打断连续窗口");
        check(slow.Observe([Row(9)], 3900).State == "warming", "长采样间断后不得拼接旧基线");
        var sparse = new CommitGrowthTracker(300);
        for (var i = 0; i < 3; i++) sparse.Observe([Row(2 + i * .04)], i * 300);
        var sparseResult = sparse.Observe([Row(2.12)], 900);
        check(sparseResult.WindowMinutes == 15 && sparseResult.Rows is [{ Minutes: 15, IncreasingIntervals: 3 }],
            "300秒采样仍需至少三个可比较的上升间隔");
    }

    static async Task CheckBackgroundTrimAsync(Action<bool, string> check, DateTimeOffset now)
    {
        var candidate = new ProcessIdentity(71, "worker.exe", now.AddMinutes(-10).UtcTicks, 2, 1, @"C:\Fixture\worker.exe");
        var settings = new RuntimeSettings { TrimProcesses = [] };
        var processes = new FakeProcesses(candidate);
        await using (var coordinator = new ActionCoordinator(settings, processes, utcNow: () => now))
        {
            var scoped = new[] { candidate with { ProtectionReason = "foreground" }, candidate with { WorkingSetGb = .1 } };
            check((await coordinator.TrimBackgroundAsync(scoped, _ => true, CancellationToken.None)).CandidateCount == 0 &&
                processes.Trims == 0, "后台批量整理应剔除已保护进程及不足128MiB工作集");
            var changed = await coordinator.TrimBackgroundAsync([candidate], _ => false, CancellationToken.None);
            check(changed.Results is [{ Status: "blocked:background_unconfirmed" }] && processes.Trims == 0,
                "后台批量整理在实际动作入口拒绝新活跃或身份不明进程");
            processes.ReuseOnRead = true;
            var reused = await coordinator.TrimBackgroundAsync([candidate], _ => true, CancellationToken.None);
            processes.ReuseOnRead = false;
            check(reused.Results is [{ Status: "skipped:pid_reused" }] && processes.Trims == 0,
                "后台批量整理须拒绝已复用的PID");
            var trimmed = await coordinator.TrimBackgroundAsync([candidate], _ => true, CancellationToken.None);
            var repeated = await coordinator.TrimBackgroundAsync([candidate], _ => true, CancellationToken.None);
            check(trimmed.Results is [{ Status: "trimmed", PrivateWorkingSetReductionBytes: 1048576 }] &&
                repeated.Results is [{ Status: "degraded:frequency_cap" }] && processes.Trims == 1,
                "非白名单的合格后台进程可手动整理，仍按实测字节和原有频次记账");
        }
        var configured = new RuntimeSettings
        {
            TrimProcesses = [new(candidate.Name, PathContains: @"D:\Configured", ManualMinWorkingSetMiB: 768)]
        };
        await using (var coordinator = new ActionCoordinator(configured, processes, utcNow: () => now))
        {
            var bypass = await coordinator.TrimBackgroundAsync([candidate], _ => true, CancellationToken.None);
            check(bypass.CandidateCount == 0 && processes.Trims == 1, "同名已配置目标不得绕过路径限制重新进入筛选");
            var undersized = candidate with { WorkingSetGb = .65, ExecutablePath = @"D:\Configured\worker.exe" };
            check((await coordinator.TrimBackgroundAsync([undersized], _ => true, CancellationToken.None)).CandidateCount == 0,
                "全量扫描沿用同名目标已配置的更高门槛");
        }
        var batch = Enumerable.Range(1, 4).Select(index => candidate with { Pid = 71 + index,
            Name = $"worker-{index}.exe", ExecutablePath = $@"C:\Fixture\worker-{index}.exe" }).ToArray();
        var batchProcesses = new FakeProcesses(candidate) { AdditionalProcesses = batch };
        await using (var coordinator = new ActionCoordinator(settings, batchProcesses, utcNow: () => now))
        {
            var bounded = await coordinator.TrimBackgroundAsync(batch, _ => true, CancellationToken.None);
            check(bounded.CandidateCount == 4 && bounded.Results.Count == 3 && batchProcesses.Trims == 3 &&
                batchProcesses.Kills == 0, "单次整理最多处理三个已识别后台程序");
        }
    }

    sealed class FakeProcesses(ProcessIdentity identity) : IProcessBoundary
    {
        public ProcessIdentity Value = identity;
        public int SelfPid = 99, Kills, Trims, Sets, FindCalls;
        public bool ReuseOnRead;
        public IReadOnlyList<ProcessIdentity> AdditionalProcesses = [];
        public ProcessLimits Limits = new(0x80, 0b0011, 0b1111);
        public int CurrentPid => SelfPid;
        public int ProcessorCount => 4;
        public IReadOnlyList<ProcessIdentity> Find(string name) { FindCalls++; return [Value]; }
        public ProcessIdentity? Read(int pid)
        {
            var process = AdditionalProcesses.FirstOrDefault(item => item.Pid == pid) ?? Value;
            return ReuseOnRead ? process with { CreatedTicks = process.CreatedTicks + 1 } : process;
        }
        public void Terminate(ProcessIdentity expected) => Kills++;
        public long? Trim(ProcessIdentity expected) { Trims++; return 1048576; }
        public ProcessLimits ReadLimits(ProcessIdentity expected) => Limits;
        public void SetLimits(ProcessIdentity expected, uint priority, ulong affinity) { Sets++; Limits = Limits with { Priority = priority, Affinity = affinity }; }
    }
    sealed class FakeServices : IServiceBoundary, IServiceSession
    {
        public ServiceState Current = ServiceState.Running;
        public bool NeverStops, NeverStarts;
        public int OpenError, Opens, Closes, Stops, Starts;
        public Action? AfterStop, AfterStart;
        public IServiceSession OpenForRestart(string service)
        {
            Opens++;
            if (OpenError != 0) throw new Win32Exception(OpenError);
            return this;
        }
        public ServiceState Status() => Current;
        public void Stop() { Stops++; Current = NeverStops ? ServiceState.StopPending : ServiceState.Stopped; AfterStop?.Invoke(); }
        public void Start() { Starts++; Current = NeverStarts ? ServiceState.Stopped : ServiceState.Running; AfterStart?.Invoke(); }
        public void Dispose() => Closes++;
    }
}
