"""核对同版运行树与 ZIP。仅在显式指定 --exercise 时运行本机构建的受信候选。"""
import argparse
import hashlib
import json
import subprocess
import tempfile
import zipfile
from datetime import datetime, timezone
from pathlib import Path

from build import MANIFEST, ROOT, VERSION, verify_runtime


def digest(file):
    with file.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def verify_zip(runtime, archive):
    files = verify_runtime(runtime)
    expected = {"Zhulong/" + name: row["sha256"] for name, row in files.items()}
    expected["Zhulong/" + MANIFEST] = digest(runtime / MANIFEST)
    with zipfile.ZipFile(archive) as package:
        if sorted(package.namelist()) != sorted(expected):
            raise SystemExit("压缩包有重复、缺失或额外文件。")
        for name, sha in expected.items():
            with package.open(name) as stream:
                if hashlib.file_digest(stream, "sha256").hexdigest() != sha:
                    raise SystemExit(f"压缩包内容与运行目录不一致：{name}")
    return len(files)


def exercise(runtime, fixture, output):
    def run(file, *args):
        subprocess.run([runtime / "Zhulong.exe", *args], cwd=output, check=True, timeout=180)
        report = json.loads((output / file).read_text(encoding="utf-8-sig"))
        if report["status"] != "PASS":
            raise SystemExit(f"验收失败：{file}")
        return report

    results = {"desktop": run("desktop/desktop-tests.json", "--self-test", output / "desktop")["assertions"]}
    if fixture:
        results["native"] = run("native/native-safety.json", "--self-test-native", fixture.resolve(),
                                output / "native")["assertions"]
    probe = run("probe/probe.json", "--runtime-probe", output / "probe", "45")
    results["probe"] = {key: probe[key] for key in ("stored", "injected", "recovered", "durationSeconds")}
    return results


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("runtime", type=Path, help="build.py 新生成的受信运行目录")
    parser.add_argument("--exercise", action="store_true", help="运行已有桌面自测和 45 秒隔离采样")
    parser.add_argument("--fixture", type=Path, help="同时测试本轮构建的 Zhulong.NativeFixture.exe")
    args = parser.parse_args()
    if args.fixture and not args.exercise:
        parser.error("--fixture 必须与 --exercise 一起使用")
    runtime = args.runtime.resolve()
    archive = runtime.parent / f"Zhulong-{VERSION}-win-x64.zip"
    installer = runtime.parent / f"Zhulong-{VERSION}-setup.exe"
    info = {"version": VERSION, "runtime_files": verify_zip(runtime, archive), "zip_sha256": digest(archive)}
    if installer.is_file():
        info["installer_sha256"] = digest(installer)
    if args.exercise:
        root = ROOT / "out" / "acceptance"
        root.mkdir(parents=True, exist_ok=True)
        output = Path(tempfile.mkdtemp(prefix=VERSION + "-", dir=root))
        print(output, flush=True)
        info.update(exercise(runtime, args.fixture, output))
        info["finished_utc"] = datetime.now(timezone.utc).isoformat()
        (output / "summary.json").write_text(json.dumps(info, indent=2), encoding="utf-8", newline="\n")
    print(json.dumps(info))


if __name__ == "__main__":
    main()
