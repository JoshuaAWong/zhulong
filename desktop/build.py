"""构建独立便携运行目录；不修改旧烛龙或用户数据。"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parent.parent
PROJECT = ROOT / "desktop" / "Zhulong.Desktop"
WEB_SOURCE = PROJECT / "Web"
CSPROJ = PROJECT / "Zhulong.Desktop.csproj"
VERSION = ET.parse(CSPROJ).findtext("PropertyGroup/Version")
MANIFEST = "runtime-manifest.json"


def check_destination(path):
    # 允许另选暂存盘，但不能往运行实例或它的数据、更新目录下写。
    for parent in (path, *path.parents):
        if (parent / MANIFEST).exists() or (parent / "Zhulong.exe").exists() or (parent / "installation.json").exists():
            raise SystemExit(f"拒绝向已有烛龙实例内构建：{parent}")


def runtime_files(root):
    # ZIP 和安装器必须使用完全相同的文件集，发现混入文件立即中止。
    files = {}
    for path in sorted(root.rglob("*")):
        relative = path.relative_to(root)
        if (path.is_symlink() or path.is_junction() or path.name.casefold() in
                {"data", "updates", "installation.json", "settings.json", "actions.json", ".git", ".env"}
                or path.suffix.lower() in {".cs", ".csproj", ".sln", ".py", ".pyc", ".rs", ".pdb",
                                           ".db", ".db-wal", ".db-shm", ".sqlite", ".sqlite3", ".jsonl", ".log"}):
            raise SystemExit(f"运行目录含非发行内容：{relative}")
        if path.is_file() and relative.as_posix() != MANIFEST:
            files[relative.as_posix()] = {"size": path.stat().st_size, "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}
    for name in ("Zhulong.exe", "Web/index.html", "Assets/zhulong-next.ico"):
        if name not in files:
            raise SystemExit(f"运行产物缺少：{name}")
    return files


def verify_runtime(root):
    manifest = root / MANIFEST
    if manifest.is_symlink() or not manifest.is_file():
        raise SystemExit("需要独立构建的运行清单。")
    files = runtime_files(root)
    if json.loads(manifest.read_text(encoding="utf-8-sig")) != {"version": VERSION, "mode": "portable", "files": files}:
        raise SystemExit("版本、文件集或摘要与运行清单不一致。")
    return files


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, default=ROOT / "dist" / "Zhulong")
    local_sdk = ROOT / "out/p0-tools/dotnet-local/dotnet.exe"
    parser.add_argument("--sdk", type=Path, default=local_sdk if local_sdk.exists() else shutil.which("dotnet"))
    args = parser.parse_args()
    output = args.output.resolve()
    archive = output.parent / f"Zhulong-{VERSION}-win-x64.zip"
    check_destination(output)
    if output.exists() or archive.exists():
        raise SystemExit("请指定新的构建目录及包路径，已有运行目录或同名 ZIP 不会被覆盖。")
    if args.sdk is None or not args.sdk.is_file():
        raise SystemExit("请用 --sdk 指定 .NET 10 SDK 的 dotnet.exe。")
    output.mkdir(parents=True)
    environment = os.environ.copy()
    environment.update(DOTNET_ROOT=str(args.sdk.resolve().parent),
                       DOTNET_CLI_HOME=str(ROOT / "out/p0-tools/dotnet-home"),
                       NUGET_PACKAGES=environment.get("NUGET_PACKAGES", str(ROOT / "out/p0-tools/nuget")),
                       DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1",
                       DOTNET_GENERATE_ASPNET_CERTIFICATE="false", DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="false")
    subprocess.run([str(args.sdk.resolve()), "publish", str(CSPROJ), "-p:RestoreLockedMode=true",
                    "-c", "Release", "-r", "win-x64", "--self-contained", "true", "-o", str(output),
                    "-p:Version=" + VERSION, "-p:UseSharedCompilation=false", "-p:DebugType=None"], check=True, env=environment)
    web = output / "Web"
    web.mkdir(exist_ok=True)
    html = (WEB_SOURCE / "index.html").read_text(encoding="utf-8")
    names = re.findall(r'(?:src|href)="([^"#]+\.(?:css|js))"', html)
    for name in names:
        shutil.copy2(WEB_SOURCE / name, web / name)
    assets = web / "assets"
    assets.mkdir(exist_ok=True)
    # 仅当前已选两组昼夜图和品牌，不分发候选图、源工程或设计记录。
    for name in ["ink-day-v7.png", "ink-night-v7.png", "ink-header-day-v3.png", "ink-header-night-v3.png", "zhulong-coiled-mark.svg"]:
        shutil.copy2(WEB_SOURCE / "assets" / name, assets / name)
    shutil.copy2(PROJECT / "Assets" / "zhulong-next.png", assets / "zhulong-next.png")
    html = html.replace('href="assets/zhulong-coiled-mark.svg" type="image/svg+xml"', 'href="assets/zhulong-next.png" type="image/png"')
    for name in ("live.js", "live.css", "portal.js"):
        shutil.copy2(PROJECT / "Web" / name, web / name)
    html = html.replace("</head>", '<link rel="stylesheet" href="live.css"><script src="portal.js" defer></script><script src="live.js" defer></script></head>')
    (web / "index.html").write_text(html, encoding="utf-8", newline="\n")
    shutil.copy2(ROOT / "desktop/Zhulong.Runtime/Providers/AI/THIRD_PARTY_NOTICES.md", output / "THIRD_PARTY_NOTICES.md")
    shutil.copy2(ROOT / "LICENSE", output / "LICENSE")
    (output / "使用说明.txt").write_text(
        "烛龙新版替代候选版（朱红方印图标，便携）\n双击 Zhulong.exe；关闭窗口后留在托盘，托盘菜单可打开或彻底退出。\n"
        "数据在data目录，升级保留该目录；运行无需源码、Python或Node。\n"
        "需要系统已有Microsoft Edge WebView2 Runtime；本包不会自动安装。\n"
        "本程序独立采样，不连接旧烛龙；托盘提供设置、暂停、限流、导入及按需浏览器入口。\n", encoding="utf-8", newline="\n")
    files = runtime_files(output)
    (output / MANIFEST).write_text(json.dumps({"version": VERSION, "mode": "portable", "files": files}, ensure_ascii=False, indent=2), encoding="utf-8", newline="\n")
    with zipfile.ZipFile(archive, "x", zipfile.ZIP_DEFLATED) as package:
        for name in (*files, MANIFEST):
            # ZipInfo 用标准纪元，避免文件时间或目录遍历顺序改变包摘要。
            package.writestr(zipfile.ZipInfo("Zhulong/" + name), (output / name).read_bytes(), zipfile.ZIP_DEFLATED)
    with archive.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    print(json.dumps({"runtime": str(output), "archive": str(archive), "version": VERSION, "files": len(files),
                      "sha256": digest,
                      "bytes": sum(item["size"] for item in files.values())}, ensure_ascii=False))


if __name__ == "__main__":
    main()
