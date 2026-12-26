# AGENTS.md — EnergyStar Next

Windows 离电续航工具：WinUI 3 托盘应用 + 纯 C# 核心。对外文档见 `README.md`（功能 / 兼容性 / 命令行 / FAQ），版本历史见 `CHANGELOG.md`，开发细节见 `EnergyStarNext.WinUI/README.md`。

## 怎么跑

- 构建（x64，需 .NET 10 SDK）：`dotnet build EnergyStarNext.WinUI\EnergyStarNext.WinUI.csproj -c Debug -p:Platform=x64`
- 自检：`EnergyStarNext.WinUI\bin\x64\Debug\net10.0-windows10.0.19041.0\EnergyStarNext.exe --selftest`（58 项，退出码 0）；`--check-update` 可实测 GitHub 检查更新（退出码 0=成功）
- 干跑看会压谁：同上的 exe 加 `--dry-run --once --battery`（不改任何东西）
- 发布：改 `EnergyStarNext.WinUI\EnergyStarNext.WinUI.csproj` 的 `<Version>` → `powershell -ExecutionPolicy Bypass -File scripts\release.ps1`（publish → selftest → dist → zip → Inno Setup 编 Setup → `release\`）→ `gh release create vX.Y.Z release\EnergyStarNext-Setup-X.Y.Z.exe release\EnergyStarNext-vX.Y.Z-win-x64.zip release\...sha256 --title ... --notes-file ...` 上传资产；**不用 GitHub Actions**（仓库 Actions 已关闭）。发布后可用安装版 `--check-update` 复测，并删掉 `release\` 里的旧版本产物
- 安装器：`installer\EnergyStarNext.iss`（Inno Setup 6，`%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe`）。`DefaultDirName` 是 `{autopf}\EnergyStar Next`（带空格，别改回 `EnergyStarNext`：本机 Inno 往旧目录覆盖 exe 恒报 MoveFile 5）
- 可选签名：`scripts\sign.ps1 -PfxPath ...`（无证书跳过）

## 约定与坑（改代码前先看）

- 核心在 `EnergyStarNext\`，WinUI 工程用 `<Compile Include="..\EnergyStarNext\*.cs" Link="Core\..."/>` 链接；**新增核心文件要同时加进 csproj**。
- 发布是 framework-dependent（`WindowsAppSDKSelfContained=false`）：目标机需 .NET 10 桌面运行时 + Windows App Runtime 2.7；csproj 的 `TrimUnusedRuntimeAssets` 删 onnxruntime / DirectML 与其它架构——**别删 `runtimes\win\lib\net9.0\System.Management.dll`**（删了界面构造 FileNotFound）。
- DisplayConfig：flags 为 `QDC_ONLY_ACTIVE_PATHS` / `QDC_ALL_PATHS` 时 `currentTopologyId` 必须传 `NULL`（`IntPtr.Zero`），否则 `QueryDisplayConfig` 返回 87。结构体尺寸断言在 selftest 里。
- 托盘图标必须用 `System.Drawing.Icon`（HICON）；XAML `BitmapImage` IconSource 在 unpackaged WinUI 3 下首帧崩（0xc000027b）。
- 托盘菜单项必须用 `Command` 绑定（`H.NotifyIcon` 默认 `ContextMenuMode.PopupMenu` 把 `MenuFlyout` 转成原生弹出菜单，只执行 `Command`，`Click` 不触发——曾因此点“退出”等所有项无反应）；`ToggleMenuFlyoutItem` 同样用 `Command`，勾选状态在 `UpdateTray()` 调 `SyncMenu()` 同步（该模式下 `MenuFlyout.Opening` 不触发）。
- 窗口尺寸用 `XamlRoot.RasterizationScale`（`GetDpiForWindow` 激活前误报 96）。
- 单实例：命名 Mutex `Local\EnergyStarNext.SingleInstance`；`--exit` 广播 `RegisterWindowMessage("EnergyStarNext.ExitRequest")`，由 `PowerNotificationWindow` 接收后走 `TrayController.RequestExit()`。
- 安装器**不要设 `AppMutex`**（Inno 在 `PrepareToInstall` 之前检查，静默安装会中止 exit 1）；关闭运行中实例由 `[Code] PrepareToInstall → StopRunningApp` 调 `--exit`，等不到再 taskkill。`{app}` 常量在 `InitializeSetup` 里不可展开。
- 豁免优先级：黑名单 > 暂停 > 前台组 / 可见窗口 / 音频 / 最近 N 分钟 / 白名单 > 普通后台；只恢复自己压过的（PID + 启动时间 + `throttled.json` 对账）。
- 能耗账本 `EnergyBook.cs`（核心）：离电每 5 秒采样 `Metrics.Read()` 积分，写 `%LOCALAPPDATA%\EnergyStarNext\energy-daily.json`（干跑不记）；A/B 对照实测按「差值 > 2×均差标准误」判可信，`ComputeAbTest` 有自检、旧记录载入时自动重判。
- 检查更新在 `Updater.cs`（核心，纯解析 `ParseReleaseJson` / `TryParseTag` 有自检；网络只用 `CheckAsync` / `DownloadInstallerAsync`，仅访问 GitHub Releases API，不需 token；GitHub API 未登录限流 60 次/小时，403 错误要给出可读提示）。更新弹窗 `UpdateDialog` 与 `AddDialog`/`ConfirmDialog` 一样受“WinUI 同时只能开一个 ContentDialog”约束；`OnUpdatePrimary` 始终 `args.Cancel = true` 由代码控制关闭（下载完改按钮为「运行安装包」，点击后启动 Setup 再 `RequestExit()`）。自动检查只改按钮文字 + InfoBar，不自动弹窗。
- 改核心逻辑后跑 selftest；同步 `CHANGELOG.md` 当前版本段与 README 里的版本号 / 路径。
- `.workbuddy/`、`release/`、`battery-report.html` 已在 `.gitignore`，别提交。

## 目录

- `EnergyStarNext\` — 核心：Engine / AudioSessions / DisplayPower / SysPower / EnergyBook / Updater / ProcessTable / Settings / Native / Tests（另含第一代 WinForms 界面，仅历史参考）
- `EnergyStarNext.WinUI\` — WinUI 3 入口：App / MainWindow（含 `UpdateDialog`）/ TrayController / PowerNotificationWindow / Metrics / ProcRow / ProcChoice
- `installer\` — Inno 脚本 + 中文向导 + runtime_check / runtime_bootstrap
- `scripts\` — release.ps1 / sign.ps1 / install.ps1 / uninstall.ps1 / ui_smoke.py / power_probe.py
- `LICENSE`（GPL-3.0）、`CHANGELOG.md`

## 当前状态

- v0.11.1 已发布：https://github.com/choksta/EnergyStarNext/releases/tag/v0.11.1（修复托盘菜单点击无反应）
- 仅 x64；HDR 下刷新率未实测；Setup 未签名；检查更新支持手动/每 24h 静默查询 + 下载安装包并运行安装向导（不静默后台安装）；无 GitHub Actions
