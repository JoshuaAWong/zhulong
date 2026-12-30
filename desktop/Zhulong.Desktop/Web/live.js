"use strict";
// 独立桌面数据层：只通过受限宿主桥读取新版数据，不连接旧面板。
(async () => {
  await KimiCard.dashboardReady;
  const nativeBridge = window.chrome?.webview;
  const bridge = nativeBridge || window.zhulongPortalBridge;
  const cardOnly = location.hash === "#usage-card";
  const windowControls = document.querySelector("#windowControls");
  function setWindowMode(value) {
    const maximized = value === "maximized";
    root.dataset.windowState = maximized ? "maximized" : "normal";
    const button = windowControls?.querySelector("[data-window-command='toggle-maximize']");
    if (button) {
      const label = maximized ? "还原窗口" : "最大化";
      button.setAttribute("aria-label", label);
      button.title = label;
    }
  }
  function windowCommand(command) {
    if (nativeBridge && token) nativeBridge.postMessage({ kind: "window-command", token, command });
  }
  function initWindowControls() {
    if (!nativeBridge || !windowControls) return;
    const drag = $(".window-drag");
    windowControls.addEventListener("click", event => {
      const command = event.target.closest("[data-window-command]")?.dataset.windowCommand;
      if (command) windowCommand(command);
    });
    let start;
    drag.addEventListener("pointerdown", event => {
      if (root.dataset.nativeDrag !== "true" && event.isPrimary && event.button === 0) start = [event.clientX, event.clientY];
    });
    drag.addEventListener("pointermove", event => {
      if (!start || !(event.buttons & 1) || Math.hypot(event.clientX - start[0], event.clientY - start[1]) < 4) return;
      start = null;
      windowCommand("drag");
    });
    ["pointerup", "pointerleave", "pointercancel"].forEach(type => drag.addEventListener(type, () => start = null));
    drag.addEventListener("dblclick", () => { if (root.dataset.nativeDrag !== "true") windowCommand("toggle-maximize"); });
  }

  const pending = new Map(), histories = new Map();
  let token = null, sequence = 0, refreshTimer = null, quotaTimer = null;
  let latest = null, liveReadout = null, usage = null, lastUsageRead = 0, usageBusy = false;
  let usagePushVersion = 0, backgroundKimi = null;
  let kimiRefreshProgress = "";
  let deferredUsageText = null;
  let health = null, eventHours = 24, actionBusy = false;
  let quotaRows = [], chartCleanup = null;
  const kimiAccountTones = [];
  function clearChartHover() { chartCleanup?.(); chartCleanup = null; }
  const number = (value, digits = 1) => Number.isFinite(value) ? value.toLocaleString("zh-CN", { maximumFractionDigits: digits }) : "—";
  const percentText = value => Number.isFinite(value) ? number(value) + "%" : "未知";
  const date = value => value && Number.isFinite(Date.parse(value)) ? new Date(value).toLocaleString("zh-CN", { hour12: false }) : "未知";
  const text = (selector, value) => { const node = $(selector); if (node) node.textContent = value; };
  function node(tag, value, className) {
    const result = document.createElement(tag);
    if (value !== undefined) result.textContent = value;
    if (className) result.className = className;
    return result;
  }
  const kimiProvider = value => value?.provider_reports?.find(provider => provider.tool === "kimi");
  const mergeKimiProvider = (value, kimi) => ({
    ...value, provider_reports: [kimi, ...(value?.provider_reports || []).filter(provider => provider.tool !== "kimi")]
  });
  function request(api, parameters = {}) {
    if (!bridge || !token) return Promise.reject(new Error("桌面数据桥尚未就绪"));
    const id = ++sequence;
    return new Promise((resolve, reject) => {
      // 网页账号遇到凭据过期会先续期再重读，也可能等候另一笔设置查询。
      const timeoutMs = ["refresh-kimi-account", "poll-kimi-account"].includes(api) ? 90000 : 20000;
      const timer = api === "action" ? null : setTimeout(() => { pending.delete(id); reject(new Error("读取超时")); }, timeoutMs);
      pending.set(id, { api, resolve, reject, timer, backgroundKimi });
      bridge.postMessage({ kind: "query", id, token, api, ...parameters });
    });
  }
  function receiveQuery(message) {
    const item = pending.get(message?.id);
    if (!item) return;
    clearTimeout(item.timer); pending.delete(message.id);
    if (message.error) { item.reject(new Error(message.error)); return; }
    const result = message.result;
    // 已在途中读取的缓存响应可能落后于新推送，以新推送保留最新的 Kimi 信息。
    const behindPush = item.api === "usage" && backgroundKimi && item.backgroundKimi !== backgroundKimi && kimiProvider(result);
    item.resolve(behindPush ? mergeKimiProvider(result, backgroundKimi) : result);
  }
  function cancelPending() {
    for (const [id, item] of pending) {
      clearTimeout(item.timer); item.reject(new Error("页面已暂停")); pending.delete(id);
    }
  }
  const quotaSection = node("section", undefined, "panel live-quota");
  const toolNames = { codex: "Codex", kimi: "Kimi Code", zcode: "GLM（ZCode）", deepseek: "DeepSeek" };
  const kimiQuotaPeriods = ["monthTotal", "limit7d", "limit5h"];
  let selectedTool = cardOnly ? "kimi" : "codex";
  const tokenUnitKey = "zhulong-token-units";
  const tokenUnits = { chinese: [[100_000_000n, "亿"], [10_000n, "万"]], international: [[1_000_000_000n, "B"], [1_000_000n, "M"]] };
  const tokenUnitPicker = node("select");
  tokenUnitPicker.id = "tokenUnitPicker";
  for (const [value, label] of [["chinese", "万 / 亿"], ["international", "B / M"]]) {
    const option = node("option", label);
    option.value = value;
    tokenUnitPicker.append(option);
  }
  try { if (localStorage.getItem(tokenUnitKey) === "international") tokenUnitPicker.value = "international"; } catch { /* 存储不可用时沿用默认单位。 */ }
  const groupDigits = digits => digits.replace(/\B(?=(\d{3})+(?!\d))/g, ",");
  const tokenQuota = unit => /^tokens?$/i.test(unit);
  const usageStatus = node("p", "等待读取本机记录", "fine-print live-usage-status");
  usageStatus.setAttribute("role", "status");
  let previousInkLevels = new Map();
  const quotaInkObserver = new IntersectionObserver(entries => {
    for (const { target, isIntersecting } of entries) {
      target.toggleAttribute("data-in-view", isIntersecting);
      if (!isIntersecting) continue;
      const from = target.dataset.inkFrom;
      delete target.dataset.inkFrom;
      if (from !== undefined && !document.hidden && document.documentElement.dataset.motion === "on") {
        target.firstElementChild.animate(
          [{ width: from + "%" }, { width: target.dataset.inkLevel + "%" }],
          { duration: 480, easing: "ease-out" });
      }
    }
  });
  if (cardOnly) {
    KimiCard.openWindow(bridge, quotaSection, usageStatus, value => {
      quotaInkObserver.disconnect();
      quotaRows = [];
      kimiAccountTones.length = 0;
      renderProviderUsage(value?.provider_reports?.find(provider => provider.tool === "kimi"));
    }, countdown, request, message => {
      if (message?.kind === "init") token = message.token;
      else if (message?.kind === "kimi-quota-updated") backgroundKimi = kimiProvider(message.value) || backgroundKimi;
      else if (message?.kind === "usage-updated") backgroundKimi = null;
      else receiveQuery(message);
    });
    return;
  }
  let hostVisible = true, activePage = null, refreshVersion = 0, refreshingVersion = null, historyVersion = 0;
  const panelVisible = () => hostVisible && !document.hidden;
  function applyKimiProvider(kimi) {
    if (kimi) applyUsage(mergeKimiProvider({ report: null, ...usage }, kimi));
  }
  const pollKimi = KimiCard.quotaPolling(request, value => applyKimiProvider(kimiProvider(value)),
    error => { usageStatus.textContent = "Kimi 额度更新失败：" + error.message; }, true);
  function kimiPanelVisible() {
    return nativeBridge && token && panelVisible() && selectedTool === "kimi" && !$("#usage").hidden;
  }
  function syncKimiPolling(restart = false) {
    pollKimi(Boolean(kimiPanelVisible()), restart);
  }
  function status(value) { text(".sample-time", value); $(".sample-time").title = value; }
  let sentTheme;
  function syncWindowTheme() {
    const theme = root.dataset.theme;
    if (!["light","dark"].includes(theme) || theme === sentTheme) return;
    try { localStorage.setItem("zhulong-panel-theme", theme); } catch { /* 存储不可用时只同步本次窗口。 */ }
    if (!nativeBridge || !token) return;
    nativeBridge.postMessage({ kind: "theme", token, theme });
    sentTheme = theme;
  }
  if (nativeBridge && typeof MutationObserver === "function") {
    new MutationObserver(syncWindowTheme).observe(root, { attributes: true, attributeFilter: ["data-theme"] });
  }
  const desktopFrameGap = "desktop_frame_gap_ms";
  const historyHours = { "1h": 1, "24h": 24, "7d": 168, "30d": 720 };
  const metricsByName = {
    [desktopFrameGap]: ["桌面帧间隔", "桌面连续提交时的最长间隔，数值越高表示提交停顿越久", "ms"],
    ussm_outstanding: ["Ussm 存量", "全机分页池中尚未释放的条数，无法直接归到某个进程", "条"],
    ussm_net: ["Ussm 区间净增", "相邻采样的存量变化，负数表示回落", "条"],
    ussm_released: ["Ussm 区间释放", "相邻采样之间释放的条数，历史曲线按时间段取均值", "条"],
    ussm_growth_10m: ["Ussm 十分钟净增", "连续两次达到一万条时复核隐藏窗口，结果见事件与处置记录", "条"],
    pagefile_used_gb: ["分页文件已用", "分页文件承载的内存，结合提交水位观察", "GB"],
    pagefile_total_gb: ["分页文件总量", "Windows 报告的分页文件容量", "GB"],
    cpu_max_core: ["单核峰值", "最繁忙逻辑核心，区别于整机平均占用", "%"],
    io_read_mb_s: ["磁盘读取", "全部磁盘读取吞吐，不代表活动时间占比", "MB/s"],
    io_write_mb_s: ["磁盘写入", "全部磁盘写入吞吐，不代表活动时间占比", "MB/s"],
    net_down_mb_s: ["网络下载", "网络下行速率", "MB/s"],
    net_up_mb_s: ["网络上传", "网络上行速率", "MB/s"],
    ping_gw_ms: ["网关延迟", "本机到网关的往返时间", "ms"],
    ping_net_ms: ["外网延迟", "配置目标的往返时间", "ms"],
    ping_jitter_ms: ["网络抖动", "连续探测的延迟变化", "ms"],
    gpu_temp: ["显卡温度", "当前显卡温度", "°C"],
    gpu_util: ["显卡利用率", "显卡计算负载", "%"],
    gpu_mem_used: ["显存已用", "当前显卡显存使用量", "GB"],
    gpu_mem_total: ["显存总量", "当前显卡显存容量", "GB"],
    disk_total_gb: ["磁盘总容量", "被采集磁盘的容量合计", "GB"],
    disk_free_gb: ["磁盘可用容量", "被采集磁盘剩余空间", "GB"],
    disk_temp_c: ["磁盘温度", "可读磁盘传感器的最高温度", "°C"],
    disk_used_percent: ["磁盘空间占比", "已用空间占比，不是磁盘活动时间", "%"]
  };
  const metric = name => latest?.metrics?.[name];
  const sampledAt = item => item?.sampledAt || latest?.timestamp;
  function thermalReading(item, fallbackTime) {
    const stamp = Date.parse(item?.sampledAt || fallbackTime);
    const stale = item?.state === "stale" || Number.isFinite(stamp) && Date.now() - stamp > 180000;
    const valid = !stale && (!item?.state || item.state === "ok") && Number.isFinite(item?.value) && Number.isFinite(stamp);
    const hot = valid && Number.isFinite(item.highTemperatureC) && item.value >= item.highTemperatureC;
    const state = stale ? "已过期" : valid ? (hot ? "高温" : "正常") : item?.state === "timeout" ? "读取超时" :
      !item || item.state === "not_sampled" ? "等待读数" : "无可用读数";
    return { valid, hot, state };
  }
  function isOldSample(stamp) {
    const interval = Number.isFinite(health?.sampleSeconds) && health.sampleSeconds > 0 ? health.sampleSeconds : 30;
    return Number.isFinite(stamp) && Date.now() - stamp > Math.max(90, interval * 3) * 1000;
  }
  function sampleState(item) {
    if (item?.state && item.state !== "ok") return item.state === "stale" ? "旧采样" : "暂无有效值";
    if (!Number.isFinite(item?.value)) return "未知";
    return isOldSample(Date.parse(sampledAt(item))) ? "旧采样" : "有效";
  }
  function metricText(name, digits = 1) {
    const item = metric(name), info = metricsByName[name];
    const suffix = sampleState(item) === "有效" ? "" : sampleState(item) === "旧采样" ? "（旧）" : "（未知）";
    const value = ["有效", "旧采样"].includes(sampleState(item)) ? item?.value : null;
    return number(value, digits) + " " + (item?.unit || info?.[2] || "") + suffix;
  }
  function newestReadout() {
    if (liveReadout && !(Date.parse(latest?.timestamp) > Date.parse(liveReadout.timestamp))) return liveReadout;
    return latest;
  }
  function describeMetric(name) {
    const readout = newestReadout();
    if (name === "commit") return { title: "提交内存", meaning: "系统承诺提供的内存，与物理内存分开观察", value: latest?.commitUsedGb, unit: "GB", plotUnit: "%", percent: latest?.commitPercent, at: latest?.timestamp };
    if (name === "physical") return { title: "物理内存", meaning: "当前驻留物理内存的占用", value: readout?.memoryUsedGb, unit: "GB", plotUnit: "%", percent: readout?.memoryPercent, at: readout?.timestamp };
    if (name === "cpu") return { title: "处理器", meaning: "整机 CPU，按所有逻辑核心归一为 0–100%", value: readout?.cpuPercent, unit: "%", plotUnit: "%", percent: readout?.cpuPercent, at: readout?.timestamp };
    const item = metric(name), info = metricsByName[name] || [name, "系统指标", ""];
    return { title: info[0], meaning: item?.label ? info[1] + " · " + item.label : info[1], value: ["有效", "旧采样"].includes(sampleState(item)) ? item?.value : null, unit: item?.unit || info[2], plotUnit: item?.unit || info[2], at: sampledAt(item), state: sampleState(item), peak: name === desktopFrameGap };
  }
  ranges["1h"] = { label: "过去 1 小时" };
  const oneHour = node("button", "1 小时");
  oneHour.type = "button"; oneHour.dataset.range = "1h";
  oneHour.setAttribute("aria-pressed", "false");
  $(".range-switch").prepend(oneHour);
  const moreMetrics = node("select", undefined, "live-metric-select");
  moreMetrics.setAttribute("aria-label", "选择更多历史指标");
  const defaultMetric = node("option", "更多指标"); defaultMetric.value = ""; moreMetrics.append(defaultMetric);
  Object.entries(metricsByName).forEach(([key, info]) => { const option = node("option", info[0]); option.value = key; moreMetrics.append(option); });
  $(".metric-tabs").after(moreMetrics);
  moreMetrics.addEventListener("change", () => {
    if (!moreMetrics.value) return;
    currentMetric = moreMetrics.value;
    if (currentMetric === desktopFrameGap) { currentRange = "1h"; markButtons("[data-range]", "range", currentRange); }
    markButtons("[data-metric]", "metric", currentMetric); renderChart();
    readHistory();
  });
  const rankGroup = $(".ranking [data-rank]").parentElement;
  rankGroup.querySelector("[data-rank='memory']").textContent = "提交";
  const growthRank = node("button", "增长");
  growthRank.dataset.rank = "growth"; growthRank.type = "button"; growthRank.setAttribute("aria-pressed", "false");
  rankGroup.insertBefore(growthRank, rankGroup.querySelector("[data-rank='cpu']"));
  const ioRank = node("button", "I/O"); ioRank.dataset.rank = "io"; ioRank.setAttribute("aria-pressed", "false"); rankGroup.append(ioRank);
  const growthKey = item => String(item.pid) + ":" + String(item.createdTicks);
  const growthName = item => item.name || "未知进程";
  const growthStale = () => isOldSample(Date.parse(latest?.timestamp));
  const growthRows = () => latest?.commitGrowth?.state === "ready" && !growthStale() ? latest.commitGrowth.rows : [];
  const detailDialog = $("#detailDialog");
  let selectedGrowth = null;
  detailDialog.addEventListener("close", () => { selectedGrowth = null; delete detailDialog.dataset.growth; });
  function growthAdvice(name) {
    if (/^mumu/i.test(name)) return "保留正在使用的模拟器实例。先在闲置实例内保存进度，再从多开管理器关闭这些实例。";
    if (/^zenlesszonezero/i.test(name)) return "正在玩的《绝区零》可以继续保留。等游戏结束、确认进度保存后，可从游戏菜单正常退出。";
    if (/^hyphelper(?:\.exe)?$/i.test(name)) return "先完成当前游戏或下载。任务结束后可从启动器菜单正常退出，再按需启动。";
    return "先在应用内结束闲置任务，或使用应用提供的内存释放选项。若仍持续上升，保存工作后从应用菜单正常退出。";
  }
  function describeGrowth(item) {
    const name = growthName(item);
    return {
      title: name,
      text: "PID " + item.pid + "。在 " + number(item.minutes) + " 分钟内私有提交增加 " + number(item.growthGb, 2) + " GB，当前 " +
        number(item.commitGb, 2) + " GB。采样中有 " + item.increasingIntervals + " 段上升。最后采样于 " + date(latest?.timestamp) + "。",
      note: "持续增长是排查线索，结合当时的应用任务判断原因。" + growthAdvice(name) +
        "随后按 PID 复核提交占用。整理内存针对物理工作集，提交需要由应用释放。"
    };
  }
  const commitAdviceLink = node("button", undefined, "text-button live-commit-advice-link");
  commitAdviceLink.type = "button";
  commitAdviceLink.hidden = true;
  $(".hero-description").after(commitAdviceLink);
  commitAdviceLink.addEventListener("click", () => {
    const search = $("#processSearch");
    search.value = "";
    const rank = rankGroup.querySelector(`[data-rank='${commitAdviceLink.dataset.openRank}']`);
    rank.click();
    rank.focus();
  });

  function commitAdvice(value) {
    const { commitUsedGb: used, commitLimitGb: limit } = value;
    const headroom = Number.isFinite(limit) && Number.isFinite(used)
      ? "剩余提交额度 " + number(Math.max(0, limit - used)) + " GB。" : "";
    const growing = growthRows()[0];
    if (growing) {
      const name = growthName(growing);
      return {
        rank: "growth",
        text: headroom + name + " 在 " + number(growing.minutes) + " 分钟内私有提交增加 " +
          number(growing.growthGb, 2) + " GB。" + growthAdvice(name)
      };
    }
    const contributor = processes.reduce((highest, item) =>
      Number.isFinite(item.memory) && (!highest || item.memory > highest.memory) ? item : highest, null);
    const evidence = value.commitGrowth?.state === "ready" ? "近期未发现符合条件的持续增长。" : "连续增长证据暂不足。";
    const highest = contributor ? "当前已采集进程中，" + contributor.name + " 的提交量最高（" +
      number(contributor.memory, 2) + " GB）。" : "";
    return { rank: "memory", text: headroom + evidence + highest + "先保存工作并正常退出确认闲置的应用，保留正在使用的游戏和模拟器。" };
  }

  function renderCommitVerdict() {
    const percent = latest?.commitPercent;
    const valid = Number.isFinite(percent);
    const stale = growthStale();
    const high = valid && !stale && percent >= (health?.commitEnter ?? 85);
    const state = !valid ? ["候", "等待采样"] : stale ? ["候", "等待新样本"] : high ? ["慎", "提交水位偏高"] :
      health?.paused ? ["候", "处置已暂停"] : ["安", "当前平稳"];
    const advice = high ? commitAdvice(latest) : null;
    $(".hero").classList.toggle("needs-attention", !!(advice || stale || latest?.error || health?.paused));
    text(".verdict-character", state[0]); text(".verdict h2", state[1]);
    text(".hero-description", advice?.text || (stale ? "采样已过期，等待最新读数后再判断。" : latest?.error ||
      (health?.paused ? "自动处置已暂停，采样、告警与历史记录继续。" : "关注资源变化，处置结果会另行留档。")));
    commitAdviceLink.hidden = !advice;
    if (advice) {
      commitAdviceLink.dataset.openRank = advice.rank;
      commitAdviceLink.textContent = advice.rank === "growth" ? "查看增长进程" : "查看提交内存排行";
    }
  }
  function refreshGrowthDetail() {
    if (!selectedGrowth || !detailDialog.open) return;
    const item = growthRows().find(row => growthKey(row) === selectedGrowth);
    const detail = item ? describeGrowth(item) : {
      text: "当前采样已无法确认这条增长记录。",
      note: "返回增长榜查看新样本。"
    };
    const [evidence, advice] = $("#detailContent").children;
    evidence.textContent = detail.text;
    advice.textContent = detail.note;
  }
  // 增长只认同一进程实例的连续观察结果。提交榜未收录的增长记录仍可查看。
  function processRow(list, item, growth, max) {
    const growing = currentRank === "growth";
    const button = node("button", undefined, "process" + (growing ? " live-growth-process" : ""));
    button.type = "button";
    if (growing) button.dataset.commitGrowth = growthKey(growth);
    else button.dataset.process = String(processes.indexOf(item));
    const name = item?.name || growthName(growth);
    button.title = name + " · PID " + (item || growth).pid + (item ? " · 工作集 " + number(item.workingSet, 2) + " GB" : "") +
      (growth ? " · 观察 " + number(growth.minutes) + " 分钟" : "");
    const label = node("span", undefined, "process-top");
    label.append(node("span", name.slice(0, 1), "process-icon"), node("span", name, "process-name"));
    if (item) label.append(node("small", "PID " + item.pid + " · 工作集 " + number(item.workingSet, 2) + " GB", "live-process-meta"));
    button.append(label);
    for (const [key, value, unit] of [
      ["memory", item?.memory ?? growth?.commitGb, "GB"], ["growth", growth?.growthGb, "GB"],
      ["cpu", item?.cpu, "%"], ["io", item?.io, "MB/s"]
    ]) {
      const known = Number.isFinite(value);
      const cell = node("span", (known && key === "growth" && value > 0 ? "+" : "") +
        number(value, key === "memory" || key === "growth" ? 2 : 1), "process-value");
      if (known) cell.append(node("small", unit));
      if (key === currentRank) {
        cell.classList.add("rank-value");
        if (known && max > 0) cell.style.setProperty("--share", Math.min(100, value / max * 100) + "%");
      }
      button.append(cell);
    }
    button.append(node("span", "›", "row-arrow"));
    list.append(button);
  }
  function renderCommitGrowth(list, search) {
    const growth = latest?.commitGrowth;
    text(".ranking .section-subtitle", "私有提交持续增长");
    text("#rankUnit", "按净增长量排序 · 点击查看证据和建议");
    const candidates = growthRows();
    const rows = candidates.filter(item => growthName(item).toLowerCase().includes(search)).slice(0, 5);
    if (!rows.length) {
      let reason = "正在积累同一进程的连续采样。";
      if (growthStale()) reason = "采样已过期，等待新样本。";
      else if (growth?.state === "ready") reason = candidates.length ? "当前没有匹配进程。" : "本窗口未发现符合条件的持续增长进程。";
      else if (growth?.state === "unavailable" || (latest && !growth)) reason = "进程增长数据暂不可用。";
      else if (Number.isFinite(growth?.windowMinutes)) reason = "正在积累采样，至少连续观察 " + number(growth.windowMinutes) + " 分钟。";
      list.append(node("p", reason, "fine-print live-empty"));
      return;
    }
    for (const growth of rows) {
      const item = processes.find(row => row.createdTicks != null && growthKey(row) === growthKey(growth));
      processRow(list, item, growth, rows[0].growthGb);
    }
  }
  const originalProcesses = renderProcesses;
  $("#processSearch").removeEventListener("input", originalProcesses);
  renderProcesses = function () {
    const search = $("#processSearch").value.trim().toLowerCase();
    const list = $("#processList"); list.replaceChildren();
    if (currentRank === "growth") { renderCommitGrowth(list, search); return; }
    const rows = processes.filter(item => item.name.toLowerCase().includes(search))
      .sort((a, b) => (Number.isFinite(b[currentRank]) ? b[currentRank] : -1) - (Number.isFinite(a[currentRank]) ? a[currentRank] : -1)).slice(0, 5);
    const candidates = growthRows();
    for (const item of rows) {
      const growth = item.createdTicks == null ? null : candidates.find(row => growthKey(row) === growthKey(item));
      processRow(list, item, growth, rows[0][currentRank]);
    }
    if (!rows.length) list.append(node("p", latest ? "当前没有匹配进程" : "等待首次采集", "fine-print live-empty"));
    const meaning = { memory: "单进程提交内存，GB", cpu: "单进程整机归一化 CPU，0–100%", io: "单进程读写吞吐合计，MB/s" }[currentRank];
    text("#rankUnit", meaning + " · 未知或无持续增长记录显示 —");
    text(".ranking .section-subtitle", "当前" + { memory: "提交内存", cpu: "CPU", io: "读写吞吐" }[currentRank] + "最高的5个单进程");
  };
  $("#processSearch").addEventListener("input", renderProcesses);
  document.addEventListener("click", event => {
    const growth = event.target.closest("[data-commit-growth]");
    if (growth) {
      event.stopImmediatePropagation();
      const item = growthRows().find(row => growthKey(row) === growth.dataset.commitGrowth);
      if (!item) { renderProcesses(); return; }
      selectedGrowth = growth.dataset.commitGrowth;
      detailDialog.dataset.growth = "";
      showDetail(describeGrowth(item));
      return;
    }
    const button = event.target.closest("[data-process]");
    if (!button) return;
    event.stopImmediatePropagation();
    const item = processes[Number(button.dataset.process)];
    if (item) showDetail({ title: item.name,
      text: "PID " + item.pid + "；提交 " + number(item.memory, 2) + " GB；工作集 " + number(item.workingSet, 2) + " GB；整机 CPU " + number(item.cpu) + "%；读取 " + number(item.read) + " / 写入 " + number(item.write) + " MB/s。",
      note: (item.path ? "路径：" + item.path + "。" : "路径暂不可读。") + "采样于 " + date(latest?.timestamp) + "。进程处置需经过白名单和原生确认。" });
  }, true);
  // 已存的卡顿现场是 StallWindow 生成的文本。这里只筛选摘要，未知格式保留在详情中。
  function stallReport(item) {
    if (item.title !== "卡顿现场") return null;
    const parts = (item.text || "").split("。").map(s => s.trim()).filter(Boolean);
    const trigger = parts[0]?.match(/^(?:交互桌面呈现间隔 ([\d.]+) ms|手动标记)$/);
    let caption = trigger?.[1] ? "帧间隔 " + trigger[1] + " ms" : trigger?.[0] || "";
    if (trigger) parts.shift();
    const rows = [], peaks = new Map();
    let minFree = Infinity;
    // 单次峰值只作为查看线索，不代替持续告警，也不据此判定卡顿原因。
    function high(label, raw, limit, unit) {
      if (Number(raw) >= limit && Number(raw) > (peaks.get(label)?.value ?? -1))
        peaks.set(label, { value: Number(raw), score: Number(raw) / limit, text: label + " " + raw + unit });
    }
    for (const part of parts) {
      const maximum = trigger && part.match(/^现场最大停顿 (\d+) ms（相对标记 ([+-]?\d+) ms）$/);
      if (maximum) {
        const first = trigger[1] ? "首次 " + trigger[1] + " ms" : trigger[0];
        caption = first + " · 最大 " + maximum[1] + " ms";
        rows.push(["最大停顿", maximum[1] + " ms　相对标记 " + maximum[2] + " ms"]);
        continue;
      }
      if (part.startsWith("各采样区间平均耗时和瞬时队列的峰值：")) {
        for (const disk of part.split("：")[1].split("；")) {
          const m = disk.match(/^盘(\d+) 读 ([\d.]+|—) \/ 写 ([\d.]+|—) ms，队列 (\d+)$/);
          if (!m) { rows.push(["磁盘", disk]); continue; }
          const [, id, read, write, queue] = m, name = "盘 " + id;
          high(name + " 读取", read, 50, " ms");
          high(name + " 写入", write, 50, " ms");
          high(name + " 队列", queue, 4, "");
          rows.push([name + " 峰值", "读 " + read + " ms　写 " + write + " ms　队列 " + queue]);
        }
        continue;
      }
      const evidence = part.match(/^(取证范围|界面锁|硬缺页读入|现场读入|工作集换出|进程取证) (.+)$/);
      if (evidence) { rows.push([evidence[1], evidence[2]]); continue; }
      if (part.startsWith("工作集") || part.startsWith("同期 SysMain") || part.startsWith("仅凭快照")) {
        rows.push(["工作集", part]); continue;
      }
      const phase = part.match(/^(最近读数（[^）]+）|标记[前后]峰值)\s*(CPU .+)$/);
      const top = part.match(/^([\d:]+) 完整采样 (CPU|I\/O)首位 (.+) ([\d.]+) (%|MB\/s)$/);
      const paging = part.match(/^分页读入峰值 ([\d.]+|—) 页\/秒$/);
      if (phase) {
        const [metrics, foreground] = phase[2].split("，前台 ");
        high("CPU", metrics.match(/^CPU ([\d.]+)%/)?.[1], 70, "%");
        high("最忙核", metrics.match(/最忙核 ([\d.]+)%/)?.[1], 95, "%");
        const free = metrics.match(/可用(?:物理)?内存 ([\d.]+) GiB/);
        if (free) minFree = Math.min(minFree, Number(free[1]));
        rows.push([phase[1], metrics.replace(/[，、]/g, "　")]);
        if (foreground) rows.push(["前台", foreground]);
      } else if (top) {
        const [, time, metric, name, value, unit] = top;
        const suffix = unit === "%" ? "%" : " MB/s";
        high(name + " " + metric, value, metric === "CPU" ? 20 : 100, suffix);
        rows.push([metric + " 首位", name + "　" + value + suffix + "　完整采样 " + time]);
      } else if (paging) {
        high("分页读入", paging[1], 5000, " 页/秒");
        rows.push(["分页读入峰值", paging[1] + " 页/秒"]);
      } else if (part.startsWith("标记前还出现过 ")) {
        rows.push(["此前前台", part.slice("标记前还出现过 ".length).replaceAll("、", "\n")]);
      } else if (part.startsWith("覆盖 ")) rows.push(["实际覆盖", part.slice(3)]);
      else rows.push([part.startsWith("标记前后") ? "采样范围" : "记录", part]);
    }
    const highlights = Array.from(peaks.values())
      .sort((a, b) => b.score - a.score || (a.text < b.text ? -1 : a.text > b.text ? 1 : 0))
      .map(p => p.text);
    if (minFree <= 2) highlights.unshift("可用内存仅 " + minFree + " GiB");
    return { caption, rows, highlights };
  }
  function stallDetails(report, item, open) {
    const details = node("details", undefined, "stall-details");
    details.dataset.stamp = item.timestamp;
    const summary = node("summary");
    summary.append(node("strong", item.title));
    if (report.caption) summary.append(node("span", report.caption, "stall-gap"));
    for (const text of report.highlights) summary.append(node("span", text, "stall-high"));
    details.append(summary);
    function fill() {
      const grid = node("dl");
      for (const [label, value] of report.rows) grid.append(node("dt", label), node("dd", value));
      details.append(grid);
    }
    if (open) { fill(); details.open = true; }
    else details.addEventListener("toggle", fill, { once: true });
    return details;
  }
  renderEvents = function (filter = "all") {
    const list = $("#eventList");
    const expanded = new Set(all("#eventList .stall-details[open]").map(el => el.dataset.stamp));
    list.replaceChildren();
    events.filter(item => filter === "all" || item.level === filter).forEach(item => {
      const article = node("article", undefined, "event-item");
      article.append(node("time", date(item.timestamp)), node("span", item.level === "error" ? "警" : item.level === "warning" ? "慎" : "记", "small-seal"));
      const copy = node("div"), report = stallReport(item);
      if (report?.rows.length) copy.append(stallDetails(report, item, expanded.has(String(item.timestamp))));
      else copy.append(node("h3", item.title), node("p", item.text));
      article.append(copy); list.append(article);
    });
    if (!list.children.length) list.append(node("p", "当前范围没有观察事件", "live-empty"));
  };
  function svgElement(tag, attributes) {
    const result = document.createElementNS("http://www.w3.org/2000/svg", tag);
    Object.entries(attributes).forEach(([key, value]) => result.setAttribute(key, String(value)));
    return result;
  }
  const chartStats = node("div", undefined, "live-chart-stats");
  $(".chart-head").before(chartStats);
  const wideButton = node("button");
  wideButton.type = "button";
  wideButton.dataset.wide = "";
  wideButton.setAttribute("aria-controls", "chartContainer");
  const wideIcon = svgElement("svg", { viewBox: "0 0 24 24", "aria-hidden": true });
  const corners = svgElement("path", {});
  wideIcon.append(corners); wideButton.append(wideIcon);
  $(".trend-panel .section-heading").append(wideButton);
  function setWide(wide) {
    $("#overview").classList.toggle("wide-trend", wide);
    wideButton.title = wide ? "收起趋势图" : "展开趋势图";
    wideButton.setAttribute("aria-label", wideButton.title);
    wideButton.setAttribute("aria-expanded", String(wide));
    corners.setAttribute("d", wide ? "M3 9h6V3m6 0v6h6M3 15h6v6m6 0v-6h6" : "M3 9V3h6m6 0h6v6M3 15v6h6m6 0h6v-6");
  }
  setWide(false);
  wideButton.addEventListener("click", () => {
    setWide(wideButton.getAttribute("aria-expanded") !== "true");
    $(".trend-panel").scrollIntoView({ block: "nearest" });
  });
  const bucketNote = description => description.peak
    ? "每段取最高值，时间为峰值发生时刻。"
    : "每段取均值，时间为段内最近记录，不作插值。";
  function markPeak(svg, box, points, description) {
    const valid = points.filter(item => item.y !== null);
    if (!valid.length) return;
    const peak = valid.reduce((best, item) => item.point.value > best.point.value ? item : best);
    const mean = valid.reduce((sum, item) => sum + item.point.value, 0) / valid.length;
    const low = Math.min(...valid.map(item => item.point.value));
    const format = value => number(value, 2) + description.plotUnit;
    const note = bucketNote(description) + "统计仅计入 " + valid.length + " 个有效历史点，各点等权。";
    chartStats.title = note;
    for (const [name, value] of [["平均", mean], ["最低", low], ["峰值", peak.point.value]]) {
      const label = node("span", name + " ");
      label.append(node("b", format(value))); chartStats.append(label);
    }
    svg.append(svgElement("path", { class: "live-peak-line", d: "M" + peak.x + " " + peak.y + "V168" }));
    const time = new Date(peak.point.timestamp).toLocaleTimeString("zh-CN", { hour12: false, hour: "2-digit", minute: "2-digit" });
    const button = node("button", undefined, "live-peak");
    button.type = "button"; button.dataset.peak = "";
    button.style.left = peak.x / 6.2 + "%"; button.style.top = peak.y / 2 + "%";
    const tag = node("span", time + "　" + format(peak.point.value));
    // 顶部高点旁排，给图外的统计行留出空间。
    if (peak.y < 60) {
      tag.style.bottom = "auto";
      tag.style.left = peak.x < 310 ? "100%" : "auto";
      if (peak.x >= 310) tag.style.right = "100%";
    } else tag.style.transform = "translateX(-" + peak.x / 6.2 + "%)";
    button.append(tag); box.append(button);
    button.title = "查看峰值详情";
    button.setAttribute("aria-label", button.title + "，" + date(peak.point.timestamp) + "，" + format(peak.point.value));
    button.addEventListener("click", () => showDetail({
      title: description.title + "趋势峰值",
      text: ranges[currentRange].label + "，图中最高点为 " + number(peak.point.value, 6) + description.plotUnit + "，记录时间 " + date(peak.point.timestamp) + "。",
      note
    }));
  }
  function bindChartHover(svg, box, points, description, left) {
    if (!points.length) return;
    const cursor = svgElement("g", { class: "live-history-crosshair", visibility: "hidden" });
    const vertical = svgElement("path", {}), horizontal = svgElement("path", {}), dot = svgElement("circle", { r: 3 });
    cursor.append(vertical, horizontal, dot); svg.append(cursor);
    const tooltip = node("div", undefined, "live-history-tooltip"); tooltip.hidden = true; tooltip.setAttribute("role", "tooltip"); box.append(tooltip);
    let selected = null, index = points.length - 1;
    const reading = hit => (Number.isFinite(hit.point.value) ? number(hit.point.value, 6) + " " + description.plotUnit : "暂无有效值") + "\n" + date(hit.point.timestamp);
    svg.setAttribute("role", "slider"); svg.setAttribute("tabindex", "0");
    svg.setAttribute("aria-valuemin", "0"); svg.setAttribute("aria-valuemax", String(index));
    svg.setAttribute("aria-valuenow", String(index)); svg.setAttribute("aria-valuetext", reading(points[index]));
    function hide() { cursor.setAttribute("visibility", "hidden"); tooltip.hidden = true; selected = null; }
    function move(event) {
      const matrix = svg.getScreenCTM();
      if (!matrix || !points.length) { hide(); return; }
      const position = new DOMPoint(event.clientX, event.clientY).matrixTransform(matrix.inverse());
      if (!Number.isFinite(position.x) || !Number.isFinite(position.y) || position.x < left || position.x > 602 || position.y < 20 || position.y > 168) { hide(); return; }
      const hit = points.reduce((nearest, point) => Math.abs(point.x - position.x) < Math.abs(nearest.x - position.x) ? point : nearest);
      show(hit, matrix);
    }
    function keys(event) {
      const target = { ArrowLeft: index - 1, ArrowRight: index + 1, Home: 0, End: points.length - 1 }[event.key];
      if (!Number.isInteger(target)) return;
      event.preventDefault();
      show(points[Math.max(0, Math.min(points.length - 1, target))], svg.getScreenCTM());
    }
    function show(hit, matrix) {
      if (!matrix) return;
      if (selected === hit && !tooltip.hidden) return;
      index = points.indexOf(hit);
      const valueText = reading(hit);
      svg.setAttribute("aria-valuenow", String(index)); svg.setAttribute("aria-valuetext", valueText);
      selected = hit; cursor.setAttribute("visibility", "visible");
      vertical.setAttribute("d", "M" + hit.x.toFixed(2) + " 20V168");
      horizontal.setAttribute("d", hit.y === null ? "" : "M" + left + " " + hit.y.toFixed(2) + "H602");
      dot.setAttribute("visibility", hit.y === null ? "hidden" : "visible");
      if (hit.y !== null) { dot.setAttribute("cx", hit.x); dot.setAttribute("cy", hit.y); }
      tooltip.textContent = description.title + " · " + valueText + "\n" + bucketNote(description);
      tooltip.hidden = false;
      const anchor = new DOMPoint(hit.x, hit.y ?? 20).matrixTransform(matrix), rect = box.getBoundingClientRect();
      tooltip.style.left = Math.max(8, Math.min(rect.width - tooltip.offsetWidth - 8, anchor.x - rect.left + 12)) + "px";
      tooltip.style.top = Math.max(8, Math.min(rect.height - tooltip.offsetHeight - 8, anchor.y - rect.top - tooltip.offsetHeight - 10)) + "px";
    }
    svg.addEventListener("keydown", keys); svg.addEventListener("blur", hide); svg.addEventListener("pointerdown", move);
    svg.addEventListener("pointermove", move); svg.addEventListener("pointerleave", hide); window.addEventListener("resize", hide);
    chartCleanup = () => {
      svg.removeEventListener("keydown", keys); svg.removeEventListener("blur", hide); svg.removeEventListener("pointerdown", move);
      hide(); svg.removeEventListener("pointermove", move); svg.removeEventListener("pointerleave", hide); window.removeEventListener("resize", hide);
      cursor.remove(); tooltip.remove();
    };
  }
  // 标签独立于伸缩的曲线，展开、窄窗和切换页面时无需监听尺寸或重算坐标。
  function chartAxes(svg, box, left, bottom, top, start, end, hours) {
    for (let index = 0; index <= 4; index++) {
      const value = bottom + (top - bottom) * index / 4;
      const y = 168 - index * 37;
      svg.append(svgElement("path", { class: "grid", d: "M" + left + " " + y + "H602" }));
      const tick = node("span", number(value, left === 65 && top >= 100 ? 0 : 2), "live-y-tick");
      tick.style.top = y / 2 + "%"; tick.style.right = (100 - left / 6.2) + "%";
      const stamp = new Date(start + (end - start) * index / 4);
      const dateLabel = (stamp.getMonth() + 1) + "/" + stamp.getDate();
      const time = stamp.toLocaleTimeString("zh-CN", { hour12: false, hour: "2-digit", minute: "2-digit" });
      const label = node("span", index === 4 ? "现在" : hours > 24 ? dateLabel : hours === 24 && !index ? dateLabel + " " + time : time, "live-x-tick");
      label.style.left = (left + (602 - left) * index / 4) / 6.2 + "%";
      label.style.transform = "translateX(-" + index * 25 + "%)";
      box.append(tick, label);
    }
  }
  renderChart = function () {
    clearChartHover();
    const description = describeMetric(currentMetric);
    const points = (histories.get(currentMetric + ":" + currentRange) || []).slice(-288);
    const percent = description.plotUnit === "%";
    const values = points.map(point => point.value).filter(Number.isFinite);
    const signed = currentMetric === "ussm_net" || currentMetric === "ussm_growth_10m";
    const samples = [...values, Number.isFinite(description.value) ? description.value : 0];
    const highest = Math.max(...(signed ? samples.map(Math.abs) : samples));
    const rawStep = highest > 0 ? highest * 1.08 / 4 : .25;
    const base = 10 ** Math.floor(Math.log10(rawStep));
    const top = percent ? 100 : Math.ceil(rawStep / base) * base * 4;
    const bottom = signed && samples.some(value => value < 0) ? -top : 0;
    const left = currentMetric.startsWith("ussm_") ? 65 : 34;
    text("#chartTitle", description.title + "趋势"); text("#chartMeaning", description.meaning);
    text("#chartValue", number(description.value, 2) + " " + description.unit);
    text("#chartLimit", (description.state ? description.state + " · " : "") + (Number.isFinite(description.percent) ? "当前占比 " + number(description.percent) + "% · " : "") + "量程 " + bottom + "–" + number(top, 2) + description.plotUnit);
    text("#chartLegend", description.title);
    text("#chartInsight", "采样于 " + date(description.at) + "。" + (description.state && description.state !== "有效" ? description.state + "，等待新样本。" : "") + (description.peak ? "空白表示桌面静止或采集不可用。将尖峰时间与事件记录对照。" : "空白表示缺少有效记录，零值按实际样本展示。"));
    text("#rangeSummary", ranges[currentRange].label + " · " + points.length + " 个历史点");
    const box = $("#chartContainer"); box.replaceChildren(); chartStats.replaceChildren();
    if (!points.length) { box.append(node("p", "当前范围尚无该指标的历史记录", "live-empty")); return; }
    const svg = svgElement("svg", { viewBox: "0 0 620 200", preserveAspectRatio: "none", role: "img", "aria-label": description.title + "历史读数，单位" + description.plotUnit + "，左右方向键逐点查看" });
    const hours = historyHours[currentRange];
    const end = Date.now(), start = end - hours * 3600000;
    chartAxes(svg, box, left, bottom, top, start, end, hours);
    const hoverPoints = [], segmentStarts = [];
    const maxGap = description.peak ? 2000 * Math.max(health?.sampleSeconds || 30, Math.ceil(hours * 3600 / 288)) : Infinity;
    let path = "", segment = false, lastPoint = null, lastStamp = null;
    const baseline = bottom < 0 ? 94 : 168;
    let area = "", firstX;
    points.forEach(point => {
      const stamp = Date.parse(point.timestamp);
      if (!Number.isFinite(stamp)) { segment = false; return; }
      const x = Math.max(left, Math.min(602, left + (stamp - start) / (end - start) * (602 - left)));
      const y = Number.isFinite(point.value) ? 168 - (Math.max(bottom, Math.min(top, point.value)) - bottom) / (top - bottom) * 148 : null;
      hoverPoints.push({ point, x, y });
      if (y === null) { segment = false; return; }
      if (lastStamp !== null && stamp - lastStamp > maxGap) segment = false;
      if (!segment && description.peak) segmentStarts.push([x, y]);
      if (!segment) {
        if (lastPoint) area += "V" + baseline + "H" + firstX + "Z";
        firstX = x.toFixed(2);
      }
      const command = (segment ? "L" : "M") + x.toFixed(2) + " " + y.toFixed(2) + " ";
      path += command; area += command; segment = true; lastPoint = [x, y]; lastStamp = stamp;
    });
    if (path) {
      const fill = svgElement("linearGradient", { id: "live-area", x2: "0%", y2: "100%" });
      fill.append(svgElement("stop", { offset: 0, "stop-opacity": .26 }), svgElement("stop", { offset: 1, "stop-opacity": .015 }));
      svg.append(fill, svgElement("path", { fill: "url(#live-area)", d: area + "V" + baseline + "H" + firstX + "Z" }), svgElement("path", { class: "curve", d: path }));
    }
    for (const [x, y] of segmentStarts) svg.append(svgElement("circle", { class: "end-dot", cx: x, cy: y, r: 2 }));
    if (lastPoint) svg.append(svgElement("circle", { class: "end-dot", cx: lastPoint[0], cy: lastPoint[1], r: 3.3 }));
    box.append(svg);
    markPeak(svg, box, hoverPoints, description);
    bindChartHover(svg, box, hoverPoints, description, left);
  };
  async function readHistory() {
    if (activePage !== "overview" || !panelVisible()) return;
    const metric = currentMetric, range = currentRange;
    const version = ++historyVersion, panelVersion = refreshVersion;
    const current = () => version === historyVersion && panelVersion === refreshVersion && panelVisible() &&
      metric === currentMetric && range === currentRange;
    try {
      const result = await request("history", { metric, hours: historyHours[range] });
      if (!current()) return;
      histories.set(metric + ":" + range, result?.points || []); renderChart();
    } catch (error) {
      if (current()) {
        renderChart();
        status("历史读取失败：" + error.message);
      }
    }
  }
  // 资源带复用既有指标选择与详情，微图只留本次面板收到的最近 24 个快照。
  const readings = [];
  function setupOverview() {
    $(".window-drag").before($(".navigation-row"));
    $(".hero").prepend($(".scene-header"));
    const verdict = $(".verdict>div");
    verdict.querySelector("h2").after($(".dial-caption"), $(".hero-facts"));
    $(".hero").after($(".resource-strip"));
    $(".ranking .section-heading .module-pick").before($(".search"));
    $(".trend-panel .section-heading .module-pick").before($(".range-switch"));
    $(".chart-head").before(moreMetrics);
    $(".chart-toolbar").remove();
    const info = node("details", undefined, "trend-info");
    const summary = node("summary");
    summary.append($("#chartValue"), $("#rangeSummary"), node("span", "指标说明"));
    info.append(summary, $("#chartMeaning"), $(".chart-head"), $(".chart-insight"));
    $(".chart-caption").replaceWith(info);
    $(".app-footer").prepend(healthNode);
    $(".concept-main").before(healthFailures);
    const strip = $(".resource-strip");
    strip.setAttribute("aria-label", "资源趋势与指标详情");
    for (const [key, label, detail] of [
      ["commit", "提交内存", "waterline"], ["physical", "物理内存", "waterline"],
      ["cpu", "处理器", "cpu"], ["gpu_util", "显卡", "gpu"],
      ["io_read_mb_s", "磁盘读取", "disk"], ["net_down_mb_s", "网络下载", "network"]
    ]) {
      const cell = node("div", undefined, "reading");
      const pick = node("button", undefined, "resource");
      pick.dataset.metric = key;
      pick.title = "查看" + label + "趋势";
      const graph = svgElement("svg", {viewBox:"0 0 76 24", "aria-hidden":true});
      const line = svgElement("path", {});
      graph.append(line);
      const more = node("button", undefined, "reading-more");
      more.dataset.detail = detail;
      more.title = "查看" + label + "详情";
      const value = key === "physical" ? $("#liveMemoryPercent") : node("strong", "—");
      if (key === "physical") more.append($("#liveMemoryBytes"));
      pick.append(node("span", label), value, graph);
      cell.append(pick, more);
      readings.push({ key, line, value, more, samples:[] });
      strip.append(cell);
    }
    strip.querySelectorAll(":scope>button").forEach(button => button.remove());
    $(".hero-facts>div:last-child").remove();
    markButtons("[data-metric]", "metric", currentMetric);
  }
  function updateSpark(reading, timestamp, value) {
    if (!timestamp || reading.stamp === timestamp) return;
    reading.stamp = timestamp;
    const { samples, line } = reading;
    samples.push(value);
    if (samples.length > 24) samples.shift();
    const valid = samples.filter(Number.isFinite);
    if (valid.length < 2) { line.removeAttribute("d"); return; }
    const low = Math.min(...valid), span = Math.max(...valid) - low;
    const path = samples.map((v, i) => Number.isFinite(v) ?
      (Number.isFinite(samples[i-1]) ? "L" : "M") + (i * 76 / (samples.length - 1)).toFixed(1) +
      " " + (span ? 21 - 18 * (v - low) / span : 12).toFixed(1) : "").join("");
    line.setAttribute("d", path);
  }
  function updateReadoutNumbers() {
    const sample = newestReadout();
    text(".resource[data-metric='cpu'] strong", percentText(sample?.cpuPercent));
    text("#liveMemoryPercent", percentText(sample?.memoryPercent));
    text("#liveMemoryBytes", number(sample?.memoryUsedGb) + " / " + number(sample?.memoryTotalGb) + " GB");
  }
  function applyLiveReadout(value) {
    if (!Number.isFinite(Date.parse(value?.timestamp)) || (liveReadout && Date.parse(value.timestamp) < Date.parse(liveReadout.timestamp))) return;
    liveReadout = value;
    if (!panelVisible() || $("#overview").hidden) return;
    updateReadoutNumbers();
    if (currentMetric === "cpu" || currentMetric === "physical") {
      const item = describeMetric(currentMetric);
      text("#chartValue", number(item.value, 2) + " " + item.unit);
      text("#chartLimit", "当前占比 " + percentText(item.percent) + " · 量程 0–100%");
    }
  }
  function applySnapshot(value) {
    latest = value;
    const rows = value?.processMetrics?.length ? value.processMetrics : value?.processes || [];
    processes.splice(0, processes.length, ...rows.map(item => ({ pid: item.pid, name: item.name || "未知进程",
      memory: item.commitGb, workingSet: item.memoryGb, cpu: item.cpuPercent, read: item.readMbS, write: item.writeMbS,
      io: Number.isFinite(item.readMbS) && Number.isFinite(item.writeMbS) ? item.readMbS + item.writeMbS : null,
      createdTicks: item.createdTicks, path: item.executablePath })));
    const percent = value?.commitPercent;
    const ratio = Number.isFinite(percent) ? Math.max(0, Math.min(100, percent)) : null;
    const stale = sampleState({ value: percent, sampledAt: value?.timestamp }) === "旧采样";
    renderCommitVerdict();
    const facts = all(".hero-facts strong");
    facts[0].textContent = number(value?.commitUsedGb) + " / " + number(value?.commitLimitGb) + " GB";
    const dial = $(".instrument-dial");
    mainFluid.setRatio(ratio);
    const caption = $(".dial-caption strong");
    caption.textContent = number(ratio);
    if (ratio !== null) caption.append(node("small", "%"));
    dial.setAttribute("aria-label", "提交内存占用 " + percentText(ratio) + (stale ? "，旧采样" : ""));
    dial.setAttribute("title", "提交 " + number(value?.commitUsedGb) + " / " + number(value?.commitLimitGb) + " GB，采样于 " + date(value?.timestamp));
    const read = metric("io_read_mb_s")?.value, write = metric("io_write_mb_s")?.value;
    const throughput = Number.isFinite(read) && Number.isFinite(write) ? read + write : null;
    const notes = {
      commit: number(value?.commitUsedGb) + " / " + number(value?.commitLimitGb) + " GB",
      cpu: "单核峰值 " + metricText("cpu_max_core"),
      gpu_util: metricText("gpu_temp") + " · 显存 " + metricText("gpu_mem_used"),
      io_read_mb_s: "读写合计 " + number(throughput) + " MB/s",
      net_down_mb_s: "上传 " + metricText("net_up_mb_s")
    };
    for (const reading of readings) {
      const { key, more } = reading;
      if (key !== "physical") more.textContent = notes[key];
      if (key === "commit") reading.value.textContent = percentText(percent);
      else if (key !== "cpu" && key !== "physical") reading.value.textContent = metricText(key);
      const sample = describeMetric(key);
      updateSpark(reading, value?.timestamp, key === "commit" || key === "physical" ? sample.percent : sample.value);
    }
    updateReadoutNumbers();
    Object.assign(details, {
      waterline: { title: "提交内存", text: "当前 " + number(value?.commitUsedGb) + " / " + number(value?.commitLimitGb) + " GB，占 " + number(percent) + "%；物理内存 " + number(value?.memoryUsedGb) + " / " + number(value?.memoryTotalGb) + " GB。", note: "采样于 " + date(value?.timestamp) + "。单次高水位不能证明泄漏。" },
      cpu: { title: "处理器", text: "整机 CPU " + number(value?.cpuPercent) + "%，单核峰值 " + metricText("cpu_max_core") + "。", note: "整机占比按全部逻辑核心归一化。首次差分或采集失败时显示未知。" },
      gpu: { title: "显卡", text: "利用率 " + metricText("gpu_util") + "；温度 " + metricText("gpu_temp") + "；显存 " + metricText("gpu_mem_used") + " / " + metricText("gpu_mem_total") + "。", note: "设备：" + (metric("gpu_util")?.label || "未识别") + "。采样于 " + date(sampledAt(metric("gpu_util"))) },
      disk: { title: "磁盘", text: "读取 " + metricText("io_read_mb_s") + "；写入 " + metricText("io_write_mb_s") + "；空间已用 " + metricText("disk_used_percent") + "；剩余 " + metricText("disk_free_gb") + "；盘温 " + metricText("disk_temp_c") + "。", note: "温度取可读设备的最高值，缺少传感器数据时显示未知。" },
      network: { title: "网络", text: "下载 " + metricText("net_down_mb_s") + "；上传 " + metricText("net_up_mb_s") + "；网关 " + metricText("ping_gw_ms") + "；外网 " + metricText("ping_net_ms") + "；抖动 " + metricText("ping_jitter_ms") + "。", note: "零速率可以表示当前没有流量；延迟探测失败保留未知。" }
    });
    for (const button of all(".live-metric-strip [data-metric]")) {
      const key = button.dataset.metric;
      button.querySelector("strong").textContent = metricText(key);
      button.dataset.state = sampleState(metric(key));
      button.title = metricsByName[key][1] + "，采样于 " + date(sampledAt(metric(key)));
    }
    renderDeviceTemperatures();
    renderProcesses(); refreshGrowthDetail(); syncUnifiedMotion();
    status(value?.timestamp ? (stale ? "旧采样 " : "采样于 ") + date(value.timestamp) : "等待首次采样");
  }
  const metricStrip = node("section", undefined, "live-metric-strip");
  metricStrip.setAttribute("aria-label", "分页文件、网络延迟与磁盘容量");
  ["pagefile_used_gb", "ping_gw_ms", "ping_net_ms", "ping_jitter_ms", "disk_free_gb", "gpu_mem_used"].forEach(key => {
    const button = node("button"); button.dataset.metric = key;
    button.append(node("span", metricsByName[key][0]), node("strong", "—")); metricStrip.append(button);
  });
  $(".resource-strip").after(metricStrip);
  const devices = node("section", undefined, "live-device-sensors");
  devices.setAttribute("aria-label", "设备温度");
  $(".resource-strip").after(devices);
  function renderDeviceTemperatures() {
    const diskKeys = Object.keys(latest?.metrics || {}).filter(key => /^disk_\d+_temp_c$/.test(key))
      .sort((a, b) => Number(a.split("_")[1]) - Number(b.split("_")[1]));
    const gpu = metric("gpu_temp")?.label || metric("gpu_util")?.label || "显卡";
    const labels = [[gpu, "gpu_temp"], ...diskKeys.map(key => [metric(key)?.label || "磁盘 " + key.split("_")[1], key])];
    if (!diskKeys.length) labels.push(["磁盘", "disk_temp_c"]);
    devices.replaceChildren(...labels.map(([label, key]) => {
      const item = node("span", undefined, "live-device-temperature");
      item.classList.toggle("thermal-hot", thermalReading(metric(key), latest?.timestamp).hot);
      item.append(node("span", label), node("strong", metricText(key)));
      return item;
    }));
  }

  let thermalSnapshot = null;
  const thermalScaleC = 120;
  function renderTemperaturePage(snapshot, loading = false) {
    const metrics = snapshot?.metrics || {};
    const entries = Object.entries(metrics);
    let validCount = 0, hotCount = 0;
    function card(title, item, source) {
      const reading = thermalReading(item, snapshot?.timestamp);
      if (reading.valid) validCount++;
      if (reading.hot) hotCount++;
      const article = node("article", undefined, "thermal-card");
      article.classList.toggle("thermal-hot", reading.hot);
      if (reading.valid) {
        const temperature = Math.max(0, Math.min(thermalScaleC, item.value));
        article.style.setProperty("--thermal-level", (temperature / thermalScaleC * 100) + "%");
      }
      const header = node("div", undefined, "thermal-card-head");
      header.append(node("h4", title), node("span", reading.state, "thermal-state"));
      const value = node("strong", reading.valid ? number(item.value) : "—", "thermal-value");
      if (reading.valid) value.append(node("small", "°C"));
      article.append(header);
      if (item?.hardwareModel) article.append(node("div", item.hardwareModel, "thermal-model"));
      article.append(value);
      if (source) article.append(node("div", source, "thermal-source"));
      const footer = node("div", undefined, "thermal-meta");
      if (Number.isFinite(item?.highTemperatureC)) footer.append(node("span", "提示线 " + item.highTemperatureC + "°C"));
      if (item?.sampledAt) footer.append(node("time", new Date(item.sampledAt).toLocaleTimeString("zh-CN", { hour12:false })));
      article.append(footer);
      return article;
    }
    $("#thermalCompute").replaceChildren(card("CPU", metrics.cpu_temp_c, metrics.cpu_temp_c?.label),
      card("GPU", metrics.gpu_temp, metrics.gpu_temp?.label));
    const disks = entries.filter(([key]) => /^disk_\d+_temp_c$/.test(key)).sort(([a], [b]) => a.localeCompare(b, "en", { numeric:true }));
    $("#thermalDisks").replaceChildren(...(disks.length ? disks.map(([key, item]) => card("物理磁盘 " + key.split("_")[1], item, item.label)) :
      [node("p", "尚无逐盘温度读数", "thermal-empty")]));
    const probes = entries.filter(([key]) => key.startsWith("board_") && key.endsWith("_temp_c") && key !== "board_status_temp_c");
    $("#thermalBoard").replaceChildren(...(probes.length ? probes.map(([, item]) => {
      const [chip, ...parts] = (item.label || "主板测点").split(" · ");
      const name = parts.join(" · ");
      const generic = /^Temperature #(\d+)$/i.exec(name);
      return card(generic ? "温度探头 " + generic[1] : name || chip, item, generic ? chip + " · 位置未标定" : name ? chip : "");
    }) : [node("p", metrics.board_status_temp_c?.state === "timeout" ? "主板探头读取超时" :
      loading ? "正在读取主板探头…" : "尚无可用的主板探头读数", "thermal-empty")]));
    text("#thermalSummary", validCount ? validCount + " 个有效测点 · " + (hotCount ? hotCount + " 个高温" : "当前无高温") : "暂无有效温度读数");
  }
  const healthNode = node("p", "后台状态待同步", "live-runtime-health");
  healthNode.setAttribute("role", "status");
  const healthFailures = node("ul", undefined, "live-runtime-failures"); healthFailures.hidden = true;
  $(".navigation-row").after(healthNode, healthFailures);
  const marker = $("#stallMarker"), markerButton = marker.querySelector("button");
  const limitsPanel = $("#commitLimitDetails");
  marker.hidden = limitsPanel.hidden = cardOnly;
  markerButton.addEventListener("click", async () => {
    markerButton.disabled = true;
    try { marker.querySelector("[role=status]").textContent = await request("action", { metric: "mark-stall" }); }
    catch (error) { marker.querySelector("[role=status]").textContent = "标记失败：" + error.message; }
    finally { markerButton.disabled = false; }
  });
  const limitStates = {disabled:"已关闭", warming:"等待读数", not_running:"尚未启动", path_missing:"配置路径已失效",
    path_mismatch:"同名程序路径不同", instance_unverified:"实例待核验", unavailable:"读数不可用",
    preexisting:"启动前已运行", paused:"暂停挂载", below_threshold:"未到挂载水位", foreground_wait:"等待切到后台",
    applied:"已挂限", failed:"挂载失败", mixed:"多种状态"};
  function renderLimits() {
    if (!limitsPanel.open || $("#events").hidden || document.hidden) return;
    const rows = health?.commitLimits, body = limitsPanel.querySelector("tbody"), note = limitsPanel.querySelector("p");
    body.replaceChildren();
    note.textContent = !Array.isArray(rows) ? "等待读取硬限状态" : rows.length ? "" : "本机尚未配置进程硬限";
    (rows || []).forEach(item => {
      const stateText = key => limitStates[key] || "状态未知";
      const state = item.state === "mixed" ? Object.entries(item.states || {}).map(([key, count]) => stateText(key) + " " + count).join("、") : stateText(item.state);
      const gib = amount => Number.isFinite(amount) ? number(amount, 2) + " GiB" : "—";
      const row = document.createElement("tr");
      const values = [[item.name, item.instance].filter(Boolean).join(" · "), gib(item.maxCommitGb), state,
        number(item.appliedCount, 0) + " / " + number(item.processCount, 0), gib(item.totalCommitGb),
        item.largestPid ? "PID " + item.largestPid + " · " + gib(item.largestCommitGb) : "—",
        item.growingPid ? "PID " + item.growingPid + " · +" + number(item.growthMiBPerSecond, 2) + " MiB/s" : "—"];
      row.append(...values.map(value => node("td", value)));
      body.append(row);
    });
  }
  limitsPanel.addEventListener("toggle", renderLimits);
  const ccStatus = node("p", "", "fine-print");
  ccStatus.setAttribute("role", "status");
  marker.after(ccStatus);
  function renderCcSwitch(item) {
    ccStatus.hidden = cardOnly || !item;
    if (ccStatus.hidden) return;
    const at = new Date(item.time);
    const mode = item.paused ? "恢复已暂停" : item.mode === "Recover" ? "自动恢复" : "仅监控";
    const label = Date.now() - at.getTime() > 60000 ? "读数已过期" : item.label;
    ccStatus.textContent = ["CC Switch " + (item.version || ""), mode, label, "PID " + (item.pid || "—"),
      "15721 属主 " + (item.owner || "—"), "HTTP " + (item.http || "—"), at.toLocaleTimeString(),
      "今日已恢复 " + (item.restored ?? "—") + " 次"].join(" · ");
  }
  function applyHealth(value) {
    renderCcSwitch(value?.ccSwitch);
    health = value;
    if (activePage === "events") renderLimits();
    if (!value) { healthNode.textContent = "后台状态待同步"; return; }
    const failures = Array.isArray(value.failures) ? value.failures : value.failures && typeof value.failures === "object" ? Object.entries(value.failures).map(([key, failure]) => key + "：" + (failure?.message || failure?.error || failure)) : value.failures ? [String(value.failures)] : [];
    healthNode.textContent = "自动处置" + (value.paused ? "已暂停" : "未暂停") + "；临时静音" + (value.muted ? "生效" : "未启用") + "；采样周期 " + number(value.sampleSeconds, 0) + " 秒" + (failures.length ? "；有 " + failures.length + " 项异常" : "");
    healthNode.dataset.state = failures.length ? "error" : value.paused ? "paused" : "ok";
    healthFailures.replaceChildren(); healthFailures.hidden = !failures.length;
    failures.slice(0, 10).forEach(failure => healthFailures.append(node("li", typeof failure === "string" ? failure : failure.message || failure.error || "后台任务异常")));
  }
  const actionsSection = node("section", undefined, "live-actions");
  actionsSection.append(node("h3", "操作与待处置"));
  const actionsList = node("div", undefined, "live-actions-list"); actionsSection.append(actionsList);
  const actionStatus = node("p", undefined, "fine-print live-action-status"); actionStatus.setAttribute("role", "status"); actionsSection.append(actionStatus);
  $(".notice").after(actionsSection);
  function applyActions(value) {
    const rows = Array.isArray(value) ? value : value?.actions;
    actionsList.replaceChildren();
    if (!rows) { actionsList.append(node("p", "等待读取操作状态", "fine-print")); return; }
    rows.slice(0, 130).forEach(item => {
      const article = node("article", undefined, "live-action-item"), copy = node("div");
      copy.append(node("strong", item.title || item.action || "待处置"), node("p", item.text || item.target || "查看并确认后执行"));
      const button = node("button", "查看并确认", "text-button"); button.disabled = actionBusy;
      button.setAttribute("aria-label", (item.title || "待处置") + "，查看并确认");
      button.addEventListener("click", async () => {
        if (actionBusy || document.hidden) return;
        actionBusy = true; all(".live-actions button").forEach(control => { control.disabled = true; });
        actionStatus.textContent = "等待确认与执行结果";
        try {
          const result = await request("action", { metric: String(item.id) });
          const statuses = { killed: "进程已结束", trimmed: "工作集已整理", restarted: "服务已重启", throttled: "限流已应用", restored: "限流已还原", rejected: "动作已失效", ok: "执行完成", success: "执行完成", cancelled: "已取消", canceled: "已取消", refused: "未执行", denied: "未执行", skipped: "未执行", protected: "目标受保护", rate_limited: "操作冷却中", cooldown: "操作冷却中", not_found: "目标已退出", timeout: "操作超时", failed: "执行失败", error: "执行失败" };
          const parts = String(result?.status || "").split(":");
          const reasons = { protected_process: "目标受保护", not_whitelisted: "目标不在白名单", accounting_unavailable: "处置记账不可用", frequency_cap: "操作频次达到限制", process_gone: "目标已退出", commit_below_threshold: "提交内存已低于阈值", too_young: "进程运行时间不足", path_mismatch: "路径不符合白名单", pid_reused: "进程实例已变化", ws_below_threshold: "工作集已低于阈值", access_denied: "当前权限不足", accounting_failed: "处置结果记账失败", audit_failed: "操作审计记录失败", unknown_action: "该动作不可用", automatic_disabled: "自动处置未启用" };
          const resultText = statuses[result?.status] || reasons[parts[1]] || ({ blocked: "安全检查拒绝了操作", skipped: "本次未执行", degraded: "操作未完整完成" }[parts[0]]) || "操作已返回";
          actionStatus.textContent = resultText + (result?.detail ? "：" + result.detail : "");
          const state = await Promise.all([request("actions"), request("health"), request("events", { hours: eventHours })]);
          applyActions(state[0]); applyHealth(state[1]); applyEvents(state[2]);
        } catch (error) { actionStatus.textContent = "操作未完成：" + error.message; }
        finally { actionBusy = false; all(".live-actions button").forEach(control => { control.disabled = false; }); }
      });
      article.append(copy, button); actionsList.append(article);
    });
    if (!rows.length) actionsList.append(node("p", "当前没有待处置项目", "fine-print"));
  }
  const eventRanges = node("div", undefined, "live-event-ranges"); eventRanges.setAttribute("role", "group"); eventRanges.setAttribute("aria-label", "事件时间范围");
  [[24, "24 小时"], [168, "7 天"], [720, "30 天"]].forEach(([hours, label]) => {
    const button = node("button", label, "text-button"); button.dataset.eventHours = hours; button.setAttribute("aria-pressed", String(hours === eventHours));
    button.addEventListener("click", async () => {
      eventHours = hours; markButtons("[data-event-hours]", "eventHours", String(hours));
      const version = refreshVersion;
      try {
        const value = await request("events", { hours });
        if (version === refreshVersion && panelVisible() && hours === eventHours) applyEvents(value);
      } catch (error) { if (version === refreshVersion && panelVisible()) status("事件读取失败：" + error.message); }
    }); eventRanges.append(button);
  });
  $(".event-toolbar").prepend(eventRanges);
  const errorFilter = node("button", "异常"); errorFilter.dataset.filter = "error"; errorFilter.setAttribute("aria-pressed", "false");
  $(".event-toolbar [data-filter]").parentElement.append(errorFilter);
  function applyEvents(value, page = activePage) {
    events.splice(0, events.length, ...(value?.events || []));
    text(".tab-count", String(events.length));
    if (page === "events") renderEvents($("[data-filter].active")?.dataset.filter || "all");
    if (page !== "overview") return;
    text(".notes .section-subtitle", "提醒、操作与结果分别留档");
    const notice = $(".notice"); notice.replaceChildren();
    if (events.length) {
      const item = events[0], report = stallReport(item);
      notice.append(node("time", date(item.timestamp)), node("h3", [item.title, report?.caption].filter(Boolean).join(" · ")));
      if (!report) notice.append(node("p", item.text));
      else if (report.highlights.length) {
        const lines = report.highlights.slice(0, 2);
        if (report.highlights.length > 2) lines.push("另 " + (report.highlights.length - 2) + " 项");
        notice.append(node("p", lines.join(" · ")));
      }
    }
    else notice.append(node("h3", "暂无观察事件"), node("p", "新版开始运行后在此积累记录。"));
    $(".timeline").replaceChildren(...events.slice(1, 4).map(event => {
      const row = node("li");
      const time = node("time", date(event.timestamp).replace(/^\d+\//, "").slice(0, -3) || "未知");
      time.title = date(event.timestamp);
      row.append(time, node("strong", event.title));
      return row;
    }));
  }
  const ledger = $(".ledger");
  const usageSummary = $("#usage .usage-summary"), usageLayout = $("#usage .usage-layout");
  quotaSection.append(node("h2", "套餐额度与重置")); usageLayout.before(quotaSection);
  function formatTokens(digits) {
    const count = BigInt(digits);
    const [upper, lower] = tokenUnits[tokenUnitPicker.value];
    if (count < lower[0]) return groupDigits(digits);
    // 低一档四舍五入后达到进位线时，直接用上一档单位。
    const [divisor, label] = count >= upper[0] - lower[0] / 200n ? upper : lower;
    const hundredths = (count * 100n + divisor / 2n) / divisor;
    const fraction = String(hundredths % 100n).padStart(2, "0").replace(/0+$/, "");
    return `${groupDigits(String(hundredths / 100n))}${fraction ? "." + fraction : ""} ${label}`;
  }
  function tokenAmount(row, key, { compact = false, missing = "—" } = {}) {
    const amount = row?.[key + "_exact"] ?? row?.[key];
    const digits = typeof amount === "string" && /^\d+$/.test(amount) ? amount.replace(/^0+(?=\d)/, "")
      : Number.isSafeInteger(amount) && amount >= 0 ? String(amount) : null;
    const value = node("span", digits === null ? missing : compact ? formatTokens(digits) : groupDigits(digits), "live-token-amount");
    if (digits !== null && compact) {
      value.dataset.tokenCount = digits;
      value.title = groupDigits(digits);
    }
    return value;
  }
  tokenUnitPicker.addEventListener("change", () => {
    try { localStorage.setItem(tokenUnitKey, tokenUnitPicker.value); } catch { /* 本页仍可切换。 */ }
    all("[data-token-count]").forEach(value => { value.textContent = formatTokens(value.dataset.tokenCount); });
  });
  const usageToolbar = node("div", undefined, "usage-toolbar");
  const tokenUnitLabel = node("label", "Token 单位", "live-token-unit");
  tokenUnitLabel.append(tokenUnitPicker);
  const toolPicker = node("div", undefined, "usage-tool-picker");
  toolPicker.setAttribute("role", "group");
  toolPicker.setAttribute("aria-label", "AI 工具，可拖动排序");
  const toolOrderKey = "zhulong-ai-tool-order";
  const defaultTools = Object.keys(toolNames);
  let savedTools = [];
  try {
    const order = JSON.parse(localStorage.getItem(toolOrderKey));
    if (Array.isArray(order)) savedTools = order.filter(tool => defaultTools.includes(tool));
  } catch { /* 存储不可用时沿用默认顺序。 */ }
  function moveTool(button, target) {
    if (!target || button === target) return;
    const order = [...toolPicker.children];
    if (order.indexOf(button) < order.indexOf(target)) target.after(button);
    else target.before(button);
    try { localStorage.setItem(toolOrderKey, JSON.stringify([...toolPicker.children].map(tab => tab.dataset.usageTool))); }
    catch { /* 存储不可用时保留本次排序。 */ }
  }
  let toolDrag = null, suppressToolClick = false;
  let dropTarget = null;
  function markDropTarget(target) {
    if (dropTarget === target) return;
    dropTarget?.classList.remove("is-drop-target");
    dropTarget = target;
    dropTarget?.classList.add("is-drop-target");
  }
  for (const tool of new Set([...savedTools, ...defaultTools])) {
    const button = node("button", toolNames[tool], "text-button");
    button.dataset.usageTool = tool;
    button.title = "拖动排序，或按 Shift + 左右方向键";
    button.setAttribute("aria-keyshortcuts", "Shift+ArrowLeft Shift+ArrowRight");
    button.addEventListener("click", event => {
      if (suppressToolClick && event.detail) return;
      selectedTool = tool; applyUsage(usage); syncKimiPolling();
    });
    button.addEventListener("keydown", event => {
      if (!event.shiftKey || (event.key !== "ArrowLeft" && event.key !== "ArrowRight")) return;
      event.preventDefault();
      moveTool(button, event.key === "ArrowLeft" ? button.previousElementSibling : button.nextElementSibling);
      button.focus({ preventScroll: true });
    });
    toolPicker.append(button);
  }
  // WebView2 中原生拖放可能收不到 drop，用指针捕获跟踪到松开。
  toolPicker.addEventListener("pointerdown", event => {
    const button = event.target.closest("[data-usage-tool]");
    if (!button || !event.isPrimary || event.button !== 0) return;
    suppressToolClick = false;
    button.setPointerCapture(event.pointerId);
    toolDrag = { button, id: event.pointerId, x: event.clientX, y: event.clientY };
  });
  function trackTool(event) {
    if (toolDrag?.id !== event.pointerId) return;
    if (Math.hypot(event.clientX - toolDrag.x, event.clientY - toolDrag.y) >= 5) suppressToolClick = true;
    if (!suppressToolClick) return;
    const target = document.elementFromPoint(event.clientX, event.clientY)?.closest("[data-usage-tool]");
    markDropTarget(target !== toolDrag.button && toolPicker.contains(target) ? target : null);
  }
  function finishToolDrag(event) {
    if (toolDrag?.id !== event.pointerId) return;
    if (event.type === "pointerup") {
      trackTool(event);
      moveTool(toolDrag.button, dropTarget);
    }
    toolDrag = null;
    markDropTarget(null);
  }
  toolPicker.addEventListener("pointermove", trackTool);
  toolPicker.addEventListener("pointerup", finishToolDrag);
  toolPicker.addEventListener("pointercancel", finishToolDrag);
  toolPicker.addEventListener("lostpointercapture", finishToolDrag);
  const refreshButton = node("button", "刷新本机记录", "text-button live-refresh");
  const accountButton = node("button", "更新账户用量与额度", "text-button live-refresh");
  const usageHeading = $("#usage .page-title>div");
  usageToolbar.append(tokenUnitLabel);
  if (nativeBridge) usageToolbar.append(refreshButton, accountButton);
  usageHeading.append(toolPicker, usageToolbar);
  usageHeading.append(usageStatus);
  function sessionTable(rows, metadata) {
    const table = node("table"), head = node("thead"), header = node("tr"), body = node("tbody");
    ["会话", metadata ? "累计快照" : "已采集用量", metadata ? "来源" : "模型", "时间"].forEach(value => header.append(node("th", value)));
    head.append(header); table.append(head, body);
    rows.forEach(item => {
      const row = node("tr");
      [String(item.session_id || "未知").slice(0, 16), tokenAmount(item, "total_tokens"), metadata ? "状态库快照" : item.model || "未知", date(metadata ? item.observed_at : item.last_usage_at)].forEach(value => {
        const cell = node("td"); cell.append(value); row.append(cell);
      });
      body.append(row);
    });
    if (!rows.length) { const row = node("tr"), cell = node("td", "尚无可用记录"); cell.colSpan = 4; row.append(cell); body.append(row); }
    const wrap = node("div", undefined, "table-wrap live-session-table"); wrap.append(table); return wrap;
  }
  function countdown() {
    const now = Date.now();
    quotaRows.forEach(item => {
      const secondsLeft = (item.reset - now) / 1000;
      const remaining = Math.max(0, Math.ceil(secondsLeft));
      if (!Number.isFinite(remaining)) { item.target.textContent = "重置时间未知"; return; }
      if (item.timeBar) item.timeBar.value = Math.min(remaining, item.timeBar.max);
      if (!remaining) {
        item.target.textContent = "已到记录的重置时间 · 待新快照确认";
        if (item.periodState && item.periodState.textContent !== "待新读数") item.periodState.textContent = "待新读数";
        item.timeBar?.setAttribute("aria-valuetext", "已到重置时间");
        item.summary.textContent = item.expiredSummary;
        if (item.pace && !item.pace.hidden) {
          item.pace.hidden = true;
          item.ink.classList.remove("quota-ink-paced");
          item.ink.style.removeProperty("--quota-pace");
          item.ink.removeAttribute("title");
        }
        if (item.ink.dataset.inkLevel !== "unknown") {
          setQuotaInkLevel(item.ink, null);
          item.periodCard?.style.removeProperty("--kimi-period-used");
        }
        return;
      }
      const days = Math.floor(remaining / 86400), hours = Math.floor(remaining % 86400 / 3600), minutes = Math.floor(remaining % 3600 / 60), seconds = remaining % 60;
      item.target.textContent = "还需 " + (days ? days + "天 " : "") + hours + "小时 " + minutes + "分 " + seconds + "秒";
      if (item.timeBar) {
        const expected = 100 - Math.min(100, secondsLeft / item.timeBar.max * 100);
        const display = "参考已用 " + number(expected, 2) + "%";
        const paceLabel = "匀速" + display;
        item.ink.style.setProperty("--quota-pace", expected + "%");
        if (item.pace.hidden || item.pace.textContent !== display) {
          item.pace.textContent = display;
          item.ink.title = paceLabel;
        }
        if (item.pace.hidden) {
          item.pace.hidden = false;
          item.ink.classList.add("quota-ink-paced");
        }
        item.timeBar.setAttribute("aria-valuetext", item.target.textContent + "，" + paceLabel);
      }
    });
    for (const { card, periods } of kimiAccountTones) {
      let depth = "";
      if (periods.every(period => period.reset > now)) {
        const scores = periods.map(period => period.remaining * Math.max(0, 1 - (period.reset - now) / period.duration));
        const score = (scores[0] + scores[1]) / 2;
        depth = Math.round(score * 1000) / 10 + "%";
      }
      if (card.style.getPropertyValue("--kimi-account-depth") === depth) continue;
      card.classList.toggle("kimi-account-toned", Boolean(depth));
      if (depth) card.style.setProperty("--kimi-account-depth", depth);
      else card.style.removeProperty("--kimi-account-depth");
    }
  }

  function setQuotaInkLevel(track, value) {
    const level = Number.isFinite(value) ? Math.min(100, Math.max(0, value)) : null;
    if (level === null) {
      track.dataset.inkLevel = "unknown";
      track.style.removeProperty("--quota-level");
      delete track.dataset.inkFrom;
      track.firstElementChild.getAnimations().forEach(animation => animation.cancel());
      quotaInkObserver.unobserve(track);
      track.removeAttribute("data-in-view");
      return;
    }
    track.dataset.inkLevel = String(level);
    track.style.setProperty("--quota-level", level + "%");
  }

  function quotaInk(value, key) {
    const track = node("div", undefined, "quota-ink");
    track.setAttribute("aria-hidden", "true");
    track.append(node("span", undefined, "quota-ink-fill"));
    setQuotaInkLevel(track, value);
    if (key) track.dataset.quotaKey = key;
    const level = track.dataset.inkLevel, previous = previousInkLevels.get(key);
    if (level !== "unknown") {
      if (previous !== undefined && previous !== "unknown" && previous !== level) track.dataset.inkFrom = previous;
      if (track.dataset.inkFrom !== undefined || (level !== "0" && level !== "100")) quotaInkObserver.observe(track);
    }
    return track;
  }

  function renderUsageOverview(value) {
    text(".ai-summary h2", "Codex 已采集用量");
    $(".ai-summary p").replaceChildren(tokenAmount(value?.totals, "total_tokens", { compact: true }), " tokens · " + number(value?.metadata_session_count, 0) + " 个会话快照");
    text(".ai-price strong", "—"); text(".ai-price>span", "未估算费用");
  }
  function applyUsage(value) {
    const wrapper = value && Object.hasOwn(value, "report") ? value : null;
    quotaInkObserver.disconnect();
    previousInkLevels = new Map([...quotaSection.querySelectorAll("[data-quota-key]")].map(ink => [ink.dataset.quotaKey, ink.dataset.inkLevel]));
    usage = value; quotaRows = []; kimiAccountTones.length = 0;
    const walletOnly = selectedTool === "deepseek";
    refreshButton.hidden = usageSummary.hidden = usageLayout.hidden = walletOnly;
    tokenUnitLabel.hidden = walletOnly;
    accountButton.hidden = selectedTool !== "codex";
    for (const button of toolPicker.querySelectorAll("button")) button.setAttribute("aria-pressed", String(button.dataset.usageTool === selectedTool));
    if (selectedTool !== "codex") { renderProviderUsage(wrapper?.provider_reports?.find(provider => provider.tool === selectedTool)); return; }
    value = wrapper ? wrapper.report : value;
    const totals = value?.totals;
    const accountUsage = wrapper?.account_usage, accountQuota = wrapper?.account_quota;
    renderUsageOverview(value);
    text("#usage .page-title h2", "Codex 会话账本"); text("#usage .page-title>div>p:nth-of-type(2)", "请求明细与会话累计快照分别展示，不相加。");
    const summary = all(".usage-summary>div");
    ["账户已消耗 Token", "本机请求累计 Token", "本机会话快照"].forEach((label, index) => summary[index].querySelector("span").textContent = label);
    [tokenAmount(accountUsage, "lifetime_tokens", { compact: true }), tokenAmount(totals, "total_tokens", { compact: true }), number(value?.metadata_session_count, 0)].forEach((amount, index) => summary[index].querySelector("strong").replaceChildren(amount));
    ledger.replaceChildren(node("h2", "请求明细汇总"), sessionTable(value?.sessions || [], false), node("p", "每会话包含回放/继承历史，总览按唯一事件记账。最多展示100行。", "fine-print"), node("h2", "桌面会话累计快照"), sessionTable(value?.metadata_sessions || [], true), node("p", "累计快照没有输入输出拆分，不用于今日账单；不与请求明细相加。", "fine-print"));
    const breakdown = $(".token-breakdown"); breakdown.replaceChildren(node("h2", "已采集 Token 构成"));
    const dl = node("dl");
    [["输入（包含缓存）", "input_tokens"], ["其中缓存读取", "cached_input_tokens"], ["输出（包含推理）", "output_tokens"], ["其中推理", "reasoning_tokens"]].forEach(([name, key]) => {
      const pair = node("div"), value = node("dd"); value.append(tokenAmount(totals, key)); pair.append(node("dt", name), value); dl.append(pair);
    });
    breakdown.append(dl, node("p", "本机缓存与推理为子集。账户累计与本机请求累计分别统计。", "fine-print"));
    renderAccountUsage(breakdown, accountUsage);
    renderQuota(accountQuota, value?.quota);
    usageStatus.textContent = value?.generated_at ? "汇总生成于 " + date(value.generated_at) + " · " + (value.quality?.pending_sources ? "部分日志仍在分批读取" : "本地来源，覆盖范围有限") : "统计尚未就绪";
    if (wrapper?.last_success_at) usageStatus.textContent += " · 最近采集 " + date(wrapper.last_success_at);
    if (wrapper?.source_state === "not_observed") usageStatus.textContent = "尚未观察到 Codex 本地来源";
    if (wrapper?.metadata_pending) usageStatus.textContent += " · 会话快照仍在分批读取";
    if (wrapper?.scanning) usageStatus.textContent += " · 正在扫描本地来源";
    if (wrapper?.error) usageStatus.textContent += " · " + wrapper.error;
    if (value?.quality?.sources_without_token_usage) usageStatus.textContent += " · " + value.quality.sources_without_token_usage + " 个来源尚未观察到token明细";
    countdown();
  }
  function renderAccountUsage(container, account) {
    container.append(node("h3", "账户近期用量"));
    const days = account?.daily_usage_buckets;
    if (!Array.isArray(days) || !days.length) {
      container.append(node("p", "账户日用量未知。", "fine-print"));
    } else {
      const rows = node("dl", undefined, "live-account-days");
      [...days].sort((a, b) => String(b.start_date).localeCompare(String(a.start_date))).slice(0, 7).forEach(day => {
        const row = node("div"), value = node("dd");
        value.append(tokenAmount(day, "tokens")); row.append(node("dt", day.start_date || "未知日期"), value);
        rows.append(row);
      });
      container.append(rows);
    }
    if (account?.fetched_at) container.append(node("p", "Codex 官方接口 · 更新于 " + date(account.fetched_at), "fine-print"));
    if (account?.state === "stale") container.append(node("p", "当前显示上次成功读取的账户用量。", "fine-print"));
  }
  function kimiWindowMinutes(window) {
    // 月度响应只有截止时间，固定天数刻度仅用于比较剩余时间。
    return window.name === "monthTotal" || window.name === "monthCode" ? 31 * 1440
      : window.window_minutes ?? ({ limit5h: 300, limit7d: 10080 })[window.name];
  }
  function appendKimiTimeBar(row, window, monthly, duration) {
    const minutes = kimiWindowMinutes(window);
    if (!(Number.isFinite(minutes) && minutes > 0)) return null;
    const scale = monthly ? "31 天参考刻度" : minutes === 300 ? "5 小时周期" : minutes === 10080 ? "7 天周期" : minutes + " 分钟周期";
    const track = node("progress"), line = node("div", undefined, "kimi-time-scale");
    track.max = minutes * 60;
    track.value = 0;
    track.setAttribute("aria-label", duration + "剩余时间 · " + scale);
    line.append(node("span", "剩余时间"), track, node("span", scale));
    row.append(line);
    return track;
  }
  function quotaWindow(group, window, key) {
    const row = node("div", undefined, "live-quota-window"), clock = node("p", "等待计算", "live-countdown");
    const used = window.used_percent;
    const reset = Date.parse(window.resets_at);
    const kimi = selectedTool === "kimi";
    const nested = kimi && kimiQuotaPeriods.includes(window.name);
    if (nested) row.dataset.kimiPeriod = window.name;
    const retained = kimi && window.retained === true;
    const monthHistory = kimi && window.name === "monthTotal" && Number.isFinite(window.remaining_percent);
    const resetPassed = reset <= Date.now();
    const remaining = resetPassed && !monthHistory ? null : window.remaining_percent;
    const knownNames = { limit5h: "5 小时窗口", limit7d: selectedTool === "kimi" ? "周额度（7 天窗口）" : "7 天窗口",
      monthTotal: selectedTool === "kimi" ? "月度总额度" : "本月总额度", monthCode: selectedTool === "kimi" ? "月度代码额度" : "本月代码额度" };
    const duration = knownNames[window.name] || (window.window_minutes === 10080 ? "7 天窗口" : window.window_minutes === 300 ? "5 小时窗口" : window.window_minutes ? number(window.window_minutes, 0) + " 分钟窗口" : window.name || "额度窗口");
    function quotaPercent(value) {
      if (selectedTool !== "kimi" || !Number.isFinite(value)) return percentText(value);
      if (value > 0 && value < 0.01) return "<0.01%";
      if (value > 99.99 && value < 100) return ">99.99%";
      return number(value, 2) + "%";
    }
    const usageLabel = (kimi && window.status === "stale" || retained ? "上次已用 " : "已用 ") + quotaPercent(used);
    const label = nested ? usageLabel : duration + " · " + usageLabel;
    const summary = node("strong", label + (retained ? " · 上次剩余 " : " · 剩余 ") + quotaPercent(remaining));
    const prefix = nested ? "" : duration + " · ";
    const expiredSummary = monthHistory ? prefix + "上次剩余 " + quotaPercent(remaining) + " · 当前额度待更新"
      : (kimi ? prefix + "已到重置时间" : label) + " · 剩余未知";
    const ink = quotaInk(resetPassed || !Number.isFinite(remaining) ? null : kimi ? used : remaining, key);
    if (nested) {
      if (window.status === "fresh" && !retained) row.style.setProperty("--kimi-period-used", ink.style.getPropertyValue("--quota-level"));
      const head = node("div", undefined, "kimi-quota-period-head");
      head.append(node("h4", duration), summary);
      row.append(head);
    } else row.append(summary);
    row.append(ink);
    if (Number.isFinite(window.used_units) || Number.isFinite(window.total_units)) {
      const unit = window.unit ? " " + window.unit : "";
      const amount = node("p");
      const showUnits = key => tokenQuota(window.unit) ? tokenAmount(window, key) : number(window[key], 2);
      amount.append("已用 ", showUnits("used_units"), " / 总额 ", showUnits("total_units"), unit);
      row.append(amount);
    }
    const monthly = window.name === "monthTotal" || window.name === "monthCode";
    const resetNote = node("p", "重置时间 " + date(window.resets_at));
    let periodState;
    if (kimi) {
      const source = !window.source ? "Kimi 额度接口" : ({
        kimi_subscription_page: "Kimi 官方订阅页", kimi_subscription_page_and_api: "Kimi 官方订阅页＋额度接口"
      })[window.source] || "额度来源未知";
      const resetLabel = Number.isFinite(reset) ? resetNote.textContent : monthly ? "月度刷新时间未返回" : "重置时间未返回";
      const status = retained ? "沿用上次读数" : window.status === "stale" ? "上次读数"
        : !Number.isFinite(used) || !Number.isFinite(reset) ? "部分数据" : "已读取";
      periodState = node("span", status);
      resetNote.replaceChildren(source + " · ", periodState, " · " + resetLabel);
      clock.hidden = !Number.isFinite(reset);
    }
    row.append(resetNote);
    if (kimi && window.fetched_at) row.append(node("p", (retained || window.status === "stale" ? "上次更新于 " : "更新于 ") + date(window.fetched_at), "kimi-quota-read-at"));
    row.append(clock);
    const timeBar = kimi && Number.isFinite(reset) ? appendKimiTimeBar(row, window, monthly, duration) : null;
    let pace;
    if (timeBar) {
      const timing = node("div", undefined, "kimi-quota-timing");
      pace = node("span", undefined, "kimi-quota-reference");
      pace.hidden = true;
      clock.replaceWith(timing);
      timing.append(clock, pace);
      ink.classList.add("kimi-quota-pace-track");
    }
    quotaRows.push({ target: clock, reset, summary, ink, timeBar, pace, periodCard: nested ? row : null,
      periodState: retained && monthHistory ? null : periodState, expiredSummary });
    group.append(row);
    return row;
  }
  function renderKimiQuotaWindows(card, account, windows) {
    const ordered = kimiQuotaPeriods.map(name => windows.find(window => window.name === name)).filter(Boolean);
    if (ordered.length) {
      const nest = node("div", undefined, "kimi-quota-nest");
      card.append(nest);
      let parent = nest;
      for (const window of ordered) parent = quotaWindow(parent, window, JSON.stringify(["kimi", account.id, window.name]));
    }
    windows.forEach((window, index) => {
      if (!ordered.includes(window)) quotaWindow(card, window, JSON.stringify(["kimi", account.id, window.name || index]));
    });
    // 月、周均有完整且新鲜的读数才比较账号，历史值和五小时窗口不参与。
    const periods = ordered.filter(window => ["monthTotal", "limit7d"].includes(window.name) &&
      window.status === "fresh" && !window.retained && Number.isFinite(window.remaining_percent))
      .map(window => ({ remaining: window.remaining_percent / 100, reset: Date.parse(window.resets_at), duration: kimiWindowMinutes(window) * 60_000 }));
    if (periods.length === 2 && periods.every(period => Number.isFinite(period.reset) &&
        Number.isFinite(period.duration) && period.duration > 0 && period.remaining >= 0 && period.remaining <= 1)) {
      kimiAccountTones.push({ card, periods });
    }
  }
  function groupLocalCodexQuotas(snapshots) {
    const ordered = snapshots.map(snapshot => ({ snapshot, time: Date.parse(snapshot.observed_at) }))
      .sort((a, b) => (b.time || 0) - (a.time || 0));
    const groups = [], byPeriod = new Map();
    for (const { snapshot, time } of ordered) {
      const windows = [snapshot.primary, snapshot.secondary];
      const pattern = windows.map(window => {
        if (!window) return null;
        const reset = Date.parse(window.resets_at);
        return window.name && Number.isSafeInteger(window.window_minutes) && window.window_minutes > 0 && Number.isFinite(reset)
          ? [window.name, window.window_minutes, reset] : null;
      });
      // 本地日志不包含可确认的账号，只有周期信息齐全时才折叠同样的显示组。
      const known = snapshot.limit_id && snapshot.plan_type && Number.isFinite(time) &&
        windows.some(Boolean) && windows.every((window, index) => !window || pattern[index] !== null);
      const key = known ? JSON.stringify([snapshot.limit_id, snapshot.limit_name || null, snapshot.plan_type, ...pattern]) : null;
      const existing = byPeriod.get(key);
      if (existing) {
        existing.count++;
      } else {
        const group = { snapshot, count: 1 };
        groups.push(group);
        if (key !== null) byPeriod.set(key, group);
      }
    }
    return groups;
  }
  function renderQuota(account, snapshots) {
    quotaSection.replaceChildren(node("h2", "套餐额度与重置"));
    const official = account?.windows;
    if (Array.isArray(official) && official.some(limit => limit.primary || limit.secondary)) {
      const plan = account.plan_type ? String(account.plan_type) : "未知";
      quotaSection.append(node("p", "Codex 官方账户 · 套餐 " + plan + " · 更新于 " + date(account.fetched_at), "fine-print"));
      if (account.state === "stale") quotaSection.append(node("p", "当前显示上次成功读取的额度。", "fine-print"));
      for (const [index, limit] of official.entries()) {
        const group = node("article", undefined, "live-quota-group");
        group.append(node("h3", limit.limit_name || limit.limit_id || "Codex"));
        if (limit.primary) quotaWindow(group, limit.primary, JSON.stringify(["codex", limit.limit_id || index, "primary"]));
        if (limit.secondary) quotaWindow(group, limit.secondary, JSON.stringify(["codex", limit.limit_id || index, "secondary"]));
        quotaSection.append(group);
      }
      return;
    }
    const unavailable = { not_checked: nativeBridge ? "点击「更新账户用量与额度」读取 Codex 套餐。" : "请在桌面窗口读取 Codex 套餐。", cli_unavailable: "未找到 Codex CLI。",
      not_signed_in: "请先在 Codex 登录 ChatGPT 账户。", auth_unsupported: "当前认证方式没有 ChatGPT 套餐数据。",
      unsupported: "当前 Codex 接口未提供套餐额度。", cli_unsupported: "当前 Codex CLI 不支持账户接口。",
      timeout: "读取账户额度超时。", unavailable: "官方账户额度暂不可用。" };
    quotaSection.append(node("p", account?.refreshing ? "正在读取账户额度…" : unavailable[account?.state] || unavailable.unavailable, "fine-print"));
    if (!Array.isArray(snapshots) || !snapshots.length) {
      quotaSection.append(node("p", "本机也尚无额度快照。重置时间未知。", "fine-print"));
      return;
    }
    for (const { snapshot, count } of groupLocalCodexQuotas(snapshots).slice(0, 5)) {
      const group = node("article", undefined, "live-quota-group");
      const details = ["本机日志快照", date(snapshot.observed_at), "账户未确认"];
      if (count > 1) details.push("同周期 " + count + " 条快照");
      group.append(node("h3", snapshot.limit_name || snapshot.limit_id || "Codex"), node("p", details.join(" · "), "fine-print"));
      [snapshot.primary, snapshot.secondary].filter(Boolean).forEach(window => quotaWindow(group, window));
      quotaSection.append(group);
    }
  }
  function providerState(state, hasData) {
    const labels = {
      not_configured: "尚未配置账户来源", not_checked: "尚未读取账户数据", not_observed: "尚未观察到本机来源",
      stale: "显示上次成功读取的数据", login_required: "账户需要登录", not_signed_in: "账户需要登录",
      auth_required: "需要验证账户来源", unsupported: "该来源未提供账户额度", unsupported_auth: "认证方式不支持额度读取",
      scanning: "正在补录本机历史", partial: "部分记录暂不可读", source_missing: "本机来源当前不可用", local_sources: "已读取本机记录",
      cli_unavailable: "未找到 Kimi Code CLI", cli_unsupported: "当前 Kimi CLI 不支持账户接口", auth_rejected: "Key 未通过账户接口验证",
      auth_expired: "登录已过期", duplicate_account: "两个来源登录了同一账户", duplicate_profile: "此账户来源目录已被使用",
      rate_limited: "达到读取频率限制", timeout: "读取超时", unavailable: "数据暂不可用", error: "读取失败"
    };
    return labels[state] || (hasData ? "已读取" : "暂未获取数据");
  }
  function renderWallet(card, balances, available, accountId) {
    for (const balance of balances) {
      const row = node("div", undefined, "live-quota-window");
      const { topped_up_balance: toppedUp, granted_balance: granted } = balance;
      row.append(node("strong", balance.currency + " 总余额 " + number(balance.total_balance, 8)),
        node("p", "充值余额 " + number(toppedUp, 8) + " · 赠金余额 " + number(granted, 8)));
      const total = balance.total_balance, parts = toppedUp + granted;
      if (Number.isFinite(toppedUp) && Number.isFinite(granted) && toppedUp >= 0 && granted >= 0 && parts > 0 &&
          Number.isFinite(total) && Math.abs(total - parts) <= Math.max(1e-8, total * Number.EPSILON * 2)) {
        const ink = quotaInk(toppedUp / parts * 100, JSON.stringify(["wallet", accountId, balance.currency]));
        ink.classList.add("quota-ink-wallet");
        row.append(ink, node("p", "余额构成 · 深墨为充值，淡墨为赠金", "fine-print quota-wallet-key"));
      }
      card.append(row);
    }
    if (available === false) card.append(node("p", "余额不足以调用 API。", "fine-print"));
  }
  function renderProviderUsage(provider) {
    const label = toolNames[selectedTool], report = provider?.report, totals = report?.totals;
    const accounts = Array.isArray(provider?.accounts) ? provider.accounts : [];
    const walletOnly = selectedTool === "deepseek";
    if (!cardOnly) renderProviderOverview(label, walletOnly, accounts, provider, report, totals);
    renderProviderAccounts(label, walletOnly, accounts, provider, report);
  }
  function kimiSubscriptionAction(account) {
    if (["duplicate_account", "duplicate_profile"].includes(account.state)) return null;
    if (account.subscription_state === "login_required") return "重新登录订阅页";
    if (account.source === "kimi_web_oauth") return account.subscription_state === "not_paired" ? "恢复订阅页" : null;
    if (!["ok", "stale", "unsupported"].includes(account.state)) return null;
    return !account.subscription_state || account.subscription_state === "not_paired" ? "连接订阅页" : "打开订阅页";
  }
  function kimiQuotaNotes(card, account, windows) {
    if (["duplicate_account", "duplicate_profile"].includes(account.state)) return;
    if (account.state === "not_checked") {
      card.append(node("p", "此来源尚无额度快照。", "fine-print"));
      return;
    }
    const checked = windows.length || ["ok", "stale", "unsupported"].includes(account.state);
    const names = new Set(windows.map(window => window.name));
    const missing = [["monthTotal", "月度总额度"], ["limit7d", "周额度"], ["limit5h", "5 小时额度"]]
      .filter(([name]) => !names.has(name)).map(([, label]) => label);
    if (checked && missing.length) card.append(node("p", "本次未取得" + missing.join("、") + "。", "fine-print"));
    const action = kimiSubscriptionAction(account);
    if (account.subscription_state === "login_required" || account.subscription_state === "not_paired" && missing.length) {
      const problem = account.subscription_state === "login_required" ? "订阅页登录已失效。" : "此来源尚未与官方订阅页配对。";
      const where = nativeBridge && !cardOnly ? "点" : "在烛龙主窗口点";
      card.append(node("p", problem + (action ? where + "「" + action + "」可恢复网页读数。" : ""), "fine-print"));
    } else if (missing.length && account.subscription_state === "timeout") {
      card.append(node("p", "官方订阅页读取超时，稍后会自动重试。", "fine-print"));
    } else if (missing.length && account.subscription_state === "unavailable") {
      card.append(node("p", "本次未能读取官方订阅页。", "fine-print"));
    }
  }
  function renderProviderOverview(label, walletOnly, accounts, provider, report, totals) {
    text("#usage .page-title h2", label + (walletOnly ? " API 钱包" : " 会话账本"));
    text("#usage .page-title>div>p:nth-of-type(2)", walletOnly ? "按币种查看开放平台余额。"
      : "账户数据按来源展示。共享本机记录列在待归属会话中。");
    if (!walletOnly) {
      const summary = all(".usage-summary>div");
      const count = report?.session_count ?? report?.sessions?.length;
      ["待归属 Token", Number.isFinite(report?.session_count) ? "待归属会话" : "已列出会话记录", "账户来源"].forEach((item, index) => summary[index].querySelector("span").textContent = item);
      [tokenAmount(totals, "total_tokens", { compact: true }), number(count, 0), provider ? number(accounts.length, 0) : "—"].forEach((amount, index) => summary[index].querySelector("strong").replaceChildren(amount));
      ledger.replaceChildren(node("h2", "本机待归属会话"), sessionTable(report?.sessions || [], false),
        node("p", "会话没有可确认的账户归属。最多显示 100 行。", "fine-print"));
      const breakdown = $(".token-breakdown");
      breakdown.replaceChildren(node("h2", "待归属 Token 构成"));
      const dl = node("dl");
      [["输入", "input_tokens"], ["其中缓存读取", "cached_input_tokens"], ["输出", "output_tokens"], ["其中推理", "reasoning_tokens"]].forEach(([name, key]) => {
        const row = node("div"), value = node("dd"); value.append(tokenAmount(totals, key)); row.append(node("dt", name), value); dl.append(row);
      });
      breakdown.append(dl);
    }
  }
  function renderProviderAccounts(label, walletOnly, accounts, provider, report) {
    const isKimi = selectedTool === "kimi";
    const openAddKimi = () => request("show-ai-settings", { metric: "kimi-add" }).catch(error => { usageStatus.textContent = error.message; });
    const active = document.activeElement;
    const focusedSource = active?.closest(".kimi-daily")?.dataset.kimiSource;
    const focusedDate = active?.dataset.date;
    const hasKimiBindings = isKimi && accounts.some(account => account.source === "kimi_web_oauth");
    const quotaAccounts = isKimi ? KimiCard.quotaAccounts(accounts) : accounts;
    const cliWasOpen = quotaSection.querySelector(".provider-cli-sources")?.open;
    const quotaHeading = node("div", undefined, "live-quota-heading");
    quotaHeading.append(node("h2", walletOnly ? "钱包余额" : label + " 账户额度"));
    if (nativeBridge && !cardOnly) {
      const actions = node("div");
      if (isKimi && accounts.length) {
        const update = node("button", "更新全部额度", "text-button");
        update.dataset.providerRefresh = "true";
        update.disabled = usageBusy;
        update.addEventListener("click", () => refreshKimiAccounts(quotaAccounts));
        actions.append(update);
      }
      if (isKimi) {
        const add = node("button", hasKimiBindings ? "添加账号" : "添加第二账号", "text-button");
        add.addEventListener("click", openAddKimi);
        actions.append(add);
      }
      const manage = node("button", "管理账户", "text-button");
      manage.addEventListener("click", () => request("show-ai-settings", { metric: selectedTool }).catch(error => { usageStatus.textContent = error.message; }));
      actions.append(manage);
      quotaHeading.append(actions);
    }
    quotaSection.replaceChildren(quotaHeading);
    const cards = node("div", undefined, "provider-account-grid");
    const cliCards = hasKimiBindings ? node("div", undefined, "provider-account-grid") : null;
    for (const account of accounts) {
      const card = node("article", undefined, "provider-account");
      const isKimiBinding = isKimi && account.source === "kimi_web_oauth";
      const cardGroup = cliCards && !quotaAccounts.includes(account) ? cliCards : cards;
      const head = node("div", undefined, "provider-account-head");
      const windows = Array.isArray(account.windows) ? account.windows : [];
      head.append(node("h3", account.label || "账户"));
      if (nativeBridge && !cardOnly && account.id) {
        const actionLabel = walletOnly ? "余额" : "额度";
        const button = node("button", "更新" + actionLabel, "text-button");
        button.dataset.providerRefresh = "true";
        button.disabled = usageBusy;
        button.setAttribute("aria-label", "更新 " + (account.label || "账户") + " 的" + actionLabel);
        button.addEventListener("click", () => isKimi ? refreshKimiAccounts([account]) : readUsage("refresh-provider-account", { metric: account.id }));
        const actions = node("div", undefined, "provider-account-actions");
        actions.append(button);
        if (isKimi) {
          const rename = node("button", "改备注", "text-button");
          rename.setAttribute("aria-label", "修改 " + (account.label || "账户") + " 的备注");
          rename.addEventListener("click", () => request("show-ai-settings", { metric: account.id }).catch(error => { usageStatus.textContent = error.message; }));
          actions.append(rename);
          const subscriptionAction = kimiSubscriptionAction(account);
          if (subscriptionAction) {
            const connect = node("button", subscriptionAction, "text-button");
            connect.setAttribute("aria-label", (account.label || "账户") + "的官方订阅页");
            connect.addEventListener("click", () => request("connect-kimi-subscription", { metric: account.id }).catch(error => { usageStatus.textContent = error.message; }));
            actions.append(connect);
          }
        }
        head.append(actions);
      }
      const balances = Array.isArray(account.balances) ? account.balances : [];
      const state = providerState(account.state, windows.length > 0 || balances.length > 0 || Number.isFinite(account.account_tokens));
      card.append(head, node("p", [state, account.plan_type, ({ kimi_local_api: "Kimi 本地接口", kimi_web_oauth: "Kimi 账号授权", glm_official_plan: "GLM 官方套餐", deepseek_official_balance: "DeepSeek 官方接口" })[account.source], account.fetched_at && "更新于 " + date(account.fetched_at)].filter(Boolean).join(" · "), "fine-print"));
      if (nativeBridge && !cardOnly && isKimiBinding && !kimiSubscriptionAction(account) &&
          ["auth_expired", "login_required", "auth_required"].includes(account.state)) {
        card.append(node("p", "在「管理账户」删除过期绑定，再新增网页账号。", "fine-print"));
      }
      if (nativeBridge && !cardOnly && isKimi && !isKimiBinding && account.state === "duplicate_account") {
        const owner = accounts.find(row => row.id === account.duplicate_of);
        if (owner) card.append(node("p", "与「" + owner.label + "」为同一账号，额度见该账号卡。", "fine-print"));
      }
      if (nativeBridge && !cardOnly && account.id === "kimi-secondary" && !hasKimiBindings &&
          ["duplicate_account", "duplicate_profile", "not_signed_in", "cli_unavailable"].includes(account.state)) {
        const login = node("button", "在烛龙内登录第二账号", "text-button");
        login.addEventListener("click", openAddKimi);
        card.append(login);
      }
      if (walletOnly) {
        renderWallet(card, balances, account.is_available, account.id);
        cardGroup.append(card);
        continue;
      }
      const accountTotal = node("p", "账户累计 ", "fine-print"), count = tokenAmount(account, "account_tokens", { compact: true, missing: "未知" });
      accountTotal.append(count);
      if (count.dataset.tokenCount !== undefined) accountTotal.append(" Token");
      card.append(accountTotal);
      if (isKimi) {
        renderKimiQuotaWindows(card, account, windows);
        kimiQuotaNotes(card, account, windows);
      } else {
        windows.forEach((window, index) => quotaWindow(card, window, JSON.stringify([selectedTool, account.id, window.name || index])));
        if (!windows.length && account.state !== "duplicate_account") card.append(node("p", "剩余额度和重置时间未知。", "fine-print"));
      }
      if (isKimi && account.id === "kimi-secondary") card.append(KimiCard.daily(account.local_report, "独立 CLI 目录", account.id, formatTokens));
      if (account.local_report && !cardOnly) {
        const detail = node("details", undefined, "provider-local-sessions");
        const summary = node("summary", "此来源本机累计 ");
        summary.append(tokenAmount(account.local_report.totals, "total_tokens"), " Token");
        detail.append(summary, sessionTable(account.local_report.sessions || [], false));
        card.append(detail);
      } else if (!account.local_report && account.local_state) card.append(node("p", "本机来源 · " + providerState(account.local_state, false), "fine-print"));
      cardGroup.append(card);
    }
    if (cards.childElementCount) {
      if (isKimi && cards.querySelector(".kimi-time-scale")) {
        quotaSection.append(node("p", "额度条和周期底色表示已用比例，亮色刻度是匀速消耗的参考已用量，月按 31 天估算。外层账号底色综合月、周余量和距重置的时间。", "fine-print kimi-quota-legend"));
      }
      quotaSection.append(cards);
    }
    else if (!isKimi || !nativeBridge || !accounts.length) quotaSection.append(node("p", "尚无已配置账户来源。", "fine-print"));
    if (cliCards?.childElementCount) {
      const details = node("details", undefined, "provider-local-sessions provider-cli-sources");
      details.open = Boolean(cliWasOpen);
      details.append(node("summary", "本机 CLI 来源"), cliCards);
      quotaSection.append(details);
    }
    if (isKimi) quotaSection.append(KimiCard.daily(report, "主 CLI 日志 · 未归入网页账号", "kimi-primary", formatTokens));
    if (isKimi && focusedSource) {
      const block = [...quotaSection.querySelectorAll(".kimi-daily")].find(item => item.dataset.kimiSource === focusedSource);
      const nextFocus = focusedDate ? [...(block?.querySelectorAll(".kimi-bars button") || [])].find(button => button.dataset.date === focusedDate)
        : block?.querySelector(".kimi-day-detail summary");
      nextFocus?.focus({ preventScroll:true });
    }
    usageStatus.textContent = walletOnly ? "" : providerState(provider?.state, Boolean(report));
    if (report?.generated_at) usageStatus.textContent += " · 本机汇总于 " + date(report.generated_at);
    if (isKimi && kimiRefreshProgress) usageStatus.textContent = kimiRefreshProgress;
    countdown();
  }
  async function refreshKimiAccounts(accounts) {
    if (usageBusy || !accounts.length) return;
    const version = usagePushVersion;
    let updated = 0;
    const failed = [];
    setUsageBusy(true);
    try {
      for (const [index, account] of accounts.entries()) {
        if (usagePushVersion !== version) return;
        kimiRefreshProgress = "正在更新 " + (index + 1) + "/" + accounts.length + " · " + account.label;
        if (selectedTool === "kimi" && !document.hidden) usageStatus.textContent = kimiRefreshProgress;
        let value;
        try { value = await request("refresh-kimi-account", { metric: account.id }); }
        catch { failed.push(account.label); continue; }
        if (usagePushVersion !== version) return;
        const kimi = value?.provider_reports?.find(provider => provider.tool === "kimi");
        if (!kimi) { failed.push(account.label); continue; }
        usage.provider_reports = usage.provider_reports.map(provider => provider.tool === "kimi" ? kimi : provider);
        if (kimi.accounts.some(row => row.id === account.id && row.state === "ok")) updated++;
      }
      if (selectedTool === "kimi" && usagePushVersion === version) {
        displayUsage(usage, "取得最新额度的账户来源 " + updated + "/" + accounts.length + "。"
          + (failed.length ? "未收到更新结果：" + failed.join("、") + "。" : ""));
      }
    } finally {
      const interrupted = !document.hidden && usagePushVersion !== version && selectedTool === "kimi" && usageStatus.textContent === kimiRefreshProgress;
      kimiRefreshProgress = "";
      setUsageBusy(false);
      if (interrupted) applyUsage(usage);
    }
  }
  function displayUsage(value, message = "") {
    if (!panelVisible() || $("#usage").hidden) { usage = value; deferredUsageText = message; return; }
    deferredUsageText = null;
    applyUsage(value);
    if (message) usageStatus.textContent = message;
  }
  function setUsageBusy(value) {
    usageBusy = value;
    if (!panelVisible() || $("#usage").hidden) return;
    refreshButton.disabled = accountButton.disabled = value;
    all("[data-provider-refresh]").forEach(button => button.disabled = value);
  }
  async function readUsage(api = "usage", parameters = {}) {
    if (usageBusy) return;
    const pushVersion = usagePushVersion;
    setUsageBusy(true);
    if (api === "refresh-codex-account" || api === "refresh-provider-account") usageStatus.textContent = parameters.metric === "deepseek"
      ? "正在查询 DeepSeek API 余额…" : "正在读取账户用量与额度…";
    try {
      const value = await request(api, parameters);
      // 本机绑定变更已推送时，先前发起的读取可能仍带着旧的账号列表。
      if (pushVersion === usagePushVersion) {
        displayUsage(value);
        lastUsageRead = Date.now();
      }
    } catch (error) {
      if (pushVersion === usagePushVersion) usageStatus.textContent = "统计读取未完成：" + error.message;
    }
    finally { setUsageBusy(false); }
  }
  refreshButton.addEventListener("click", () => readUsage("refresh-usage"));
  accountButton.addEventListener("click", () => readUsage("refresh-codex-account"));
  async function refresh() {
    if (!activePage || !panelVisible() || refreshingVersion === refreshVersion) return;
    const page = activePage, version = refreshVersion, hours = eventHours;
    const current = () => version === refreshVersion && panelVisible();
    refreshingVersion = version;
    try {
      const queries = [[request("health"), applyHealth]];
      if (page === "overview" || page === "events")
        queries.push([request("events", { hours }), value => { if (hours === eventHours) applyEvents(value); }]);
      if (page === "overview") queries.push([request("actions"), applyActions], [request("snapshot"), applySnapshot]);
      if (page === "temperatures") {
        const temperatures = request("snapshot", { metric: "temperatures" }).catch(error => {
          if (current()) renderTemperaturePage(thermalSnapshot || latest);
          throw error;
        });
        queries.push([temperatures, value => { thermalSnapshot = value; renderTemperaturePage(value); }]);
      }
      const results = await Promise.allSettled(queries.map(([reading]) => reading));
      if (!current()) return;
      results.forEach((result, index) => {
        if (result.status === "fulfilled") queries[index][1](result.value);
      });
      const failed = results.filter(value => value.status === "rejected");
      if (failed.length) status("部分读取未完成：" + failed.map(value => value.reason.message).join("；"));
      if (page === "usage") {
        if (!lastUsageRead || Date.now() - lastUsageRead >= 60000) await readUsage();
      } else if (page === "overview") {
        if (results.at(-1).status === "rejected") {
          renderCommitVerdict();
          if (currentRank === "growth" && growthStale()) { renderProcesses(); refreshGrowthDetail(); }
        }
        const [, overview] = await Promise.all([readHistory(), request("usage", { metric: "overview" })]);
        if (current()) renderUsageOverview(overview);
      }
    } catch (error) { if (current()) status("读取暂不可用：" + error.message + (latest?.timestamp ? " · 保留 " + date(latest.timestamp) + " 样本" : "")); }
    finally { if (refreshingVersion === version) refreshingVersion = null; }
  }
  function syncPanel() {
    const visible = panelVisible();
    root.dataset.paused = String(!visible);
    const page = token && visible ? $(".page:not([hidden])")?.id || null : null;
    if (page === activePage) return;
    activePage = page;
    refreshVersion++;
    clearInterval(refreshTimer); clearInterval(quotaTimer); refreshTimer = quotaTimer = null;
    clearChartHover(); syncUnifiedMotion(); syncKimiPolling();
    if (!page) return;
    if (page === "overview") updateReadoutNumbers();
    if (page === "temperatures") renderTemperaturePage(thermalSnapshot || latest, true);
    if (page === "usage") {
      if (deferredUsageText !== null) displayUsage(usage, deferredUsageText);
      setUsageBusy(usageBusy);
      countdown();
      quotaTimer = setInterval(countdown, 1000);
    }
    refreshTimer = setInterval(refresh, 30000);
    refresh();
  }
  document.addEventListener("click", event => {
    const button = event.target.closest("button");
    if (button?.dataset.metric || button?.dataset.range) {
      moreMetrics.value = Object.hasOwn(metricsByName, currentMetric) ? currentMetric : "";
      readHistory();
    }
  });
  const pageObserver = new MutationObserver(syncPanel);
  for (const page of all(".page")) pageObserver.observe(page, { attributes: true, attributeFilter: ["hidden"] });
  document.addEventListener("visibilitychange", syncPanel);
  window.addEventListener("pagehide", () => { usagePushVersion++; pollKimi(false); clearChartHover(); clearInterval(refreshTimer); clearInterval(quotaTimer); cancelPending(); });
  bridge?.addEventListener("message", event => {
    const message = event.data;
    if (message?.kind === "init") {
      token = message.token;
      hostVisible = message.visible !== false;
      if (nativeBridge) {
        setWindowMode(message.windowState);
        root.dataset.nativeDrag = String(message.nativeDrag === true);
        if (windowControls) windowControls.hidden = false;
      }
      sentTheme = null; syncWindowTheme(); syncPanel(); return;
    }
    if (nativeBridge && message?.kind === "window-state") { setWindowMode(message.state); hostVisible = message.visible !== false; syncPanel(); return; }
    if (nativeBridge && message?.kind === "live-readout") { applyLiveReadout(message.value); return; }
    if (nativeBridge && message?.kind === "kimi-quota-updated") {
      if (kimiPanelVisible()) {
        backgroundKimi = kimiProvider(message.value) || backgroundKimi;
        applyKimiProvider(backgroundKimi);
      }
      return;
    }
    if (nativeBridge && message?.kind === "usage-updated") {
      backgroundKimi = null;
      usagePushVersion++;
      displayUsage(message.value);
      lastUsageRead = Date.now();
      syncKimiPolling(true);
      return;
    }
    receiveQuery(message);
  });
  if (nativeBridge && windowControls) {
    const settingsButton = node("button", "设置", "icon-button");
    settingsButton.type = "button";
    settingsButton.title = "打开原生设置（Ctrl+,）";
    settingsButton.addEventListener("click", () => request("show-settings").catch(error => status(error.message)));
    windowControls.before(settingsButton);
  }
  root.dataset.live = "true";
  if (nativeBridge) { root.dataset.nativeChrome = "true"; initWindowControls(); }
  text(".brand p", "本地系统守护"); text(".device-kind", "Windows · 本机运行");
  text(".ranking .section-subtitle", "单进程排行 · 前五项");
  text(".app-footer>span:first-child", "烛龙 · 本机监控与受限处置");
  text("#events .page-title p:last-of-type", "按范围查看资源提醒、后台异常和操作结果。");
  text("#events .page-title h2", "事件与处置记录");
  text("#events .event-toolbar h3", "最近记录");
  setupOverview();
  text("#detailDialog .overline", "观察详情");
  processes.splice(0); applyUsage(null); applyEvents(null, "overview"); renderEvents();
  applyActions(null); applyHealth(null); applySnapshot(null); renderChart();
  status(bridge ? "正在连接新版数据" : "请在烛龙桌面程序中打开");
  bridge?.postMessage({ kind: "ready" });
})();
