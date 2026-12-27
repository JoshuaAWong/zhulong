using System.Diagnostics;
using Zhulong.Runtime.Collectors;

namespace Zhulong.Runtime.Actions;

public static partial class RuntimeSafetyTests
{
    static void CheckStallEvidence(Action<bool, string> check)
    {
        long ms = Stopwatch.Frequency / 1000, t = Stopwatch.GetTimestamp() + 90 * Stopwatch.Frequency;
        using var evidence = new StallEvidence();
        evidence.Trimmed(t, "白名单应用.exe");
        check(evidence.Describe(t, t, null).Contains("烛龙已执行整理") &&
            !evidence.Describe(t + 31 * Stopwatch.Frequency, t, null).Contains("白名单应用"),
            "自身已执行的工作集整理只在对应现场显示");
        var data = new StallLedger();
        var app = new StallLedger.Actor(23, "前一进程.exe");
        var reused = new StallLedger.Actor(23, "后一进程.exe");
        var peer = new StallLedger.Actor(42, "同桌面.exe");
        var empty = data.Describe(t, t, null, false, false);
        check(empty.Contains("未提供界面锁") && empty.Contains("未提供换出") && empty.Contains("未观测到读入"),
            "来源缺测不能当作零读入或无持锁");
        data.Lock(t + 810 * ms, 90 * ms, app, false);
        data.Lock(t + 811 * ms, 79 * ms, peer, true);
        data.Lock(t + 8000 * ms, 300 * ms, peer, false);
        data.OutSwap(t - 400 * ms, peer, app, 237);
        data.Fault(t + 800 * ms, app, 4096);
        data.Fault(t + 810 * ms, app, 8192);
        data.Fault(t + 812 * ms, reused, 4096);
        data.Fault(t - 10000 * ms, peer, 32768);
        data.Fault(t - 32000 * ms, peer, 65536);
        var text = data.Describe(t, t + 450 * ms, 765, true, true);
        check(text.Contains("前一进程.exe PID 23 持锁 90") && text.Contains("重叠 90") &&
            text.Contains("同桌面.exe PID 42 等待 79"), "优先最大停顿同期的持锁，等待者与持锁者分开");
        check(text.Contains("前一进程.exe PID 23 12 KiB、后一进程.exe PID 23 4 KiB") &&
            text.Contains("同桌面.exe PID 42 32 KiB") && !text.Contains("96 KiB"),
            "读入按进程生存期区分，近端和全窗独立，不包括窗外");
        check(text.Contains("目标 前一进程.exe PID 23") && text.Contains("处理 237 页") && text.Contains("未必是发起者"),
            "工作集换出区分记录进程和目标");
        check(data.Describe(t, t, 375, true, true).Contains("未与最大停顿重叠"), "错开的持锁不能解释停顿");
        for (int i = 0; i < 40; i++) data.Fault(t, new(100 + i, "突发"), 4096);
        check(data.Describe(t, t, null, true, true).Contains("达到容量上限"), "过载时明确标记不完整");
        check(!data.Describe(t + 75 * Stopwatch.Frequency, t + 75 * Stopwatch.Frequency, null, true, true)
            .Contains("前一进程"), "旧窗口不得串入新现场");
    }
}
