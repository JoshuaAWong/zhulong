using Zhulong.Core;
using Zhulong.Runtime.Collectors;
using Zhulong.Runtime.Rules;

namespace Zhulong.Runtime.Actions;

public static partial class RuntimeSafetyTests
{
    static async Task CheckCcSwitchAsync(Action<bool, string> check)
    {
        var good = new CcSwitchSample("healthy", 123, DateTime.UtcNow.ToFileTimeUtc(), 123, 200);
        var missing = new CcSwitchSample("missing");
        var policy = new CcSwitchRecoveryPolicy();
        string xml = $"""
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System><EventRecordID>10</EventRecordID></System>
              <EventData><Data Name="AppPath">{System.Security.SecurityElement.Escape(CcSwitchProbe.Image)}</Data>
              <Data Name="ProcessId">0x7b</Data><Data Name="ProcessCreationTime">0x{good.Born:x}</Data>
              <Data Name="ExceptionCode">c0000374</Data></EventData>
            </Event>
            """;
        string? Find(CcSwitchSample expected) => CcSwitchCrash.Match(xml, expected);
        string See(CcSwitchSample sample, double at, bool allow = true) =>
            policy.Observe(sample, at, allow, Find, out _);
        check(Find(good)?.Contains("c0000374") == true, "崩溃证据应能匹配十六进制创建时间");
        check(Find(good with { Pid = 124 }) == null && Find(good with { Born = good.Born + 1 }) == null,
            "不得接受其他实例的崩溃");
        check(CcSwitchCrash.Match(xml.Replace("cc-switch.exe", "other.exe"), good) == null, "错误路径不能作为证据");
        check(See(missing, 0) == "absent-unarmed", "从未健康不启动");
        check(See(good, 1) == "healthy", "先建立基线");
        check(See(good with { State = "live-unhealthy", Http = 429 }, 5) == "live-unhealthy", "活着不重启");
        check(See(missing, 20) == "missing", "首次缺失");
        check(See(missing, 40) == "missing", "两次缺失");
        check(policy.Observe(missing, 60, true, _ => null, out _) == "absent-no-crash", "正常退出不重启");
        check(See(missing, 80) == "recover", "三次以上缺失且证据匹配");
        policy.Launched(80);
        check(See(missing, 100) == "absent-unarmed", "同一崩溃不得重复执行");
        check(policy.Verify(missing, 169) == null && policy.Verify(missing, 170) == "verification-failed",
            "到期仍未恢复");
        policy.Launched(180);
        check(policy.Verify(good, 200) == "verified" && policy.Verify(good, 210) == null, "验证成功只记录一次");
        See(good, 220);
        check(See(missing, 521) == "expired", "超过五分钟拒绝");
        See(good, 530, false);
        check(See(missing, 550) == "absent-unarmed", "仅监控不留待办");
        See(good, 600);
        See(missing, 620);
        See(missing, 640);
        policy.Interrupted();
        check(See(missing, 660) == "missing", "探测失败中断连续缺失");
        See(missing, 680, false);
        check(See(missing, 700) == "absent-unarmed", "暂停后须重新建立基线");
        See(good, 720);
        See(new("other-instance"), 740);
        check(See(missing, 760) == "absent-unarmed", "遇到其他实例解除基线");

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using (var store = new Storage.MonitorStore(Path.Combine(directory.FullName, "monitor.db")))
            {
                var start = DateTimeOffset.UtcNow;
                foreach (int minutes in new[] { -1, 0, 1 })
                    store.AddEvent(new(start.AddMinutes(minutes), "恢复", "测试", "info"));
                check(store.CountEvents("恢复", start, start.AddMinutes(1)) == 1, "日计数应包含起点、排除终点");
            }
            var file = Path.Combine(directory.FullName, "actions.json");
            double clock = 0;
            var origin = DateTimeOffset.UtcNow;
            int launches = 0;
            var settings = new RuntimeSettings { CcSwitch = CcSwitchMode.Monitor };
            ActionCoordinator Open() => new(settings, statePath: file, monotonic: () => clock,
                utcNow: () => origin.AddSeconds(clock));
            Task<ActionResult> Run(ActionCoordinator a, Func<bool>? allowed = null, Func<bool>? absent = null) =>
                a.RecoverCcSwitchAsync("模拟", allowed ?? (() => true), default, absent ?? (() => true), () => ++launches);
            await using (var a = Open())
            {
                check((await Run(a)).Status == "cancelled", "仅监控禁止启动");
                settings.CcSwitch = CcSwitchMode.Recover;
                check((await Run(a, absent: () => false)).Status == "cancelled", "端口占用取消");
                check((await Run(a, () => false)).Status == "cancelled", "暂停取消启动");
                check((await Run(a)).Status == "ok" && launches == 1, "独立授权仅调用替身一次");
                clock = 179;
                check((await Run(a)).Status == "cooldown", "冷却期拒绝");
            }
            await using (var a = Open())
            {
                check((await Run(a)).Status == "cooldown", "跨重启冷却");
                clock = 180;
                int reads = 0;
                check((await Run(a, absent: () => ++reads == 1)).Status == "cancelled" && launches == 1,
                    "启动前端口或进程重新出现");
                clock = 360;
                check((await Run(a)).Status == "ok", "冷却后可执行");
                clock = 540;
                check((await Run(a)).Status == "hour-limit" && launches == 2, "每小时最多三次尝试");
            }
            File.WriteAllText(file, "{", System.Text.Encoding.UTF8);
            await using var broken = Open();
            check((await Run(broken)).Status == "degraded:accounting_unavailable" && launches == 2,
                "动作历史损坏禁止启动");
        }
        finally { directory.Delete(true); }
    }
}
