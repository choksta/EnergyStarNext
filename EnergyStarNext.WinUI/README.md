# EnergyStar Next v0.14.1（WinUI 3 / Fluent 版）

基于 [EnergyStarX](https://github.com/JasonWei512/EnergyStarX)（GPL-3.0）与 [EnergyStar](https://github.com/imbushuo/EnergyStar) 思路重写的 Windows 11 离电续航工具。界面为 WinUI 3（Windows App SDK 2.7.2，Fluent 原生控件）；共享核心在 `..\EnergyStarNext\`（Engine / AudioSessions / DisplayPower / SysPower / EnergyBook / StandbyDiag / Updater / Settings / Native / Tests 等）。

## 安装与运行

```text
# 方式一（推荐）：安装包，双击即可（无需管理员，装到 %LOCALAPPDATA%\Programs\Energy Star Next；从旧版本升级沿用原目录 Programs\EnergyStar Next）
release\EnergyStarNext-Setup-0.14.1.exe

# 方式二：release\EnergyStarNext-v0.14.1-win-x64.zip 解压后双击 install.cmd（脚本安装，效果相同）

# 方式三：不安装，直接跑 dist\EnergyStarNext.exe（约 40.7MB，需要系统已安装下面两个运行时）
```

- **运行时依赖（v0.7.0 起改为框架依赖，包体从 246MB 砍到 44.8MB）**：需要微软的 **Windows App Runtime 2.7**（Windows App SDK 2.7.2）和 **.NET 10 桌面运行时**。安装器启动时会自动检测，缺哪个就询问并下载官方安装器静默补装（Windows App Runtime 约 120MB、.NET 10 桌面运行时约 58MB，需联网）；拒绝或失败时给出官方下载链接。
- **升级 / 重装**：安装器在整个安装开始前调用 `EnergyStarNext.exe --exit`，让正在运行的实例广播退出请求并**优雅退出**（还原后台进程节流与 120Hz、清理状态文件），然后才覆盖文件。v0.6 及更早的版本不认识 `--exit`，会被 `taskkill` 兜底结束（刷新率记录在 `display.json`，下次启动会还原）。静默升级（`/VERYSILENT`）在应用运行时也能成功。
- 卸载：`设置 > 应用 > EnergyStar Next > 卸载`（或安装目录里 `unins000.exe`）；脚本安装用 `scripts\uninstall.ps1`。卸载会清空安装目录、快捷方式与卸载项，配置与日志保留。
- 重新发版：改 `EnergyStarNext.WinUI.csproj` 的 `<Version>` 后运行 `scripts\release.ps1`，一条流水线完成 publish → selftest → 同步 dist（附带安装脚本）→ `release\...zip` + `.sha256` → 用 Inno Setup（`%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe`，winget 装 `JRSoftware.InnoSetup`）自动同步 `.iss` 版本号并编出 `Setup.exe`；没有 ISCC 则跳过安装包。产物用 `gh release create vX.Y.Z release\EnergyStarNext-Setup-X.Y.Z.exe ...` 上传到 GitHub Releases（不走 Actions）。
- 单实例：重复启动只会把已有窗口拉到前台（命名 Mutex + FindWindow）。
- 首次启动弹一次引导；关窗只隐藏到托盘并首次弹气泡提示。
- 命令行：`--dry-run`（不改任何东西）/ `--once` / `--battery` / `--selftest`（94 项自检）/ `--exit`（请运行中的实例优雅退出，安装器与脚本在用）/ `--check-update`（检查一次更新并打印结果，退出码 0=成功）。

## 功能（v0.14.1）

- **Mica 背景 + 自定义标题栏**，按 `XamlRoot.RasterizationScale` 居中定尺寸（1000×1000 逻辑像素；能耗弹窗内容最大宽 720）。
- 状态卡：状态圆点 + 大字状态 + 副标题（离电/插电 · 直流叠加模式 · 休眠状态 · **熄屏深档 待命/已激活** · 前台应用）+ **“证据”一行**（当前放电功率 W / 本次电池已耗 mWh / 本次已压后台 CPU 秒数 / 主屏刷新率 Hz）+ 「能耗详情」按钮 + 暂停/恢复按钮（临时暂停 / 暂停到插电时大字显示到期时间；演示模式在副标题显示）。
- **v0.14.1 修复**：合盖待机再打开后，系统/驱动把刷新率重置回默认时自动重新降回目标（休眠恢复 + 亮屏事件后校验，2 秒后复查；`DisplayPower.Reapply`）。
- **v0.14.0 修复 / 优化**：休眠状态改以 `hiberfil.sys` 是否存在为准（不再在休眠文件没建出来时误报「休眠已启用」），「启用休眠」失败会明确提示 C 盘空间不足；耗电记账改用电池剩余容量差（覆盖采样间隙与待机/唤醒），「约省」改按节流覆盖时段 × Δ/(1−Δ) 推算；主界面读数改用后台采样缓存不再每秒查 WMI；**能耗与节省弹窗重排**——顶部三块大数字（本次会话 / 今日 / 今日约省）+ 分节（电池健康 · A/B 对照实测 · 进程 Top 6 带占比小条与加白 · 待机诊断 · 近 7 天）+ 折叠口径说明，弹窗加宽到 720。
- **v0.13.0 新增**：配置损坏 / 上次异常退出（已还原 N 个进程）启动提示条；托盘菜单「临时暂停 30 分钟 / 1 小时 / 暂停到插电 / 2 小时内不降刷新率（演示/会议）」，状态卡显示「已暂停（暂停至 HH:mm）」，副标题显示演示模式截止时间；「仅降内屏（外接显示器保持原刷新率）」开关；被节流进程搜索框；规则冲突提示（同一规则同时在白/黑名单时黄条提醒）、配置导入/导出（JSON）；「关于与帮助」弹窗（GitHub/Releases、常见问题、重看首次引导、打开配置文件夹）；更新弹窗「跳过此版本」；能耗弹窗：进程 Top 6 每行「加入白名单」、A/B 历史与中位数「约省」、**待机诊断**（powercfg /a、/lastwake、可唤醒设备）+「待机报告（需管理员）」+「电池与电源设置」与充电上限建议；隐藏到托盘后用 `EmptyWorkingSet` 归还工作集；卸载前安装器调 `--exit` 优雅退出。
- **v0.12.1 修复**：更新弹窗下载中点「取消下载」不再把弹窗关掉——取消后保留弹窗、提示「已取消下载。」、进度条收起、按钮恢复「下载安装包 / 打开发布页」，`.part` 同步删除，可立即重下。
- **v0.12.0 新增**：节能开关卡加「自动检查更新」开关（关闭后启动不再查询 GitHub，仍可手动检查）；能耗弹窗加**电池健康**（powercfg 电池报告：设计/满充容量、损耗、循环）、**进程能耗影响 Top 6**（按进程 CPU 时间相对整机，只反映 CPU 占用不是瓦数，标注已节流）与「导出报告…」（Markdown 写到 `%LOCALAPPDATA%\EnergyStarNext\energy-report-*.md`）；更新弹窗说明按 Markdown 清洗展示、下载中「打开发布页」变「取消下载」、有 `.sha256` 资产时校验 SHA-256（否则退回大小校验并提示）；配置/账本/显示状态改原子写入并保留 `.bak`，配置损坏时另存 `.corrupt-<时间>`。第一代 WinForms 遗留源码已从仓库移除（git 历史可查）。
- **能耗账本 + A/B 对照实测**：「能耗详情」弹窗（`EnergyDialog`，标题「能耗与节省」）——每 5 秒读电池状态，耗电优先用剩余容量之差（覆盖采样间隙与待机/唤醒，异常才退回功率×时间）记出本次会话 / 今日 / 近 7 天的耗电（Wh）、离电时长、节流覆盖率；「测一测（约 6 分钟）」跑两段各 3 分钟（节能生效 vs 全部暂停，期间阻止熄屏、接电即中止）比较平均放电功率，给 ΔW/Δ% + 均差标准误 + 样本数，差值 > 2×标准误才「可信」，历史保留≤12 次；「今日约省」= 节流生效时段耗电 × Δ/(1−Δ)（Δ 取可信实测中位数），没有就显示 `—`。v0.14.0 重排：三块大数字卡 + 分节（电池健康 / A/B / 进程 Top 6（占比小条 + 加白）/ 待机诊断 / 近 7 天）+ 折叠口径说明。`EnergyBook.cs` 核心，`TrayController` 5 秒采样 + `StartAbTest`，`Metrics.Read()` 读 WMI。
- **暂停 = 全部放开**：停节流 + 还原刷新率 + 托盘变琥珀暂停图标；恢复时按当前策略重新套用。
- **熄屏深档**：订阅 `GUID_CONSOLE_DISPLAY_STATE`，熄屏且离电时，已压的后台进程额外进入 `PROCESS_MODE_BACKGROUND_BEGIN`（CPU/IO/内存优先级一起降）；亮屏、暂停、切 AC、退出时退出深档或整体还原。只看“真正没窗口的后台进程”（前台、最近用过、有可见窗口的应用整组都不在深档名单里）。
- 节能开关卡：离电节流 / 插电也节流 / 离电降刷新率（目标 60 / 90 / 120 Hz / 最低可用 下拉 + 「仅降内屏」勾选）/ **播放音频的程序不节流**（CoreAudio 活跃音频会话，默认开）/ 开机自动启动（HKCU Run）/ 自动检查更新；按钮：启用休眠（UAC；失败会提示磁盘空间不足）、导出诊断（zip：配置+日志+电池报告+info.txt）、打开日志、退出程序。
- **音频播放豁免**：`AudioSessions.cs` 枚举 CoreAudio 渲染会话里状态为 Active 的进程（2 秒缓存，任何失败返回空集），Engine 把这些 PID 并入豁免组——后台听歌/看视频（无可见窗口、早过了“最近用过”窗口）不会被节流，也不会进熄屏深档；黑名单仍优先。
- **跨硬件通用性（v0.9.0）**：无系统电池（`BatteryFlag == 128`）一律按插电处理（台式机安全）；内置白名单加 Synaptics / ELAN / Alps 触摸板与 Realtek / Nahimic / Waves 音频常驻；「补齐推荐白名单」加各家厂商控制中心（ROG / Legion / MSI Center / OMEN / Dell 等）；刷新率目标新增「最低可用」（≥48Hz 最低档，适配 144/165/240Hz 屏）；窗口尺寸下限 640×560 逻辑像素，小屏 / 高 DPI 可滚；诊断包 info.txt 增加 WMI 硬件摘要（CPU/显卡/机型/电池/OS）；安装器要求 Windows 10 1809+。
- **多屏 / HDR 友好的刷新率切换**：`DisplayPower` 改用 DisplayConfig（`QueryDisplayConfig` / `SetDisplayConfig`），对每条活动显示路径单独改 `refreshRate`，只动刷新率这一项、不重置 HDR/高级颜色；驱动/远程会话不支持时自动回退到原 GDI 主屏逻辑。`display.json` 改为按显示路径记录（兼容旧版单屏格式）。
- 进程卡：实时列表 + 搜索框，每行「加入白名单」链接（点了立刻写入并恢复该进程）。
- 规则卡：白名单/黑名单文本框 + 添加…（进程多选/搜索/exe 文件选择，即写即生效）+ 移除…（勾选现有规则删除）+ 补齐推荐白名单 + 导入… / 导出…（JSON）+ 保存并应用规则（黑名单新增/变更先弹确认；同一规则同时在白/黑名单时黄条提醒）。
- **检查更新（v0.11.0）**：底部版本行加「检查更新」链接（托盘右键菜单也有「检查更新…」），启动 6 秒后还会静默检查一次（每 24 小时最多一次，`Settings.LastUpdateCheckUnix`）。检查请求 `api.github.com/repos/choksta/EnergyStarNext/releases/latest`（`Updater.cs`，纯解析 `ParseReleaseJson` 有自检）；有新版本时弹 `UpdateDialog`：更新说明（可滚动）、发布时间、安装包名与大小，按钮「下载安装包」→ 下载到 `%LOCALAPPDATA%\EnergyStarNext\updates\`（进度条、按资产大小校验，不符即删除返错）→ 变「运行安装包」→ 启动 Setup 并 `RequestExit()` 优雅退出（Setup 的 `PrepareToInstall` 也会调 `--exit` 兜底）；「打开发布页」用默认浏览器打开 Release 页。下载中可点「取消下载」（弹窗保留并提示「已取消下载。」，可立即重下）或关闭弹窗取消下载（`.part` 清理）。
- 托盘：三态图标（运行绿 / 待机灰 / 暂停琥珀），右键原生 `MenuFlyout`，左键唤醒主窗口。主界面尺寸 1000×1000 逻辑像素；右键菜单含临时暂停 / 暂停到插电 / 2 小时不降刷新率 / 关于与帮助。**菜单项必须用 `Command` 绑定**（H.NotifyIcon 默认 `ContextMenuMode.PopupMenu` 转成系统原生弹出菜单，只执行 `Command`、不触发 `Click`）；勾选状态由 `UpdateTray()` 里的 `SyncMenu()` 同步（`MenuFlyout.Opening` 在该模式下不会触发）。
- 电源事件：隐藏顶层窗口收 `WM_POWERBROADCAST`（电源状态变化、睡眠恢复、显示器开关），不再轮询；同一个隐藏窗口还监听注册消息 `EnergyStarNext.ExitRequest`，用于 `--exit` 的优雅退出请求。

## 行为与配置

| 项 | 说明 |
|---|---|
| 节流策略 | 黑名单 > 前台豁免（前台进程 + 父链应用 + 同名进程 + 后代 + 有可见窗口应用的整组）> 最近 2 分钟 > 白名单；只还原自己压过的进程（PID+启动时间 + throttled.json 崩溃对账） |
| 后台降压 | 常规档：EcoQoS + `IGNORE_TIMER_RESOLUTION` + `IDLE_PRIORITY_CLASS`；熄屏深档再加 `PROCESS_MODE_BACKGROUND_BEGIN` |
| 离电降刷新率 | 首选 DisplayConfig 按显示路径改 `refreshRate`（多屏逐屏、不动其它模式属性），失败回退 GDI 主屏；原刷新率记录在 `%LOCALAPPDATA%\EnergyStarNext\display.json`，AC/暂停/退出还原并删除，强杀后下次启动可还原 |
| 音频播放豁免 | `Settings.AudioExemption`（默认 true）；CoreAudio 活跃会话的进程并入豁免组（同前台整组保护，黑名单依然优先） |
| 能耗账本 | `%LOCALAPPDATA%\EnergyStarNext\energy-daily.json`：近 14 天每日耗电 mWh / 离电时长 / 节流覆盖时长 + A/B 对照实测历史（≤12 次）；离电时每 5 秒采样，耗电优先用 `RemainingCapacity` 差（异常退回功率×时间），插电不计；干跑不记账 |
| 前台名解析 | 过滤 DWM cloaked 窗口与自身窗口；UWP 走 `ApplicationFrameHost` 子窗口；拿不到合法 exe 名时退回窗口标题 |
| 配置 | `%APPDATA%\EnergyStarNext\config.json`（`ExtraWhitelist` / `Blacklist` 支持 `*` `?` 与 `//` 注释；`FirstRunDone` / `TrayHintShown` / `AutoCheckUpdates` / `LastUpdateCheckUnix` / `SkippedVersion` / `RefreshInternalOnly`；原子写入 + `.bak`，损坏另存 `.corrupt-<时间>`） |
| 日志 | `%LOCALAPPDATA%\EnergyStarNext\energy.log`（1MB 滚动） |
| 测试脚本 | `..\scripts\preflight.ps1`（编译+自检+干跑+检查更新）、`..\scripts\ui_smoke.py`（按坐标点击/输入/截图）、`..\scripts\power_probe.py`（刷新率与状态文件探针） |
| 目录 | `release\` 发布产物（本机 `scripts\release.ps1` 生成，不依赖 CI）；`installer\EnergyStarNext.iss` Inno Setup 脚本（+ `runtime_check.ps1` / `runtime_bootstrap.ps1` 运行时检测与补装、`ChineseSimplified.isl` 中文向导）；`scripts\sign.ps1` 可选签名（PFX + signtool，无证书跳过）；`..\CHANGELOG.md` 版本历史 |

## 已知边界

- 刷新率走 DisplayConfig（多屏逐屏、只改 refreshRate，不重置 HDR/高级颜色）；驱动或远程会话不支持时自动回退 GDI 主屏逻辑。HDR 开启下的实际效果本机无法验证（本机非 HDR 屏）。
- 托盘图标必须用 `System.Drawing.Icon` 给 HICON（H.NotifyIcon 的 XAML 位图 IconSource 在 unpackaged WinUI 3 下首帧崩溃，别改回去）。
- 音频豁免依赖 CoreAudio 活跃会话（播放中才 Active；暂停/静音后会话可能仍 Active，属正常现象，可用开关关闭）。
- 安装包不内嵌运行时：目标机需 .NET 10 桌面运行时 + Windows App Runtime 2.7（安装向导可自动补装；`dist` / zip 裸跑需自行满足）。
- 安装目录分两种：全新安装装到 `Programs\Energy Star Next`（`.iss` 的 `DefaultDirName`）；从旧版本（同 AppId）升级则沿用原目录 `Programs\EnergyStar Next`。标准参考都是注册表 `InstallLocation`。原因是本机曾出现 Inno 往旧目录替换 `EnergyStarNext.exe` 时持续报 MoveFile 5（换任何新目录都成功，且 360 安全卫士在运行，未能进一步定位）。
- 安装器不再使用 Inno 的 `AppMutex`（它在 `PrepareToInstall` 之前检查，静默安装会直接中止）；关闭运行中实例由 `[Code]` 的 `PrepareToInstall → StopRunningApp` 负责。
- 能耗数字来自电池固件读数（剩余容量与放电功率，几秒到一分钟更新）：耗电优先用剩余容量之差（覆盖待机/唤醒），读不到才退回功率积分；容量更新粒度粗时数字会跳着涨，不是电表级；「约省」只在做过且可信的 A/B 对照后才推算，受当时后台负载影响，仅供参考；A/B 实测需离电（插电时放电功率为 0）。
- **检查更新只做“检查 + 一键下载安装包 + 打开安装向导”**：不静默自动安装、不做后台差分更新、不验证安装包代码签名（有 `.sha256` 资产时校验 SHA-256，否则只校验大小并明确提示）；也不使用 GitHub Actions：构建 / 自检 / 打包 / 发布全部由本机 `scripts\release.ps1` 完成（需要 .NET 10 SDK + Inno Setup 6）；`scripts\sign.ps1` 是可选签名脚本（需 PFX 证书与 signtool，未提供时跳过）；`Setup.exe` 默认未签名（首次运行可能被 SmartScreen 提示“未知发布者”）。

## 许可

GPL-3.0（沿用 EnergyStarX）。
