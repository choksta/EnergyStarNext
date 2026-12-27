# Changelog

## v0.14.1 — 2026-12-27

- **修复：合盖待机后再打开，离电刷新率从 60Hz 变回 120Hz 不再自动降。** 原因：新式待机唤醒后系统/驱动会把刷新率重置回默认，而 `TrayController.OnPowerEvent` 只在电源状态变化（离电↔插电）时重套用显示策略；一直离电就不会重套，且 `DisplayPower._lowered` 还是 true 导致 `LowerTo` 直接返回，日志里提交 05:11 睡到 15:45 醒来只有 `display: on` 没有 `lowered`。
  - 新增 `DisplayPower.Reapply(target, internalOnly)`：已降过且当前有屏幕刷新率又高于目标时，按记录重新降一次（重降失败保留原记录，AC/退出时仍能还原）；没被改回去则零侧效。
  - `TrayController.ReassertDisplayAfterResume()` 在**睡眠恢复事件**和**亮屏事件**后调用，并在 2 秒后复查一次（亮屏事件可能比驱动切回默认早一拍）；暂停 / 演示模式 / 插电 / 干跑时不动。
- 验证（Debug 真机，离电）：启动后降到 60Hz → 外部强制改回 120Hz（模拟系统重置）→ 触发复查 → 日志 `display: refresh rose above 60Hz after resume -> re-applying` + `display: lowered 1 display(s) toward 60Hz (battery)`，刷新率回到 60Hz。`--selftest` 94 项通过。

## v0.14.0 — 2026-12-27

复检全部功能与能耗算法，修掉 3 个真问题 + 重排「能耗与节省」弹窗。

**修复**
- **休眠状态误报（真机命中）**：`SysPower.HibernateEnabled()` 之前只读注册表 `HibernateEnabled==1`。当 C 盘空间不足、`powercfg /hibernate on` 建不出 `hiberfil.sys`（`powercfg /a` 报 `0xc000007f`）时注册表仍是 1，界面却显示「休眠已启用/可用」。现在要求**注册表=1 且 `hiberfil.sys` 存在**；`OnHibernateClick` 也以它为准——开启失败时不再报成功，而是提示「休眠文件没建出来，多半是 C 盘空间不足（约需内存 40%）」。
- **能耗算法（两处精度问题）**：
  1. 耗电改为优先用**电池剩余容量差（ΔRemainingCapacity）**记账：每 5 秒读 `RemainingCapacity`，差值直接等于真实耗电，覆盖 5 秒采样间隙和待机/唤醒期间（跨睡眠的 `dt` 被截断到 120 秒，纯功率积分会严重低估）。读不到容量、容量 30 分钟不刷新（固件不上报）或差值异常（电量校准反涨 / 一跳超满充）才退回 `功率×时间` 积分（单测覆盖了睡眠大间隔、反涨回退、新会话重建基准）。
  2. 「约省」公式修正：之前 `今日耗电 × Δ%`（把全天耗电都算收益，且 Δ% 是相对“全部暂停”基准）。现在只对**节流生效时段**的耗电生效并按 `M_on × Δ/(1−Δ)` 换算（例：Δ=16.1% → ×0.192 而不是 ×0.161，同时乘节流覆盖占比）。同一天数据下今日约省 4.0 Wh → 5.1 Wh 左右，更贴近实测差值。
- **UI 线程 WMI**：主界面每秒刷新时调用的 `Metrics.Power()`（每 3 秒一次同步 WMI 查询）改为读 `TrayController` 每 5 秒后台采样的缓存读数（`PowerNow()`），界面刷新不再卡顿；只在启动最初几秒用一次同步读取兜底。

**能耗与节省弹窗重排**（不再是字堆在一起）
- 顶部三块等宽大数字卡片：**本次电池会话**（Wh · 时长 · 平均 W · 占电池 %）｜**今日**（Wh · 离电时长 · 节流覆盖率）｜**今日约省**（Wh ≈ 几分钟，强调色）。
- 数值统一换成人看的单位（Wh / 分钟），近 7 天表格改成「离电 · 耗电 Wh · 节流覆盖 % · 约省 Wh」。
- 分节：电池健康（+充电建议）/ 节能效果对照实测 A/B / 进程能耗影响 Top 6（名称 + 占比小条 + CPU 秒数 + 全机平均 % + 加白，三列对齐）/ 待机诊断 + 两个按钮 / 近 7 天 / 折叠的「口径说明」。
- 弹窗内容最大宽 548 → 720（`ContentDialogMaxWidth`），三卡与进程行不再被挤断；打开后自动把滚动位置拉回顶部（之前焦点落在「测一测」按钮上会把开头滚掉）。
- 导出报告同步新口径说明。

