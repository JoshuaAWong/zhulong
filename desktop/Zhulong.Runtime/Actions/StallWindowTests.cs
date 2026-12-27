using System.Diagnostics;
using Zhulong.Core;
using Zhulong.Runtime.Collectors;

namespace Zhulong.Runtime.Actions;

public static partial class RuntimeSafetyTests
{
    static void CheckStallWindow(Action<bool,string> check, DateTimeOffset now)
    {
        CheckUssmPool(check, now);
        CheckUssmPressure(check, now);
        CheckTestBrowserOwner(check, now);
        CheckUssmLedger(check, now);
        var origin = Stopwatch.GetTimestamp() + 60 * Stopwatch.Frequency;
        long At(int seconds) => origin + seconds * Stopwatch.Frequency;
        var window = new StallWindow((tick, focus, maximum) => tick == At(0) && maximum == 765 && focus == At(0) + 450 * Stopwatch.Frequency / 1000 ? "测试进程证据。" : "");
        StallPoint Point(int seconds) => new(At(seconds), 10, 20, 9, new(127, now.AddMinutes(-2).UtcTicks),
            new(At(seconds), 221, [new(1, 12, 7, 3)]));
        for (var i = -45; i <= 0; i += 3) window.Observe(Point(i));
        window.Frame(At(0), now, StallWindow.FrameThresholdMs - 1);
        check(window.Finish() is null, "短帧不得生成卡顿现场");
        window.Frame(At(0), now, 410);
        window.Frame(At(0) + 450 * Stopwatch.Frequency / 1000, now.AddMilliseconds(450), 765);
        window.Frame(At(1), now.AddSeconds(1), 765);
        check(window.Mark(At(1), now.AddSeconds(1)).Contains("已有"), "连续标记必须合并在途窗口");
        for (var i = 3; i < 30; i += 3) window.Observe(Point(i));
        check(window.Ready is null, "后窗未满不得提前保存");
        window.Observe(Point(30));
        check(window.Ready is null, "等待尾段长帧和跟踪事件交付");
        window.Observe(Point(33));
        var ready = window.Ready!;
        check(ready.Timestamp == now && ready.Text.Contains("410 ms") && ready.Text.Contains("21 个读数") &&
              ready.Text.Contains("221.0 页/秒") && ready.Text.Contains("盘1") && ready.Text.Contains("PID 127"),
              "卡顿窗口应归于标记实际时刻并包含前后、分页、逐盘和前台证据");
        check(ready.Text.Contains("现场最大停顿 765 ms（相对标记 +450 ms）") && ready.Text.EndsWith("测试进程证据。"),
            "同一现场保留首次触发和最大停顿的最早时刻，取证仍以首次为准");
        check(ReferenceEquals(ready, window.Ready), "落库未确认时必须保留同一条记录重试");
        window.Saved(ready);
        window.Frame(At(100), now.AddSeconds(100), 600);
        check(window.Finish() is null, "自动长帧在冷却期内不应重复保存");
        window.Mark(At(120), now.AddSeconds(120));
        window.Observe(new(At(120), null, null, null, null, null));
        var sparse = window.Finish();
        check(sparse?.Text.Contains("手动标记") == true && sparse.Text.Contains("实际 1 个读数") &&
              sparse.Text.Contains("分页读入峰值 —") && sparse.Text.Contains("逐盘数据未取得") && !sparse.Text.Contains("盘1"),
              "退出时保留未满的手动窗口；过期和缺测数据不可变成零或沿用");
        check(sparse is not null && sparse.Text.Contains("现场最大停顿 600 ms（相对标记 -20000 ms）"),
            "手动标记覆盖此前冷却期内的长帧");
        var manual = new StallWindow((_, _, _) => throw new InvalidOperationException());
        manual.Frame(At(-31), now.AddSeconds(-31), 349);
        manual.Frame(At(-30), now.AddSeconds(-30), 180);
        manual.Mark(At(0), now);
        manual.Observe(Point(30));
        manual.Frame(At(30), now.AddSeconds(30), 240);
        manual.Frame(At(31), now.AddSeconds(31), 890);
        manual.Observe(Point(33));
        check(manual.Ready?.Text.Contains("现场最大停顿 240 ms（相对标记 +30000 ms）") == true &&
              manual.Ready.Text.Contains("进程取证失败"), "手动标记保留窗口内短帧，不引入窗口外的长帧，取证失败不丢现场");
        check(StallIoSampler.MeanMs(600000,0,3,0) == 20 && StallIoSampler.MeanMs(1,0,0,0) is null &&
              StallIoSampler.MeanMs(1,2,2,1) is null, "磁盘平均完成时间使用100ns和真实请求数，无请求或重置保留空值");
    }

