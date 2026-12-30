using Zhulong.Runtime.Collectors;

namespace Zhulong.Runtime.Rules;

// 只由守护循环推进。暂停、错误和身份变化都不能拼接成三次缺失。
internal sealed class CcSwitchRecoveryPolicy
{
    CcSwitchSample? armed;
    int misses;
    double seen, verifyUntil;
    internal bool Fresh(double now) => armed != null && now - seen <= 300;
    internal void Reset() { armed = null; misses = 0; }
    internal void Interrupted() => misses = 0;

    internal string Observe(CcSwitchSample sample, double now, bool allowed,
        Func<CcSwitchSample, string?> findCrash, out string? proof)
    {
        proof = null;
        if (!allowed) { Reset(); return sample.State; }
        if (sample.State == "healthy")
        {
            armed = sample;
            seen = now;
            misses = 0;
            return sample.State;
        }
        if (sample.State != "missing")
        {
            misses = 0;
            if (sample.Pid != armed?.Pid || sample.Born != armed.Born) Reset();
            return sample.State;
        }
        if (armed == null) return "absent-unarmed";
        if (!Fresh(now)) { Reset(); return "expired"; }
        if (++misses < 3) return "missing";
        proof = findCrash(armed);
        return proof == null ? "absent-no-crash" : "recover";
    }

    internal void Launched(double now) { Reset(); verifyUntil = now + 90; }
    internal string? Verify(CcSwitchSample sample, double now)
    {
        if (verifyUntil == 0 || (sample.State != "healthy" && now < verifyUntil)) return null;
        verifyUntil = 0;
        return sample.State == "healthy" ? "verified" : "verification-failed";
    }
}