**测试**：`--selftest` 89 → 94 项（Δ容量记账、睡眠大间隔精确入账、容量反涨回退功率积分、新会话重建基准、节流覆盖率 × Δ/(1−Δ) 公式；原中位数测试同步新公式）。真机核验：能耗弹窗新布局（三卡/分节/小条排行/加白按钮完整）、主界面状态行显示「休眠未启用」（修复前误报「休眠已启用」）。

## v0.13.0 — 2026-12-27

复盘 P0/P1 清单收口（v0.12 已做：更新 SHA-256、自动检查开关、原子写+损坏备份、Markdown 清洗、下载取消）。本版补齐其余功能项：

**可信 / 可靠（P0 收尾）**
- **配置损坏启动提示**：`Settings.Load` 记录损坏备份文件名，主界面 InfoBar 警告「配置文件损坏，已另存为 `config.json.corrupt-…` 并重置为默认规则」。
- **上次异常退出恢复提示**：`Engine.RecoveredOnStart`；启动对账 `throttled.json` 后 InfoBar 显示「上次未正常退出：已还原 N 个被节流的后台进程」。
- **卸载前优雅退出**：安装器新增 `[UninstallRun]` 调 `EnergyStarNext.exe --exit`，先还原被节流进程与刷新率再删文件。
- （代码签名仍待证书，不在本版范围。）

**看得见的收益（P1）**
- **能耗弹窗**：进程能耗 Top 6 每行加「加入白名单」；A/B 对照改为保留历史（最多 12 次），「今日约省」改用可信实测 Δ% 的**中位数**推算，只测过 1 次时提示建议复测；新增**待机诊断**（`powercfg /a` 睡眠状态、`/lastwake`、`/devicequery wake_armed`，按 OEM 代码页解码重定向输出）；「待机报告（需管理员）…」按需提权生成 `powercfg /sleepstudy` HTML 并打开；「电池与电源设置…」+ 充电上限（80%）建议。
- **场景**：托盘菜单新增「临时暂停 30 分钟」「临时暂停 1 小时」「暂停到插电」「2 小时内不降刷新率（演示/会议）」；状态卡显示「已暂停（暂停至 HH:mm）/（暂停到插电）」，副标题显示演示模式截止时间；定时检查每 10 秒一次，到点自动恢复。
- **多屏**：「仅降内屏（外接显示器保持原刷新率）」开关（`DISPLAYCONFIG_PATH_TARGET_INFO.outputTechnology == INTERNAL` 判定内屏）。
- **交互**：「关于与帮助」弹窗（版本、GitHub/Releases、常见问题、重看首次引导、打开配置文件夹，托盘也有入口）；规则冲突提示（同一条同时在白/黑名单，黑名单优先）；配置导入/导出（JSON，文件选择器）；被节流进程列表搜索；更新弹窗「跳过此版本」（自动检查不再提示，手动检查仍会弹出）。
- **内存**：窗口隐藏到托盘后 `K32EmptyWorkingSet` 归还工作集——实测 213MB → 56MB；私有提交（~143MB）不变，懒加载主窗口未做。

**测试**：`--selftest` 72 → 89 项（FindConflicts、配置 JSON 导入导出往返、ShouldOffer、EnergyBook.Median/中位数 EffectiveDeltaPct/历史重载、StandbyDiag 中英文睡眠状态与唤醒解析、GBK/UTF-8/UTF-16 控制台输出解码、DisplayPower.IsInternalTarget）。

**实测（Debug 真机）**：搜索框输入 conhost → 52 个已压进程筛出 7 个；能耗弹窗新板块（中位数文案、待机「新式待机（S0 低功耗空闲）· 休眠未启用 · 无记录 · 可唤醒设备 USB4 根路由器」）；关于 → 重看首次引导 → 返回；模拟 `throttled.json` 残留 + 活进程 → 启动日志 `crash-recovery: restored 1` 且 InfoBar「已还原 1 个」；破坏 config.json → InfoBar 黄条提示并生成 `.corrupt-` 备份（测试后已还原配置）；关闭窗口后工作集 213MB → 56MB；临时钩子验证 15 秒临时暂停 + 25 秒演示模式：`pause-for → paused → display restored → resume timed pause: timer expired → resumed → refresh-hold: expired → lowered 60Hz`。
**未逐项点测**：托盘新增菜单项与「关于与帮助…」入口（沿用已实测的 Command 绑定机制）、导入/导出文件选择器、待机报告 UAC 提权、暂停到插电（需真实插拔电源）。

