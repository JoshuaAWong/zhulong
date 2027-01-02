# 烛龙 · 墨信与只读采样原型

Windows x64 独立实验。既有 .NET 托盘、挂件、配置、账本和处置仍由原实例管理。原型没有安装步骤、开机任务、网络服务或自动处置入口。试用包不包含驱动、测试工具和真实数据。

## 先看效果

解压独立 ZIP，双击 `zhulong-observer.exe`。四条标明「预览」的提示在主屏上方从右向左移动，约 5 秒后退出。双击不读取设置，也不会订阅任何来源。实际使用见[使用说明](使用说明.txt)。

在解压目录打开 PowerShell。先改同目录 `observer.json` 的 `enabled` 为 `true`，选择需要的来源。第一条命令用自己的样式预览，第二条才启动真实监听。停止时在另一个 PowerShell 窗口执行第三条。更改配置后需要重启原型。

~~~powershell
.\zhulong-observer.exe preview .\observer.json | Out-Host
.\zhulong-observer.exe listen 2>&1 | Out-Host
.\zhulong-observer.exe stop | Out-Host
~~~

| 配置 | 范围和作用 |
| --- | --- |
| enabled | 总开关。默认 false，关闭时 listen 直接退出。 |
| wechat、qq、system、codex | 分别控制四类来源。system 同时控制烛龙资源告警。 |
| theme、opacity | day 纸色或 night 墨色，整体不透明度 25–100。 |
| lanes、top_percent | 1–4 条轨道，从主屏工作区顶部 0–70% 开始，按可用高度限制位置。 |
| duration_ms、font_px | 每条 3000–20000 毫秒，基准字号 16–40，按 DPI 和工作区缩放。 |

不认识的字段或越界值会报错。未配置来源、独立权限不足或未启用事件日志时，先查看启动输出。一个来源不可用可以继续使用其余可用来源，全部不可用则退出。只允许同一会话一个真实监听实例。停止使用时执行 stop 即可，不用改回桌面版设置。

## 信号和限制

- 微信仅观察后台 Weixin.exe、WeChat.exe 的任务栏闪动。QQ 观察 QQ.exe 的后台闪动和本机匹配的 Windows 推送。客户端前台、免打扰或不发闪动时可能没有提示。闪动只表示请求注意。程序不读聊天数据库、会话名或正文，不激活窗口、不点按、不注入、不确认通知。
- Windows 监听 System 的严重、错误和资源耗尽事件。烛龙通知使用已有的 Zhulong.Monitor 标识。仅接收启动后系统过滤出的事件句柄，不读取通知正文。没有启用相应日志时不会自动修改系统设置。
- Codex 在 `CODEX_HOME/sessions` 或默认 `%USERPROFILE%/.codex/sessions` 下追踪发生变更的 rollout JSONL 文件。识别任务开始、完成、失败、中止及指定的等待输入调用。原始字节会短暂经过内存，解析只取时间、类型、工具名及错误是否存在，不输出请求或回复，不改文件。只接受本轮开始后、毫秒精度 UTC 的完整记录。跨会话不显示项目名，不做当前任务归属推断。
- 同类事件 3 秒内合并，每类最多排一个。系统提示优先，排队满 30 秒丢弃。高峰期可能省略部分中间状态。每个变更文件只读取末尾最多 256 KiB，保存最近 128 个文件的位置，通知缓冲溢出会提示缺测。没有历史回放或补发。
- 真实聊天来信及未读状态仍须有自然到达事件时复核。不要为验收向联系人发消息。

## 构建和打包

从仓库根目录在 Windows x64 开发环境运行。此次使用 Rust 1.101.0 MSVC、Visual Studio Build Tools 的 MSVC 14.50、Windows SDK 10.0.26100、Python 3.13 和 .NET SDK 10.0.404。普通用户无需这些工具。包管理缓存首次下载后可离线重建。

~~~powershell
$proto = "prototypes/rust-observer"
$manifest = "$proto/Cargo.toml"
cargo fetch --locked --manifest-path $manifest
cargo fmt --manifest-path $manifest --check
cargo test --manifest-path $manifest --locked --offline --target-dir out/rust
cargo clippy --manifest-path $manifest --locked --offline --all-targets --target-dir out/rust -- -D warnings
cargo build --manifest-path $manifest --locked --offline --release --target-dir out/rust
python -X utf8 "$proto/package.py"
~~~