    static void CheckUssmLedger(Action<bool,string> check, DateTimeOffset now)
    {
        var origin = Stopwatch.GetTimestamp();
        long At(int seconds) => origin + seconds * Stopwatch.Frequency;
        var created = now.AddMinutes(-5).ToFileTime();
        var writer = new UssmActor(10, 11, created, created, "writer.exe");
        var reader = new UssmActor(12, 13, created, created, "reader.exe");
        var reused = writer with { ThreadCreated = created + 1 };
        var ledger = new UssmLedger();
        void Send(long address, int seconds, UssmActor actor, bool allocate = false) =>
            ledger.Observe(new(At(seconds), address, 160, actor.Pid, actor.Tid, allocate), actor);

        for (var i = 1; i <= 3000; i++) Send(i, 0, writer, true);
        Send(5000, 10, reused, true);
        check(ledger.Retained(At(60))[writer] == 3000 && ledger.Retained(At(70))[reused] == 1,
            "同号不同创建时间的线程要分开，短期分配不算一分钟留存");
        Send(7000, 61, reader);
        for (var i = 1; i < 2000; i++) Send(i, 72, reader);
        check(ledger.Active == null, "不能跨十秒滚动窗口凑够释放阈值");
        Send(7001, 82, reader);
        check(ledger.Active is { Count: 2000, Unknown: 1 }, "跨采样边界达到两千笔，未见分配的标为未知");
        for (var i = 2000; i <= 3000; i++) Send(i, 83, reader);
        var batch = ledger.Finish(At(88));
        check(batch is { Count: 3001, OlderThanMinute: 3000 } && batch.Allocators[writer] == 3000 &&
            batch.Releasers[reader] == 3001 && ledger.Outstanding == 1 && ledger.Finish(At(89)) is null,
            "合并后续释放，区分分配与清理线程，不重复计数");
        Send(1, 90, reused, true);
        Send(1, 91, reader);
        check(ledger.Paired == 3001 && ledger.Freed == 3003, "地址复用后须按新生命周期配对");
        bool refused = false;
        try { Send(5000, 92, reused, true); }
        catch (InvalidDataException) { refused = true; }
        check(refused, "重复分配同一地址时不能继续做完整归因");
    }

    static void CheckUssmPool(Action<bool,string> check, DateTimeOffset now)
    {
        var data = new byte[88];
        data[0] = 2;
        check(UssmPool.Parse(data) is null, "没有 Ussm 标签时读数未知");
        "Ussm"u8.CopyTo(data.AsSpan(48));
        BitConverter.TryWriteBytes(data.AsSpan(52), 7000u);
        BitConverter.TryWriteBytes(data.AsSpan(56), 3000u);
        BitConverter.TryWriteBytes(data.AsSpan(64), 5UL << 30);
        var baseline = UssmPool.Parse(data);
        check(baseline == new UssmPool.Sample(7000, 3000, 4000, 5UL << 30) && UssmPool.Parse(data.AsSpan(0, 87)) is null,
            "按 x64 标签步长读取分页池完整计数与字节，截断不越界");

        var pool = new UssmPool();
        var metrics = new Dictionary<string, MetricValue>();
        var start = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        RuntimeEvent? Observe(int seconds, UssmPool.Sample? sample) =>
            pool.BeginSave(sample, start + seconds, 30, now.AddSeconds(seconds), metrics);
        check(Observe(0, baseline) is null && metrics.Count == 4 && metrics["ussm_outstanding"].Value == 4000,
            "首轮只记录水位，不报变化");
        pool.CompleteSave();
        check(Observe(30, new(8999, 4999, 4000, 640000)) is null &&
              Observe(60, new(9000, 5000, 4000, 640000)) is { Kind: "diagnostic" } delta && delta.Text.Contains("释放 2000 条"),
            "未写入的读数不能推进基线，分配抵消净变化也要记录大量释放");
        pool.CompleteSave();
        check(Observe(90, new(11000, 5000, 6000, 960000))?.Text.Contains("净变化 +2000 条") == true,
            "净增长达到边界单独记录");
        pool.CompleteSave();
        check(Observe(120, null) is null && metrics.Values.All(v => v.Value is null && v.State == "unavailable"),
            "缺测的四项指标不可记零");
        pool.CompleteSave();
        check(Observe(150, baseline) is null, "缺测恢复时重建基线");
        pool.CompleteSave();
        check(Observe(240, new(14000, 3000, 11000, 1760000)) is null, "长间隔不报突增");
        pool.CompleteSave();
        check(Observe(270, new(6900, 5200, 1700, 272000)) is null, "计数回退不报释放");
    }

