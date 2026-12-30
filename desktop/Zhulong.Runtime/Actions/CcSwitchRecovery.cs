using System.Diagnostics;
using Zhulong.Core;
using Zhulong.Runtime.Collectors;

namespace Zhulong.Runtime.Actions;

public sealed partial class ActionCoordinator
{
    // 只供内置守护调用。目标和启动参数固定，不允许网页、通用动作或配置传入路径。
    internal Task<ActionResult> RecoverCcSwitchAsync(string proof, Func<bool> eligible,
        CancellationToken stop, Func<bool>? missing = null, Func<int>? launch = null)
    {
        const string action = "cc_switch_recovery", target = "cc-switch.exe";
        missing ??= CcSwitchProbe.Missing;
        launch ??= StartCcSwitch;
        return ExecuteGuardedAsync(action, target, token =>
        {
            bool Allowed() => settings.CcSwitch == CcSwitchMode.Recover &&
                !token.IsCancellationRequested && eligible();
            Task<ActionResult> Result(string status, string? detail = null) =>
                Task.FromResult(new ActionResult(status, action, target, detail ?? proof));
            if (!Allowed() || !missing()) return Result("cancelled");
            if (!state.Readable) return Result("degraded:accounting_unavailable");
            if (OverLimit(action, target, 3, 3600)) return Result("hour-limit");
            if (OverLimit(action, target, 1, 180)) return Result("cooldown");
            // 先记尝试再启动，失败也计入限额。记账异常由协调器捕获，禁止启动。
            Record(action, target);
            if (!missing() || !Allowed()) return Result("cancelled");
            int pid = launch();
            return Result("ok", $"{proof}，已请求启动 PID {pid}，等待健康验证");
        }, stop);
    }

    static int StartCcSwitch()
    {
        using var child = Process.Start(new ProcessStartInfo(CcSwitchProbe.Image)
        {
            WorkingDirectory = Path.GetDirectoryName(CcSwitchProbe.Image)!,
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        });
        return child?.Id ?? throw new InvalidOperationException("CC Switch 启动失败");
    }
}
