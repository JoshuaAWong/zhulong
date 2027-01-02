"""Windows x64 同机对照。只启动两个只读子程序。可选旁观的 PID 不接收任何命令。"""
import argparse
import ctypes
from datetime import datetime, timezone
import hashlib
import json
import math
import os
from pathlib import Path
import re
import statistics
import struct
import subprocess
import time

import psutil
import win32pdh as pdh

MIB = 1 << 20
ROOT = Path(__file__).resolve().parents[2]


def disk_bytes(pids):
    # Windows x64 SystemFullProcessInformation。扩展在变长的线程数组之后。
    # 只取目标的 PID / 读写累计数，结构或权限不符则保留缺测。
    if ctypes.sizeof(ctypes.c_void_p) != 8:
        return {}
    buf = ctypes.create_string_buffer(16 * MIB)
    used = ctypes.c_ulong()
    status = ctypes.windll.ntdll.NtQuerySystemInformation(148, buf, len(buf), ctypes.byref(used))
    if status != 0 or used.value > len(buf):
        return {}
    result = {}
    pos = 0
    while pos + 256 <= used.value:
        step, threads = struct.unpack_from("<II", buf, pos)
        end = pos + step if step else used.value
        ext = pos + 256 + threads * 136
        if ext + 40 > end or end > used.value:
            return {}
        pid = struct.unpack_from("<Q", buf, pos + 80)[0]
        if pid in pids:
            result[pid] = struct.unpack_from("<QQ", buf, ext)
        if not step:
            break
        pos = end
    return result


class Gpu:
    def __init__(self):
        self.query = pdh.OpenQuery()
        try:
            self.counter = pdh.AddEnglishCounter(self.query, r"\GPU Engine(*)\Utilization Percentage")
            pdh.CollectQueryData(self.query)
        except pdh.error:
            self.counter = None

    def read(self):
        if self.counter is None:
            return {}
        try:
            pdh.CollectQueryData(self.query)
            counters = pdh.GetFormattedCounterArray(self.counter, pdh.PDH_FMT_DOUBLE)
        except pdh.error:
            return {}
        engines = {}
        for name, value in counters.items():
            match = re.fullmatch(r"pid_(\d+)_(luid_.+)", name)
            if match and value >= 0:
                engines.setdefault(int(match[1]), {})[match[2]] = value
        return engines


def snapshot(procs, gpu):
    engines = {}
    private = working = handles = 0
    counters = {}
    for p in procs:
        with p.oneshot():
            times = p.cpu_times()
            mem = p.memory_info()
            private += mem.private
            working += mem.rss
            handles += p.num_handles()
            io = p.io_counters()
            counters[p.pid, p.create_time()] = (times.user + times.system, io.read_bytes, io.write_bytes)
        for key, value in gpu.get(p.pid, {}).items():
            engines[key] = engines.get(key, 0) + value
    return dict(private=private, working=working, handles=handles,
                gpu=max(engines.values(), default=None), count=len(procs)), counters


def round_trip(children, reverse):
    for p in children[::(-1 if reverse else 1)]:
        p.stdin.write(b"sample\n")
        p.stdin.flush()
    return [json.loads(p.stdout.readline()) for p in children]


def measure(children, extra, args):
    for p in children:
        if p.stdout.readline().strip() != b"ready":
            raise RuntimeError("采样进程未就绪")
    warmup = round_trip(children, False)
    if any(s["cpu"] is not None or s["peak"] is not None for s in warmup):
        raise ValueError("首次 CPU 读数应为空")
    gpu = Gpu()
    groups = {"rust": [psutil.Process(children[0].pid)], "dotnet": [psutil.Process(children[1].pid)], **extra}
    pids = {p.pid for group in groups.values() for p in group}
    for i in range(4):
        time.sleep(.25)
        round_trip(children, i % 2)
    start_disk = disk_bytes(pids)
    previous = {}
    changed = set()
    start = time.perf_counter()
    rows = []
    for index in range(args.pairs + 1):
        time.sleep(max(0, start + index * args.interval - time.perf_counter()))
        at = time.perf_counter() - start
        pair = round_trip(children, index % 2)
        readings = gpu.read()
        if any(not p.is_running() for group in groups.values() for p in group):
            raise RuntimeError("样本进程退出或身份变化，请重新测量")
        resources = {}
        targets = groups.copy()
        if "desktop" in groups:
            desktop = groups["desktop"][0]
            targets["tree"] = [desktop, *desktop.children(recursive=True)]
        for key, group in targets.items():
            try:
                point, current = snapshot(group, readings)
            except (psutil.NoSuchProcess, psutil.AccessDenied):
                if key != "tree":
                    raise
                changed.add(key)
                point, current = snapshot([desktop], readings)
            old = previous.get(key, current)
            if old.keys() != current.keys():
                changed.add(key)
            # 进程树会增减。只有跨两次采样身份相同的成员才能差分。
            point["delta"] = [sum(current[k][i] - old[k][i] for k in current.keys() & old.keys())
                              for i in range(3)]
            previous[key] = current
            resources[key] = point
        rows.append(dict(at=at, samples=pair, gpu_pids=len(readings), resources=resources))
    end_disk = disk_bytes(pids)
    pdh.CloseQuery(gpu.query)
    disks = {}
    for key, group in groups.items():
        if all(p.pid in start_disk and p.pid in end_disk for p in group):
            disks[key] = [sum(end_disk[p.pid][i] - start_disk[p.pid][i] for p in group) for i in range(2)]
    return rows, disks, sorted(changed)


def p95(values):
    return sorted(values)[math.ceil(.95 * len(values)) - 1] if values else None