## v0.12.1 — 2026-12-27

- **修复：更新弹窗点「取消下载」会把整个弹窗关掉**。`OnUpdateSecondary` 在下载中处理取消时漏了 `args.Cancel = true`，ContentDialog 默认点任意按钮就关闭，用户刚点了取消弹窗就没了，也看不到「已取消下载。」的结果提示。现在取消后弹窗保留：提示「已取消下载。」、进度条收起、主按钮恢复「下载安装包」、次级按钮恢复「打开发布页」，`.part` 临时文件同步删除，可立即重新下载。
- 验证（0.11.1 构建对 v0.12.0 Release，本地慢速 HTTP 模拟 1.0 MB 慢下载）：下载到 14% 时点「取消下载」→ 弹窗未关闭，显示「已取消下载。」、按钮恢复、`updates\` 下无残留 `.part`；随后再次下载完整 10.7 MB 安装包 → 弹出「下载完成（SHA-256 与发布页一致）」、按钮变「运行安装包」。

## v0.12.0 — 2026-12-27

- **可靠性**：新增核心 `Storage.cs`，`config.json` / `energy-daily.json` / `display.json` 改为原子写入（临时文件 + `File.Replace`）并保留 `.bak`；配置/账本解析失败时先把损坏文件另存 `.corrupt-<时间>` 再重建（不再静默覆盖用户规则）。
- **更新校验**：`release.ps1` 为 Setup 额外生成 `.sha256`；`Updater` 解析并下载该资产，校验通过后才落盘（缺失时退回大小校验并在界面写明）；下载失败提示区分 SHA-256/大小校验；更新说明经 `MarkdownLite` 清洗（去掉 `##` / `**` / 反引号，链接转「文字（地址）」，列表转 `•`）；下载中可点「取消下载」取消（Secondary 按钮动态切换）。
- **自动检查更新开关**：`Settings.AutoCheckUpdates`（默认开）+ 节能开关卡新增开关；关闭后启动不再请求 GitHub，仍可手动「检查更新」。
- **能耗弹窗增强**：新增「进程能耗影响 Top 6」（每 5 秒采样进程累计 CPU 时间增量，按相对整机平均占用排序并标注已节流；口径写明只反映 CPU 占用不是瓦数；核心 `ProcessEnergy.cs`）；新增「电池健康」（后台 `powercfg /batteryreport` 解析设计/满充容量、损耗、循环，核心 `BatteryHealth.cs`）；新增「导出报告…」把会话、今日、A/B、电池健康、进程排行、近 7 天账本写成 `energy-report-*.md`；弹窗内容放进 ScrollViewer，窗口高度 940→972 逻辑像素。
- **工程清理**：删除第一代 WinForms 遗留源码（`MainForm.cs` / `ToggleSwitch.cs` / `TrayContext.cs` / `Program.cs` / 旧 csproj / 旧 README）；新增 `scripts/preflight.ps1`（编译 + 自检 + 干跑 + 检查更新）；自检 58 → 72 项（原子写/备份、Markdown 清洗、SHA-256 解析与资产挑选、进程 CPU 增量排行、电池报告解析、pid 复用防护）。
- 验证：自检 72 项；Debug 实机验证 6 开关布局、自动检查开关写配置、能耗弹窗新板块（电池健康 99072/99072 mWh 0.0%、进程 Top 6、报告导出 1317 字节 md）；发布 v0.12.0 后用旧版构建实测 更新弹窗（SHA-256 校验下载）、更新检查、安装升级（详见发布记录/记忆）。

## v0.11.1 — 2026-12-27

