using System.Diagnostics;
using Zhulong.Runtime.Collectors;

namespace Zhulong.Runtime.Actions;

public static partial class RuntimeSafetyTests
{
    static void CheckStallReclaim(Action<bool, string> check)
    {
        const long mib = 1024 * 1024;
        long origin = Stopwatch.GetTimestamp() + 60 * Stopwatch.Frequency;
        long At(int seconds) => origin + seconds * Stopwatch.Frequency;
        Dictionary<int, StallReclaim.Reading> Frame(int drop = 0, int commit = 0, int generation = 1) => new()
        {
            [11] = new(1, (120 - drop) * mib, (150 - commit) * mib, 100, "first.exe"),
            [12] = new(1, (90 - drop / 2) * mib, (160 - commit) * mib, 200, "second.exe"),
            [13] = new(generation, 40 * mib, 45 * mib, drop * 10000L, "svchost.exe")
        };
        int queries = 0;
        int Service() { queries++; return 13; }

        using var reclaim = new StallReclaim();
        reclaim.Observe(At(-4), Frame(), Service);
        check(reclaim.Describe(origin, null).Contains("缺少"), "不能将单次工作集快照解释为没有回收");
        reclaim.Observe(At(-1), Frame(80, 75), Service);
        check(queries == 0 && reclaim.Describe(origin, null).Contains("未见"), "提交同步下降不计工作集裁剪且不查询服务");
        reclaim.Observe(At(2), Frame(), Service);
        reclaim.Observe(At(5), Frame(90), Service);
        string full = reclaim.Describe(origin, 400);
        check(queries == 1 && full.Contains("2 个存活进程") && full.Contains("135 MiB") &&
              full.Contains("first.exe PID 11") && full.Contains("second.exe PID 12") &&
              full.Contains("SysMain 宿主 PID 13") && full.Contains("90 ms") && full.Contains("无法确定回收发起者"),
            "批量收缩列出受影响者，服务 CPU 增量只作同期证据");
        var fresh = Frame();
        fresh[11] = fresh[11] with { Created = 2, WorkingSet = 20 * mib };
        fresh.Remove(12);
        reclaim.Observe(At(8), Frame(), Service);
        reclaim.Observe(At(11), fresh, Service);
        check(!reclaim.Describe(At(10), null).Contains("100 MiB"), "相邻快照复用同一 PID 的新进程不参与差分");
        reclaim.Observe(At(14), Frame(90), Service);
        check(queries == 1, "退出和进程编号复用不能触发服务查询");
        reclaim.Observe(At(17), Frame(), Service);
        reclaim.Observe(At(20), Frame(40, generation: 2), Service);
        string near = reclaim.Describe(At(18), null);
        check(near.Contains("60 MiB") && !near.Contains("SysMain"), "优先标记附近的收缩，服务宿主编号复用时不推断 CPU");
        check(reclaim.Describe(At(49), null).Contains("缺少"), "越过前窗边界的差分不可用");
        reclaim.Observe(At(55), Frame(), Service);
        reclaim.Observe(At(58), null, Service);
        reclaim.Observe(At(61), Frame(80), Service);
        check(reclaim.Describe(At(60), null).Contains("缺少"), "采样失败或间断须丢弃旧基线");
        reclaim.Observe(At(64), Frame(), Service);
        reclaim.Observe(At(67), Frame(50), () => 0);
        string noService = reclaim.Describe(At(66), null);
        check(noService.Contains("75 MiB") && !noService.Contains("SysMain"), "无服务查询权限也保留工作集变化");
        reclaim.Observe(At(70), Frame(), Service);
        var single = Frame();
        single[11] = single[11] with { WorkingSet = 40 * mib };
        reclaim.Observe(At(73), single, Service);
        string isolated = reclaim.Describe(At(72), 400);
        check(isolated.Contains("1 个存活进程") && !isolated.Contains("second.exe") && queries == 2,
            "单进程收缩与批量回收区分，不查询服务也不沿用之前的受影响者");
    }
}
