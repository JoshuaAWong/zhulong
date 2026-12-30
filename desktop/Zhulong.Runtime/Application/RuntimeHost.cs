using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Zhulong.Core;
using Zhulong.Runtime.Actions;
using Zhulong.Runtime.Collectors;
using Zhulong.Runtime.Providers.AI;
using Zhulong.Runtime.Rules;
using Zhulong.Runtime.Storage;
namespace Zhulong.Runtime.Application;

public sealed record ManualTrimReport(IReadOnlyList<ActionResult> Results, long? AvailableDeltaBytes,
    int CandidateCount, long? CommitDeltaBytes = null, bool HasRecentSamples = true, int IdleProcessCount = 0);

// 唯一后台属主：独立节拍，无重叠；UI只读快照，慢IO不阻塞快采样。
public sealed class RuntimeHost : IDisposable
{
    public const string MarkStallAction = "mark-stall";
    static readonly TimeSpan OpenNetworkPeriod = TimeSpan.FromSeconds(1), DockedNetworkPeriod = TimeSpan.FromSeconds(3),
        NetworkFreshness = TimeSpan.FromSeconds(6);
    sealed record NetworkSample(LiveNetworkReadout Value, long ObservedAt);
    readonly object storeGate=new(), lifecycleGate=new(), decisionGate=new();
    readonly string directory;
    readonly MonitorStore store;
    readonly SystemMonitor monitor;
    readonly DesktopFrameMonitor desktopFrames=new();
    readonly UssmPool ussmPool = new();
    readonly UssmPressure pressure = new();
    UssmReview? review;
    double pressureUntil;
    readonly StallWindow stallWindow;
    readonly StallEvidence evidence = new();
    readonly StallIoSampler stallIo = new();
    ForegroundId? lastForeground;
    readonly RuleEngine rules;
    readonly ActionCoordinator actions;
    readonly CommitLimitMonitor commitLimits;
    readonly CcSwitchMonitor? ccSwitch;
    public void SetCcSwitchPaused(bool value) => ccSwitch?.SetPaused(value);
    readonly AiUsageService usage;
    readonly AdditionalAiUsage additionalUsage;
    readonly bool syncBoundKimi;
    readonly CancellationTokenSource stopped=new();
    readonly SemaphoreSlim throttleWorkflow=new(1,1);
    readonly Dictionary<string,AlertDecision> pending=new(),manualActions=new();
    readonly Dictionary<string,AlertDecision> automaticPending=new();
    readonly Dictionary<string,string> failures=new();
    Task[] loops=[];Task? stopTask,activeManual;Task<object>? activeImport;
    int started, refreshMemoryNotices;double pausedUntil,mutedUntil,nextThrottle;SystemSnapshot? latest;
    NativeCounters.CoreTimes[] readoutBaseline = [];
    LiveSystemReadout? liveReadout;
    NetworkSample? liveNetwork;
    bool liveNetworkExpanded;
    CancellationTokenSource? liveNetworkCancellation;
    Task liveNetworkTask = Task.CompletedTask;
    public RuntimeSettings Settings {get;}
    public IReadOnlyList<CommitLimitStatus> CommitLimitStatuses => commitLimits.Statuses;
    public LiveSystemReadout? LiveReadout => Volatile.Read(ref liveReadout);
    public LiveNetworkReadout? LiveNetwork
    {
        get
        {
            var sample = Volatile.Read(ref liveNetwork);
            return sample is not null && Stopwatch.GetElapsedTime(sample.ObservedAt) <= NetworkFreshness ? sample.Value : null;
        }
    }
    public event Action<SystemSnapshot>? Sampled;
    public event Action<RuntimeEvent>? Notified;
    public event Action<MemoryAlertNotice>? MemoryNoticeChanged;
    public void RefreshMemoryNotices() => Interlocked.Exchange(ref refreshMemoryNotices, 1);
    public event Action<LiveSystemReadout>? ReadoutChanged;
    public event Action<LiveNetworkReadout>? LiveNetworkChanged;
    public event Action<object?>? KimiQuotaChanged;
    public event Action<JsonElement, bool>? UsageReported;
    public event Action<QuotaSnapshot> LocalQuotaCommitted
    {
        add => usage.QuotaCommitted += value;
        remove => usage.QuotaCommitted -= value;
    }
    public RuntimeHost(string directory, Func<string, string, CancellationToken, Task<KimiSubscriptionReading>>? readKimiSubscription = null)
    {
        this.directory=directory;Directory.CreateDirectory(directory);
        stallWindow = new(evidence.Describe);
        desktopFrames.Frame += stallWindow.Frame;
        Settings=new SettingsStore(directory).Load();
        store=new(Path.Combine(directory,"monitor.db"));monitor=new(Settings);rules=new(Settings);
        actions=new(Settings,statePath:Path.Combine(directory,"actions.json"),audit:result=>
        {
            if (result.Action == "mem_trim" && result.Status == "trimmed")
                evidence.Trimmed(Stopwatch.GetTimestamp(), result.Target);
            Record(new(DateTimeOffset.UtcNow,"处置 · "+result.Action,result.Target+" · "+result.Status+" · "+result.Detail,result.Status=="ok"?"info":"warning","action"));return Task.CompletedTask; });
        commitLimits = new(Settings, RecordCommitLimit);
        if (Settings.CcSwitch != CcSwitchMode.Off)
            ccSwitch = new(directory, Settings.CcSwitch, actions, () => Paused, Record, store.CountEvents,
                notice => { if (!Muted && Settings.Notifications) Notified?.Invoke(notice); });
        usage=new(Path.Combine(directory,"ai.db"));
        additionalUsage=new(directory, readSubscription: readKimiSubscription);
        syncBoundKimi = readKimiSubscription is not null;
        foreach(var policy in Settings.TrimProcesses)
        {
            var minimum = policy.ManualMinWorkingSetMiB is { } manualMiB ? $"{manualMiB} MiB" : $"{policy.MinWorkingSetGb:F1} GiB";
            manualActions[Guid.NewGuid().ToString("N")]=new("manual_trim","手动整理白名单工作集 · "+policy.Name,$"将复核工作集至少{minimum}、存活{policy.MinAgeSeconds}秒、路径及频次；不结束进程，不降低提交内存。","info",ProcessName:policy.Name,SuggestedAction:"mem_trim",Target:policy.Name);
        }
        foreach(var service in Settings.RestartServices.Concat(Settings.RestartServiceRules.Select(p=>p.Name)).Distinct(StringComparer.OrdinalIgnoreCase))
            manualActions[Guid.NewGuid().ToString("N")]=new("manual_service","重启白名单服务 · "+service,"连接此服务的设备或应用可能暂时断开；将先确认运行状态、权限与频次。","warning",SuggestedAction:"restart_service",Target:service);
    }
    static double Clock=>Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency;
    public bool Paused=>Clock<Volatile.Read(ref pausedUntil);
    public bool Muted=>Clock<Volatile.Read(ref mutedUntil);
    public void PauseFiveMinutes(){var until=Clock+300;Volatile.Write(ref pausedUntil,until);Volatile.Write(ref mutedUntil,until);ccSwitch?.Invalidate();lock(decisionGate)automaticPending.Clear();}
    public void MuteFiveMinutes()=>Volatile.Write(ref mutedUntil,Clock+300);
    public void Resume(){ccSwitch?.Invalidate();Volatile.Write(ref pausedUntil,0);Volatile.Write(ref mutedUntil,0);}
    public void Start()
    {
        if(Interlocked.Exchange(ref started,1)!=0)return;
        loops=[RunLoop("采样",TimeSpan.FromSeconds(Settings.SampleSeconds),SampleAsync),
               RunLoop("实时读数",TimeSpan.FromSeconds(3),ReadoutAsync),
               RunLoop("桌面帧间隔",TimeSpan.FromMilliseconds(500),()=>{desktopFrames.Poll();return Task.CompletedTask;}),
               RunLoop("慢采集",TimeSpan.FromSeconds(60),()=>monitor.CollectSlowAsync(stopped.Token)),
               RunLoop("安全动作",TimeSpan.FromSeconds(5),ProcessActionsAsync),
               RunLoop("AI统计",TimeSpan.FromSeconds(60),async()=>{await usage.ScanAsync(stopped.Token);await additionalUsage.RefreshLocalAsync(stopped.Token);}),
               RunLoop("自身资源",TimeSpan.FromHours(1),()=>{using var process=Process.GetCurrentProcess();lock(storeGate)store.SaveSelf(DateTimeOffset.UtcNow,process.PrivateMemorySize64,process.WorkingSet64,process.HandleCount,process.TotalProcessorTime.TotalSeconds);return Task.CompletedTask;}),
               RunLoop("历史清理",TimeSpan.FromHours(6),()=>{lock(storeGate)store.Cleanup(Settings.RetentionDays);return Task.CompletedTask;})];
        if (ccSwitch != null)
            loops = [..loops, RunLoop("CC Switch 守护", TimeSpan.FromSeconds(20), () => ccSwitch.TickAsync(stopped.Token))];
        if (syncBoundKimi)
            loops = [..loops, RunLoop("Kimi 额度", TimeSpan.FromSeconds(5), () =>
                additionalUsage.RefreshBoundKimiAsync(() => KimiQuotaChanged?.Invoke(KimiQuotaReport()), stopped.Token))];
        if (Settings.CommitLimitsEnabled && Settings.CommitLimits.Count != 0)
            loops = [..loops, RunLoop("进程提交硬限", TimeSpan.FromSeconds(1), () =>
            { commitLimits.Scan(allowNew: !Paused); return Task.CompletedTask; })];
        if (Settings.CompletedTestBrowserCleanup)
            loops = [..loops, Task.Run(ListenForCompletedTestsAsync, stopped.Token)];
    }
    async Task ListenForCompletedTestsAsync()
    {
        const string job = "专用测试浏览器清理";
        try
        {
            var cleanup = new TestBrowserCleanup(
                () => Settings.CompletedTestBrowserCleanup && !Paused && !stopped.IsCancellationRequested &&
                    Clock < Volatile.Read(ref pressureUntil),
                Record, notice => { if (!Muted && Settings.Notifications) Notified?.Invoke(notice); });
            await cleanup.ListenAsync(stopped.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        {
            lock (failures) failures[job] = error.Message;
            WriteDiagnostic(job, error.Message);
        }
    }
    Task RunLoop(string name,TimeSpan period,Func<Task> run)=>Task.Run(async()=>
    {
        using var timer=new PeriodicTimer(period);
        do
        {
            try {await run().ConfigureAwait(false);lock(failures)failures.Remove(name);}
            catch(OperationCanceledException)when(stopped.IsCancellationRequested){break;}
            catch(Exception error)when(error is not (OutOfMemoryException or StackOverflowException))
            {
                bool changed;lock(failures){changed=!failures.TryGetValue(name,out var old)||old!=error.Message;failures[name]=error.Message;}
                if(changed)WriteDiagnostic(name,error.Message);
            }
        }while(await timer.WaitForNextTickAsync(stopped.Token).ConfigureAwait(false));
    },stopped.Token);
    Task ReadoutAsync()
    {
        // 显示单独计算CPU差分，完整采样保留自身周期和基线。
        var current = NativeCounters.CpuTimes();
        var (cpu, busiest, _) = NativeCounters.CpuLoad(readoutBaseline, current);
        readoutBaseline = current;
        var (physical, used, total) = NativeCounters.PhysicalMemory();
        var value = new LiveSystemReadout(DateTimeOffset.UtcNow, cpu, physical, used, total);
        Volatile.Write(ref liveReadout, value);
        ReadoutChanged?.Invoke(value);
        var tick = Stopwatch.GetTimestamp();
        var metrics = Volatile.Read(ref latest)?.Metrics;
        lastForeground = ForegroundId.Read(lastForeground);
        evidence.Sample(tick);
        stallWindow.Observe(new(tick, cpu, busiest, total - used, lastForeground, stallIo.Poll(monitor.ReadableDisks, tick),
            metrics?.GetValueOrDefault("cpu_top_pct"), metrics?.GetValueOrDefault("io_top_mb_s")));
        return Task.CompletedTask;
    }

    public string MarkStall() => stopped.IsCancellationRequested ? "烛龙正在退出。" :
        stallWindow.Mark(Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow);

    public void SetLiveNetworkExpanded(bool expanded)
    {
        lock (lifecycleGate) liveNetworkExpanded = expanded;
    }

    public void SetLiveNetworkEnabled(bool enabled)
    {
        lock (lifecycleGate)
        {
            if (!enabled)
            {
                liveNetworkCancellation?.Cancel();
                liveNetworkCancellation = null;
                liveNetworkExpanded = false;
                Volatile.Write(ref liveNetwork, null);
            }
            else if (stopTask is null && !stopped.IsCancellationRequested && liveNetworkCancellation is null)
            {
                var previous = liveNetworkTask;
                var source = new CancellationTokenSource();
                liveNetworkCancellation = source;
                liveNetworkTask = Task.Run(() => RunLiveNetworkAsync(previous, source));
            }
        }
    }

    async Task RunLiveNetworkAsync(Task previous, CancellationTokenSource source)
    {
        try
        {
            // 隐藏后重新启用时先等上一轮释放原生表。悬停切换不重建基线，也不重置本轮等待。
            await previous.ConfigureAwait(false);
            var monitor = new LiveNetworkMonitor(NetworkFreshness);
            bool first = true;
            while (!source.IsCancellationRequested)
            {
                var current = monitor.Read();
                bool expanded;
                lock (lifecycleGate)
                {
                    if (liveNetworkCancellation != source) break;
                    Volatile.Write(ref liveNetwork, new NetworkSample(current, Stopwatch.GetTimestamp()));
                    expanded = liveNetworkExpanded;
                }
                if (expanded) LiveNetworkChanged?.Invoke(current);
                await Task.Delay(first || expanded ? OpenNetworkPeriod : DockedNetworkPeriod, source.Token).ConfigureAwait(false);
                first = false;
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        {
            WriteDiagnostic("挂件网速", error.Message);
        }
        finally
        {
            lock (lifecycleGate)
            {
                if (liveNetworkCancellation == source)
                {
                    liveNetworkCancellation = null;
                    Volatile.Write(ref liveNetwork, null);
                }
                source.Dispose();
            }
        }
    }

    Task SampleAsync()
    {
        var value=monitor.Collect(rules.MemoryAlertProcessIds);
        value.Metrics![DesktopFrameMonitor.MetricName]=desktopFrames.BeginSave(value.Timestamp);
        var decisions=rules.Evaluate(value,Clock, ProcessEnded).ToArray();
        var events=decisions.Select(d=>new RuntimeEvent(value.Timestamp,d.Title,d.Text,d.Level,"alert",d.ProcessName)).ToList();
        var prior=Volatile.Read(ref latest);
        if(!string.IsNullOrEmpty(value.Error)&&value.Error!=prior?.Error)events.Add(new(value.Timestamp,"部分指标采集失败",value.Error,"warning"));
        var freshEvents = events.Count;
        var pool = ussmPool.Read();
        var tick = Clock;
        var poolChange = ussmPool.BeginSave(pool, tick, Settings.SampleSeconds, value.Timestamp, value.Metrics!);
        var trend = pressure.Observe(pool, tick, Settings.SampleSeconds);
        SystemMonitor.Put(value.Metrics!, value.Timestamp, "ussm_net", trend.Net, "条");
        SystemMonitor.Put(value.Metrics!, value.Timestamp, "ussm_released", trend.Freed, "条");
        SystemMonitor.Put(value.Metrics!, value.Timestamp, "ussm_growth_10m", trend.Growth, "条");
        if (poolChange is not null) events.Add(poolChange);
        events.AddRange(rules.RecoveredMemoryAlerts.Select(notice => notice.Event));
        var stall = stallWindow.Ready;
        if (stall is not null) events.Add(stall);
        Volatile.Write(ref latest,value);
        Exception? storageError=null;
        try
        {
            lock(storeGate) store.Save(value,events);
            ussmPool.CompleteSave();
            Volatile.Write(ref pressureUntil, trend.Elevated ? tick + Settings.SampleSeconds * 1.6 : 0);
            if (trend.Reason is { } reason && pool is { } sample)
                Interlocked.Exchange(ref review, new UssmReview(reason, sample.Outstanding, tick));
            desktopFrames.CompleteSave();
            if (stall is not null) stallWindow.Saved(stall);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            pressure.Reset();
            Volatile.Write(ref pressureUntil, 0);
            storageError=error;
        }
        lock(decisionGate)
        {
            foreach(var d in decisions.Where(x=>x.SuggestedAction is not null))pending[Guid.NewGuid().ToString("N")]=d;
            while(pending.Count>30)pending.Remove(pending.Keys.First());
        }
        PublishNotices(decisions, events, freshEvents);
        Sampled?.Invoke(value);
        try{WriteHeartbeat(value.Timestamp);lock(failures)failures.Remove("心跳");}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){lock(failures)failures["心跳"]=error.Message;WriteDiagnostic("心跳",error.Message);}
        // 存储失败仍发布实时采样和提醒；当轮自动处置不入队。
        if(storageError is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(storageError).Throw();
        if(!Paused&&Settings.AutomaticActions)lock(decisionGate)
        {
            foreach(var d in decisions.Where(x=>x.SuggestedAction is not null))automaticPending[d.Rule+":"+d.Target]=d;
            while(automaticPending.Count>30)automaticPending.Remove(automaticPending.Keys.First());
        }
        return Task.CompletedTask;
    }
    void PublishNotices(AlertDecision[] decisions, IReadOnlyList<RuntimeEvent> events, int freshEvents)
    {
        foreach (var notice in rules.RecoveredMemoryAlerts) MemoryNoticeChanged?.Invoke(notice);
        var refresh = Interlocked.Exchange(ref refreshMemoryNotices, 0) != 0;
        if (Muted || !Settings.Notifications) return;
        var published = new HashSet<string>();
        for (var i = 0; i < freshEvents; i++)
        {
            var item = events[i];
            var key = i < decisions.Length ? MemoryAlertLifecycle.Key(decisions[i]) : null;
            if (key is null) Notified?.Invoke(item);
            else
            {
                MemoryNoticeChanged?.Invoke(new(key, item));
                published.Add(key);
            }
        }
        if (refresh)
            foreach (var notice in rules.CurrentMemoryAlerts)
                if (!published.Contains(notice.Key)) MemoryNoticeChanged?.Invoke(notice);
    }

    static bool ProcessEnded(int pid, long created)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited || process.StartTime.ToUniversalTime().Ticks != created;
        }
        catch (ArgumentException) { return true; }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        { return false; }
    }

    async Task ProcessActionsAsync()
    {
        if(Paused)return;
        if (Volatile.Read(ref review) is { } pendingReview &&
            pendingReview.Poll(Clock, DateTimeOffset.UtcNow, () => UssmIdentity.Hidden(80)) is { } notice)
        {
            Interlocked.CompareExchange(ref review, null, pendingReview);
            Record(notice);
            if (!Muted && Settings.Notifications) Notified?.Invoke(notice);
        }
        AlertDecision[] batch;
        lock(decisionGate){batch=automaticPending.Values.Take(8).ToArray();foreach(var d in batch)automaticPending.Remove(d.Rule+":"+d.Target);}
        foreach(var d in batch){if(Paused)break;await actions.ExecuteAsync(d.SuggestedAction!,d,stopped.Token,automatic:true).ConfigureAwait(false);}
        if(!Paused&&Settings.ThrottleEnabled&&Clock>=Volatile.Read(ref nextThrottle))
        {
            await throttleWorkflow.WaitAsync(stopped.Token).ConfigureAwait(false);
            try{if(!Paused&&Settings.ThrottleEnabled&&Clock>=Volatile.Read(ref nextThrottle)){Volatile.Write(ref nextThrottle,Clock+120);await actions.ApplyThrottleAsync(stopped.Token).ConfigureAwait(false);}}
            finally{throttleWorkflow.Release();}
        }
    }
    public async Task<object?> QueryAsync(string api,string? metric=null,int hours=24)
    {
        switch(api)
        {
            case "snapshot":
                var snapshot = Volatile.Read(ref latest);
                if (metric != "temperatures" || snapshot is null) return snapshot;
                var board = await monitor.ReadBoardAsync(stopped.Token).ConfigureAwait(false);
                snapshot = Volatile.Read(ref latest) ?? snapshot;
                var metrics = new Dictionary<string, MetricValue>(snapshot.Metrics ?? []);
                foreach (var sensor in board) metrics[sensor.Name] = sensor;
                return snapshot with { Metrics = metrics };
            case "history":
                if(metric is null || hours is not (1 or 24 or 168 or 720))
                    throw new ArgumentException("不支持的历史查询。");
                return await Task.Run(()=>new {points=store.History(metric,hours)},stopped.Token);
            case "events":return await Task.Run(()=>new {events=store.Events(hours)},stopped.Token);
            case "usage" when metric == "overview":return await usage.OverviewAsync(stopped.Token);
            case "usage" when metric == "kimi-card":
            case "poll-kimi-account" when metric is "kimi-primary" or "kimi-secondary" || KimiWebAccounts.IsAccountId(metric):
            case "refresh-kimi-account" when metric is "kimi-primary" or "kimi-secondary" || KimiWebAccounts.IsAccountId(metric):
                if (api != "usage") await additionalUsage.RefreshAccountAsync(metric!, stopped.Token, onlyIfDue: api == "poll-kimi-account");
                return KimiQuotaReport();
            case "usage":return AiReport(await usage.ReportAsync(stopped.Token));
            case "refresh-usage":
                var local=await usage.RefreshAsync(stopped.Token);
                await additionalUsage.RefreshLocalAsync(stopped.Token);
                return AiReport(local);
            case "refresh-codex-account":return AiReport(await usage.RefreshAccountAsync(stopped.Token));
            case "refresh-provider-account":
                await additionalUsage.RefreshAccountAsync(metric ?? "",stopped.Token);
                return AiReport(await usage.ReportAsync(stopped.Token));
            case "health":lock(failures)return new {paused=Paused,muted=Muted,failures=new Dictionary<string,string>(failures),sampleSeconds=Settings.SampleSeconds,commitEnter=Settings.Alerts.CommitEnter,commitLimits=CommitLimitStatuses,ccSwitch=ccSwitch?.Latest};
            case "actions":lock(decisionGate)return pending.Concat(manualActions).Select(x=>new {id=x.Key,title=x.Value.Title,text=x.Value.Text,action=x.Value.SuggestedAction,target=x.Value.Target??x.Value.ProcessName}).ToArray();
            default:throw new ArgumentException("不支持的面板请求。");
        }
    }

    JsonElement KimiQuotaReport()
    {
        var card = new JsonObject { ["provider_reports"] = JsonSerializer.SerializeToNode(additionalUsage.Report(kimiOnly: true)) };
        PreserveTokenPrecision(card);
        return PublishUsage(card, kimiOnly: true);
    }
    JsonElement AiReport(string text)
    {
        var result=JsonNode.Parse(text)!.AsObject();
        var providers=JsonSerializer.SerializeToNode(additionalUsage.Report())!.AsArray();
        result["provider_reports"]=providers;
        foreach(var status in result["providers"]!.AsArray())
        {
            var provider=providers.FirstOrDefault(item=>(string?)item?["tool"]==(string?)status?["tool"]);
            if(provider is not null)status!["state"]=(string?)provider["state"];
        }
        PreserveTokenPrecision(result);
        return PublishUsage(result, kimiOnly: false);
    }

    JsonElement PublishUsage(JsonObject report, bool kimiOnly)
    {
        var payload = JsonSerializer.SerializeToElement(report);
        UsageReported?.Invoke(payload, kimiOnly);
        return payload;
    }

    internal static void PreserveTokenPrecision(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array) PreserveTokenPrecision(item);
        }
        else if (node is JsonObject obj)
        {
            List<(string Key, string Value)>? exact = null;
            foreach (var (key, value) in obj)
            {
                var tokenField = key is "tokens" or "lifetime_tokens" or "account_tokens" or "total_tokens" or
                    "input_tokens" or "cached_input_tokens" or "output_tokens" or "reasoning_tokens" or "cache_write_tokens";
                if (key is "used_units" or "total_units")
                    tokenField = obj["unit"]?.GetValue<string>()?.ToLowerInvariant() is "token" or "tokens";
                if (tokenField && value is JsonValue number && number.TryGetValue<long>(out var amount) && amount > 9_007_199_254_740_991L)
                    (exact ??= []).Add((key + "_exact", amount.ToString(CultureInfo.InvariantCulture)));
                else PreserveTokenPrecision(value);
            }
            if (exact is not null)
                foreach (var (key, value) in exact) obj[key] = value;
        }
    }
    public AlertDecision? FindAction(string id){lock(decisionGate)return pending.GetValueOrDefault(id)??manualActions.GetValueOrDefault(id);}
    public Task<ActionResult> ExecuteConfirmedAsync(string id)=>RunManual(()=>ExecuteConfirmedCoreAsync(id));
    async Task<ActionResult> ExecuteConfirmedCoreAsync(string id)
    {
        AlertDecision? decision;lock(decisionGate){if(!pending.Remove(id,out decision))decision=manualActions.GetValueOrDefault(id);}
        if(decision?.SuggestedAction is null)return new("rejected","unknown","","动作已失效，请重新查看告警。");
        return await actions.ExecuteAsync(decision.SuggestedAction,decision,stopped.Token).ConfigureAwait(false);
    }
    public Task<IReadOnlyList<ActionResult>> TrimWorkingSetsAsync()=>RunManual(TrimWorkingSetsCoreAsync);
    async Task<IReadOnlyList<ActionResult>> TrimWorkingSetsCoreAsync()
    {
        const string action = "mem_trim";
        var decisions = manualActions.Values
            .Where(decision => decision.SuggestedAction == action)
            .DistinctBy(decision => SafetyPolicy.Normalize(decision.Target!)).ToArray();
        if (decisions.Length == 0) return [];
        var results = new List<ActionResult>(decisions.Length);
        foreach (var decision in decisions)
        {
            stopped.Token.ThrowIfCancellationRequested();
            results.Add(await actions.ExecuteAsync(action, decision, stopped.Token).ConfigureAwait(false));
        }
        return results;
    }