def fast_errors(valid):
    result = {}
    for metric in ("page_used", "page_total", "down", "up"):
        diffs = [abs(a[metric] - b[metric]) for a, b in valid if a[metric] is not None and b[metric] is not None]
        result[metric] = dict(pairs=len(diffs), p95=p95(diffs))
    # 零速率不参与排名。比较 PID 与创建时间，不把同名进程或复用 PID 视为同一项。
    for metric in ("working_top", "private_top", "cpu_top", "io_top"):
        count = match = slots = hits = tied = 0
        errors = []
        for a, b in valid:
            x, y = ({(pid, stamp): value for pid, stamp, value in sample[metric]} for sample in (a, b))
            if not x and not y:
                continue
            count += 1
            if next(iter(x), None) == next(iter(y), None):
                match += 1
            elif x and y and y.get(next(iter(x))) == next(iter(y.values())):
                tied += 1
            slots += max(len(x), len(y))
            common = x.keys() & y.keys()
            hits += len(common)
            errors.extend(abs(x[k] - y[k]) for k in common)
        result[metric] = dict(pairs=count, first=match, reference_tied_misses=tied,
                              overlap=hits, slots=slots, common_p95=p95(errors))
    return result


def summary(rows, disks):

    results = {}
    duration = rows[-1]["at"] - rows[0]["at"]
    for group in rows[0]["resources"]:
        points = [row["resources"][group] for row in rows]
        cpu, read, write = map(sum, zip(*(p["delta"] for p in points)))
        def median(name):
            return round(statistics.median(p[name] for p in points) / MIB, 3)
        gpu = [p["gpu"] for p in points[1:] if p["gpu"] is not None]
        results[group] = dict(count_range=[min(p["count"] for p in points), max(p["count"] for p in points)],
                              cpu_pct=round(cpu * 100 / duration / os.cpu_count(), 5),
                              private_mib=median("private"), working_mib=median("working"),
                              handle_delta=points[-1]["handles"] - points[0]["handles"], io_bytes=[read, write],
                              disk_bytes=disks.get(group), gpu_engine_p95=p95(gpu), gpu_samples=len(gpu))
    pairs = [r["samples"] for r in rows[1:]]
    valid = [(a, b) for a, b in pairs if abs(a["timestamp"] - b["timestamp"]) <= 100 and
             all(s[k] is not None for k in ("cpu", "peak", "commit", "limit", "physical", "total") for s in (a, b))]
    errors = {k: p95([abs(a[k] - b[k]) for a, b in valid]) for k in ("cpu", "peak", "commit", "physical", "timestamp")}
    fixed = all(a[k] == b[k] for a, b in valid for k in ("total", "limit"))
    base = dict(duration=duration, groups=results, p95_errors=errors, pairs=len(pairs), valid=len(valid),
                totals_equal=fixed if valid else None, gpu_system_min_pids=min(r["gpu_pids"] for r in rows[1:]))
    if "cpu_top" in pairs[0][0]:
        return dict(base, fast=fast_errors(valid))
    drives = set(pairs[0][0].get("disks", {}))
    disks_match = bool(drives) and all(s.get("disks", {}).keys() == drives and all(s["disks"].values())
                                        for pair in valid for s in pair)
    differences = [[abs(a["disks"][d][i] - b["disks"][d][i]) for a, b in valid for d in drives]
                   for i in range(2)] if disks_match else [[], []]
    return dict(base, drive_count=len(drives), drives_match=disks_match if valid else None,
                disk_abs_p95=[p95(v) for v in differences])


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--rust", type=Path, default=ROOT / "out/rust/release/zhulong-observer.exe")
    parser.add_argument("--dotnet", type=Path, default=ROOT / "out/ref/Reference.exe")
    parser.add_argument("--desktop-pid", type=int)
    parser.add_argument("--observer-pid", type=int)
    parser.add_argument("--fast", action="store_true", help="对照主线 SystemMonitor.Collect 快采")
    parser.add_argument("--pairs", type=int, default=65)
    parser.add_argument("--interval", type=float, default=1)
    args = parser.parse_args()
    if not 1 <= args.pairs <= 10000 or not .1 <= args.interval <= 60:
        parser.error("采样次数 1–10000，间隔 0.1–60 秒")
    extra = {}
    if args.desktop_pid:
        desktop = psutil.Process(args.desktop_pid)
        if desktop.name().lower() != "zhulong.exe":
            parser.error("桌面 PID 与烛龙不符")
        extra["desktop"] = [desktop]
    if args.observer_pid:
        extra["overlay"] = [psutil.Process(args.observer_pid)]
    start = datetime.now(timezone.utc)
    children = []
    try:
        for command in ([args.rust, "bench-fast" if args.fast else "bench"],
                        [args.dotnet, "--fast"] if args.fast else [args.dotnet]):
            children.append(subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                             creationflags=subprocess.CREATE_NO_WINDOW))
        rows, disks, changed = measure(children, extra, args)
        if any(("cpu_top" in sample) != args.fast for sample in rows[0]["samples"]):
            raise ValueError("采样器模式不一致，请重建两端")
    finally:
        for p in children:
            p.stdin.close()
            p.wait(timeout=10)
    result = summary(rows, disks)
    result["partial_groups"] = changed
    info = dict(utc=start.isoformat(), interval=args.interval, cpus=os.cpu_count(), windows=os.sys.getwindowsversion().build,
                hashes=[hashlib.sha256(path.read_bytes()).hexdigest() for path in (args.rust, args.dotnet)], summary=result)
    output = ROOT / "out" / "acceptance" / start.strftime("compare-%Y%m%d-%H%M%S-%f.json")
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(dict(info, rows=rows), indent=2), encoding="utf-8", newline="\n")
    print(output)
    print(json.dumps(info, indent=2))


if __name__ == "__main__":
    main()
