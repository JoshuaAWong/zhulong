"""独立对比首卡读数。沿用 SlowMetrics.GpuAsync 的命令，不测进程 GPU 归因。"""
import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import statistics
import subprocess
import time

from measure import ROOT, p95

KEYS = ("temperature", "busy", "used", "total")


def cli():
    command = [Path(os.environ["SystemRoot"]) / "System32/nvidia-smi.exe",
               "--query-gpu=temperature.gpu,utilization.gpu,memory.used,memory.total,name",
               "--format=csv,noheader,nounits"]
    raw = subprocess.check_output(command, timeout=2, creationflags=subprocess.CREATE_NO_WINDOW)
    fields = raw.splitlines()[0].split(b",", 4)
    return {key: float(val) if val.strip().replace(b".", b"", 1).isdigit() else None
            for key, val in zip(KEYS, fields)}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--probe", type=Path, default=ROOT / "out/rust/release/examples/gpu.exe")
    args = parser.parse_args()
    start = datetime.now(timezone.utc)
    rows = []
    with subprocess.Popen([args.probe], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          creationflags=subprocess.CREATE_NO_WINDOW) as proc:
        if proc.stdout.readline().strip() != b"ready":
            raise RuntimeError("独立 NVML 实验不可用")

        def read():
            proc.stdin.write(b"sample\n")
            proc.stdin.flush()
            return json.loads(proc.stdout.readline())

        read()
        begin = time.perf_counter()
        for i in range(65):
            time.sleep(max(0, begin + i - time.perf_counter()))
            before = read()
            t = time.perf_counter()
            ref = cli()
            ms = (time.perf_counter() - t) * 1000
            rows.append(dict(before=before, smi=ref, after=read(), smi_ms=ms))
    if proc.returncode:
        raise RuntimeError("NVML 进程异常结束")
    summary = {}
    for k in KEYS:
        pairs = [(r["before"][k], r["smi"][k], r["after"][k]) for r in rows]
        valid = [(a, b, c) for a, b, c in pairs if None not in (a, b, c)]
        summary[k] = dict(valid=len(valid), before_p95=p95([abs(a-b) for a, b, c in valid]),
                          after_p95=p95([abs(c-b) for a, b, c in valid]))
    summary["smi_ms_median"] = statistics.median(r["smi_ms"] for r in rows)
    summary["nvml_us_median"] = statistics.median(r["before"]["query_us"] for r in rows)
    output = ROOT / "out/acceptance" / start.strftime("gpu-%Y%m%d-%H%M%S-%f.json")
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(dict(utc=start.isoformat(), summary=summary, rows=rows), indent=2),
                      encoding="utf-8", newline="\n")
    print(output)
    print(json.dumps(summary, indent=2))


if __name__ == "__main__":
    main()
