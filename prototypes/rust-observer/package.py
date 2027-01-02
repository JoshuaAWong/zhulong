"""从锁定的离线缓存构建独立原型。仅打包列出的文件，用户配置永不作为输入。"""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import tomllib
import zipfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
NAME = "zhulong-observer.exe"


def notices():
    info = json.loads(subprocess.check_output(
        ["cargo", "metadata", "--locked", "--offline", "--format-version", "1"], cwd=HERE))
    sysroot = Path(subprocess.check_output(["rustc", "--print", "sysroot"], encoding="utf-8").strip())
    rust = sysroot / "share/doc/rust"
    entries = [("Rust", rust / "COPYRIGHT"), ("Rust", rust / "LICENSE-MIT")]
    for pkg in sorted(info["packages"], key=lambda p: p["name"]):
        if not pkg["source"]:
            continue
        folder = Path(pkg["manifest_path"]).parent
        files = [p for p in folder.iterdir() if p.name.lower() in ("license-mit", "license-unicode")]
        if not files or "MIT" not in pkg["license"]:
            raise SystemExit(f"请核对新增依赖的授权文件：{folder.name}")
        entries.extend((folder.name, f) for f in sorted(files))
    return "\n".join(f"{name} / {p.name}\n\n{p.read_text(encoding='utf-8')}" for name, p in entries)


def main():
    version = tomllib.loads((HERE / "Cargo.toml").read_text(encoding="utf-8"))["package"]["version"]
    cargo = Path(os.environ.get("CARGO_HOME", Path.home() / ".cargo")).resolve()
    target = ROOT / "out/observer-package"
    flags = [f"--remap-path-prefix={cargo}=/cargo", f"--remap-path-prefix={HERE}=/observer",
             "-C", "link-arg=/Brepro", "-C", "target-feature=+crt-static"]
    subprocess.run(["cargo", "build", "--release", "--locked", "--offline", "--bin", "zhulong-observer",
                    "--target", "x86_64-pc-windows-msvc", "--target-dir", target], cwd=HERE, check=True,
                   env=dict(os.environ, CARGO_ENCODED_RUSTFLAGS="\x1f".join(flags)))
    exe = (target / "x86_64-pc-windows-msvc/release" / NAME).read_bytes()
    config = (HERE / "observer.example.json").read_bytes()
    if json.loads(config)["enabled"] is not False:
        raise SystemExit("独立试用包必须默认关闭监听")
    files = {NAME: exe, "observer.json": config, "使用说明.txt": (HERE / "使用说明.txt").read_bytes(),
             "LICENSE": (ROOT / "LICENSE").read_bytes(), "THIRD_PARTY_NOTICES.txt": notices().encode("utf-8")}
    dist = ROOT / "dist"
    dist.mkdir(exist_ok=True)
    output = Path(tempfile.mkdtemp(prefix="observer-", dir=dist))
    name = f"Zhulong-Observer-{version}-win-x64"
    folder = output / name
    folder.mkdir()
    package = output / (name + ".zip")
    with zipfile.ZipFile(package, "x") as archive:
        for filename, data in files.items():
            (folder / filename).write_bytes(data)
            archive.writestr(zipfile.ZipInfo(name + "/" + filename), data, zipfile.ZIP_DEFLATED)
    with zipfile.ZipFile(package) as archive:
        if len(archive.infolist()) != len(files) or any(archive.read(name + "/" + k) != v for k, v in files.items()):
            raise SystemExit("原型包核对失败")
    print(json.dumps(dict(path=str(package), exe_sha256=hashlib.sha256(exe).hexdigest(),
                          sha256=hashlib.sha256(package.read_bytes()).hexdigest()), ensure_ascii=False))


if __name__ == "__main__":
    main()
