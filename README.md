# EnergyStar Next

> 基于 [EnergyStarX](https://github.com/JasonWei512/EnergyStarX) 思路重写的 Windows 11 离电续航工具：**WinUI 3 / Fluent 原生界面**，前台感知的后台节流 + 熄屏深档 + 音频豁免 + 多屏/HDR 刷新率，**零遥测、只使用公开 Win32 API**。

## 这是什么

EnergyStar Next 在电池供电时做三件事，让笔记本续航更长、风扇更安静：

1. **只压真正的后台**——不在前台的进程降为 EcoQoS 执行速度 + 空闲优先级 + 限制高精度定时器；前台应用及其同组进程、有可见窗口的应用、最近用过的、正在播放音频的，一律不碰。
2. **熄屏后更深一档**——熄屏 + 离电时，已压的后台进程再进入 `PROCESS_MODE_BACKGROUND_BEGIN`（CPU / IO / 内存优先级一起降）。
3. **离电自动降刷新率**——高刷屏从 120/165/240Hz 降到 60/90/120Hz 或"最低可用"，插电、暂停或退出时还原。

和原项目相比的差异：

| | EnergyStarX | EnergyStar Next |
|---|---|---|
| 界面 | WinUI 3 + MSIX（约 150MB，依赖声明有坑） | WinUI 3 / Fluent，解压/安装目录约 **44.9MB**，Setup 约 **10MB** |
| 节流范围 | 非前台进程一律压 | 前台组 / 可见窗口整组 / 最近用过 / 白名单 / **音频播放** / 黑名单优先 |
| 恢复 | 按名单猜 | **按 PID + 进程启动时间记账**，只恢复自己压过的；崩溃有 journal 对账 |
| 熄屏 | 无 | **深档**（BACKGROUND_BEGIN） |
| 刷新率 | 无 | **DisplayConfig** 多屏逐屏、不重置 HDR；纯 60Hz 屏无副作用 |
| 遥测 | 有争议 | **零遥测**；平时不联网，仅检查/下载更新时访问 GitHub |

## 功能

### 后台节流与豁免

- **常规档**：`EcoQoS`（`PROCESS_POWER_THROTTLING_EXECUTION_SPEED`）+ `IGNORE_TIMER_RESOLUTION`（压高精度定时器，待机耗电的大头）+ `IDLE_PRIORITY_CLASS`。
- **熄屏深档**：订阅 `GUID_CONSOLE_DISPLAY_STATE`，熄屏且离电时已压进程再加 `PROCESS_MODE_BACKGROUND_BEGIN`；亮屏 / 暂停 / 切 AC / 退出时退出。
- **豁免优先级**：`黑名单 > 暂停 > 前台组 / 可见窗口 / 音频 / 最近 N 分钟 / 白名单 > 普通后台`。
  - 前台组 = 前台进程 + 沿父链的应用本体 + 同名进程（Electron / Chrome / Steam 多进程）+ 全部后代
  - 有可见窗口的应用按前台同样整组保护
  - **音频豁免**：CoreAudio 活跃会话的进程不压、不进深档（后台听歌 / 看视频不卡）
  - 默认白名单内置：系统进程、输入法（微信/搜狗/QQ/百度）、键鼠驱动面板、触摸板驱动（Synaptics / ELAN / Alps）、音频常驻服务（Realtek / Nahimic / Waves）、截图工具等
- **记账式恢复**：只恢复自己压过的进程，按 `PID + 启动时间` 校验（防 PID 复用误伤）；`throttled.json` 崩溃对账；退出 / 暂停 / 切 AC 都会还原。

### 刷新率（离电降、插电还原）

- 首选 **DisplayConfig**（`QueryDisplayConfig` / `SetDisplayConfig`）：按每条活动显示路径单独改 `refreshRate`，多屏各改各的，只动刷新率一项、不重置 HDR/高级颜色；驱动不支持时自动回退到老的 GDI 主屏逻辑。
- 目标可选 **60 / 90 / 120 Hz / 最低可用**（最低可用 = 该屏 ≥48Hz 里最低的那档，适配 144/165/240Hz 各种屏）。
- 纯 60Hz 屏直接跳过，不写状态文件、无副作用。
- 原刷新率记在 `display.json`，崩溃 / 被强杀后下次启动照样能还原。
- 合盖 / 待机唤醒后若系统或显卡驱动把刷新率重置回默认（v0.14.1 修复）：恢复与亮屏后自动校验，被改回去就重新降到目标，2 秒后再确认一次。

### 界面（WinUI 3 / Fluent）

- **状态卡**：状态圆点 + 大字状态 + 副标题（离电/插电 · 直流模式 · 休眠 · 熄屏深档 · 前台应用，演示模式时追加截止时间）+ 证据行（当前放电功率 W / 本次电池已耗 mWh / 本次已压后台 CPU 秒数 / 主屏刷新率 Hz）+ 「能耗详情」+ 暂停/恢复（临时暂停时大字显示「已暂停（暂停至 HH:mm）/（暂停到插电）」）。
- **节能开关**：离电节流 / 插电也节流 / 离电自动降刷新率（目标下拉 + **仅降内屏**）/ 播放音频的程序不节流 / 开机自动启动 / **自动检查更新**（可关，关后仍可手动查）。
- **场景（v0.13.0）**：托盘菜单「临时暂停 30 分钟 / 1 小时 / 暂停到插电 / 2 小时内不降刷新率（演示/会议）」，到点自动恢复；状态卡显示到期时间。
- **交互（v0.13.0）**：被节流进程搜索；规则冲突提示（同条规则同时在白/黑名单时提醒，黑名单优先）；配置导入/导出（JSON）；「关于与帮助」（重看首次引导、打开配置文件夹、GitHub/Releases）；更新弹窗「跳过此版本」。
- **启动提示（v0.13.0）**：配置文件损坏被重置时提示备份文件名；上次被强杀时提示「已还原 N 个被节流进程」；卸载前安装器会自动让运行中的实例优雅退出。
- **常驻内存（v0.13.0）**：窗口隐藏到托盘后主动归还工作集（实测 213MB → 56MB；私有提交不变）。
- **按钮**：启用休眠（UAC，顺便设离电 15 分钟自动休眠）、导出诊断（zip：配置 + 日志 + 电池报告 + 硬件摘要）、打开日志、退出程序。
- **进程列表**：实时显示被压进程，带搜索框；每行「加入白名单」一键加白并立刻恢复。
- **白 / 黑名单**：多行文本框直接编辑；「添加…」弹窗可从运行中的进程多选或选 exe 文件（写进名单立即生效）；「移除…」勾选删除；「补齐推荐白名单」一键加入录屏/音乐播放器/各家厂商控制中心；黑名单新增会先确认（它连前台也会压）；同一条规则同时在白/黑名单时提醒冲突（黑名单优先）；「导入… / 导出…」支持 JSON 配置备份与迁移。
- **托盘**：三态图标（绿=离电节流中 / 灰=待机 / 琥珀=已暂停），左键唤醒主窗口，右键原生 `MenuFlyout`。
- **首次运行引导** + 首次隐藏到托盘的气泡提示。
- **检查更新（v0.11.0）**：底部版本行旁的「检查更新」链接（托盘菜单也有「检查更新…」）。启动 6 秒后还会静默检查一次（每 24 小时最多一次）。有新版本时弹出更新说明（Markdown 清洗后显示），可点「下载安装包」把 Setup 下载到 `%LOCALAPPDATA%\EnergyStarNext\updates\`（显示进度、按发布资产大小校验，有 `.sha256` 资产时校验 SHA-256，不符即删除；下载中可点「取消下载」，取消后弹窗保留并提示「已取消下载。」，可立即重下），下载完点「运行安装包」自动优雅退出当前实例并覆盖升级（保留配置与白/黑名单）；也可点「打开发布页」手动下载；「跳过此版本」后自动检查不再提示（手动检查仍会弹出）。检查只请求 `api.github.com` 上本仓库的 latest release，不带任何设备/用户标识。

### 能耗账本与对照实测

「能耗详情」弹窗（标题「能耗与节省」）把**实测**和**推算**分开标，不混在一起：

- **常驻实测账本**：离电时每 5 秒读一次电池状态（`root\WMI BatteryStatus` 的 `RemainingCapacity` / `DischargeRate`）。耗电优先用**电池剩余容量之差**记账（等于真实电量消耗，覆盖 5 秒采样间隙和待机/唤醒期间）；读不到容量、容量 30 分钟不刷新或差值异常（校准反涨等）才退回「放电功率 × 时间」。记录本次电池会话、今日与近 7 天的耗电（界面按 Wh 显示）、离电时长、节流覆盖时长。完全本地（`%LOCALAPPDATA%\EnergyStarNext\energy-daily.json`），不联网。
- **A/B 对照实测**（「测一测（约 6 分钟）」，需离电）：自动跑两段各 3 分钟——第 1 段「节能生效」（节流 + 离电刷新率），第 2 段「全部暂停」（刷新率也还原）——比较两段平均放电功率得 **ΔW 与 Δ%（例：19.7 W vs 23.5 W → 省 3.8 W / 16.1%）**，并给出均差的标准误与样本数；差值超过 2 倍标准误才标「可信」，否则写「波动较大，仅供参考」。期间阻止熄屏，接入电源或退出则中止并还原。结果保留历史（最多 12 次）。
- **「今日约省」** = 当日**节流生效时段**的耗电 × Δ/(1−Δ)，Δ 取可信 A/B 实测 Δ% 的**中位数**（只测过 1 次会提示复测），并折成约几分钟续航；没做过对照或结果不可信就显示 `—`，绝不拍脑袋。
- **能耗与节省弹窗（v0.14.0 重排）**：顶部三块大数字卡（本次电池会话 ｜ 今日 ｜ 今日约省）+ 分节：电池健康（设计/满充/损耗/循环 + 充电上限建议）、A/B 对照实测、进程能耗影响 Top 6（名称 + 占比小条 + CPU 秒数 + 全机平均 % + 一键加白）、待机诊断（`powercfg /a` 睡眠状态、`/lastwake`、可唤醒设备 + 「待机报告（需管理员）」按需提权跑 `powercfg /sleepstudy` + 「电池与电源设置」）、近 7 天表；最底部是折叠的「口径说明」。
- **进程能耗影响排行（v0.12.0）**：每 5 秒同时采样各进程累计 CPU 时间，按增量累计出本次运行的 Top 6 与相对整机平均占用（标注哪些已被节流）；只反映 CPU 占用、不是瓦数，口径写明。
- **电池健康（v0.12.0）**：后台读 `powercfg /batteryreport`，显示设计容量 / 满充容量 / 损耗 % / 循环次数；读不到显示「未提供」。
- **导出报告（v0.12.0）**：「导出报告…」把本次会话、今日、A/B 历史、电池健康、进程排行、近 7 天账本写成 `%LOCALAPPDATA%\EnergyStarNext\energy-report-*.md` 并在资源管理器定位。
- 明确**不做**：CPU 时间 × 功耗系数的「能耗模型估算」——看着精确，其实没有依据。

### 其他

- **单实例**（命名 Mutex；重复启动只把已有窗口拉到前台）
- **命令行**：`--exit`（请运行中的实例优雅退出，安装器升级时会用）、`--check-update`（检查一次更新并打印结果/退出码）、`--selftest`（94 项逻辑自检）、`--dry-run` / `--dry-run --once --battery`（不改任何东西，只看会压谁）
- **安装器**：Inno Setup，免管理员装到 `%LOCALAPPDATA%\Programs\Energy Star Next`（从旧版本升级则沿用原目录 `Programs\EnergyStar Next`），简体中文/英文向导；启动时自动检测 **.NET 10 桌面运行时** 与 **Windows App Runtime 2.7**，缺哪个就询问并自动下载官方安装器补装；升级前调 `--exit` 优雅关闭正在运行的实例
- **可自定义**：`%APPDATA%\EnergyStarNext\config.json`（白/黑名单支持 `*` `?` 通配与 `//` 注释）

## 安装

### 方式一：安装包（推荐）

到 [Releases](https://github.com/choksta/EnergyStarNext/releases) 下载 `EnergyStarNext-Setup-x.y.z.exe` 双击即可（免管理员）。

- 运行依赖：**.NET 10 桌面运行时** + **Windows App Runtime 2.7**。安装向导会自动检测，缺哪个就联网下载官方安装器补装（约 120MB + 58MB）。
- 系统要求：**Windows 10 1809 (17763) 及以上，x64**。

### 方式二：免安装压缩包

下载 `EnergyStarNext-vX.Y.Z-win-x64.zip` 解压 → 双击 `install.cmd`（脚本安装，效果相同），或直接运行解压目录里的 `EnergyStarNext.exe`（需自行装好上面两个运行时）。

### 方式三：从源码构建

```powershell
# 需要 .NET 10 SDK
dotnet build EnergyStarNext.WinUI\EnergyStarNext.WinUI.csproj -c Debug -p:Platform=x64
dotnet publish EnergyStarNext.WinUI\EnergyStarNext.WinUI.csproj -c Release -p:Platform=x64
# 产物在 EnergyStarNext.WinUI\bin\x64\Release\net10.0-windows10.0.19041.0\publish\
```

### 卸载

`设置 > 应用 > Energy Star Next > 卸载`，或安装目录里 `unins000.exe`。卸载会清掉安装目录、快捷方式与卸载项；配置和日志保留（`%APPDATA%\EnergyStarNext`、`%LOCALAPPDATA%\EnergyStarNext`）。

## 兼容性

软件**硬件无关**：不依赖特定 CPU 厂商（Intel / AMD x64 均可）、不依赖独显、不限屏幕厂商，**台式机 / 无电池设备**也安全（一律按插电处理，不触发离电策略）。

| 场景 | 行为 |
|---|---|
| 多显示器 / 外接屏 / 独显直连 / MUX | DisplayConfig 逐屏按路径改刷新率；失败自动回退 GDI 主屏 |
| HDR / 高级颜色 | 只改 `refreshRate`，不重置其它模式属性（本机非 HDR 屏，未实测） |
| 纯 60Hz 屏 / 无高刷模式 | 跳过、不写状态，无副作用 |
| 120 / 144 / 165 / 240Hz 屏 | 目标可选 60 / 90 / 120 / 最低可用（自动选该屏最低 ≥48Hz） |
| 小屏 / 高 DPI 缩放 | 窗口按 `XamlRoot.RasterizationScale` 自适应并夹在工作区内（下限 640×560），内容可滚动 |
| 触摸板 / 音频驱动 | 内置白名单已保护 Synaptics / ELAN / Alps 触摸板、Realtek / Nahimic / Waves 音频常驻 |
| 各家厂商控制中心（ROG / Legion / MSI Center / OMEN …） | 「补齐推荐白名单」一键加入（或自己加到白名单） |
| 正在播放音频的程序（浏览器听歌、音乐客户端、视频） | CoreAudio 活跃会话豁免 + 熄屏深档豁免 |
| 老驱动 / 远程会话里 DisplayConfig 不可用 | 自动回退 GDI 主屏逻辑 |

**已知边界**

- HDR 开启下的实际效果没有实测（开发机是 SDR 屏）。
- 仅发布 x64 构建；ARM64 设备未测试。
- 默认所有活动显示器一起降到目标；勾选「仅降内屏」后外接显示器保持原刷新率。
- 检查更新是**手动或每 24 小时静默查询一次**，下载完要自己点「运行安装包」走安装向导，**不会静默后台安装**；`Setup.exe` 未签名（首次运行可能被 SmartScreen 提示"未知发布者"）。
- 节流依赖 `SetProcessInformation`（Windows 8+），受保护进程/系统进程打不开就跳过；**黑名单会连前台一起压**，别把日常主程序加进去。
- 同一时间只允许一个实例（按用户）。

## 命令行

| 参数 | 说明 |
|---|---|
| （无） | 正常启动：窗口 + 托盘 |
| `--exit` | 通知正在运行的实例优雅退出（还原节流与刷新率）并等待其结束；没有实例时立即返回 0 |
| `--dry-run` | 干跑：不改任何进程、不改刷新率、不写安装项（窗口里可看决策过程） |
| `--once` | 只跑一轮决策然后退出（配合 `--dry-run` 可看 `[dry] throttle xxx (pid)` 列表） |
| `--battery` | 配合 `--once`：假设在电池上 |
| `--check-update` | 访问 GitHub 检查一次更新并打印 `current=… latest=… hasUpdate=… asset=…`；退出码 0=检查成功，1=失败（不启动界面） |
| `--selftest` | 逻辑自检（94 项），退出码 0 = 通过 |

## 配置与数据

| 路径 | 内容 |
|---|---|
| `%APPDATA%\EnergyStarNext\config.json` | 开关、刷新率目标与 `RefreshInternalOnly`、白/黑名单、引导标记、`LastUpdateCheckUnix`、`AutoCheckUpdates`、`SkippedVersion`；原子写入并保留 `.bak`，损坏时另存 `.corrupt-<时间>` 再重建 |
| `%LOCALAPPDATA%\EnergyStarNext\energy.log` | 运行日志（1MB 滚动） |
| `%LOCALAPPDATA%\EnergyStarNext\throttled.json` | 崩溃对账用（我们压过哪些进程） |
| `%LOCALAPPDATA%\EnergyStarNext\display.json` | 降刷新率前的原刷新率（按显示路径） |
| `%LOCALAPPDATA%\EnergyStarNext\energy-daily.json` | 能耗账本：近 14 天每日耗电 mWh / 离电时长 / 节流覆盖时长 + A/B 对照实测历史（≤12 次，原子写入，保留 `.bak`） |
| `%LOCALAPPDATA%\EnergyStarNext\energy-report-*.md` | 「导出报告」生成的 Markdown 能耗报告 |
| `%LOCALAPPDATA%\EnergyStarNext\diag-*.zip` | 「导出诊断」产物：config + log + 电池报告 + info.txt（CPU/显卡/机型/电池/刷新率/OS） |
| `%LOCALAPPDATA%\EnergyStarNext\updates\EnergyStarNext-Setup-*.exe` | 从更新弹窗下载的安装包（升级完成后可手动删除） |

## 项目结构

```
EnergyStarNext/                核心（.NET 10 class library 级别的纯 C# 源文件，WinUI 工程以 link 方式编译）
  Engine.cs                    前台感知 / 豁免组 / 黑名单 / 记账式节流 / 熄屏深档 / journal
  AudioSessions.cs             CoreAudio 活跃音频会话枚举（COM）
  DisplayPower.cs              DisplayConfig + GDI 回退的刷新率切换，display.json
  SysPower.cs                  AC/电池、直流叠加模式、休眠
  Updater.cs                   检查更新（GitHub Release JSON 解析）+ 下载安装包 + SHA-256 校验
  EnergyBook.cs                能耗账本 / A-B 对照统计 / 持久化
  ProcessEnergy.cs             进程 CPU 时间采样 / 能耗影响排行
  BatteryHealth.cs             powercfg 电池报告解析（设计/满充容量、循环）
  StandbyDiag.cs               待机诊断（powercfg /a、/lastwake、可唤醒设备；OEM 代码页解码）
  Storage.cs                   原子写入 + 损坏备份
  MarkdownLite.cs              Release 说明 Markdown 轻量清洗
  ProcessTable.cs              Toolhelp 进程快照
  Settings.cs                  config.json 读写、规则文本解析
  Native.cs / Log.cs / Tests.cs
EnergyStarNext.WinUI/           WinUI 3 应用（入口）
  App.xaml(.cs)  MainWindow  TrayController  PowerNotificationWindow  Metrics  ProcRow/ProcChoice
  Assets/  README.md
installer/                      Inno Setup 脚本 + 中文向导 + 运行时检测/补装脚本
scripts/                        preflight.ps1（预检）、release.ps1（一条龙打包）、install/uninstall、sign.ps1、ui_smoke.py、power_probe.py
CHANGELOG.md                    版本历史
LICENSE                         GPL-3.0
```

## 构建 / 测试 / 发布（开发）

```powershell
# 本地预检：编译 + 自检 + 干跑 + 检查更新
powershell -ExecutionPolicy Bypass -File scripts\preflight.ps1

# 逻辑自检
EnergyStarNext.WinUI\bin\x64\Debug\net10.0-windows10.0.19041.0\EnergyStarNext.exe --selftest

# 干跑：看离电会压哪些进程
EnergyStarNext.WinUI\bin\x64\Debug\net10.0-windows10.0.19041.0\EnergyStarNext.exe --dry-run --once --battery

# 一条龙打包（改 csproj 的 <Version> 后跑；需要 .NET 10 SDK + Inno Setup 6）
powershell -ExecutionPolicy Bypass -File scripts\release.ps1
# → 产物 release\EnergyStarNext-Setup-X.Y.Z.exe（+ .sha256）、EnergyStarNext-vX.Y.Z-win-x64.zip（+ .sha256）
# 再用 gh release create vX.Y.Z 上传上述 4 个文件到 GitHub Releases

# 可选代码签名（需要 PFX 证书）
powershell -ExecutionPolicy Bypass -File scripts\sign.ps1 -PfxPath C:\certs\esn.pfx -Password '***'
```

## 安全与隐私

- **零遥测**：不上报、不收集。平时不联网；只有「检查更新」（手动或每 24 小时一次的静默检查）和下载安装包时访问 `api.github.com` / `github.com`（仅带一个 `EnergyStarNext-Updater` User-Agent，不带任何设备或用户标识）。
- 只用公开 Win32 / COM API：`SetProcessInformation`、`SetPriorityClass`、`SetWinEventHook`、`QueryDisplayConfig`、`WM_POWERBROADCAST`、CoreAudio 会话枚举。
- 不注入 DLL、不改驱动、平时不改电源计划；注册表只写自己的 `HKCU\...\Run` 自启项与卸载信息。只有你点「启用休眠」时才通过 `powercfg`（UAC）打开系统休眠并设离电 15 分钟自动休眠。
- 还原优先：`display.json` / `throttled.json` 保证崩溃或被强杀后，下次启动也能把进程优先级与刷新率还原。

## 常见问题

**托盘图标找不到？** Win11 默认新图标收在任务栏右下角 `^` 折叠区里。左键点它打开主界面；想常显到 `设置 > 个性化 > 任务栏 > 其他系统托盘图标` 里打开 EnergyStar Next。

**开了"HDR / 自动刷新率"后又变回去？** 检查显卡驱动的"动态刷新率"（Intel/AMD 可变刷新率）与 Windows 的"动态刷新率"设置（设置 > 系统 > 显示 > 高级显示）。

**某软件被压了之后变慢 / 卡顿？** 在进程列表里点「加入白名单」，或把进程名加到白名单文本框保存；黑名单里的程序会连前台一起压，别乱加。

**想恢复默认白名单？** 白名单文本框清空保存即可（内置的默认白名单不可删，永远生效）。

**安装/卸载被安全软件拦截？** 安装包未签名，360 等可能询问，允许即可。

## 贡献

欢迎 issue / PR。改动建议先跑 `--selftest` 和 `--dry-run --once --battery` 验证决策逻辑。

## 许可

[GPL-3.0](LICENSE)（沿用 EnergyStarX）。思路与初始设计参考 [EnergyStarX](https://github.com/JasonWei512/EnergyStarX)（GPL-3.0）与 [EnergyStar](https://github.com/imbushuo/EnergyStar)（MIT）。
