using System.Diagnostics;
using System.Drawing;
using System.IO.Compression;
using System.Windows.Input;
using H.NotifyIcon;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;

namespace EnergyStarNext;

internal sealed class RelayCommand(Action action) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => action();
}

/// <summary>托盘、引擎与电源策略的总控，窗口只负责显示。</summary>
internal sealed class TrayController : IDisposable
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "EnergyStarNext";

    private readonly MainWindow _win;
    private readonly Settings _s;
    private readonly Engine _engine;
    private readonly DisplayPower _display = new();
    private readonly TaskbarIcon _tray;
    private readonly MenuFlyout _menu = new();
    private readonly ToggleMenuFlyoutItem _pauseItem = new() { Text = "暂停节流" };
    private readonly ToggleMenuFlyoutItem _acItem = new() { Text = "插电时也节流" };
    private readonly ToggleMenuFlyoutItem _rrItem = new() { Text = "离电自动降到 60Hz" };
    private readonly Icon _icoActive = LoadTrayIcon("icon_active.ico");
    private readonly Icon _icoIdle = LoadTrayIcon("icon_idle.ico");
    private readonly Icon _icoPaused = LoadTrayIcon("icon_paused.ico");
    private Icon? _curIcon;
    private PowerNotificationWindow? _powerWnd;
    private bool _trayCreated;
    private bool _lastBattery;
    private bool _disposed;
    private readonly EnergyBook _energy;
    private readonly ProcessEnergyTracker _processEnergy = new();
    private BatteryHealthInfo? _batteryHealth;
    private readonly DispatcherQueueTimer _energyTimer;
    private long _lastEnergyTick;
    private CancellationTokenSource? _abCts;
    private readonly DispatcherQueueTimer _holdTimer;
    private DateTime _pauseUntil = DateTime.MinValue;
    private bool _pauseUntilAc;
    private DateTime _refreshHoldUntil = DateTime.MinValue;
    private Metrics.BatteryReading _lastReading;
    private bool _hasReading;

    public Settings Settings => _s;
    public Engine Engine => _engine;
    public EnergyBook EnergyBook => _energy;
    public ProcessEnergyTracker ProcessEnergy => _processEnergy;
    public BatteryHealthInfo? BatteryInfo => _batteryHealth;
    public bool AbTestRunning { get; private set; }
    public string AbTestStatus { get; private set; } = "";
    public bool Exiting { get; private set; }

    public TrayController(MainWindow win, TaskbarIcon tray, Settings settings)
    {
        _win = win;
        _tray = tray;
        _s = settings;
        _lastBattery = SysPower.IsOnBattery();

        _engine = new Engine(_s, useHook: true, startTimer: true);
        _engine.Changed = () => win.DispatcherQueue.TryEnqueue(win.RefreshState);
        _engine.Init(_lastBattery);
        ApplyDisplayPolicy(_lastBattery);

        // 托盘右键菜单（WinUI MenuFlyout）
        _menu.Items.Add(MenuItem("打开主界面", ShowMain));
        _menu.Items.Add(new MenuFlyoutSeparator());
        // 注意：H.NotifyIcon 默认 ContextMenuMode=PopupMenu，会把 MenuFlyout 转成原生弹出菜单，
        // 点击时只执行 Command（不触发 Click 事件）——所有托盘菜单项必须用 Command 绑定。
        _pauseItem.Command = new RelayCommand(() =>
        {
            Log.Info("tray menu: 暂停节流");
            TogglePause();
        });
        _acItem.Command = new RelayCommand(() =>
        {
            Log.Info("tray menu: 插电时也节流");
            SetThrottleOnAc(!_s.ThrottleOnAc);
        });
        _rrItem.Command = new RelayCommand(() =>
        {
            Log.Info("tray menu: 离电自动降刷新率");
            SetSwitchRefresh(!_s.SwitchRefreshRateOnBattery);
        });
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add(MenuItem("临时暂停 30 分钟", () => PauseFor(TimeSpan.FromMinutes(30))));
        _menu.Items.Add(MenuItem("临时暂停 1 小时", () => PauseFor(TimeSpan.FromHours(1))));
        _menu.Items.Add(MenuItem("暂停到插电", PauseUntilAc));
        _menu.Items.Add(MenuItem("2 小时内不降刷新率（演示/会议）", () => HoldRefreshFor(TimeSpan.FromHours(2))));
        _menu.Items.Add(_acItem);
        _menu.Items.Add(_rrItem);
        _menu.Items.Add(new MenuFlyoutSeparator());
        _menu.Items.Add(MenuItem("启用休眠 + 离电 15 分钟休眠…", () => Task.Run(() =>
        {
            TunePower();
            _win.DispatcherQueue.TryEnqueue(_win.RefreshState);
        })));
        _menu.Items.Add(MenuItem("导出诊断包…", () => _win.RunExportDiagnostics()));
        _menu.Items.Add(MenuItem("检查更新…", () => _win.CheckUpdateFromTray()));
        _menu.Items.Add(MenuItem("关于与帮助…", () => _win.ShowAboutFromTray()));
        _menu.Items.Add(MenuItem("打开日志", OpenLog));
        _menu.Items.Add(new MenuFlyoutSeparator());
        _menu.Items.Add(MenuItem("退出", RequestExit));

        // 托盘图标：用 System.Drawing.Icon 直接给 HICON。
        // shortcut: 不走 XAML IconSource（ms-appx 位图在 unpackaged WinUI 3 里会让 H.NotifyIcon 首帧崩），要换动态图标时再处理
        ApplyTrayIcon();
        _tray.ToolTipText = "EnergyStar Next";
        _tray.ContextFlyout = _menu;
        _tray.LeftClickCommand = new RelayCommand(ShowMain);
        _tray.NoLeftClickDelay = true;
        win.Activated += OnWindowFirstActivated;

        // 用 WM_POWERBROADCAST 事件代替 2 秒轮询；同时订阅显示器开关给熄屏深档用
        _powerWnd = new PowerNotificationWindow(OnPowerEvent, OnDisplayEvent, () => _win.DispatcherQueue.TryEnqueue(RequestExit));

        // 能耗账本：每 5 秒读一次电池放电功率并积分（干跑不记账）
        _energy = new EnergyBook();
        _energyTimer = _win.DispatcherQueue.CreateTimer();
        _energyTimer.Interval = TimeSpan.FromSeconds(5);
        _energyTimer.Tick += (_, _) => SampleEnergy();
        _energyTimer.Start();

        // 临时暂停 / 演示模式（保持刷新率）的到期检查：每 10 秒看一眼，到点自动恢复
        _holdTimer = _win.DispatcherQueue.CreateTimer();
        _holdTimer.Interval = TimeSpan.FromSeconds(10);
        _holdTimer.Tick += (_, _) => CheckTimedStates();
        _holdTimer.Start();

        // 电池健康（设计/满充容量、循环次数）在后台读一次，不阻塞启动
        Task.Run(() =>
        {
            var h = BatteryHealth.Read();
            if (h != null) _batteryHealth = h;
        });
    }

    private static Icon LoadTrayIcon(string file)
    {
        try { return new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", file)); }
        catch { return new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "icon_idle.ico")); }
    }

    private void OnWindowFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_trayCreated) return;
        _trayCreated = true;
        _win.Activated -= OnWindowFirstActivated;
        try { _tray.ForceCreate(); Log.Info("tray: created"); }
        catch (Exception ex) { Log.Info("tray: create failed " + ex.Message); }
    }

    private static MenuFlyoutItem MenuItem(string text, Action action)
    {
        // PopupMenu 模式只认 Command；纯 Click 绑定在托盘菜单里不会触发
        return new MenuFlyoutItem
        {
            Text = text,
            Command = new RelayCommand(() =>
            {
                Log.Info("tray menu: " + text);
                action();
            }),
        };
    }

    // --- 窗口按钮与菜单共用 ---

    public void ShowMain() => _win.ShowFromTray();

    /// <summary>暂停 = 全部放开：停节流 + 还原刷新率；恢复 = 按当前策略重新套用。</summary>
    public void TogglePause()
    {
        if (AbTestRunning) return; // 对照实测期间由测试流程接管暂停/恢复
        _pauseUntil = DateTime.MinValue;
        _pauseUntilAc = false;
        ApplyPause(!_engine.Paused);
    }

    /// <summary>暂停的附加说明（临时暂停到几点 / 暂停到插电）；普通暂停返回空串。</summary>
    public string PauseDetail
    {
        get
        {
            if (!_engine.Paused) return "";
            if (_pauseUntilAc) return "暂停到插电";
            if (_pauseUntil > DateTime.Now) return $"暂停至 {_pauseUntil:HH:mm}";
            return "";
        }
    }

    /// <summary>演示模式（保持刷新率）说明；没生效返回空串。</summary>
    public string RefreshHoldDetail
    {
        get
        {
            if (_engine.Paused) return ""; // 暂停时本来就不降
            return DateTime.Now < _refreshHoldUntil ? $"演示模式：{_refreshHoldUntil:HH:mm} 前不降刷新率" : "";
        }
    }

    /// <summary>临时暂停：到点自动恢复（恢复 = 按当前电源策略重新套用节流与刷新率）。</summary>
    public void PauseFor(TimeSpan duration)
    {
        if (AbTestRunning) return;
        _pauseUntil = DateTime.Now + duration;
        _pauseUntilAc = false;
        Log.Info($"pause-for: {duration.TotalMinutes:0} min until {_pauseUntil:HH:mm}");
        ApplyPause(true);
    }

    /// <summary>暂停到插电：接上电源时自动恢复。</summary>
    public void PauseUntilAc()
    {
        if (AbTestRunning) return;
        _pauseUntil = DateTime.MinValue;
        _pauseUntilAc = true;
        Log.Info("pause-until-ac: armed");
        ApplyPause(true);
    }

    /// <summary>演示/会议模式：接下来一段时间不降刷新率（节流照常）。</summary>
    public void HoldRefreshFor(TimeSpan duration)
    {
        _refreshHoldUntil = DateTime.Now + duration;
        if (!_s.DryRun) _display.Restore();
        Log.Info($"refresh-hold: until {_refreshHoldUntil:HH:mm}");
        _win.RefreshState();
    }

    private void ApplyPause(bool pause)
    {
        _engine.SetPaused(pause);
        if (!_s.DryRun)
        {
            if (pause) _display.Restore();
            else ApplyDisplayPolicy(SysPower.IsOnBattery());
        }
        _win.RefreshState();
    }

    private void ResumeTimed(string why)
    {
        _pauseUntil = DateTime.MinValue;
        _pauseUntilAc = false;
        if (!_engine.Paused) return;
        Log.Info("resume timed pause: " + why);
        ApplyPause(false);
    }

    private void CheckTimedStates()
    {
        if (_disposed) return;
        try
        {
            var now = DateTime.Now;
            if (_engine.Paused && !AbTestRunning && _pauseUntil != DateTime.MinValue && now >= _pauseUntil)
                ResumeTimed("timer expired");
            if (_refreshHoldUntil != DateTime.MinValue && now >= _refreshHoldUntil)
            {
                _refreshHoldUntil = DateTime.MinValue;
                Log.Info("refresh-hold: expired");
                ApplyDisplayPolicy(SysPower.IsOnBattery());
                _win.RefreshState();
            }
        }
        catch (Exception ex) { Log.Info("hold timer error: " + ex.Message); }
    }

    public void SetThrottleOnBattery(bool on)
    {
        _s.ThrottleOnBattery = on;
        _s.Save();
        _engine.RequestPass(0);
        _win.RefreshState();
    }

    public void SetThrottleOnAc(bool on)
    {
        _s.ThrottleOnAc = on;
        _s.Save();
        _engine.RequestPass(0);
        _win.RefreshState();
    }

    public void SetAudioExemption(bool on)
    {
        _s.AudioExemption = on;
        _s.Save();
        _engine.RequestPass(0);
        _win.RefreshState();
    }

    public void SetSwitchRefresh(bool on)
    {
        _s.SwitchRefreshRateOnBattery = on;
        _s.Save();
        ApplyDisplayPolicy(SysPower.IsOnBattery());
        _win.RefreshState();
    }

    public void SetAutoCheckUpdates(bool on)
    {
        _s.AutoCheckUpdates = on;
        _s.Save();
        _win.RefreshState();
    }

    public void SetBatteryRefreshRate(int hz)
    {
        if (_s.BatteryRefreshRate == hz) return;
        _s.BatteryRefreshRate = hz;
        _s.Save();
        bool battery = SysPower.IsOnBattery();
        if (!_s.DryRun && battery) { _display.Restore(); ApplyDisplayPolicy(true); }
        _win.RefreshState();
    }

    public void SetInternalOnly(bool on)
    {
        if (_s.RefreshInternalOnly == on) return;
        _s.RefreshInternalOnly = on;
        _s.Save();
        bool battery = SysPower.IsOnBattery();
        if (!_s.DryRun && battery) { _display.Restore(); ApplyDisplayPolicy(true); }
        _win.RefreshState();
    }

    /// <summary>导入配置：只覆盖开关 / 刷新率 / 白黑名单 / 更新偏好；首次引导等本机标记保留。</summary>
    public void ImportSettings(Settings src)
    {
        _s.ThrottleOnBattery = src.ThrottleOnBattery;
        _s.ThrottleOnAc = src.ThrottleOnAc;
        _s.SwitchRefreshRateOnBattery = src.SwitchRefreshRateOnBattery;
        _s.BatteryRefreshRate = Array.IndexOf(new[] { 60, 90, 120, 0 }, src.BatteryRefreshRate) >= 0 ? src.BatteryRefreshRate : 60;
        _s.AudioExemption = src.AudioExemption;
        _s.ExtraWhitelist = (src.ExtraWhitelist ?? new()).ToList();
        _s.Blacklist = (src.Blacklist ?? new()).ToList();
        _s.AutoCheckUpdates = src.AutoCheckUpdates;
        _s.SkippedVersion = src.SkippedVersion ?? "";
        _s.RefreshInternalOnly = src.RefreshInternalOnly;
        _s.Save();
        _engine.ApplySettings();
        ApplyDisplayPolicy(SysPower.IsOnBattery());
        _win.RefreshState();
    }

    /// <summary>把工作集还给系统（只影响常驻内存占用，被再次访问会自动换回）。隐藏到托盘后调用。</summary>
    public void TrimWorkingSet()
    {
        try { Native.K32EmptyWorkingSet(Native.GetCurrentProcess()); } catch { }
    }

    public void SaveRules(string whiteText, string blackText)
    {
        _s.ExtraWhitelist = Settings.ParseRules(whiteText);
        _s.Blacklist = Settings.ParseRules(blackText);
        _s.Save();
        _engine.ApplySettings();
        _win.RefreshState();
    }

    public int TunePower()
    {
        int rc = SysPower.RunPowerTune();
        if (rc == 0) Log.Info("powertune: hibernate on, hibernate-timeout-dc=15min");
        else if (rc == -2) Log.Info("powertune: cancelled by user");
        else Log.Info("powertune failed rc=" + rc);
        return rc;
    }

    public static void OpenLog()
    {
        try { Process.Start(new ProcessStartInfo(Log.FilePath) { UseShellExecute = true }); } catch { }
    }

    // --- 开机自启（HKCU Run） ---

    public bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is string v && v.Contains("EnergyStarNext", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public void SetAutoStart(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on)
            {
                string exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "EnergyStarNext.exe");
                key.SetValue(RunValue, $"\"{exe}\"");
                Log.Info("autostart: on -> " + exe);
            }
            else
            {
                key.DeleteValue(RunValue, false);
                Log.Info("autostart: off");
            }
        }
        catch (Exception ex) { Log.Info("autostart failed: " + ex.Message); }
    }

    // --- 首次引导 / 托盘提示 ---

    public void CompleteOnboarding()
    {
        _s.FirstRunDone = true;
        _s.Save();
    }

    public void NotifyHiddenToTrayOnce()
    {
        if (_s.TrayHintShown) return;
        _s.TrayHintShown = true;
        _s.Save();
        try { _tray.ShowNotification("EnergyStar Next", "已隐藏到托盘，左键点击托盘图标可重新打开；右键菜单里可退出。"); }
        catch (Exception ex) { Log.Info("tray hint failed: " + ex.Message); }
    }

    // --- 诊断包：配置 + 日志 + 电池报告 + 环境信息 ---

    public string ExportDiagnostics()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EnergyStarNext");
        Directory.CreateDirectory(dir);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string zip = Path.Combine(dir, $"diag-{stamp}.zip");
        string battery = Path.Combine(dir, $"battery-{stamp}.html");
        try
        {
            using var p = Process.Start(new ProcessStartInfo("powercfg", $"/batteryreport /output \"{battery}\"")
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
            p?.WaitForExit(15000);
        }
        catch { }

        try
        {
            using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                void Add(string path, string entry)
                {
                    if (File.Exists(path)) z.CreateEntryFromFile(path, entry);
                }
                Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EnergyStarNext", "config.json"), "config.json");
                Add(Log.FilePath, "energy.log");
                Add(battery, "battery-report.html");
                var info = z.CreateEntry("info.txt");
                using var w = new StreamWriter(info.Open());
                w.WriteLine($"EnergyStarNext {typeof(TrayController).Assembly.GetName().Version}");
                w.WriteLine($"time={DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                w.WriteLine($"os={Environment.OSVersion.VersionString}");
                w.WriteLine($"battery={_lastBattery}");
                w.WriteLine($"refreshHz={DisplayPower.CurrentRefreshHz()}");
                w.WriteLine($"hibernate={SysPower.HibernateEnabled()}");
                w.WriteLine($"battery-present={Metrics.HasBattery()}");
                w.WriteLine($"cpu={Metrics.WmiList("Win32_Processor", "Name")}");
                w.WriteLine($"gpu={Metrics.WmiList("Win32_VideoController", "Name")}");
                w.WriteLine($"model={Metrics.WmiList("Win32_ComputerSystem", "Manufacturer")} / {Metrics.WmiList("Win32_ComputerSystem", "Model")}");
            }
            try { if (File.Exists(battery)) File.Delete(battery); } catch { }
            Log.Info("diag exported: " + zip);
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zip}\"") { UseShellExecute = true }); } catch { }
            return zip;
        }
        catch (Exception ex)
        {
            Log.Info("diag export failed: " + ex.Message);
            return "";
        }
    }

    public void RequestExit()
    {
        if (Exiting) return;
        Exiting = true;
        Log.Info("exit: requested");
        try { _engine.Dispose(); } catch (Exception ex) { Log.Info("exit: engine dispose failed: " + ex.Message); }
        if (!_s.DryRun) { try { _display.Restore(); } catch (Exception ex) { Log.Info("exit: display restore failed: " + ex.Message); } }
        try { _tray.Dispose(); } catch (Exception ex) { Log.Info("exit: tray dispose failed: " + ex.Message); }
        try { _win.CloseForExit(); } catch (Exception ex) { Log.Info("exit: close failed: " + ex.Message); }
    }

    public void UpdateTray()
    {
        string tip = "EnergyStar Next · " + _engine.StatusLine;
        _tray.ToolTipText = tip.Length > 63 ? tip[..63] : tip;
        SyncMenu();
        ApplyTrayIcon();
    }

    private void ApplyTrayIcon()
    {
        Icon want = _engine.Paused ? _icoPaused : (_engine.ActiveNow ? _icoActive : _icoIdle);
        if (ReferenceEquals(want, _curIcon)) return;
        _curIcon = want;
        try { _tray.Icon = want; } catch { }
    }

    private void SyncMenu()
    {
        _pauseItem.IsChecked = _engine.Paused;
        _acItem.IsChecked = _s.ThrottleOnAc;
        _rrItem.IsChecked = _s.SwitchRefreshRateOnBattery;
    }

    private void OnDisplayEvent(bool displayOff)
    {
        if (_disposed) return;
        _win.DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            _engine.SetDisplayOff(displayOff);
            if (!displayOff) ReassertDisplayAfterResume();
            _win.RefreshState();
        });
    }

    /// <summary>
    /// 亮屏/睡眠恢复后，系统或显卡驱动可能把刷新率重置回默认（合盖再打开 60→120）。
    /// 离电且策略生效时检查一次：还是降过的状态就什么都不做，被系统改回去就重新降。
    /// </summary>
    private void ReassertDisplayAfterResume(bool retry = true)
    {
        if (_disposed) return;
        if (!_s.DryRun && !_engine.Paused && _s.SwitchRefreshRateOnBattery && DateTime.Now >= _refreshHoldUntil && SysPower.IsOnBattery())
            _display.Reapply(_s.BatteryRefreshRate, _s.RefreshInternalOnly);
        if (!retry) return;
        // 亮屏事件可能比驱动真正切回默认模式早一拍：2 秒后再确认一次
        _ = Task.Delay(2000).ContinueWith(_ =>
        {
            if (!_disposed && !_s.DryRun) _win.DispatcherQueue.TryEnqueue(() => ReassertDisplayAfterResume(false));
        });
    }

    private void OnPowerEvent(bool resume)
    {
        if (_disposed) return;
        _win.DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            try
            {
                if (resume)
                {
                    _engine.OnForeground(Native.GetForegroundWindow());
                    _engine.RequestPass(1000);
                    ReassertDisplayAfterResume();
                }
                bool battery = SysPower.IsOnBattery();
                if (battery != _lastBattery)
                {
                    _lastBattery = battery;
                    _engine.SetOnBattery(battery);
                    if (!battery && _pauseUntilAc && _engine.Paused) ResumeTimed("ac plugged");
                    ApplyDisplayPolicy(battery);
                }
                _win.RefreshState();
            }
            catch (Exception ex) { Log.Info("power event error: " + ex.Message); }
        });
    }

    private void ApplyDisplayPolicy(bool onBattery)
    {
        if (_s.DryRun) return;
        if (_engine.Paused || !_s.SwitchRefreshRateOnBattery || DateTime.Now < _refreshHoldUntil) { _display.Restore(); return; }
        if (onBattery) _display.LowerTo(_s.BatteryRefreshRate, _s.RefreshInternalOnly);
        else _display.Restore();
    }

    // --- 能耗账本 + A/B 对照实测 ---

    private void SampleEnergy()
    {
        if (_disposed || _s.DryRun) return;
        _ = Task.Run(() =>
        {
            var r = Metrics.Read();
            var samples = ProcessEnergyTracker.Collect();
            return (r, samples);
        }).ContinueWith(t =>
        {
            if (t.IsFaulted) return;
            var (r, samples) = t.Result;
            _win.DispatcherQueue.TryEnqueue(() => OnEnergySample(r, samples));
        });
    }

    /// <summary>界面刷新用的电源读数：直接用每 5 秒后台采样的最新结果，不再在 UI 线程上查 WMI。</summary>
    public (bool Online, double Watts) PowerNow() => _hasReading ? (_lastReading.Online, _lastReading.Watts) : Metrics.Power();

    private void OnEnergySample(Metrics.BatteryReading r, List<ProcCpuSample> samples)
    {
        if (_disposed) return;
        _lastReading = r;
        _hasReading = true;
        long now = Environment.TickCount64;
        if (_lastEnergyTick != 0)
        {
            double dt = (now - _lastEnergyTick) / 1000.0;
            _energy.Tick(r.Watts * 1000.0, dt, !r.Online, _engine.ActiveNow && !_engine.Paused, DateTime.Now, r.RemainingMWh, r.FullMWh);
            _processEnergy.Tick(samples, dt);
        }
        _lastEnergyTick = now;
    }

    /// <summary>
    /// A/B 对照实测：第 1 段（节流 + 离电刷新率生效）与第 2 段（全部暂停）各 3 分钟，
    /// 比较两段平均放电功率得出“本机实测省电”。期间阻止熄屏；接入电源 / 退出则中止并还原。
    /// </summary>
    public async void StartAbTest()
    {
        if (AbTestRunning || _disposed) return;
        if (_s.DryRun) { AbTestStatus = "干跑模式不测"; _win.RefreshState(); return; }
        if (!SysPower.IsOnBattery()) { AbTestStatus = "对照实测需要离电：请先拔掉电源再测"; _win.RefreshState(); return; }

        AbTestRunning = true;
        var cts = new CancellationTokenSource();
        _abCts = cts;
        bool wasPaused = _engine.Paused;
        Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED | Native.ES_DISPLAY_REQUIRED);
        Log.Info("ab test: start");
        try
        {
            // 第 1 段：节能生效（取消暂停 + 套用离电策略）
            _engine.SetPaused(false);
            ApplyDisplayPolicy(true);
            var on = await CollectPhaseAsync("第 1/2 段：节能生效", TimeSpan.FromSeconds(180), cts.Token);
            if (on == null) return;

            // 第 2 段：全部暂停（连刷新率一起还原）
            _engine.SetPaused(true);
            _display.Restore();
            var off = await CollectPhaseAsync("第 2/2 段：全部暂停", TimeSpan.FromSeconds(180), cts.Token);
            if (off == null) return;

            var r = EnergyBook.ComputeAbTest(on, off, DateTime.Now);
            _energy.SaveAbTest(r);
            AbTestStatus = r.Note;
            Log.Info($"ab test: on={r.AvgOnW:0.00}W off={r.AvgOffW:0.00}W delta={r.DeltaW:0.00}W ({r.DeltaPct:0.0}%) reliable={r.Reliable} n={r.SamplesOn}/{r.SamplesOff}");
        }
        catch (OperationCanceledException) { AbTestStatus = "已取消"; }
        catch (Exception ex) { AbTestStatus = "测试出错：" + ex.Message; Log.Info("ab test error: " + ex.Message); }
        finally
        {
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
            _abCts = null;
            cts.Dispose();
            // 还原测试前的暂停 / 刷新率状态
            _engine.SetPaused(wasPaused);
            if (!_s.DryRun)
            {
                if (wasPaused) _display.Restore();
                else ApplyDisplayPolicy(SysPower.IsOnBattery());
            }
            AbTestRunning = false;
            _win.RefreshState();
        }
    }

    /// <summary>采一段：每 5 秒读一次放电功率；前 20 秒是稳定期不计入。接入电源或被取消返回 null。</summary>
    private async Task<List<double>?> CollectPhaseAsync(string label, TimeSpan dur, CancellationToken ct)
    {
        var samples = new List<double>();
        DateTime t0 = DateTime.UtcNow;
        while (DateTime.UtcNow - t0 < dur)
        {
            if (ct.IsCancellationRequested) { AbTestStatus = "已取消"; return null; }
            if (!SysPower.IsOnBattery()) { AbTestStatus = "已中断：测试期间接入了电源（请离电重测）"; return null; }

            var r = await Task.Run(() => Metrics.Read());
            double elapsed = (DateTime.UtcNow - t0).TotalSeconds;
            double left = Math.Max(0, dur.TotalSeconds - elapsed);
            AbTestStatus = $"{label} · 剩余 {(int)left / 60}:{(int)left % 60:00} · 当前 {(r.Online ? "已接电源" : $"{r.Watts:0.0} W")}";
            if (elapsed > 20 && r.Watts > 0) samples.Add(r.Watts);

            _win.RefreshState();
            await Task.Delay(5000, ct);
        }
        return samples;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _energyTimer.Stop(); } catch { }
        try { _holdTimer.Stop(); } catch { }
        try { _abCts?.Cancel(); } catch { }
        try { _powerWnd?.Dispose(); } catch { }
        try { _tray.Dispose(); } catch { }
        if (!_s.DryRun) { try { _display.Restore(); } catch { } }
        try { _engine.Dispose(); } catch { }
    }
}
