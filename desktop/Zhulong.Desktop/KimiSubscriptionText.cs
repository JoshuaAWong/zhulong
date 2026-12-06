using System.Globalization;
using System.Text.Json;
using Zhulong.Runtime.Providers.AI;

namespace Zhulong.Desktop;

internal static class KimiSubscriptionText
{
    // 按可见标题划分额度区，只传回各自的比例、重置时间及页面所在时区。
    internal const string Script = """
        (() => {
          const unavailable = { state: "unavailable" }, login = { state: "login_required" };
          if (location.origin !== "https://www.kimi.com" ||
              !["/membership/subscription", "/settings/subscription"].includes(location.pathname) ||
              new URLSearchParams(location.search).get("tab") !== "quota" || !document.body) return unavailable;
          const visible = e => e?.getClientRects().length && e.checkVisibility({checkOpacity:true, checkVisibilityCSS:true});
          const dialogs = [...document.querySelectorAll('dialog[open],[role="dialog"],[aria-modal="true"]')].filter(visible);
          const loginPrompt = /扫码登录|手机号登录|验证码登录|登录\s*[／/]\s*注册|登录\s*Kimi|Sign in to Kimi/i;
          const prompts = [...document.querySelectorAll('button,[role="button"],h1,h2,h3')].filter(visible);
          if (dialogs.some(e=>loginPrompt.test(e.innerText)) || prompts.some(e=>loginPrompt.test(e.innerText))) return login;
          // 官网的取消续订告知可挡在有效额度前；只识别已核实的文案和按钮，不操作页面。
          let notice;
          const dismiss = prompts.filter(e=>e.matches('button,[role="button"]') && e.innerText.trim()==="我知道了");
          if (dismiss.length===1) {
            for(let box=dismiss[0].parentElement;box && box!==document.body;box=box.parentElement) {
              const text=box.innerText.trim();
              if(text.length>350) break;
              if(/^已取消自动续订\s*订阅将于/.test(text) && text.includes("到期前权益不受影响") && text.endsWith("我知道了") &&
                 !loginPrompt.test(text) && ![...box.querySelectorAll('button,[role="button"],input,a[href]')].some(e=>visible(e) && e!==dismiss[0])) notice=box;
            }
          }
          const headings = { month: /总使用量/, fiveHour: /5\s*小时\s*用量/, week: /7\s*天\s*用量/ };
          const boundaries = /总使用量|(?:5\s*小时|7\s*天|周)\s*用量|(?:额度)?加油包|下次自动续费|用量进度/;
          const labels = {month:new Set(),fiveHour:new Set(),week:new Set()};
          const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
          let line;
          while ((line = walker.nextNode())) {
            if (!/^(?:总使用量|5|7)/.test(line.nodeValue.trim())) continue;
            let el = line.parentElement;
            if (!(el instanceof HTMLElement) || !visible(el)) continue;
            // 数字与标题偶有不同的行内标签。
            if (/^[57]$/.test(el.innerText.trim()) && el.parentElement) el=el.parentElement;
            const text = el.innerText.trimStart();
            for(const [key,heading] of Object.entries(headings))
              if(text.search(heading)===0) labels[key].add(el);
          }
          function uncovered(el) {
            if(dialogs.some(d=>!d.contains(el) && !notice?.contains(d))) return false;
            const r=el.getBoundingClientRect();
            if(r.right<=0 || r.bottom<=0 || r.left>=innerWidth || r.top>=innerHeight) return true;
            const hit=document.elementFromPoint((Math.max(0,r.left)+Math.min(innerWidth,r.right))/2,(Math.max(0,r.top)+Math.min(innerHeight,r.bottom))/2);
            return !!hit && (el.contains(hit) || hit.contains(el) || notice?.contains(hit));
          }
          function section(key,el) {
            const values={};
            const amount = key === "month" ? /^\s*(?:查看明细\s*)?(\d+(?:\.\d+)?)\s*%/ : /^\s*Code\s*(\d+(?:\.\d+)?)\s*%/i;
            for(let box=el;box;box=box.parentElement) {
              const text=box.innerText;
              if(!text || text.length>8000) break;
              const title=headings[key].exec(text);
              if(!title) continue;
              const area=text.slice(title.index+title[0].length).split(boundaries,1)[0];
              const pct=amount.exec(area);
              if(pct && +pct[1]<=100) values.used=+pct[1];
              const dates=[...area.matchAll(/(?<![\d-])((?:\d{4}-)?\d{2}-\d{2}\s+\d{2}:\d{2})\s*后重置/g)];
              if(dates.length===1 && (key!=="month" || /^\d{4}-/.test(dates[0][1]))) values.reset=dates[0][1].replace(/\s+/g," ");
              if(values.used!==undefined && values.reset) break;
            }
            return Object.keys(values).length ? values : null;
          }
          const result={state:"ok",zone:Intl.DateTimeFormat().resolvedOptions().timeZone};
          let found=false;
          for(const [key,els] of Object.entries(labels)) {
            if(els.size!==1) continue;
            const el=[...els][0];
            // 分区加载中时跳过该分区，其余分区继续检查。
            if(el.closest('[aria-busy="true"]')) continue;
            if(!uncovered(el)) return unavailable;
            const data=section(key,el);
            if(data){result[key]=data;found=true;}
          }
          return found ? result : unavailable;
        })()
        """;

