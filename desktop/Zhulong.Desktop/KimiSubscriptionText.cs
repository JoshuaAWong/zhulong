using System.Globalization;
using System.Text.Json;
using Zhulong.Runtime.Providers.AI;

namespace Zhulong.Desktop;

internal static class KimiSubscriptionText
{
    // 只传回总使用量及相邻月度重置时间；后续五小时、周、加油包面板均是边界。
    internal const string Script = """
        (() => {
          const unavailable = { state: "unavailable" }, login = { state: "login_required" };
          if (location.origin !== "https://www.kimi.com" ||
              !["/membership/subscription", "/settings/subscription"].includes(location.pathname) ||
              new URLSearchParams(location.search).get("tab") !== "quota" || !document.body) return unavailable;
          const visible = e => e?.getClientRects().length && e.checkVisibility({checkOpacity:true, checkVisibilityCSS:true});
          const loginPrompt = s => /扫码登录|手机号登录|验证码登录|登录\s*[／/]\s*注册|登录\s*Kimi|Sign in to Kimi/i.test(s);
          const dialogs = [...document.querySelectorAll('dialog[open],[role="dialog"],[aria-modal="true"]')].filter(visible);
          const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
          const labels = [];
          let text;
          while ((text = walker.nextNode())) {
            if (/^总使用量(?:\s|\d|$)/.test(text.nodeValue.trim()) && visible(text.parentElement)) labels.push(text.parentElement);
          }
          if (labels.length !== 1) {
            const prompts = [...document.querySelectorAll('button,[role="button"],h1,h2,h3')].filter(visible);
            return [...dialogs,...prompts].some(e => loginPrompt(e.innerText.trim())) ? login : unavailable;
          }
          const label = labels[0];
          for (const dialog of dialogs) {
            if (!dialog.contains(label)) return loginPrompt(dialog.innerText) ? login : unavailable;
          }
          const r = label.getBoundingClientRect();
          const x = (Math.max(0,r.left) + Math.min(innerWidth,r.right))/2, y = (Math.max(0,r.top) + Math.min(innerHeight,r.bottom))/2;
          if (x >= 0 && x < innerWidth && y >= 0 && y < innerHeight) {
            const top = document.elementFromPoint(x,y);
            if (top && !label.contains(top) && !top.contains(label)) return unavailable;
          }
          for (let box = label; box && box !== document.body; box = box.parentElement) {
            const contents = box.innerText;
            if (contents.length > 8000) break;
            const start = contents.indexOf("总使用量");
            if (start < 0) continue;
            const section = contents.slice(start).split(/(?:5\s*小时|7\s*天|周)\s*用量|加油包|下次自动续费/, 1)[0];
            const pct = /^总使用量\s*(?:查看明细\s*)?(\d+(?:\.\d+)?)\s*%/.exec(section);
            const stamps = [...section.matchAll(/(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})\s*后重置/g)];
            if (pct && stamps.length === 1 && Number(pct[1]) <= 100)
              return { state: "ok", used: Number(pct[1]), reset: stamps[0][1].replace(/\s+/g," ") };
          }
          return unavailable;
        })()
        """;

    internal static KimiSubscriptionReading Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("state", out var state)) return new("unavailable");
        if (state.ValueEquals("login_required")) return new("login_required");
        if (!state.ValueEquals("ok") || !root.TryGetProperty("used", out var used) || used.ValueKind != JsonValueKind.Number ||
            !used.TryGetDouble(out var pct) || pct is < 0 or > 100 || !root.TryGetProperty("reset", out var reset) ||
            reset.ValueKind != JsonValueKind.String || !DateTimeOffset.TryParseExact(reset.GetString(), "yyyy-MM-dd HH:mm",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time)) return new("unavailable");
        return new("ok", pct, time);
    }
}