- **修复托盘菜单点击无反应（含「退出」）**：`H.NotifyIcon` 默认 `ContextMenuMode.PopupMenu`，会把 XAML `MenuFlyout` 转成系统原生弹出菜单，点击项时只执行 `Command`（`PopupItem.Click` → `flyoutItem.Command?.TryExecute`），不会触发 `MenuFlyoutItem.Click` 事件。之前所有托盘菜单项（打开主界面 / 暂停节流 / 插电时也节流 / 离电自动降刷新率 / 启用休眠 / 导出诊断 / 检查更新 / 打开日志 / 退出）都绑的 `Click`，所以菜单能弹出但点任何一项都无效。改用 `Command = new RelayCommand(...)` 绑定全部菜单项（含 `ToggleMenuFlyoutItem`）；该模式下 `MenuFlyout.Opening` 也不会触发，勾选状态改由 `UpdateTray()` 调 `SyncMenu()` 同步。
- 托盘菜单与退出路径增加日志：`tray menu: <项>`、`exit: requested` 及引擎/刷新率/托盘释放/关窗失败原因。
- 验证（Debug 0.11.0 真实模式逐项点击）：托盘「退出」→ `tray menu: 退出` → `exit: requested` → 还原 120Hz、清 `throttled.json`/`display.json` 并退出；托盘「暂停节流」→ `paused`、清状态；「插电时也节流」写入配置；「检查更新…」触发 manual check 并显示窗口。窗口侧：暂停/恢复、能耗详情弹窗（含 AC 下点「测一测」提示需离电）、插电节流/离电降刷新/音频豁免/开机自启四个开关、补齐推荐白名单、保存规则、白名单添加（搜索 wps → 勾选 wpscloudsvr.exe → 加入）与移除、导出诊断（zip 4 文件）、打开日志、退出程序、底部「检查更新」均已点测；更新弹窗用临时 0.10.0 构建对新版 0.11.0 实测：自动/手动发现新版本 → 弹窗 → 下载安装包 10.68MB（`.part` → 校验大小 → 改名）→ 按钮变「运行安装包」。`--selftest` 58 项通过。
- 更新弹窗「运行安装包」也实测通过（临时 0.10.0 构建 → 自动发现 v0.11.1 → 弹窗 → 下载 10684898 字节 → 点「运行安装包」→ 应用优雅退出并还原 120Hz，启动 Setup 出现「选择安装语言」窗口）。未单独点测：托盘「打开主界面/启用休眠（UAC）/导出诊断/打开日志」与弹窗「打开发布页」（与已验证项共用 Command/Process.Start 路径）。

## v0.11.0 — 2026-12-27