    public Task<ManualTrimReport> AccelerateMemoryAsync() => RunManual(AccelerateMemoryCoreAsync);

    async Task<ManualTrimReport> AccelerateMemoryCoreAsync()
    {
        var sample = monitor.ManualTrimIdleSnapshot;
        var before = NativeCounters.ReadTrimMemoryCounters();
        (int candidates, IReadOnlyList<ActionResult> results) = sample.HasRecentSamples
            ? await actions.TrimBackgroundAsync(sample.Rows, StillIdle, stopped.Token).ConfigureAwait(false) : (0, []);
        var attempted = results.Any(item => item.Status == "trimmed" || item.PrivateWorkingSetReductionBytes.HasValue);
        (long? AvailableBytes, long? CommitBytes) after = attempted ? NativeCounters.ReadTrimMemoryCounters() : (null, null);
        var report = new ManualTrimReport(results, after.AvailableBytes - before.AvailableBytes, candidates,
            after.CommitBytes - before.CommitBytes, sample.HasRecentSamples, sample.Rows.Count);
        var measured = results.Where(item => item.PrivateWorkingSetReductionBytes.HasValue).ToArray();
        var incomplete = results.Any(item => item.Status.StartsWith("degraded:", StringComparison.Ordinal) && item.Status != "degraded:frequency_cap");
        var checkedCount = results.Count(item => item.Status != "cancelled");
        var detail = sample.HasRecentSamples
            ? $"已存活五分钟、达到 {ManualTrimCandidates.MinimumWorkingSetMiB} MiB 且连续两段低活动 {sample.Rows.Count} 项，符合后台身份和策略 {candidates} 项，复核 {checkedCount} 项。"
            : "等待连续两段有效活动采样。";
        if (measured.Length > 0)
            detail += $"已测 {measured.Length} 项的专用工作集合计减少 {measured.Sum(item => item.PrivateWorkingSetReductionBytes!.Value) / NativeCounters.Mb:F1} MiB。";
        detail += "同期整机可用物理内存 " + FormatDelta(report.AvailableDeltaBytes) +
            "，提交量 " + FormatDelta(report.CommitDeltaBytes) + "。";
        try
        {
            Record(new(DateTimeOffset.UtcNow, "手动整理内存", detail, incomplete ? "warning" : "info", "action"));
        }
        catch (Microsoft.Data.Sqlite.SqliteException error)
        {
            WriteDiagnostic("手动整理结果", error.Message);
        }
        return report;

        bool StillIdle(ProcessIdentity process)
        {
            return monitor.ManualTrimIdleSnapshot.IsIdle(process);
        }

        static string FormatDelta(long? bytes) => bytes is { } change
            ? $"{change / NativeCounters.Mb:+0.0;-0.0;0.0} MiB" : "变化未知";
    }