打包器使用 `Cargo.toml` 中的原型版本，只编译主程序，离线读取锁定的依赖和 Rust 许可。需要工具链自带的 `share/doc/rust/COPYRIGHT` 和 `LICENSE-MIT`。打包时静态链接 C 运行库，链接器使用 `/Brepro`，重映射缓存与源码路径。在 `dist/observer-*` 新目录输出独立试用目录、ZIP 和控制台摘要。默认包内只含 EXE、关闭的示例配置、说明、项目和第三方许可。不能将试用包交给 .NET 更新器。不同工具链或换行规则可能影响摘要。

## 复验

用本机已有的 psutil、pywin32 做外部观察，它们不进入试用包。测量的可执行文件必须是刚刚构建过的可信程序。先执行上节构建命令，再运行以下命令。想复验打包版本时用 `--rust` 明确传入该包内的程序路径。

~~~powershell
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = "false"
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = "false"
dotnet publish "$proto/reference/Reference.csproj" -c Release -r win-x64 --self-contained true -p:RestoreLockedMode=true -p:DebugType=None -o out/ref
.\out\rust\release\zhulong-observer.exe sample | Out-Host
.\out\rust\release\zhulong-observer.exe sample-fast | Out-Host
python -X utf8 "$proto/measure.py" --pairs 65 --interval 1
python -X utf8 "$proto/measure.py" --fast --pairs 65 --interval 1
python -X utf8 "$proto/measure.py" --pairs 60 --interval 30
python -X utf8 "$proto/measure.py" --fast --pairs 60 --interval 30
~~~

默认对照编入主线 NativeCounters.cs 的程序，含 CPU、单核峰值、物理内存、系统提交和物理盘读写累计量。快采对照直接调用主线 SystemMonitor.Collect，增加分页文件、非回环活动网卡的上下行和四项进程前五名。进程身份用 PID 与创建时间，速率按单调时钟差分，零速率不排。进程 I/O 含管道等，和物理盘读写不同。Rust 快采不运行提交增长分析、空闲资格检查或动作。两端均不启动完整宿主。

可选的 `--desktop-pid` 只旁观已核对的 Zhulong 主进程和进程树。`--observer-pid` 可附加已在运行的弹幕进程。进程树增减时只累加跨采样点身份一致的成员，短命进程可能漏记。结果写入 `out/acceptance`，含本机过程数据，分享前只取汇总。GPU 引擎无 PID 样本时记空，磁盘归因依赖 Windows x64 系统信息类 148，权限或布局不合时也记空。

以下命令按需运行。第一条只显示一条 3.2 秒的测试弹幕，需保持前台和底层窗口不动。第二条在独立桌面运行 40 轮约 2 分钟，不切换桌面。两条都可用 `--rust` 指定试用包程序。第三条只读历史匹配和两次自然到达的系统事件，需本机有 QQ 推送和系统历史，最长约 10 分钟。显卡实验仅适用于安装了对应驱动接口的 NVIDIA 机器。

~~~powershell
python -X utf8 "$proto/verify_preview.py"
python -X utf8 "$proto/verify_preview.py" --events 40
cargo test --manifest-path $manifest --locked --offline --target-dir out/rust -- --ignored
cargo build --manifest-path $manifest --locked --offline --release --example gpu --target-dir out/rust
python -X utf8 "$proto/measure_gpu.py"
~~~

`--events` 关闭微信、QQ 和系统来源，为子进程指定临时 CODEX_HOME，验证历史跳过、半行补齐、300 条重复合并及四轨同时显示。每轮核验分层、鼠标穿透与禁止激活样式，等待窗口自动清空，检查 GDI、USER 回到基线和写入量不增加。在 `out/acceptance/preview-*/events.json` 保存全部轮次、句柄数和私有提交。已有监听时测试进程退出，不停止已有实例。该模式只验合成事件，不能证明真实客户端通知或聊天的未读状态。

显卡实验在单独进程按需载入系统 NVML，查询第一张卡。用与主线 SlowMetrics 相同参数启动 nvidia-smi，前后各取一次驱动读数。只比较设备温度、整卡利用率和显存。命令含进程启动，原生调用耗时不含初始化。二者不能换算成整套应用的加速倍数。详见[阶段证据与继续条件](../../docs/Rust渐进重构.md)。