- **检查更新**：新增核心 `Updater.cs`（`TryParseTag` / `ParseReleaseJson` 为纯函数，可自检）：请求 GitHub `releases/latest`，比较 `tag_name`（忽略预发布/草稿与 `-beta` 后缀）与当前程序集版本；从资产中优先选 `EnergyStarNext-Setup-*.exe`，没有则退到 zip；记录发布说明、发布时间、资产大小与下载地址。错误（限流 403/429、404、超时 12s、网络异常）均转成可读中文提示，不抛异常。
- **界面上**：底部版本行新增「检查更新」链接，托盘右键菜单新增「检查更新…」。启动 6 秒后静默检查一次（每 24 小时最多一次，`Settings.LastUpdateCheckUnix`）；有新版本时按钮文字变为「有新版本 vX.Y.Z」并弹 InfoBar，不自动弹窗；手动点击则弹 `UpdateDialog`：新版本号/当前版本、发布日期、安装包名与大小、更新说明（可滚动）、以及「下载安装包 / 打开发布页 / 关闭」。
- **一键下载安装包**：`Updater.DownloadInstallerAsync` 流式下载到 `%LOCALAPPDATA%\EnergyStarNext\updates\`（先写 `.part`，按 Release 资产 `size` 校验，不一致即删除报错），弹窗内显示进度百分比与 MB；下载完主按钮变「运行安装包」，启动 Setup 并调用 `RequestExit()` 优雅退出（安装器 `PrepareToInstall` 本身也会 `--exit` 兜底）；取消/关闭弹窗会取消下载并清掉 `.part`。备注：安装包未签名，弹窗中明确提示 SmartScreen 属预期。
- **CLI**：新增 `--check-update`（检查一次并打印 `current=… latest=… hasUpdate=… asset=…`，退出码 0=成功），便于脚本/排障。
- **自检**：46 → 58 项（新增 12 项：tag 解析、短 tag、预发布后缀、非法 tag、格式化、更新检测、Setup 资产优先、notes 规范化、同版本非更新、预发布不提示、zip 回退、API 错误透出）。
- 说明：本轮实现后未逐按钮点测更新弹窗（按用户要求停止界面点测）；`--check-update` 发布前实测 `current=v0.11.0 latest=v0.10.0 hasUpdate=False`，发布后安装版实测 `current=v0.11.0 latest=v0.11.0 hasUpdate=False asset=EnergyStarNext-Setup-0.11.0.exe size=10684609`；自动检查实测生效且不弹窗（仅改按钮文字）。

## v0.10.0 — 2026-12-27

- **能耗账本（实测，常驻）**：新增 `EnergyBook.cs`（核心）：`TrayController` 每 5 秒用 `Metrics.Read()` 读 `root\WMI BatteryStatus`（PowerOnline / DischargeRate / RemainingCapacity + BatteryFullChargedCapacity），离电时积分得耗电 mWh，记录本次电池会话（时长 / mWh / 占电池容量 % / 平均 W）与每日汇总（耗电 mWh / 离电时长 / 节流覆盖时长，保留 14 天），写 `%LOCALAPPDATA%\EnergyStarNext\energy-daily.json`（干跑不记账）。状态卡「证据」行改为：当前放电 W · 本次电池已耗 mWh · 本次已压后台 CPU s · 主屏 Hz。
- **A/B 对照实测（「测一测（约 6 分钟）」，需离电）**：`TrayController.StartAbTest` 跑两段各 3 分钟——第 1 段节能生效（取消暂停 + 离电刷新率），第 2 段全部暂停（刷新率也还原）——每 5 秒采 `DischargeRate`（前 20 秒稳定期不计），`EnergyBook.ComputeAbTest` 得两段均值、ΔW、Δ%、样本数、均差标准误（`SeW`）；差值 > Max(0.2, 2×标准误) 才 `Reliable`；期间 `SetThreadExecutionState(ES_CONTINUOUS|ES_SYSTEM_REQUIRED|ES_DISPLAY_REQUIRED)` 防熄屏，接入电源 / 退出即中止并还原暂停与刷新率状态。
- **「今日约省」**：今日耗电 × 最近一次可信实测的 Δ% （并折算约几分钟续航，`SavedMinutes`）；没做过 / 不可靠 / 当天为 0 时显示 `—`，不编数；不做 CPU 时间×系数的模型估算。旧记录缺 `SeW` 时按 `NoiseW/√(2·min(n))` 反推并重判（实测那次 `19.72→23.51 W，Δ3.79W/16.1%，SeW 0.48 → 可信`）。
- **界面**：状态卡新增「能耗详情」按钮 → `EnergyDialog`（本次会话 / 今日 / 今日约省 / 对照实测结果 / 「测一测」/ 近 7 天账本 / 口径说明）；`Format` 秒级时长支持；自检 37 → 46 项。
- 实测：真机离电跑完整 6 分钟 A/B（32/32 样本，Δ16.1%，可信）；弹窗显示 `今日约省 575 mWh ≈ 1.7 分钟续航` 与近 7 天一行；状态卡显示实测 mWh。
- 文档与发布：README / WinUI README / AGENTS.md 同步；v0.10.0 发布到 GitHub Releases。

## v0.9.0 — 2026-12-26

- **跨硬件通用性**
  - `SysPower.IsOnBattery`：识别 `BatteryFlag == 128`（没有系统电池）→ 台式机 / 无电池设备一律按插电处理，不触发离电节流与降刷新率。
  - 内置白名单扩充跨品牌项：触摸板驱动常驻（`syntpenh.exe` / `syntphelper.exe` / `etdctrl.exe` / `etdservice.exe` / `apoint.exe`）、音频驱动常驻（`rtkauduservice64.exe` / `rtkbtmanserv.exe` / `nahimic*.exe` / `wavesyssvc64.exe`）；「补齐推荐白名单」加入各家厂商控制中心/风扇热键（`armoury*`、`asusoptimization.exe`、`legion*`、`lenovo*vantage*`、`msi.central*`、`omencommandcenter*`、`dellpowermanager*` 等）。
  - 刷新率目标新增「最低可用」（值 0：该屏 ≥48Hz 里最低档），ComboBox 加宽到 124；`DisplayModeMath.PickBest` 支持 target=0。
  - 窗口初始尺寸下限 640×560（小屏 / 高 DPI 仍可滚动操作）。
  - 诊断包 `info.txt` 增加 WMI 硬件摘要：`battery-present` / `cpu` / `gpu` / `model`（`Metrics.WmiList` / `Metrics.HasBattery`）。
  - 安装器 `MinVersion=10.0.17763`（Windows 10 1809+）。
  - `--selftest` 37 项（新增 PickBest(0) 与跨品牌白名单断言）。
- **开源到 GitHub**：根 `README.md`（含完整功能说明/兼容性/命令行/FAQ）、`LICENSE`（GPL-3.0）、`.gitignore`；公开仓库 `choksta/EnergyStarNext` + Release `v0.9.0`（Setup.exe、zip、sha256）。**不使用 GitHub Actions**：删除 v0.8.0 的 CI 占位工作流，仓库 Actions 已关闭；构建 / 自检 / 打包 / 发布全部由本机 `scripts\release.ps1` 完成。README 不配图。

## v0.8.0 — 2026-12-26

- **音频播放豁免（CoreAudio）**：新增 `EnergyStarNext/AudioSessions.cs`（`IMMDeviceEnumerator → IAudioSessionManager2 → IAudioSessionControl2`，只读 COM、2 秒缓存、任何失败返回空集）。Engine 每轮把状态为 Active 的音频会话 PID 并入豁免组——后台听歌/看视频（无可见窗口、已过“最近用过”窗口）不再被节流，也不会进熄屏深档；黑名单仍优先。`Settings.AudioExemption` 默认开；界面「节能开关」新增「播放音频的程序不节流」开关（TrayController.SetAudioExemption）。
- **多屏 / HDR 友好的刷新率切换**：`DisplayPower` 改用 DisplayConfig（`GetDisplayConfigBufferSizes` / `QueryDisplayConfig` / `SetDisplayConfig` + `DisplayConfigGetDeviceInfo` 取 GDI 设备名）：按每条活动显示路径单独改 `refreshRate`（只改这一项、不重置其它模式属性），失败自动回退原 GDI 主屏逻辑；`display.json` 改为 `{Displays:[{Target,Num,Den}]}`（兼容旧单屏 `{W,H,Bpp,Freq}` 格式）。踩坑：flags 为 `QDC_ONLY_ACTIVE_PATHS`/`QDC_ALL_PATHS` 时 `currentTopologyId` **必须传 NULL**，否则 `QueryDisplayConfig` 返回 87 (`ERROR_INVALID_PARAMETER`)。
- **CI 占位 + 签名脚本**：`.github/workflows/build.yml`（windows-latest：publish → selftest → zip 工件）；`scripts/sign.ps1`（PFX + signtool 给 Setup 与 publish 产物签名，无证书则跳过）。
- 自检 35 项（新增音频默认值/探针、3 个 DisplayConfig 结构体尺寸）；实测：音频为无窗口进程时「静默→被节流、放音→不被节流」（用 explorer→wscript→python 独立进程链对照）；真实模式 120→60→120 与旧格式 display.json 采纳还原均通过；v0.8.0 安装版运行中（60Hz、43 个后台进程）。

## v0.7.0 — 2026-12-26

- **体积瘦身**：安装从 Windows App SDK 自包含（246MB / 365 文件）改为框架依赖（44.7MB / 65 文件），并去掉用不到的 Windows AI 组件（onnxruntime + DirectML，约 120MB，多架构）。`release\EnergyStarNext-Setup-0.7.0.exe` **77.4MB → 10.1MB**，zip **90.8MB → 11.3MB**。新增 `TrimUnusedRuntimeAssets` 发布后清理目标（别删 `runtimes\win\lib\net9.0\System.Management.dll`，删了界面构造时会 FileNotFound）。
- **安装器依赖检测与自动补装**：启动时用 `runtime_check.ps1` 查 .NET 10 桌面运行时（`%ProgramFiles%\dotnet\shared\Microsoft.WindowsDesktop.App\10.*`）与 Windows App Runtime 2.7（`Microsoft.WindowsAppRuntime.2 >= 2.7.2.0`），缺哪个就询问并联网下载官方安装器静默补装（`runtime_bootstrap.ps1`），失败给官方链接。
- **升级不中断**：新增 `EnergyStarNext.exe --exit`（广播注册消息 `EnergyStarNext.ExitRequest`，由隐藏的 `PowerNotificationWindow` 接收后走常规 `RequestExit` 优雅退出：还原节流 + 刷新率 + 清理状态文件）。安装器 `PrepareToInstall` 里先调它，等 20 秒仍不退（v0.6 及更早不认 `--exit`）再 `taskkill` 兜底。实测应用运行中静默升级成功（9.7s，日志 `shutdown` + `display: restored @120Hz`）。
- **安装向导中文**：`installer\ChineseSimplified.isl`（Inno 官方仓库 6.5.0+ 翻译），简体中文为首选语言、英文备选。
- **安装目录改名**：`%LOCALAPPDATA%\Programs\EnergyStarNext` → `%LOCALAPPDATA%\Programs\EnergyStar Next`（带空格）。原因：本机对旧目录反复出现 Inno 替换 `EnergyStarNext.exe` 的 MoveFile 5（dll/json 正常、换任何新目录都成功、360 安全卫士在运行，未彻底定位）；`install.ps1` / `uninstall.ps1` / `release.ps1` 已同步。
- 升级时 `[InstallDelete]` 清掉旧版残留文件；`desktopicon` 任务去掉 `checkedonce`（升级不再丢桌面快捷方式）；去掉 Inno `AppMutex`（其检查在 `PrepareToInstall` 之前，会让静默安装直接退出码 1）。
- 实测：0.6.0(246MB) → 0.7.0 覆盖升级目录干净（44.7MB / 65 文件）；安装→卸载→重装往返通过；运行中 `--exit` 1.2s 优雅退出；`--selftest` 30 项通过。

## v0.6.0 — 2026-12-26

- 新增 **熄屏深档**：订阅 `GUID_CONSOLE_DISPLAY_STATE`，熄屏且离电时已压的后台进程额外进入 `PROCESS_MODE_BACKGROUND_BEGIN`（CPU/IO/内存优先级一起降）；亮屏、暂停、切 AC、退出时自动退出深档或整体还原。主界面副标题显示“熄屏深档 待命/已激活”。实测熄屏瞬间 +42 个后台进程进深档，亮屏 -41 退出，退出程序后全部还原、120Hz 恢复。
- 新增 **Inno Setup 安装程序**：`installer/EnergyStarNext.iss`（免管理员装到 `%LOCALAPPDATA%\Programs\EnergyStarNext`，开始菜单+桌面快捷方式、卸载项、静默安装 `/VERYSILENT`），产物 `release/EnergyStarNext-Setup-0.6.0.exe`（77.4MB）。
- 发布脚本 `scripts/release.ps1` 升级为一条龙：publish → selftest → dist（附带 install.cmd/install.ps1/uninstall.ps1）→ zip + sha256 → 同步 `.iss` 版本号并调 ISCC 编出 Setup.exe。
- 安装脚本 `install.ps1`：自动识别自身所在目录（zip 解压即可双击 `install.cmd`）并从 exe 读取实际版本号。
- 卸载清理：Inno 卸载加 `[UninstallDelete]` 清掉 WinUI 多语言空目录，卸载后安装目录完全移除。
- 文档：README 与 CHANGELOG 入仓。

## v0.5.0 — 2026-12-26

- 单实例（命名 Mutex + 激活已有窗口）；暂停 = 停节流 + 还原刷新率 + 托盘琥珀暂停图标。
- 进程列表行内“加入白名单”；规则“移除…”弹窗；“补齐推荐白名单”；黑名单加入/保存前确认。
- 首次引导弹窗；关窗首次托盘气泡；开机自动启动开关（HKCU Run）；目标刷新率 60/90/120 Hz 下拉。
- 状态卡“证据”行：本次已压后台 CPU 秒数 / 当前放电功率 W / 主屏刷新率。
- 导出诊断包（zip）；`WM_POWERBROADCAST` 事件替代 2 秒轮询；前台进程名解析过滤 cloaked 窗口。
- 安装/卸载脚本 `scripts/install.ps1` / `uninstall.ps1`（复制、快捷方式、卸载注册表项）。

## v0.3.0 — 2026-12-26

- WinUI 3 / Fluent 重写：Mica 背景、自定义标题栏、原生 ToggleSwitch / ListView / TextBox / InfoBar / ContentDialog / MenuFlyout。
- 白/黑名单“添加…”支持进程多选搜索与 exe 文件选择，保存即生效；CR 换行解析修复。

## v0.1.0 — 2026-12-26

- 首个可运行版：EcoQoS + 忽略定时器精度 + 空闲优先级、前台豁免组、可见窗口豁免、LRU、PID+启动时间记账恢复与崩溃对账、离电 60Hz（display.json 持久化）、前台识别事件驱动。
