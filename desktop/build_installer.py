"""用已核验的Inno Setup编译共享运行产物；不安装或启动程序。"""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
from build import VERSION, check_destination, verify_runtime

ROOT = Path(__file__).resolve().parent.parent
# PawnIO 2.2.0 官方原安装器，签名和散列对应同一发行文件。
PAWNIO_SHA256 = "1f519a22e47187f70a1379a48ca604981c4fcf694f4e65b734aaa74a9fba3032"


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--runtime", type=Path, default=ROOT / "dist/Zhulong")
    parser.add_argument("--compiler", type=Path, default=ROOT / "out/installer-tools/compiler/ISCC.exe")
    parser.add_argument("--output", type=Path, default=ROOT / "dist")
    parser.add_argument("--pawnio-installer", type=Path,
                        help="将未修改的 PawnIO 2.2.0 官方安装器作为可选离线 CPU 温度组件打包")
    parser.add_argument("--task-cleanup", action="store_true",
                        help="仅在程序已实现并验证--uninstall-tasks后启用卸载任务清理")
    args = parser.parse_args()
    runtime = args.runtime.resolve()
    compiler = args.compiler.resolve()
    output = args.output.resolve()
    pawnio = args.pawnio_installer.resolve() if args.pawnio_installer else None
    if pawnio and (not pawnio.is_file() or hashlib.sha256(pawnio.read_bytes()).hexdigest() != PAWNIO_SHA256):
        raise SystemExit("PawnIO 2.2.0 官方安装器缺失或 SHA-256 不符。")
    if not compiler.is_file():
        raise SystemExit("缺少已核验的ISCC.exe；编译器仅放开发工具目录，不进入发行包。")
    check_destination(output)
    installer = output / ("Zhulong-" + VERSION + "-setup.exe")
    if installer.exists():
        raise SystemExit("安装包已存在，请另选输出目录。")
    checked = len(verify_runtime(runtime))
    output.mkdir(parents=True, exist_ok=True)
    command = [str(compiler), "/Q", "/DRuntimeDir=" + str(runtime),
               "/DOutputDir=" + str(output), "/DAppVersion=" + VERSION,
               "/DVersionInfoNumber=" + VERSION.split("-", 1)[0] + ".0"]
    if args.task_cleanup:
        command.append("/DEnableOwnedTaskCleanup")
    if pawnio:
        command.extend(["/DPawnIOInstaller=" + str(pawnio), "/DPawnIOSHA256=" + PAWNIO_SHA256])
    command.append(str(ROOT / "desktop/installer.iss"))
    subprocess.run(command, check=True)
    if not installer.is_file():
        raise SystemExit("编译器未生成预期安装包。")
    print(json.dumps({"installer": str(installer), "version": VERSION,
                      "app_id": "{4332A2F6-91D8-4441-897C-77A711B7E568}",
                      "runtime_files_verified": checked, "task_cleanup": args.task_cleanup,
                      "pawnio_sha256": PAWNIO_SHA256 if pawnio else None,
                      "size": installer.stat().st_size,
                      "sha256": hashlib.sha256(installer.read_bytes()).hexdigest()}, ensure_ascii=False))


if __name__ == "__main__":
    main()
