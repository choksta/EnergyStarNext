using System.Diagnostics;
using System.Drawing;
using System.IO.Compression;
using System.Windows.Input;
using H.NotifyIcon;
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

    public Settings Settings => _s;
    public Engine Engine => _engine;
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
        _pauseItem.Click += (_, _) => TogglePause();
        _acItem.Click += (_, _) => SetThrottleOnAc(!_s.ThrottleOnAc);
        _rrItem.Click += (_, _) => SetSwitchRefresh(!_s.SwitchRefreshRateOnBattery);
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add(_acItem);
        _menu.Items.Add(_rrItem);
        _menu.Items.Add(new MenuFlyoutSeparator());
        _menu.Items.Add(MenuItem("启用休眠 + 离电 15 分钟休眠…", () => Task.Run(() =>
        {
            TunePower();
            _win.DispatcherQueue.TryEnqueue(_win.RefreshState);
        })));
        _menu.Items.Add(MenuItem("导出诊断包…", () => _win.RunExportDiagnostics()));
        _menu.Items.Add(MenuItem("打开日志", OpenLog));
        _menu.Items.Add(new MenuFlyoutSeparator());
        _menu.Items.Add(MenuItem("退出", RequestExit));
        _menu.Opening += (_, _) => SyncMenu();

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
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }

    // --- 窗口按钮与菜单共用 ---

    public void ShowMain() => _win.ShowFromTray();

    /// <summary>暂停 = 全部放开：停节流 + 还原刷新率；恢复 = 按当前策略重新套用。</summary>
    public void TogglePause()
    {
        bool pause = !_engine.Paused;
        _engine.SetPaused(pause);
        if (!_s.DryRun)
        {
            if (pause) _display.Restore();
            else ApplyDisplayPolicy(SysPower.IsOnBattery());
        }
        _win.RefreshState();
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

    public void SetBatteryRefreshRate(int hz)
    {
        if (_s.BatteryRefreshRate == hz) return;
        _s.BatteryRefreshRate = hz;
        _s.Save();
        bool battery = SysPower.IsOnBattery();
        if (!_s.DryRun && battery && _s.SwitchRefreshRateOnBattery && !_engine.Paused)
        {
            _display.Restore();
            _display.LowerTo(hz);
        }
        _win.RefreshState();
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
        try { _engine.Dispose(); } catch { }
        if (!_s.DryRun) { try { _display.Restore(); } catch { } }
        try { _tray.Dispose(); } catch { }
        _win.CloseForExit();
    }

    public void UpdateTray()
    {
        string tip = "EnergyStar Next · " + _engine.StatusLine;
        _tray.ToolTipText = tip.Length > 63 ? tip[..63] : tip;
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
            _win.RefreshState();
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
                }
                bool battery = SysPower.IsOnBattery();
                if (battery != _lastBattery)
                {
                    _lastBattery = battery;
                    _engine.SetOnBattery(battery);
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
        if (_engine.Paused || !_s.SwitchRefreshRateOnBattery) { _display.Restore(); return; }
        if (onBattery) _display.LowerTo(_s.BatteryRefreshRate);
        else _display.Restore();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _powerWnd?.Dispose(); } catch { }
        try { _tray.Dispose(); } catch { }
        if (!_s.DryRun) { try { _display.Restore(); } catch { } }
        try { _engine.Dispose(); } catch { }
    }
}