    static void CheckUssmPressure(Action<bool,string> check, DateTimeOffset now)
    {
        var rules = new UssmPressure();
        var start = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        UssmPressure.Reading At(int step, uint count, uint freed = 0) =>
            rules.Observe(new(count + freed, freed, count, count * 160UL), start + step * 30, 30);
        for (int i = 0; i < 20; i++) check(At(i, 5000).Growth is null, "窗口未满时不拼凑十分钟增长");
        check(At(20, 15000) is { Growth: 10000, Reason: null, Elevated: false }, "一次突增只观察");
        check(At(21, 15000) is { Reason: not null, Elevated: true }, "两次到线触发一次复核");
        check(At(22, 15000) is { Reason: null, Elevated: true }, "同一波不重复通知");
        check(At(23, 0, 15000) is { Net: -15000, Freed: 15000, Elevated: false }, "回落后撤销处置许可");
        for (int i = 24; i < 46; i++) At(i, 0, 15000);
        check(At(46, 10001, 15000).Reason is null && At(47, 10001, 15000).Reason != null, "恢复十分钟后重新布防");
        check(At(50, 30000, 15000) is { Growth: null, Net: null, Elevated: false }, "漏采后不跨段处置");
        check(At(51, 13000) is { Growth: null, Freed: null }, "计数回退重新建立基线");
        check(rules.Observe(null, start + 1560, 30) == default, "标签不可读时没有处置许可");
        for (int i = 0; i < 20; i++) At(53 + i, 200000);
        check(At(73, 200000) is { Growth: 0, Elevated: true, Reason: not null } &&
              At(74, 200000).Reason is null, "启动时已积压也要复核一次");
        rules.Reset();
        check(!At(75, 250000).Elevated, "写入失败后不能沿用旧高位");

        var stamp = now.AddMinutes(-2).ToFileTime();
        var wps = new UssmActor(4511, 4512, stamp, stamp, "wps.exe");
        var old = wps with { Pid = 4513, Image = "old.exe" };
        int calls = 0;
        Dictionary<UssmActor, int> Inspect() => new()
        {
            [wps] = 3, [old with { ThreadCreated = stamp + calls++ }] = 4,
            [old with { Pid = 4514, ProcessCreated = null, Image = "unknown.exe" }] = 8
        };
        var review = new UssmReview("复核", 200000, start);
        check(review.Poll(start, now, Inspect) is null && review.Poll(start + 29, now, Inspect) is null && calls == 1,
            "复核不轮询桌面");
        var notice = review.Poll(start + 30, now, Inspect);
        check(notice is { Kind: "alert", Target: null } && notice.Text.Contains("wps.exe") && notice.Text.Contains("保存") &&
            !notice.Text.Contains("old.exe") && !notice.Text.Contains("unknown.exe") && calls == 2, "WPS 仅提醒，复用线程与不完整身份不归因");
        check(new UssmReview("复核", 1, start).Poll(start, now, () => null)!.Text.Contains("不完整") &&
              new UssmReview("复核", 1, start).Poll(start + 121, now, Inspect)!.Text.Contains("过期") && calls == 2,
            "枚举不完整或过期时保留未知");
    }

    static void CheckTestBrowserOwner(Action<bool,string> check, DateTimeOffset now)
    {
        var proof = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var path = Path.Combine(Path.GetTempPath(), "ZhulongTest-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(proof)));
        string[] args = ["chrome.exe", "--enable-automation", "--user-data-dir=" + path];
        check(TestBrowserOwner.Dedicated(args, proof) && !TestBrowserOwner.Dedicated(args, new byte[32]) &&
            !TestBrowserOwner.Dedicated([..args, "--user-data-dir=other"], proof) &&
            !TestBrowserOwner.Dedicated([..args, "--type=renderer"], proof) &&
            !TestBrowserOwner.Dedicated([args[0], args[2]], proof), "凭据、独占目录与自动化主进程缺一不可");
        var parent = new ProcessIdentity(2301, "node.exe", now.AddHours(-1).UtcTicks, 0, 0, "node.exe") { UserSid = "test" };
        var child = parent with { Pid = 2302, Name = "chrome.exe", CreatedTicks = now.AddMinutes(-10).UtcTicks,
            ExecutablePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe") };
        check(TestBrowserOwner.Allowed(parent, child) &&
            !TestBrowserOwner.Allowed(parent, child with { ProtectionReason = "foreground" }) &&
            !TestBrowserOwner.Allowed(parent, child with { UserSid = "another" }) &&
            !TestBrowserOwner.Allowed(parent, child with { Name = "wps.exe" }) &&
            !TestBrowserOwner.Allowed(parent, child with { ExecutablePath = "chrome.exe" }) &&
            !TestBrowserOwner.Allowed(parent, child with { Pid = Environment.ProcessId }) &&
            !TestBrowserOwner.Allowed(parent, child with { CreatedTicks = parent.CreatedTicks }),
            "前台、异账户、非浏览器、路径不明、自身与复用进程不得处置");
    }
}