    public Task<IReadOnlyList<ActionResult>> ToggleThrottleAsync()=>RunManual(ToggleThrottleCoreAsync);
    async Task<IReadOnlyList<ActionResult>> ToggleThrottleCoreAsync()
    {
        await throttleWorkflow.WaitAsync(stopped.Token).ConfigureAwait(false);
        try
        {
            var target=!Settings.ThrottleEnabled;
            new SettingsStore(directory).Update(saved => saved.ThrottleEnabled = target);
            Settings.ThrottleEnabled=target;Volatile.Write(ref nextThrottle,target?Clock+120:0);
            return target?await actions.ApplyThrottleAsync(stopped.Token).ConfigureAwait(false):await actions.RestoreThrottleAsync(stopped.Token).ConfigureAwait(false);
        }
        finally{throttleWorkflow.Release();}
    }
    public Task<IReadOnlyList<ActionResult>> ResetThrottleAsync()=>RunManual(ResetThrottleCoreAsync);
    async Task<IReadOnlyList<ActionResult>> ResetThrottleCoreAsync()
    {
        await throttleWorkflow.WaitAsync(stopped.Token).ConfigureAwait(false);
        try
        {
            var defaults=new RuntimeSettings().ThrottleRules;
            new SettingsStore(directory).Update(saved => saved.ThrottleRules = defaults);
            var result=(await actions.RestoreThrottleAsync(stopped.Token).ConfigureAwait(false)).ToList();Settings.ThrottleRules=defaults;
            Volatile.Write(ref nextThrottle,Clock+120);
            if(Settings.ThrottleEnabled&&!result.Any(x=>x.Status.StartsWith("degraded:")||x.Status.StartsWith("blocked:")))
                result.AddRange(await actions.ApplyThrottleAsync(stopped.Token).ConfigureAwait(false));
            return result;
        }
        finally{throttleWorkflow.Release();}
    }
    Task<T> RunManual<T>(Func<Task<T>> operation)
    {
        lock(lifecycleGate)
        {
            if(stopped.IsCancellationRequested)throw new InvalidOperationException("新版正在退出。");
            if(activeManual is{IsCompleted:false})throw new InvalidOperationException("已有操作在进行，请等待结果。");
            var task=Task.Run(operation);activeManual=task;return task;
        }
    }
    public Task<object> ImportLegacyAsync(string source)
    {lock(lifecycleGate){if(stopped.IsCancellationRequested)throw new InvalidOperationException("新版正在退出。");if(activeImport is{IsCompleted:false})throw new InvalidOperationException("已有历史导入在进行。");return activeImport=Task.Run(()=>{using var archive=new MonitorStore(Path.Combine(directory,"legacy.db"));return archive.ImportLegacy(source,stopped.Token);},stopped.Token);}}
    public void Record(RuntimeEvent value){lock(storeGate)store.AddEvent(value);}
    void RecordCommitLimit(RuntimeEvent value)
    {
        try { Record(value); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        { WriteDiagnostic("进程提交硬限", value.Text + " · " + error.Message); }
    }
    public SystemSnapshot CollectDiagnostic()=>monitor.Collect();
    public object Diagnostics()
    {
        using var process=Process.GetCurrentProcess();
        lock(failures)return new {timestamp=DateTimeOffset.UtcNow,version="0.2.0-replacement",sample=Volatile.Read(ref latest),ccSwitch=ccSwitch?.Latest,paused=Paused,muted=Muted,failures=new Dictionary<string,string>(failures),self=new {pid=Environment.ProcessId,privateBytes=process.PrivateMemorySize64,workingSet=process.WorkingSet64,handles=process.HandleCount,totalCpuSeconds=process.TotalProcessorTime.TotalSeconds}};
    }
    void WriteHeartbeat(DateTimeOffset timestamp)
    {using var process=Process.GetCurrentProcess();var path=Path.Combine(directory,"heartbeat.json");File.WriteAllText(path+".tmp",JsonSerializer.Serialize(new {pid=Environment.ProcessId,createdTicks=process.StartTime.ToUniversalTime().Ticks,timestamp,managedExecutable=Environment.ProcessPath,sampleSeconds=Settings.SampleSeconds,ccSwitch=ccSwitch?.Latest}),System.Text.Encoding.UTF8);File.Move(path+".tmp",path,true);}
    void WriteDiagnostic(string job,string message)
    {
        lock(lifecycleGate)
        {
            var path=Path.Combine(directory,"runtime-errors.jsonl");
            try{if(File.Exists(path)&&new FileInfo(path).Length>1024*1024)File.Move(path,path+".previous",true);File.AppendAllText(path,JsonSerializer.Serialize(new {timestamp=DateTimeOffset.UtcNow,job,message})+"\n",System.Text.Encoding.UTF8);}
            catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
    public Task StopAsync(){lock(lifecycleGate)return stopTask??=StopCoreAsync();}
    async Task StopCoreAsync()
    {
        stopped.Cancel();
        SetLiveNetworkEnabled(false);
        await liveNetworkTask.ConfigureAwait(false);
        foreach(var loop in loops)try{await loop.ConfigureAwait(false);}catch(OperationCanceledException){}
        stallIo.Dispose();
        if (stallWindow.Finish() is { } lastStall)
        {
            try { Record(lastStall); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            { WriteDiagnostic("卡顿现场", error.Message); }
        }
        evidence.Dispose();
        if(activeManual is not null)try{await activeManual.ConfigureAwait(false);}catch(OperationCanceledException){}catch(Exception error)when(error is not(OutOfMemoryException or StackOverflowException)){WriteDiagnostic("手动操作",error.Message);}
        if(activeImport is not null)try{await activeImport.ConfigureAwait(false);}catch(OperationCanceledException){}catch(Exception error)when(error is not(OutOfMemoryException or StackOverflowException)){WriteDiagnostic("历史导入",error.Message);}
        commitLimits.ReleaseAll();
        await actions.DisposeAsync().ConfigureAwait(false);
        await usage.DisposeAsync().ConfigureAwait(false);
        await additionalUsage.DisposeAsync().ConfigureAwait(false);
    }
    public string? GetKnownKimiCliLabel(string identity) => additionalUsage.GetKnownKimiCliLabel(identity);

    public async Task<KimiSubscriptionTarget?> GetKimiSubscriptionTargetAsync(string id)
    {
        if (id is not ("kimi-primary" or "kimi-secondary") && !KimiWebAccounts.IsAccountId(id)) return null;
        if (!KimiWebAccounts.IsAccountId(id)) await additionalUsage.RefreshAccountAsync(id, stopped.Token, onlyIfDue: true).ConfigureAwait(false);
        return additionalUsage.SubscriptionTarget(id);
    }

    public void Dispose(){StopAsync().GetAwaiter().GetResult();monitor.Dispose();store.Dispose();throttleWorkflow.Dispose();stopped.Dispose();}
}
