"""默认验证交互桌面穿透。--events 在独立桌面从临时会话送入合成事件。"""
import argparse
import ctypes
from datetime import datetime, timezone
import json
import math
import os
from pathlib import Path
import subprocess
import tempfile
import time
import uuid

import psutil
import win32api
import win32con
import win32event
import win32gui
import win32process
import win32service

ROOT = Path(__file__).resolve().parents[2]


def find_lines(pid, desktop=None):
    lines = []

    def collect(hwnd, _):
        if (win32process.GetWindowThreadProcessId(hwnd)[1] == pid and win32gui.IsWindowVisible(hwnd)
                and win32gui.GetClassName(hwnd) == "Zhulong.InkObserver"):
            lines.append(hwnd)
    if desktop is None:
        win32gui.EnumWindows(collect, None)
    else:
        try:
            # 空桌面可能返回失败但不设置错误码，先排除同线程上次调用残留。
            ctypes.windll.kernel32.SetLastError(0)
            handles = desktop.EnumDesktopWindows()
        except win32gui.error as error:
            if error.winerror != 0:
                raise
            handles = []  # 独立桌面还没有任何窗口。
        for hwnd in handles:
            try:
                collect(hwnd, None)
            except win32gui.error as error:
                if error.winerror != 1400:  # 枚举后恰好已销毁
                    raise
    return lines


def event_check(app, folder, config, rounds):
    home = folder / "own"
    log = home / "sessions" / datetime.now().strftime("%Y/%m/%d") / "rollout-test.jsonl"
    log.parent.mkdir(parents=True)
    config.update(enabled=True, wechat=False, qq=False, system=False, codex=True, duration_ms=3000, lanes=4)
    settings = folder / "observer.json"
    settings.write_text(json.dumps(config), encoding="utf-8")

    def record(event, **data):
        now = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
        return json.dumps(dict(timestamp=now, type="response_item" if data else "event_msg",
                               payload=dict(type=event, **data))) + "\n"

    def send(text):
        with log.open("a", encoding="utf-8", newline="\n") as stream:
            stream.write(text)

    def wait_for(count, seconds):
        start = time.monotonic()
        while time.monotonic() - start < seconds:
            if win32event.WaitForSingleObject(process, 0) != win32event.WAIT_TIMEOUT:
                raise RuntimeError("测试进程已退出，请检查是否已有监听实例")
            lines = find_lines(pid, desktop)
            if len(lines) == count:
                required = win32con.WS_EX_LAYERED | win32con.WS_EX_TRANSPARENT | win32con.WS_EX_NOACTIVATE
                if any(win32gui.GetWindowLong(h, win32con.GWL_EXSTYLE) & required != required for h in lines):
                    raise RuntimeError("弹幕缺少分层、穿透或禁止激活样式")
                return round(1000 * (time.monotonic() - start))
            time.sleep(.02)
        raise RuntimeError(f"弹幕数未达到 {count}")

    def resources():
        query = ctypes.windll.user32.GetGuiResources
        handle = ctypes.c_void_p(int(process))
        return dict(gdi=query(handle, 0), user=query(handle, 1), handles=observer.num_handles(),
                    private_mib=round(observer.memory_info().private / 1048576, 3),
                    write_bytes=observer.io_counters().write_bytes)

    send(record("task_complete"))
    si = win32process.STARTUPINFO()
    si.lpDesktop = "Zhulong.InkTest-" + uuid.uuid4().hex
    rights = (win32con.DESKTOP_READOBJECTS | win32con.DESKTOP_CREATEWINDOW | win32con.DESKTOP_CREATEMENU |
              win32con.DESKTOP_ENUMERATE | win32con.DESKTOP_WRITEOBJECTS)
    desktop = win32service.CreateDesktop(si.lpDesktop, 0, rights, None)
    samples = []
    try:
        process, thread, pid, tid = win32process.CreateProcess(
            str(app), subprocess.list2cmdline([app, "listen", settings]), None, None, False,
            subprocess.CREATE_NO_WINDOW, dict(os.environ, CODEX_HOME=str(home)), str(folder), si)
        try:
            observer = psutil.Process(pid)
            time.sleep(.8)
            wait_for(0, .3)
            before = resources()
            partial = record("task_started")
            send(record("user_message") + partial[:18])
            time.sleep(.3)
            wait_for(0, .2)
            send(partial[18:] + partial * 300)
            wait_for(1, 2)
            time.sleep(.2)
            wait_for(1, .2)
            for index in range(rounds):
                send((record("task_started") if index else "") +
                     record("function_call", name="request_user_input_async") +
                     record("task_complete") + record("turn_aborted"))
                arrival = wait_for(4, 2)
                active = resources()
                wait_for(0, 5)
                time.sleep(.2)
                after = resources()
                if (active["gdi"] <= before["gdi"] or after["gdi"] != before["gdi"] or
                        after["user"] != before["user"] or after["write_bytes"] != before["write_bytes"]):
                    raise RuntimeError(f"第 {index+1} 轮资源未归还或出现额外写入")
                samples.append(dict(arrival_ms=arrival, active=active, after=after))
        finally:
            # 只退出亲自创建且仍存活的测试线程，不广播会话级 stop。
            if win32event.WaitForSingleObject(thread, 0) == win32event.WAIT_TIMEOUT:
                win32api.PostThreadMessage(tid, win32con.WM_QUIT, 0, 0)
            if win32event.WaitForSingleObject(process, 5000) != win32event.WAIT_OBJECT_0:
                raise RuntimeError("测试进程未按时退出")
    finally:
        desktop.CloseDesktop()
    if win32process.GetExitCodeProcess(process) != 0:
        raise RuntimeError("测试进程返回失败")
    summary = dict(rounds=rounds, arrival_p95_ms=sorted(s["arrival_ms"] for s in samples)[math.ceil(rounds * .95) - 1],
                   first=samples[0]["after"], last=samples[-1]["after"])
    (folder / "events.json").write_text(json.dumps(dict(summary=summary, before=before, samples=samples),
                                                  indent=2), encoding="utf-8", newline="\n")
    print(folder, summary)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--rust", type=Path, default=ROOT / "out/rust/release/zhulong-observer.exe")
    parser.add_argument("--events", type=int, metavar="轮数", help="独立桌面合成事件复验，每轮约 3.2 秒")
    args = parser.parse_args()
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    folder = ROOT / "out/acceptance"
    folder.mkdir(exist_ok=True, parents=True)
    evidence = Path(tempfile.mkdtemp(prefix="preview-", dir=folder))
    config = json.loads(Path(__file__).with_name("observer.example.json").read_text(encoding="utf-8"))
    if args.events is not None:
        if args.events < 1:
            parser.error("轮数必须大于 0")
        return event_check(args.rust.resolve(), evidence, config, args.events)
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
