# AGENTS.md — EnergyStar Next

Windows 离电续航工具：WinUI 3 托盘应用 + 纯 C# 核心。对外文档见 `README.md`（功能 / 兼容性 / 命令行 / FAQ），版本历史见 `CHANGELOG.md`，开发细节见 `EnergyStarNext.WinUI/README.md`。

## 怎么跑

- 构建（x64，需 .NET 10 SDK）：`dotnet build EnergyStarNext.WinUI\EnergyStarNext.WinUI.csproj -c Debug -p:Platform=x64`
- 预检（推荐）：`powershell -ExecutionPolicy Bypass -File scripts\preflight.ps1`（Debug 编译 → selftest 94 项 → 干跑 → --check-update）
- 自检：`EnergyStarNext.WinUI\bin\x64\Debug\net10.0-windows10.0.19041.0\EnergyStarNext.exe --selftest`（94 项，退出码 0）；`--check-update` 可实测 GitHub 检查更新（退出码 0=成功）
- 干跑看会压谁：同上的 exe 加 `--dry-run --once --battery`（不改任何东西）
- 发布：改 `EnergyStarNext.WinUI\EnergyStarNext.WinUI.csproj` 的 `<Version>` → `powershell -ExecutionPolicy Bypass -File scripts\release.ps1`（publish → selftest → dist → zip → Inno Setup 编 Setup → `release\`）→ `gh release create vX.Y.Z release\EnergyStarNext-Setup-X.Y.Z.exe release\EnergyStarNext-Setup-X.Y.Z.exe.sha256 release\EnergyStarNext-vX.Y.Z-win-x64.zip release\EnergyStarNext-vX.Y.Z-win-x64.zip.sha256 --title ... --notes-file ...` 上传 4 个资产（Setup.sha256 供内置更新校验 SHA-256）；**不用 GitHub Actions**（仓库 Actions 已关闭）。发布后可用安装版 `--check-update` 复测，并删掉 `release\` 里的旧版本产物。屎坑：`release.ps1` 的 `Compress-Archive` 开始报 `dist\EnergyStarNext.dll` 被占用（selftest 后短暂锁住，重试也不行）时：用 Python `zipfile` 从 `dist\` 打 zip + 手算 sha256，再调 ISCC 编 Setup（先确认 `.iss` 的 `MyAppVersion` 已同步）并补 Setup `.sha256`（格式 `HASH  文件名`，两个空格）。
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
- 能耗账本 `EnergyBook.cs`（核心）：离电每 5 秒采样 `Metrics.Read()`，写 `%LOCALAPPDATA%\EnergyStarNext\energy-daily.json`（干跑不记）；A/B 对照实测按「差值 > 2×均差标准误」判可信，`ComputeAbTest` 有自检、旧记录载入时自动重判。`Tick` 电量口径：优先 `RemainingMWh` 差（ΔRemainingCapacity，覆盖采样间隙与待机/唤醒）；容量 30 分钟不刷新置 `_deltaStalled` 退回功率积分，差值 ≤0 或 > 满充也退回；`EstimateSavedMWh` = 当日耗电 × 节流覆盖率 × pct/(100−pct)，`TrayController.OnEnergySample` 传 `r.RemainingMWh, r.FullMWh`。主界面刷新用 `TrayController.PowerNow()`（后台 5 秒采样缓存），别在 UI 线程调 `Metrics.Power()`。`SysPower.HibernateEnabled()` = 注册表 HibernateEnabled==1 **且** `hiberfil.sys` 存在（否则 powercfg /h on 建文件失败时误报已启用）。同一采样周期还跑 `ProcessEnergyTracker`（进程 CPU 时间 Top 排行，只算 CPU 占用不是瓦数）；`BatteryHealth.Read()` 后台调 `powercfg /batteryreport` 解析容量/循环（`ParseHtml` 有自检）。
- 持久化统一走 `Storage.WriteAtomic`（临时文件 + `File.Replace` + `.bak`）；解析失败先 `Storage.BackupCorrupt` 再重建，别直接 `File.WriteAllText`。
- 检查更新在 `Updater.cs`（核心，纯解析 `ParseReleaseJson` / `TryParseTag` / `ParseSha256` 有自检；网络只用 `CheckAsync` / `DownloadInstallerAsync`，仅访问 GitHub Releases API，不需 token；GitHub API 未登录限流 60 次/小时，403 错误要给出可读提示）。发布必须同时上传 `Setup.exe.sha256`，`CheckAsync` 会抓它、`DownloadInstallerAsync` 校验 SHA-256（缺失则退回大小校验并在界面写明）。更新弹窗 `UpdateDialog` 与 `AddDialog`/`ConfirmDialog` 一样受“WinUI 同时只能开一个 ContentDialog”约束；`OnUpdatePrimary` 始终 `args.Cancel = true` 由代码控制关闭（下载完改按钮为「运行安装包」，点击后启动 Setup 再 `RequestExit()`）；下载中 Secondary 按钮变「取消下载」并 `args.Cancel = true` 保持弹窗打开（取消后提示「已取消下载。」、按钮恢复、`.part` 已删；漏了这个 Cancel 弹窗会被直接关掉）。自动检查受 `Settings.AutoCheckUpdates` 控制，只改按钮文字 + InfoBar，不自动弹窗；更新说明用 `MarkdownLite.ToPlainText` 清洗。`UpdateDialog` 有「跳过此版本」`CheckBox`（写 `Settings.SkippedVersion`）：静默检查走 `Updater.ShouldOffer(hasUpdate, latest, silent ? skipped : "")`，手动检查始终弹窗。
- `StandbyDiag.cs` 跑 `powercfg /a`、`/lastwake`、`/devicequery wake_armed`：**重定向输出是 OEM 代码页（中文 GBK），不是 UTF-8**，统一用 `StandbyDiag.Decode`（UTF-16 → 严格 UTF-8 → `MultiByteToWideChar(GetOEMCP())` 回退）；直接设 `StandardOutputEncoding = UTF8` 会把中文全解成乱码、解析全错。`/sleepstudy`、`/waketimers` 需要管理员：sleepstudy 走 `SysPower.RunElevated` 按需提权。
- 临时暂停 / 演示模式在 `TrayController`：`_pauseUntil`、`_pauseUntilAc`、`_refreshHoldUntil` + 每 10 秒 `_holdTimer` → `CheckTimedStates()`；`ApplyDisplayPolicy` 先看 `_refreshHoldUntil`（生效时 Restore）；切 AC 的 `OnPowerEvent` 里若 `_pauseUntilAc` 则 `ResumeTimed`；手动 `TogglePause` 必须清掉定时状态。`PauseDetail` / `RefreshHoldDetail` 给状态卡拼文案。
- `Settings.Load` 损坏时填 `Settings.LoadRecoveryNote`；`Engine.RecoveredOnStart` 记录启动对账还原了几个进程——两者在 `MainWindow.OnRootLoaded` 用 InfoBar 提示（RuleInfo 4 秒自动关）。`Settings.RefreshInternalOnly` → `DisplayPower.LowerTo(target, internalOnly)`（内屏 = `outputTechnology == 0x80000000`）。合盖/待机唤醒后驱动可能把刷新率重置回默认，`ReassertDisplayAfterResume()` 在 resume 与亮屏事件后调 `DisplayPower.Reapply`（已降过且当前又高于目标才重降）并 2 秒后复查——别再只在 AC↔电池变化时才 `ApplyDisplayPolicy`。A/B 历史在 `EnergyBook.AbHistory`（最多 12 条），`EffectiveDeltaPct` 取可信值中位数。隐藏到托盘后 `TrayController.TrimWorkingSet()` 调 `K32EmptyWorkingSet`（实测 WS 213→56MB，私有提交 ~143MB 不变）。主界面 1000×1000 逻辑像素；`EnergyDialog` 用 `ContentDialog.Resources` 把 `ContentDialogMaxWidth` 改成 720（默认 548 会把三卡与进程行挤断），`Opened` 里 `EnergyScroll.ChangeView(…,0,…)` 拉回顶部。
- 安装器 `[UninstallRun]` 在卸载前调 `EnergyStarNext.exe --exit`（先还原再删文件）；改 `.iss` 保持 UTF-8 BOM。
- 改核心逻辑后跑 selftest；同步 `CHANGELOG.md` 当前版本段与 README 里的版本号 / 路径。
- `.workbuddy/`、`release/`、`battery-report.html` 已在 `.gitignore`，别提交。

## 目录

- `EnergyStarNext\` — 核心：Engine / AudioSessions / DisplayPower / SysPower / EnergyBook / ProcessEnergy / BatteryHealth / StandbyDiag / Updater / Storage / MarkdownLite / ProcessTable / Settings / Native / Tests（第一代 WinForms 已移除，git 历史可查）
- `EnergyStarNext.WinUI\` — WinUI 3 入口：App / MainWindow（含 `UpdateDialog`）/ TrayController / PowerNotificationWindow / Metrics / ProcRow / ProcChoice
- `installer\` — Inno 脚本 + 中文向导 + runtime_check / runtime_bootstrap
- `scripts\` — preflight.ps1 / release.ps1 / sign.ps1 / install.ps1 / uninstall.ps1 / ui_smoke.py / power_probe.py
- `LICENSE`（GPL-3.0）、`CHANGELOG.md`

## 当前状态

- v0.14.1 已发布：https://github.com/choksta/EnergyStarNext/releases/tag/v0.14.1（修「合盖待机再打开 60Hz→120Hz」：`DisplayPower.Reapply` + `TrayController.ReassertDisplayAfterResume` 在 resume/亮屏后校验并 2 秒复查）；v0.14.0：复检修复：休眠状态以 hiberfil.sys 为准不再误报、能耗改用 ΔRemainingCapacity 计电、约省改 M×节流覆盖率×Δ/(1−Δ)、UI 线程不再查 WMI、能耗弹窗重排为三块大数字+分节+小条排行+折叠口径；v0.13.0：P0/P1 收口：配置损坏/异常退出恢复提示、卸载前优雅退出、Top6 一键加白、A/B 历史中位数、待机诊断、临时暂停/演示模式、仅内屏降刷新率、关于与帮助、规则冲突/配置导入导出/进程搜索/跳过版本、隐藏后释放工作集；v0.12.1 修更新弹窗取消下载；v0.12.0 原子写、更新 SHA-256、自动检查开关、电池健康、导出报告、清理 legacy）
- 未做：代码签名（需证书）、Core 类库 + xUnit/FlaUI 重构、英文 UI 资源化；懒加载主窗口（仅做了隐藏后 EmptyWorkingSet）
- 仅 x64；HDR 下刷新率未实测；Setup 未签名；检查更新支持手动/每 24h 静默查询 + 下载安装包并运行安装向导（不静默后台安装）；无 GitHub Actions
