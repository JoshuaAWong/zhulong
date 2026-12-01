using System.Diagnostics;
using Zhulong.Runtime.Collectors;

namespace Zhulong.Runtime.Actions;

public static partial class RuntimeSafetyTests
{
    static void CheckStallWindow(Action<bool,string> check, DateTimeOffset now)
    {
        var origin = Stopwatch.GetTimestamp() + 60 * Stopwatch.Frequency;
        long At(int seconds) => origin + seconds * Stopwatch.Frequency;
        var window = new StallWindow();
        StallPoint Point(int seconds) => new(At(seconds), 10, 20, 9, new(127, now.AddMinutes(-2).UtcTicks),
            new(At(seconds), 221, [new(1, 12, 7, 3)]));
        for (var i = -45; i <= 0; i += 3) window.Observe(Point(i));
        window.Frame(At(0), now, StallWindow.FrameThresholdMs - 1);
        check(window.Finish() is null, "短帧不得生成卡顿现场");
        window.Frame(At(0), now, 410);
        check(window.Mark(At(1), now.AddSeconds(1)).Contains("已有"), "连续标记必须合并在途窗口");
        for (var i = 3; i < 30; i += 3) window.Observe(Point(i));
        check(window.Ready is null, "后窗未满不得提前保存");
        window.Observe(Point(30));
        var ready = window.Ready!;
        check(ready.Timestamp == now && ready.Text.Contains("410 ms") && ready.Text.Contains("21 个读数") &&
              ready.Text.Contains("221.0 页/秒") && ready.Text.Contains("盘1") && ready.Text.Contains("PID 127"),
              "卡顿窗口应归于标记实际时刻并包含前后、分页、逐盘和前台证据");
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
        check(StallIoSampler.MeanMs(600000,0,3,0) == 20 && StallIoSampler.MeanMs(1,0,0,0) is null &&
              StallIoSampler.MeanMs(1,2,2,1) is null, "磁盘平均完成时间使用100ns和真实请求数，无请求或重置保留空值");
    }
}
