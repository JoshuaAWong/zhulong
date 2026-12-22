"use strict";
// 组合稿复用主题、场景和动效开关；仅增加占比试验和局部墨晕。
chooseAtmosphere("breath");
renderTaiji();
function syncUnifiedLabel() {
  const tone = root.dataset.theme;
  markButtons("[data-unified-tone]", "unifiedTone", tone);
  $("#directionDescription").textContent = "A2 整页墨气 + A1 太极墨环，点击模块感受墨色晕开。";
  $("#directionFoot").textContent = "墨气与太极 · " + (tone === "light" ? "昼 · " : "夜 · ") + $("#sceneCaption").textContent;
}
function balanceCoreMarkup(value) {
  const r = 28, bottom = r * value / 100, top = r - bottom;
  const eye = Math.min(top, bottom) * .23;
  const shape = value === 0 ? "M60 32Z" : value === 100 ? "M60 32a28 28 0 1 1 0 56a28 28 0 1 1 0-56Z" :
    "M60 32a28 28 0 0 1 0 56a" + bottom + " " + bottom + " 0 0 1 0 " + (-2 * bottom) + "a" + top + " " + top + " 0 0 0 0 " + (-2 * top) + "Z";
  // 两个鱼眼等面积抵消；深墨面积占比为 bottom / r。
  return '<circle cx="60" cy="60" r="28" class="taiji-paper"/><path d="' + shape + '" class="taiji-ink"/><circle cx="60" cy="' + (32 + top) + '" r="' + eye + '" class="taiji-ink"/><circle cx="60" cy="' + (88 - bottom) + '" r="' + eye + '" class="taiji-paper"/>';
}
$("#ringDemo").innerHTML = taijiMarkup(55, "ring");
$("#balanceDemo").innerHTML = taijiMarkup(55, "ring");
function updateRatioPreview(value) {
  $("#ratioPreview").value = String(value);
  $("#ratioReadout").textContent = value + "%";
  $("#ratioRemainder").textContent = "占用 " + value + "% · 余量 " + (100 - value) + "%";
  markButtons("[data-ratio]", "ratio", String(value));
  all(".demo-meter").forEach(meter => {
    meter.setAttribute("role", meter.id === "ringDemo" ? "group" : "img");
    meter.setAttribute("aria-label", "占用 " + value + "%，余量 " + (100 - value) + "%");
    meter.querySelectorAll(".ratio-value,.ratio-halo").forEach(arc => { arc.style.strokeDasharray = value + " 100"; });
  });
  $("#balanceDemo .taiji-core").innerHTML = balanceCoreMarkup(value);
  $("#rotationReadout").textContent = "自然 " + (60 / taijiRate(value)).toFixed(2) + " 秒/周 · 悬停 " + (60 / taijiRate(value, true)).toFixed(2) + " 秒/周";
  syncUnifiedMotion();
}
$("#ratioPreview").addEventListener("input", event => updateRatioPreview(Number(event.target.value)));
// 主仪表使用流体鱼身，独立试验保留原墨环。
const dialSvg = $(".instrument-dial>.taiji-svg");
const mainFluid = createFluidTaiji(dialSvg);
const demoSvg = $("#ringDemo .taiji-svg");
const demoRotor = document.createElementNS("http://www.w3.org/2000/svg", "g");
demoRotor.setAttribute("class", "taiji-spirit");
demoRotor.append(...Array.from(demoSvg.children));
demoSvg.append(demoRotor);
let demoAnimation = null, dialInView = false, demoInView = false;
let dialHovered = false, demoHovered = false, activeBloom = null;
function taijiRate(value, hovered = false) { return (1 + 9 * value / 100) * (hovered ? 3 : 1); }
function motionAllowed() { return root.dataset.motion === "on" && root.dataset.paused !== "true" && !reduced.matches && !document.hidden; }
function clearBloom() {
  if (!activeBloom) return;
  const previous = activeBloom;
  activeBloom = null;
  previous.node.remove();
  previous.animation.cancel();
}
function syncRotor(element, animation, value, visible, hovered) {
  if (!motionAllowed() || !visible) { animation?.cancel(); return null; }
  if (!animation || animation.playState === "idle") animation = element.animate([
    { transform:"rotate(0deg)" }, { transform:"rotate(360deg)" }
  ], { duration:60000, iterations:Infinity, easing:"linear" });
  animation.updatePlaybackRate(taijiRate(value, hovered));
  return animation;
}
function syncUnifiedMotion() {
  if (!motionAllowed()) clearBloom();
  mainFluid.setMotion(motionAllowed() && dialInView && !$("#overview").hidden, dialHovered);
  demoAnimation = syncRotor(demoRotor, demoAnimation, Number($("#ratioPreview").value), demoInView, demoHovered);
  document.dispatchEvent(new window.Event("taiji-motion-sync"));
}
const dialObserver = new IntersectionObserver(entries => { dialInView = entries[0].isIntersecting; syncUnifiedMotion(); });
dialObserver.observe($(".instrument-dial"));
const demoObserver = new IntersectionObserver(entries => { demoInView = entries[0].isIntersecting; syncUnifiedMotion(); });
demoObserver.observe($("#ringDemo"));
dialSvg.addEventListener("pointerenter", event => {
  dialHovered = true;
  syncUnifiedMotion();
  if (event.pointerType !== "touch") mainFluid.ripple(event);
});
dialSvg.addEventListener("pointerdown", event => { if (event.isPrimary && event.button === 0) mainFluid.ripple(event); });
dialSvg.addEventListener("pointerleave", () => { dialHovered = false; syncUnifiedMotion(); });
demoSvg.addEventListener("pointerenter", () => { demoHovered = true; syncUnifiedMotion(); });
demoSvg.addEventListener("pointerleave", () => { demoHovered = false; syncUnifiedMotion(); });
function bloomInk(target) {
  clearBloom();
  if (!motionAllowed()) return;
  const node = document.createElement("span");
  node.className = "ink-bloom";
  node.setAttribute("aria-hidden", "true");
  target.append(node);
  const animation = node.animate([
    { opacity:0, transform:"scale(.48,.66)" },
    { opacity:.26, transform:"scale(.8,.88)", offset:.32 },
    { opacity:0, transform:target.matches("html[data-live] .ranking") ? "scale(1)" : "scale(1.12,1.06)" }
  ], { duration:900, easing:"cubic-bezier(.2,.65,.3,1)" });
  activeBloom = { node, animation };
  animation.onfinish = animation.oncancel = () => {
    node.remove();
    if (activeBloom?.node === node) activeBloom = null;
  };
}
function cancelSharedFade() {
  all(".brand,#prototype,.page,#chartContainer,#detailDialog").forEach(element => element.getAnimations().forEach(animation => animation.cancel()));
}
document.addEventListener("click", event => {
  const button = event.target.closest("button");
  if (!button) return;
  if (button.dataset.unifiedTone) {
    if (button.dataset.unifiedTone !== root.dataset.theme) $("#themeToggle").click();
    return;
  }
  if (button.dataset.ratio !== undefined) { updateRatioPreview(Number(button.dataset.ratio)); return; }
  if (!root.dataset.live) cancelSharedFade();
  syncUnifiedLabel();
  syncUnifiedMotion();
  if (root.dataset.live) {
    if (button.dataset.rank) animateChange($("#processList"));
    if (button.dataset.metric || button.dataset.range || button.hasAttribute("data-wide")) animateChange($("#chartContainer"));
    return;
  }
  if (button.id === "motionToggle" || button.id === "themeToggle") return;
  const target = button.closest("[data-module]") ||
    (button.dataset.detail ? $("#detailDialog") :
    button.matches("#themeToggle,#sceneToggle") ? $(".scene-header") :
    button.matches("[data-page],[data-go],#replayMotion,[data-filter]") ? $(".page:not([hidden])") : null);
  if (target) bloomInk(target);
});
$(".brand").addEventListener("click", () => { cancelSharedFade(); syncUnifiedMotion(); bloomInk($("#overview")); });
document.addEventListener("visibilitychange", syncUnifiedMotion);
reduced.addEventListener("change", syncUnifiedMotion);
window.addEventListener("pagehide", () => { clearBloom(); mainFluid.setMotion(false, false); demoAnimation?.cancel(); demoAnimation = null; });
window.addEventListener("pageshow", syncUnifiedMotion);
updateRatioPreview(55);
cancelSharedFade();
syncUnifiedLabel();
