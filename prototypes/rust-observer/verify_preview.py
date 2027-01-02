"""仅在交互桌面显式运行。显示一条标注预览的弹幕，不移动鼠标，不发送点击。"""
import argparse
import ctypes
import json
from pathlib import Path
import subprocess
import tempfile
import time

import win32con
import win32gui
import win32process

ROOT = Path(__file__).resolve().parents[2]


def find_lines(pid):
    lines = []

    def collect(hwnd, _):
        if (win32process.GetWindowThreadProcessId(hwnd)[1] == pid and win32gui.IsWindowVisible(hwnd)
                and win32gui.GetClassName(hwnd) == "Zhulong.InkObserver"):
            lines.append(hwnd)
    win32gui.EnumWindows(collect, None)
    return lines


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--rust", type=Path, default=ROOT / "out/rust/release/zhulong-observer.exe")
    args = parser.parse_args()
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    folder = ROOT / "out/acceptance"
    folder.mkdir(exist_ok=True, parents=True)
    evidence = Path(tempfile.mkdtemp(prefix="preview-", dir=folder))
    config = json.loads(Path(__file__).with_name("observer.example.json").read_text(encoding="utf-8"))
    config.update(wechat=False, qq=False, system=False, duration_ms=3200, lanes=1)
    file = evidence / "preview.json"
    file.write_text(json.dumps(config), encoding="utf-8", newline="\n")
    initial = win32gui.GetForegroundWindow()
    if not initial:
        raise RuntimeError("需要存在前台窗口的交互桌面")
    points = []
    styles = set()
    start = time.monotonic()
    with subprocess.Popen([args.rust, "preview", file], creationflags=subprocess.CREATE_NO_WINDOW) as child:
        while child.poll() is None and time.monotonic() - start < 6:
            time.sleep(.04)
            for hwnd in find_lines(child.pid):
                try:
                    left, top, right, bottom = win32gui.GetWindowRect(hwnd)
                    style = win32gui.GetWindowLong(hwnd, win32con.GWL_EXSTYLE)
                except win32gui.error:
                    continue
                styles.add(style)
                point = ((left + right) // 2, (top + bottom) // 2)
                target = win32gui.WindowFromPoint(point)
                points.append((point, target, target and target != hwnd, win32gui.GetForegroundWindow() == initial))
        code = child.wait(timeout=3)
    # 结果只保存统计量。消失后重新命中相同位置，核实确实穿透到原窗口。
    frames = len(points)
    result = dict(frames=frames, duration=round(time.monotonic() - start, 3), exit_code=code,
                  passed_through=sum(bool(r[2]) for r in points),
                  same_underlying=sum(win32gui.WindowFromPoint(r[0]) == r[1] for r in points),
                  focus_unchanged=sum(r[3] for r in points),
                  moved_left=points[0][0][0] - points[-1][0][0] if points else 0,
                  styles=sorted(hex(s) for s in styles))
    (evidence / "result.json").write_text(json.dumps(result, indent=2), encoding="utf-8", newline="\n")
    print(evidence, result)
    if (code != 0 or frames < 20 or result["moved_left"] <= 0 or not 3.1 <= result["duration"] <= 5
            or any(result[key] != frames for key in ("passed_through", "same_underlying", "focus_unchanged"))
            or win32gui.GetForegroundWindow() != initial):
        raise SystemExit("未通过。请核对预览期间是否切换前台或移动底层窗口。")


if __name__ == "__main__":
    main()
