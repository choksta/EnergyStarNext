# EnergyStar Next

> **历史文档**：这是第一代 WinForms 界面（已停用，源码仅作核心参考）。现役的 WinUI 3 版本见仓库根目录 [README.md](../README.md)。

基于 [EnergyStarX](https://github.com/JasonWei512/EnergyStarX)（GPL-3.0，JasonWei512）与 [EnergyStar](https://github.com/imbushuo/EnergyStar)（imbushuo）的思路重写的 Windows 11 离电续航工具。只用公开 Win32 API，不注入、不装驱动、不改电源计划注册表、不联网、零遥测。

## 比原版多了什么

| 维度 | EnergyStarX | EnergyStar Next |
|---|---|---|
| 形态 | WinUI 3 + MSIX，约 150MB，依赖 WindowsAppRuntime | .NET 10 WinForms 托盘，**单文件 exe 约 200KB**（需 .NET 10 桌面运行时） |
| 前台豁免 | 只豁免前台单个 PID | 前台进程 + 父链上的应用本体 + 同名进程 + 全部后代；**有可见窗口的进程不压**；最近 2 分钟用过的进程不压 |
| 后台降压 | EcoQoS + `IDLE_PRIORITY_CLASS` | 再加 `PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION`（压后台高精度定时器，针对待机唤醒耗电） |
| 恢复 | 按名单推断，退出时全量写回 Normal | **只恢复自己压过的进程**（PID + 进程启动时间记账，防 PID 复用）；崩溃后下次启动按日志对账还原 |
| 默认白名单 | 少量系统进程 | 系统进程 + 输入法（微信输入法/搜狗/QQ 拼音/百度拼音）+ 键鼠驱动（G HUB / Logi Options+ / O+ Connect / SetPoint）+ ShareX |
| 离电显示 | 无 | 离电自动把主屏刷新率切到 60Hz，插电/退出还原（不写注册表，崩溃重启也不会留后遗症） |
| 休眠 | 无 | 托盘一键（UAC）：启用休眠 + 离电 15 分钟自动休眠 |
| 其它 | 5 分钟全量扫描 | 前台切换事件驱动 + 30 秒兜底扫描；电源事件/唤醒自动重算 |

## 使用

```powershell
# 直接运行发布好的单文件
.\dist\EnergyStarNext.exe

# 干跑观察（不改任何进程、不改刷新率）
.\dist\EnergyStarNext.exe --dry-run --once --battery

# 逻辑自检
.\dist\EnergyStarNext.exe --selftest
```

- 托盘图标**左键单击 = 打开主界面**；关窗只是隐藏，程序继续在托盘运行。加 `--open` 参数启动可直接弹出主界面。
- 主界面分三块：状态卡（大字状态 + 离电/插电、直流电源模式、休眠与当前前台）、节能开关（离电节流 / 插电也节流 / 离电降 60Hz，旁边是实时“被节流的后台进程”列表）、白名单 / 黑名单编辑框 + 「保存并应用规则」。
- 白名单：每行一个进程名，支持 `*` `?` 通配和 `//` 注释，永不节流（内置系统进程/输入法/键鼠驱动不可删）。黑名单：强制节流，**优先级高于白名单和前台豁免**；即使关掉“离电/插电节流”，黑名单进程仍会被压；暂停或退出时一样还原。
- 托盘右键菜单：打开主界面、暂停、插电时也节流、离电自动降到 60Hz、电源优化（启用休眠 + 离电 15 分钟自动休眠，需 UAC）、打开日志、退出。
- Win11 默认把新托盘图标收进任务栏右下角的折叠箭头（^）里：左键点它打开主界面后，可在「设置 > 个性化 > 任务栏 > 其他系统托盘图标」里把 EnergyStar Next 打开。
- 开机自启：把 `EnergyStarNext.exe` 的快捷方式放进 `shell:startup`（未内置自启开关）。
- 配置：`%APPDATA%\EnergyStarNext\config.json`（`ExtraWhitelist` 可加热通配符，如 `"photoshop.exe"`、`"code*"`）。
- 日志：`%LOCALAPPDATA%\EnergyStarNext\energy.log`。

## 配置项（config.json）

| 键 | 默认 | 含义 |
|---|---|---|
| `ThrottleOnBattery` | true | 离电时节流后台 |
| `ThrottleOnAc` | false | 插电时是否也节流（想在插电时降风扇可打开） |
| `SwitchRefreshRateOnBattery` | true | 离电自动降刷新率 |
| `BatteryRefreshRate` | 60 | 离电目标刷新率 |
| `RecentMinutes` | 2 | 最近用过的应用豁免时长 |
| `ExtraWhitelist` | [] | 追加白名单（支持 `*` `?`） |
| `Blacklist` | [] | 强制节流名单，优先于白名单与前台豁免（支持 `*` `?`） |

## 已知边界

- 刷新率切换只处理主显示器；多屏/外接屏/HDR 场景未处理。
- 没有做“正在播放音频”的进程检测（需要 CoreAudio COM），音乐/录音类软件如被误压请加白名单（它们通常有可见窗口，已被保护）。
- 压后台定时器精度和 EcoQoS 只在离电默认生效；EcoQoS 在 AMD 全大核上收益靠降频与低优先级。
- 节流覆盖不到系统服务（Session 0，权限不够）和受保护进程。
- 未内置自启动、自动更新、安装包。

## 许可

GPL-3.0（沿用 EnergyStarX）。原始思路与部分常量定义来自 EnergyStarX（Copyright 2022 Bingxing Wang）与 EnergyStar（imbushuo）。