    internal static KimiSubscriptionReading Parse(string json, DateTimeOffset? observedAt = null)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("state", out var state) ||
            state.ValueKind != JsonValueKind.String) return new("unavailable");
        if (state.ValueEquals("login_required")) return new("login_required");
        if (!state.ValueEquals("ok")) return new("unavailable");
        var zone = TimeZoneInfo.Local;
        if (root.TryGetProperty("zone", out var region) && region.ValueKind == JsonValueKind.String)
            TimeZoneInfo.TryFindSystemTimeZoneById(region.GetString()!, out zone);
        var now = observedAt ?? DateTimeOffset.UtcNow;
        var monthly = Read(root.TryGetProperty("month", out var month) ? month : root, null);
        var five = root.TryGetProperty("fiveHour", out var shortWindow) ? Read(shortWindow, TimeSpan.FromHours(5)) : null;
        var week = root.TryGetProperty("week", out var longWindow) ? Read(longWindow, TimeSpan.FromDays(7)) : null;
        return monthly is null && five is null && week is null ? new("unavailable") :
            new("ok", monthly?.UsedPercent, monthly?.ResetsAt, five, week);

        KimiSubscriptionWindow? Read(JsonElement window, TimeSpan? duration)
        {
            if (window.ValueKind != JsonValueKind.Object) return null;
            double? percent = window.TryGetProperty("used", out var used) && used.ValueKind == JsonValueKind.Number &&
                used.TryGetDouble(out var number) && number is >= 0 and <= 100 ? number : null;
            var reset = window.TryGetProperty("reset", out var stamp) && stamp.ValueKind == JsonValueKind.String &&
                zone is not null ? Reset(stamp.GetString()!, zone, now, duration) : null;
            return percent.HasValue || reset.HasValue ? new(percent, reset) : null;
        }
    }

    static DateTimeOffset? Reset(string text, TimeZoneInfo zone, DateTimeOffset now, TimeSpan? duration)
    {
        DateTimeOffset? At(string full)
        {
            if (!DateTime.TryParseExact(full, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var civil) ||
                zone.IsInvalidTime(civil) || zone.IsAmbiguousTime(civil)) return null;
            return new DateTimeOffset(civil, zone.GetUtcOffset(civil));
        }
        if (text.Length == 16) return At(text);
        if (duration is null || text.Length != 11) return null;
        var localYear = TimeZoneInfo.ConvertTime(now, zone).Year;
        // 无年份的小窗只接受一个窗口跨度内的相邻日期，保留刚到期的结果，避免跨年误报一年。
        for (var year = localYear - 1; year <= localYear + 1; year++)
        {
            var candidate = At(year.ToString("D4", CultureInfo.InvariantCulture) + "-" + text);
            if (candidate is { } date && (date - now).Duration() <= duration.Value + TimeSpan.FromMinutes(1)) return date;
        }
        return null;
    }
}
