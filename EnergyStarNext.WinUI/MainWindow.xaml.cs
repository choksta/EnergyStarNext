using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace EnergyStarNext;

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);

    // 0 = 取该屏可用刷新率里最低的（≥48Hz），适配 120/144/165/240Hz 各种屏
    private static readonly int[] RefreshChoices = { 60, 90, 120, 0 };
    private static readonly string[] RefreshLabels = { "60 Hz", "90 Hz", "120 Hz", "最低可用" };
    private static readonly string[] RecommendedWhitelist =
    {
        "obs64.exe", "obs32.exe", "cloudmusic.exe", "qqmusic.exe", "spotify.exe", "foobar2000.exe", "vlc.exe", "potplayer*.exe",
        // 厂商控制中心 / 风扇性能模式 / 热键（不同品牌笔记本：被压可能风扇策略失灵、热键无响应）
        "armoury*", "asusoptimization.exe", "asusappservice.exe", "legion*", "lenovo*vantage*", "vantage*.exe",
        "msi.central*", "omencommandcenter*", "dellpowermanager*", "controlcenter*.exe", "nitrosense*", "predatorsense*", "pcmanagerservice.exe",
    };

    private readonly TrayController _ctl;
    private readonly AppWindow _appWindow;
    private readonly IntPtr _hwnd;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _infoTimer;
    private readonly ObservableCollection<ProcRow> _rows = new();
    private readonly List<ProcChoice> _addChoices = new();
    private readonly ObservableCollection<ProcChoice> _addFiltered = new();
    private string? _rowsSig;
    private bool _updating;
    private bool _built;
    private bool _sizedForDpi;
    private bool _energyOpen;
    private bool _addingToWhitelist;
    private bool _removingFromWhitelist;
    private List<string>? _pendingBlacklist; // 黑名单确认要等“添加”弹窗关掉之后再弹，WinUI 同时只能开一个 ContentDialog
    // 检查更新状态
    private bool _updateBusy;
    private bool _updateDialogOpen;
    private bool _downloadBusy;
    private bool _launchingInstaller;
    private UpdateInfo? _updateInfo;
    private CancellationTokenSource? _downloadCts;
    private string _installerPath = "";

    public MainWindow() : this(Settings.Load()) { }

    internal MainWindow(Settings settings)
    {
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd));
        _appWindow.Title = "EnergyStar Next";
        try { _appWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")); } catch { }

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        try { SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt }; } catch { }
        SizeAndCenter();

        RefreshCombo.ItemsSource = RefreshLabels;
        ProcessList.ItemsSource = _rows;
        _ctl = new TrayController(this, Tray, settings);
        _built = true;
        LoadRulesIntoBoxes();

        var ver = typeof(MainWindow).Assembly.GetName().Version;
        FooterText.Text = $"EnergyStar Next v{ver?.Major}.{ver?.Minor}.{ver?.Build} · 基于 EnergyStarX 思路重写 · 零遥测 · 只使用公开 Win32 API";

        _appWindow.Closing += (_, e) =>
        {
            if (_ctl.Exiting) return;
            e.Cancel = true;
            _appWindow.Hide();
            _ctl.NotifyHiddenToTrayOnce();
        };

        _infoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _infoTimer.Tick += (_, _) => { _infoTimer.Stop(); RuleInfo.IsOpen = false; };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => { if (_appWindow.IsVisible) RefreshState(); };
        _timer.Start();
        Activated += OnFirstActivated;
        Root.Loaded += OnRootLoaded;

        RefreshState();
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (!_built) return;
        if (!_sizedForDpi && Root.XamlRoot != null) { _sizedForDpi = true; SizeAndCenter(); }
        if (!_ctl.Settings.DryRun) _ = AutoCheckUpdatesAsync();
        if (_ctl.Settings.FirstRunDone) return;
        DispatcherQueue.TryEnqueue(async () => await ShowOnboardingAsync());
    }

    private async Task ShowOnboardingAsync()
    {
        if (_ctl.Settings.FirstRunDone) return;
        try
        {
            OnboardDialog.XamlRoot = Root.XamlRoot;
            await OnboardDialog.ShowAsync();
            _ctl.CompleteOnboarding();
        }
        catch (Exception ex) { Log.Info("onboarding failed: " + ex.Message); }
    }

    private void OnOnboardClosing(ContentDialog sender, ContentDialogClosingEventArgs args) => _ctl.CompleteOnboarding();

    private void OnFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_sizedForDpi) return;
        if (Root.XamlRoot == null) return;
        _sizedForDpi = true;
        SizeAndCenter();
    }

    private void SizeAndCenter()
    {
        double scale = 1.0;
        try
        {
            // XamlRoot.RasterizationScale 才是 XAML 实际用的缩放；GetDpiForWindow 在未激活窗口上会误报 96
            double rs = Root.XamlRoot?.RasterizationScale ?? 0;
            if (rs > 0) scale = rs;
            else { uint dpi = GetDpiForWindow(_hwnd); if (dpi > 0) scale = dpi / 96.0; }
        }
        catch { }
        int w = (int)(1000 * scale), h = (int)(972 * scale);
        var wa = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        if (wa.Width > 0 && wa.Height > 0)
        {
            w = Math.Min(w, Math.Max(640, wa.Width - 40));   // 小屏/高缩放也要留出最小可用尺寸（内部有 ScrollViewer 可滚）
            h = Math.Min(h, Math.Max(560, wa.Height - 40));
            _appWindow.MoveAndResize(new RectInt32(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - h) / 2, w, h));
        }
    }

    private void LoadRulesIntoBoxes()
    {
        WhitelistBox.Text = string.Join(Environment.NewLine, _ctl.Settings.ExtraWhitelist);
        BlacklistBox.Text = string.Join(Environment.NewLine, _ctl.Settings.Blacklist);
    }

    internal void ShowFromTray()
    {
        _appWindow.Show();
        Activate();
        SetForegroundWindow(_hwnd);
        RefreshState();
    }

    internal void CloseForExit()
    {
        Close();
        Application.Current.Exit();
    }

    internal void RefreshState()
    {
        if (!_built) return;
        _updating = true;
        try
        {
            bool onBattery = SysPower.IsOnBattery();
            var eng = _ctl.Engine;
            bool active = eng.ActiveNow && !eng.Paused;

            StatusText.Text = eng.StatusLine;
            StatusDot.Opacity = active ? 1.0 : 0.3;
            string fg = eng.ForegroundName;
            SubText.Text = $"{(onBattery ? "离电" : "插电")} · 直流模式：{SysPower.OverlayName()} · 休眠{(SysPower.HibernateEnabled() ? "已启用" : "未启用")} · 熄屏深档{(eng.DeepActive ? "已激活" : "待命")} · 前台：{(fg.Length > 0 ? fg : "—")}";

            var (online, watts) = Metrics.Power();
            var book = _ctl.EnergyBook;
            string sessionTxt = book.SessionSec > 0 ? $"本次电池已耗 {book.SessionMWh:0} mWh" : "本次电池已耗 —";
            MetricsText.Text = $"{(online ? "电源已接入" : $"当前放电 {watts:0.0} W")} · {sessionTxt} · 本次已压后台 CPU {eng.ThrottledCpuMs / 1000.0:0.0} s · 主屏 {DisplayPower.CurrentRefreshHz()} Hz";

            OnBatterySwitch.IsOn = _ctl.Settings.ThrottleOnBattery;
            OnAcSwitch.IsOn = _ctl.Settings.ThrottleOnAc;
            RefreshSwitch.IsOn = _ctl.Settings.SwitchRefreshRateOnBattery;
            AudioSwitch.IsOn = _ctl.Settings.AudioExemption;
            AutoStartSwitch.IsOn = _ctl.IsAutoStartEnabled();
            AutoCheckSwitch.IsOn = _ctl.Settings.AutoCheckUpdates;
            int combo = Array.IndexOf(RefreshChoices, _ctl.Settings.BatteryRefreshRate);
            if (RefreshCombo.SelectedIndex != (combo < 0 ? 0 : combo)) RefreshCombo.SelectedIndex = combo < 0 ? 0 : combo;
            PauseButton.Content = eng.Paused ? "恢复节流" : "暂停节流";

            var items = eng.ThrottledSnapshot();
            string sig = string.Join(",", items.Select(x => x.Pid));
            if (sig != _rowsSig)
            {
                _rowsSig = sig;
                _rows.Clear();
                foreach (var (pid, name) in items.OrderBy(x => x.Name, StringComparer.Ordinal))
                    _rows.Add(new ProcRow { Name = name, Display = $"{name}  ({pid})" });
            }
            CountText.Text = $"被节流的后台进程（{items.Count}）";
            EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            _ctl.UpdateTray();
            if (_energyOpen) RefreshEnergyDialog();
        }
        finally
        {
            _updating = false;
        }
    }

    // --- 能耗详情（实测账本 + A/B 对照实测） ---

    private async void OnEnergyClick(object sender, RoutedEventArgs e)
    {
        if (_energyOpen) return;
        _energyOpen = true;
        RefreshEnergyDialog();
        try
        {
            EnergyDialog.XamlRoot = Root.XamlRoot;
            await EnergyDialog.ShowAsync();
        }
        catch { }
        finally { _energyOpen = false; }
    }

    private void OnAbTestClick(object sender, RoutedEventArgs e)
    {
        _ctl.StartAbTest();
        RefreshEnergyDialog();
    }

    private static string Dur(double sec)
        => sec < 60 ? $"{(int)sec}s"
         : sec >= 3600 ? $"{(int)(sec / 3600)}h{(int)(sec % 3600 / 60):00}m"
         : $"{(int)(sec / 60)}m";

    private void RefreshEnergyDialog()
    {
        if (!_energyOpen) return;
        var book = _ctl.EnergyBook;
        var ab = book.LastAbTest;
        var today = book.Today;

        // 本次会话 + 今日
        var sb = new StringBuilder();
        if (book.SessionSec > 0)
        {
            double avgW = book.SessionSec > 0 ? book.SessionMWh / (book.SessionSec / 3600.0) / 1000.0 : 0;
            sb.Append($"本次电池会话：{Dur(book.SessionSec)} · 已耗 {book.SessionMWh:0} mWh");
            double full = Metrics.FullCapacityMWh;
            if (full > 0) sb.Append($"（电池容量 {book.SessionMWh / full * 100:0.0}%）");
            sb.Append($" · 平均 {avgW:0.0} W");
        }
        else sb.Append("本次电池会话：暂无数据（接着电源，或本次启动后还没离电过）");
        sb.Append('\n');
        sb.Append($"今日：离电 {Dur(today.BatterySec)} · 耗电 {today.MWh:0} mWh · 节流覆盖 {Dur(today.ThrottledSec)}");
        if (today.BatterySec > 0) sb.Append($"（占离电 {today.ThrottledSec / today.BatterySec * 100:0}%）");
        EnergySessionText.Text = sb.ToString();

        var health = _ctl.BatteryInfo;
        if (health != null)
        {
            string design = health.DesignMWh > 0 ? $"{health.DesignMWh:0} mWh" : "—";
            string fullH = health.FullMWh > 0 ? $"{health.FullMWh:0} mWh" : "—";
            string wear = health.DesignMWh > 0 && health.FullMWh > 0 ? $"{health.WearPct:0.0}%" : "—";
            string cyc = health.Cycles.HasValue ? $"{health.Cycles} 次" : "未提供";
            EnergyHealthText.Text = $"电池健康：设计 {design} · 满充 {fullH} · 损耗 {wear} · 循环 {cyc}";
        }
        else EnergyHealthText.Text = "电池健康：读取中或当前设备不支持…";

        // 节省（只认最近一次可靠对照实测）
        double saved = book.EstimateSavedMWh(DateTime.Now);
        if (ab != null && ab.Reliable && ab.DeltaPct > 0 && saved > 0)
        {
            double min = EnergyBook.SavedMinutes(saved, ab.AvgOnW);
            EnergySavedText.Text = $"今日约省 {saved:0} mWh ≈ {min:0.#} 分钟续航（按 {ab.Time} 本机对照实测 −{ab.DeltaPct:0.#}% 推算）";
        }
        else if (ab != null && ab.Reliable && ab.DeltaPct > 0)
        {
            EnergySavedText.Text = "今日约省：今天还没有离电记录";
        }
        else if (ab != null)
        {
            EnergySavedText.Text = "今日约省：上次对照实测不可靠 / 没测出收益，暂不推算（可以重测）";
        }
        else
        {
            EnergySavedText.Text = "今日约省：—（还没做过对照实测，点下面「测一测」）";
        }

        AbResultText.Text = ab == null ? "对照实测：还没有结果"
            : $"对照实测（{ab.Time}）：节能生效 {ab.AvgOnW:0.0} W vs 全部暂停 {ab.AvgOffW:0.0} W → 省 {ab.DeltaW:0.0} W（{ab.DeltaPct:0.#}%）· 标准误 ±{ab.SeW:0.0} W · 样本 {ab.SamplesOn}/{ab.SamplesOff} · {ab.Note}";
        AbStatusText.Text = _ctl.AbTestStatus;
        AbButton.IsEnabled = !_ctl.AbTestRunning;

        // 进程能耗影响排行（按 CPU 时间；只反映 CPU 占用，不是瓦数）
        var top = _ctl.ProcessEnergy.Top(6);
        if (top.Count == 0) ProcessTopText.Text = "（启动 10 秒后开始统计）";
        else
        {
            var throttledSet = new HashSet<string>(_ctl.Engine.ThrottledSnapshot().Select(x => $"{x.Pid}:{x.Name}"));
            var topSb = new StringBuilder();
            foreach (var row in top)
            {
                string mark = throttledSet.Contains($"{row.Pid}:{row.Name}") ? "  已节流" : "";
                topSb.AppendLine($"{row.Name,-22} cpu {row.CpuMs / 1000.0,6:0.0}s  全机平均 {row.AvgCpuPct,4:0.0}%{mark}");
            }
            ProcessTopText.Text = topSb.ToString().TrimEnd();
        }

        // 近 7 天
        var h = new StringBuilder();
        bool canEst = ab != null && ab.Reliable && ab.DeltaPct > 0;
        foreach (var kv in book.RecentDays(7))
        {
            var d = kv.Value;
            string est = canEst ? $"{d.MWh * ab!.DeltaPct / 100.0:0} mWh" : "—";
            h.AppendLine($"{kv.Key}  离电 {Dur(d.BatterySec),6}  耗电 {d.MWh,6:0} mWh  节流 {Dur(d.ThrottledSec),6}  约省 {est}");
        }
        EnergyHistoryText.Text = h.Length > 0 ? h.ToString().TrimEnd() : "（暂无记录）";
    }

    private void OnExportEnergyReportClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EnergyStarNext");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"energy-report-{DateTime.Now:yyyyMMdd-HHmmss}.md");
            File.WriteAllText(path, BuildEnergyReport(), new UTF8Encoding(false));
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            AbStatusText.Text = "报告已导出：" + Path.GetFileName(path);
            Log.Info("energy report exported: " + path);
        }
        catch (Exception ex)
        {
            Log.Info("energy report failed: " + ex.Message);
            AbStatusText.Text = "导出报告失败：" + ex.Message;
        }
    }

    private string BuildEnergyReport()
    {
        var book = _ctl.EnergyBook;
        var ab = book.LastAbTest;
        var today = book.Today;
        var sb = new StringBuilder();
        sb.AppendLine("# EnergyStar Next 能耗报告");
        sb.AppendLine();
        sb.AppendLine($"- 生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- 版本：v{CurrentVersion}");
        sb.AppendLine($"- 电源：{(SysPower.IsOnBattery() ? "离电" : "插电")} · 休眠{(SysPower.HibernateEnabled() ? "已启用" : "未启用")} · 主屏 {DisplayPower.CurrentRefreshHz()} Hz");
        sb.AppendLine(book.SessionSec > 0
            ? $"- 本次电池会话：{Dur(book.SessionSec)} · 已耗 {book.SessionMWh:0} mWh · 平均 {book.SessionMWh / (book.SessionSec / 3600.0) / 1000.0:0.0} W"
            : "- 本次电池会话：暂无离电记录");
        sb.AppendLine($"- 今日：离电 {Dur(today.BatterySec)} · 耗电 {today.MWh:0} mWh · 节流覆盖 {Dur(today.ThrottledSec)}");
        double saved = book.EstimateSavedMWh(DateTime.Now);
        if (ab != null && ab.Reliable && ab.DeltaPct > 0 && saved > 0)
            sb.AppendLine($"- 今日约省：{saved:0} mWh ≈ {EnergyBook.SavedMinutes(saved, ab.AvgOnW):0.#} 分钟续航（按 {ab.Time} 对照实测 −{ab.DeltaPct:0.#}% 推算）");
        else sb.AppendLine("- 今日约省：—（无可靠对照实测）");
        sb.AppendLine();
        sb.AppendLine("## A/B 对照实测");
        sb.AppendLine(ab == null ? "还没有结果"
            : $"- {ab.Time}：节能生效 {ab.AvgOnW:0.0} W vs 全部暂停 {ab.AvgOffW:0.0} W → Δ{ab.DeltaW:0.0} W（{ab.DeltaPct:0.#}%）· 标准误 ±{ab.SeW:0.0} W · 样本 {ab.SamplesOn}/{ab.SamplesOff} · {ab.Note}");
        sb.AppendLine();
        var health = _ctl.BatteryInfo;
        sb.AppendLine("## 电池健康");
        sb.AppendLine(health == null ? "未读到（powercfg 电池报告不可用）"
            : $"设计 {health.DesignMWh:0} mWh · 满充 {health.FullMWh:0} mWh · 损耗 {health.WearPct:0.0}% · 循环 {(health.Cycles.HasValue ? health.Cycles.ToString() : "未提供")}");
        sb.AppendLine();
        sb.AppendLine("## 进程能耗影响（本次运行，按 CPU 时间，Top 6）");
        var top = _ctl.ProcessEnergy.Top(6);
        if (top.Count == 0) sb.AppendLine("暂无数据");
        else foreach (var row in top)
            sb.AppendLine($"- {row.Name} ({row.Pid})：CPU {row.CpuMs / 1000.0:0.0}s · 全机平均 {row.AvgCpuPct:0.0}%");
        sb.AppendLine();
        sb.AppendLine("## 近 7 天");
        sb.AppendLine("| 日期 | 离电 | 耗电 mWh | 节流覆盖 |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var kv in book.RecentDays(7))
            sb.AppendLine($"| {kv.Key} | {Dur(kv.Value.BatterySec)} | {kv.Value.MWh:0} | {Dur(kv.Value.ThrottledSec)} |");
        sb.AppendLine();
        sb.AppendLine("> 口径：耗电为电池固件放电功率 5 秒采样积分；进程排行仅反映 CPU 时间相对整机容量，不是瓦数。");
        return sb.ToString();
    }

    private void ShowInfo(string message, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        RuleInfo.Severity = severity;
        RuleInfo.Message = $"{message} · {DateTime.Now:HH:mm:ss}";
        RuleInfo.IsOpen = true;
        _infoTimer.Stop();
        _infoTimer.Start();
    }

    // --- 按钮事件 ---

    private void OnPauseClick(object sender, RoutedEventArgs e) => _ctl.TogglePause();

    private void OnOnBatteryToggled(object sender, RoutedEventArgs e)
    {
        if (_updating || !_built) return;
        _ctl.SetThrottleOnBattery(OnBatterySwitch.IsOn);
    }

    private void OnOnAcToggled(object sender, RoutedEventArgs e)
    {
        if (_updating || !_built) return;
        _ctl.SetThrottleOnAc(OnAcSwitch.IsOn);
    }

    private void OnRefreshToggled(object sender, RoutedEventArgs e)
    {
        if (_updating || !_built) return;
        _ctl.SetSwitchRefresh(RefreshSwitch.IsOn);
    }

    private void OnRefreshRateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || !_built) return;
        int idx = RefreshCombo.SelectedIndex;
        if (idx >= 0 && idx < RefreshChoices.Length) _ctl.SetBatteryRefreshRate(RefreshChoices[idx]);
    }

    private void OnOnAutoCheckToggled(object sender, RoutedEventArgs e)
    {
        if (_updating || !_built) return;
        bool on = AutoCheckSwitch.IsOn;
        _ctl.SetAutoCheckUpdates(on);
        ShowInfo(on ? "已开启自动检查更新（每 24 小时最多一次）" : "已关闭自动检查更新（仍可手动点「检查更新」）");
    }

    private void OnOnAudioToggled(object sender, RoutedEventArgs e)
    {
        if (_updating || !_built) return;
        _ctl.SetAudioExemption(AudioSwitch.IsOn);
    }

    private void OnOnAutoStartToggled(object sender, RoutedEventArgs e)
    {
        if (_updating || !_built) return;
        bool on = AutoStartSwitch.IsOn;
        _ctl.SetAutoStart(on);
        ShowInfo(on ? "已开启开机自动启动（登录后静默到托盘）" : "已关闭开机自动启动");
    }

    private async void OnHibernateClick(object sender, RoutedEventArgs e)
    {
        int rc = await Task.Run(_ctl.TunePower);
        RefreshState();
        if (rc == 0) ShowInfo("已启用系统休眠，并设为离电 15 分钟后自动休眠");
        else if (rc == -2) ShowInfo("已取消（未获得管理员授权）", InfoBarSeverity.Informational);
        else ShowInfo("设置休眠失败，详见日志", InfoBarSeverity.Error);
    }

    private void OnExportClick(object sender, RoutedEventArgs e) => RunExportDiagnostics();

    internal async void RunExportDiagnostics()
    {
        ShowInfo("正在生成诊断包…", InfoBarSeverity.Informational);
        string zip = await Task.Run(_ctl.ExportDiagnostics);
        if (zip.Length > 0) ShowInfo("诊断包已导出并在资源管理器里定位：" + Path.GetFileName(zip));
        else ShowInfo("导出诊断包失败，详见日志", InfoBarSeverity.Error);
    }

    private void OnOpenLogClick(object sender, RoutedEventArgs e) => TrayController.OpenLog();

    private void OnExitClick(object sender, RoutedEventArgs e) => _ctl.RequestExit();

    private void OnRowWhitelistClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ProcRow row)
        {
            ShowInfo($"已把 {row.Name} 加入白名单");
            AppendNames(true, new[] { row.Name });
        }
    }

    // --- 规则：保存 / 移除 / 推荐 ---

    private async void OnSaveRulesClick(object sender, RoutedEventArgs e)
    {
        var newBlack = Settings.ParseRules(BlacklistBox.Text);
        if (!newBlack.SequenceEqual(_ctl.Settings.Blacklist) && newBlack.Count > 0)
        {
            if (!await ConfirmBlacklistAsync(newBlack)) return;
        }
        _ctl.SaveRules(WhitelistBox.Text, BlacklistBox.Text);
        ShowInfo($"规则已保存并应用（白名单 +{_ctl.Settings.ExtraWhitelist.Count}，黑名单 {_ctl.Settings.Blacklist.Count}）");
    }

    private async void OnAddRecommendedClick(object sender, RoutedEventArgs e)
    {
        var existing = new HashSet<string>(Settings.ParseRules(WhitelistBox.Text), StringComparer.OrdinalIgnoreCase);
        existing.UnionWith(Engine.BuiltinWhitelist);
        // 通配项无法判断它是否已覆盖推荐项，保守起见按名字去重，点一次加一次不重复
        var missing = RecommendedWhitelist.Where(r => !existing.Contains(r)).ToList();
        if (missing.Count == 0)
        {
            ShowInfo("推荐项都已经在白名单或内置规则里了", InfoBarSeverity.Informational);
            return;
        }
        AppendNames(true, missing);
    }

    private async Task<bool> ConfirmBlacklistAsync(IEnumerable<string> names)
    {
        string list = string.Join("、", names.Take(12));
        if (names.Count() > 12) list += $" 等 {names.Count()} 项";
        ConfirmText.Text = $"即将加入黑名单：{list}。\n\n黑名单会强制节流，即使程序在前台也会被降速。确定继续吗？";
        ConfirmDialog.XamlRoot = Root.XamlRoot;
        var res = await ConfirmDialog.ShowAsync();
        return res == ContentDialogResult.Primary;
    }

    private void AppendNames(bool toWhitelist, IEnumerable<string> names)
    {
        var box = toWhitelist ? WhitelistBox : BlacklistBox;
        string target = toWhitelist ? "白名单" : "黑名单";
        var existing = new HashSet<string>(Settings.ParseRules(box.Text), StringComparer.OrdinalIgnoreCase);
        var lines = box.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var added = new List<string>();
        foreach (var raw in names)
        {
            string n = (raw ?? "").Trim().ToLowerInvariant();
            if (n.Length == 0 || !existing.Add(n)) continue;
            lines.Add(n);
            added.Add(n);
        }
        if (added.Count == 0)
        {
            ShowInfo($"所选已在{target}里，没有重复添加", InfoBarSeverity.Informational);
            return;
        }
        box.Text = string.Join(Environment.NewLine, lines);
        _ctl.SaveRules(WhitelistBox.Text, BlacklistBox.Text);
        ShowInfo($"已添加到{target}并立即生效：{string.Join("、", added)}");
    }

    // --- 选择添加进程 / exe ---

    private async void OnAddWhitelistClick(object sender, RoutedEventArgs e) => await OpenAddDialogAsync(true);

    private async void OnAddBlacklistClick(object sender, RoutedEventArgs e) => await OpenAddDialogAsync(false);

    private async Task OpenAddDialogAsync(bool toWhitelist)
    {
        _addingToWhitelist = toWhitelist;
        string target = toWhitelist ? "白名单" : "黑名单";
        AddDialog.Title = $"添加进程到{target}";
        AddDialog.PrimaryButtonText = $"添加到{target}";
        AddSearch.Text = "";
        RefreshProcessChoices();
        AddList.ItemsSource = _addFiltered;
        AddHint.Text = "列表里没有？可以直接选 exe 文件。";
        AddDialog.XamlRoot = Root.XamlRoot;
        _pendingBlacklist = null;
        await AddDialog.ShowAsync();
        if (_pendingBlacklist is { Count: > 0 } pending)
        {
            _pendingBlacklist = null;
            if (await ConfirmBlacklistAsync(pending)) AppendNames(false, pending);
        }
    }

    private void RefreshProcessChoices()
    {
        _addChoices.Clear();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string n = p.ProcessName.ToLowerInvariant();
                    if (n.Length > 0) counts[n] = counts.TryGetValue(n, out int c) ? c + 1 : 1;
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        foreach (var kv in counts.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            string name = kv.Key.EndsWith(".exe") ? kv.Key : kv.Key + ".exe";
            _addChoices.Add(new ProcChoice { Name = name, Display = $"{name}  ·  {kv.Value} 个进程" });
        }
        ApplyAddFilter("");
    }

    private void OnAddSearchChanged(object sender, TextChangedEventArgs e) => ApplyAddFilter(AddSearch.Text);

    private void ApplyAddFilter(string? query)
    {
        string q = (query ?? "").Trim().ToLowerInvariant();
        _addFiltered.Clear();
        foreach (var c in _addChoices)
            if (q.Length == 0 || c.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                _addFiltered.Add(c);
    }

    private void OnAddDialogPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var names = AddList.SelectedItems.OfType<ProcChoice>().Select(c => c.Name).ToList();
        if (names.Count == 0)
        {
            args.Cancel = true; // 一个都没选就留在弹窗里
            AddHint.Text = "请先在列表里勾选至少一个进程，或点下面的“从 exe 文件选择…”。";
            return;
        }
        if (!_addingToWhitelist)
        {
            // 先把弹窗关掉，黑名单确认在 OpenAddDialogAsync 的 await 之后再说
            _pendingBlacklist = names;
            AddDialog.Hide();
            return;
        }
        AppendNames(true, names);
    }

    private async void OnAddBrowseClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add(".exe");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file == null) return;
            if (!_addingToWhitelist)
            {
                _pendingBlacklist = new List<string> { file.Name };
                AddDialog.Hide();
                return;
            }
            AddDialog.Hide();
            AppendNames(true, new[] { file.Name });
        }
        catch (Exception ex)
        {
            Log.Info("picker failed: " + ex.Message);
            AddHint.Text = "打开文件选择器失败：" + ex.Message;
        }
    }

    // --- 移除规则 ---

    private async void OnRemoveWhitelistClick(object sender, RoutedEventArgs e) => await OpenRemoveDialogAsync(true);

    private async void OnRemoveBlacklistClick(object sender, RoutedEventArgs e) => await OpenRemoveDialogAsync(false);

    private readonly List<ProcChoice> _removeEntries = new();

    private async Task OpenRemoveDialogAsync(bool fromWhitelist)
    {
        _removingFromWhitelist = fromWhitelist;
        var box = fromWhitelist ? WhitelistBox : BlacklistBox;
        string target = fromWhitelist ? "白名单" : "黑名单";
        _removeEntries.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in Settings.ParseRules(box.Text))
            if (seen.Add(n)) _removeEntries.Add(new ProcChoice { Name = n, Display = n });
        RemoveDialog.Title = $"移除{target}规则";
        RemoveDialog.PrimaryButtonText = "移除所选";
        RemoveHint.Text = _removeEntries.Count == 0 ? $"当前{target}里没有自定义规则。" : $"勾选要从{target}移除的规则：";
        RemoveList.ItemsSource = _removeEntries;
        RemoveDialog.XamlRoot = Root.XamlRoot;
        await RemoveDialog.ShowAsync();
    }

    private void OnRemoveDialogPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var names = RemoveList.SelectedItems.OfType<ProcChoice>().Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0) { args.Cancel = true; RemoveHint.Text = "请先勾选至少一条要移除的规则。"; return; }
        var box = _removingFromWhitelist ? WhitelistBox : BlacklistBox;
        var kept = box.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim()).Where(l => l.Length > 0 && !names.Contains(l.Split("//")[0].Trim())).ToList();
        box.Text = string.Join(Environment.NewLine, kept);
        _ctl.SaveRules(WhitelistBox.Text, BlacklistBox.Text);
        ShowInfo($"已从{(_removingFromWhitelist ? "白名单" : "黑名单")}移除：{string.Join("、", names)}");
    }

    // --- 检查更新 ---

    private static Version CurrentVersion
    {
        get
        {
            var v = typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        }
    }

    private void OnCheckUpdateClick(object sender, RoutedEventArgs e) => _ = CheckForUpdatesAsync(silent: false);

    internal void CheckUpdateFromTray()
    {
        ShowFromTray();
        _ = CheckForUpdatesAsync(silent: false);
    }

    /// <summary>启动后静默检查：每 24 小时最多一次；有新版本时只改按钮文字并提示，不打扰。</summary>
    private async Task AutoCheckUpdatesAsync()
    {
        try
        {
            await Task.Delay(6000);
            if (!_ctl.Settings.AutoCheckUpdates) return;
            if (_ctl.Settings.DryRun || !_ctl.Settings.FirstRunDone || _updateDialogOpen || _updateBusy) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (now - _ctl.Settings.LastUpdateCheckUnix < 86400) return;
            await CheckForUpdatesAsync(silent: true);
        }
        catch (Exception ex) { Log.Info("auto update check failed: " + ex.Message); }
    }

    private async Task CheckForUpdatesAsync(bool silent)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        if (!silent)
        {
            CheckUpdateButton.Content = "正在检查…";
            CheckUpdateButton.IsEnabled = false;
            ShowInfo("正在向 GitHub 检查最新版本…", InfoBarSeverity.Informational);
        }
        try
        {
            var r = await Updater.CheckAsync(CurrentVersion);
            Log.Info($"update check ({(silent ? "auto" : "manual")}): current={r.Current} latest={r.Latest} hasUpdate={r.HasUpdate} ok={r.Ok} err={r.Error}");
            if (r.Ok)
            {
                _ctl.Settings.LastUpdateCheckUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                _ctl.Settings.Save();
            }
            if (!r.Ok)
            {
                CheckUpdateButton.Content = "检查更新";
                if (!silent) ShowInfo("检查更新失败：" + r.Error, InfoBarSeverity.Error);
                return;
            }
            if (r.HasUpdate)
            {
                CheckUpdateButton.Content = $"有新版本 v{r.Latest}";
                if (silent)
                    ShowInfo($"发现新版本 v{r.Latest}（当前 v{r.Current}），点底部「检查更新」查看", InfoBarSeverity.Informational);
                else
                    await ShowUpdateDialogAsync(r);
            }
            else
            {
                CheckUpdateButton.Content = "检查更新";
                if (!silent)
                {
                    string extra = r.Latest.Length > 0 && r.Latest != r.Current ? $"（GitHub 最新发布 v{r.Latest}）" : "";
                    ShowInfo($"当前已是最新版本 v{r.Current}{extra}");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Info("update check error: " + ex.Message);
            CheckUpdateButton.Content = "检查更新";
            if (!silent) ShowInfo("检查更新失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _updateBusy = false;
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private async Task ShowUpdateDialogAsync(UpdateInfo r)
    {
        if (_updateDialogOpen) return;
        _updateDialogOpen = true;
        _updateInfo = r;
        _installerPath = "";
        _downloadBusy = false;
        _launchingInstaller = false;

        string sizeTxt = r.AssetSize > 0 ? $"{r.AssetSize / 1048576.0:0.0} MB" : "大小未知";
        string dateTxt = r.PublishedAt.Length >= 10 ? r.PublishedAt[..10] : "";
        UpdateHeadline.Text = $"发现新版本 v{r.Latest}（当前 v{r.Current}）";
        UpdateMeta.Text = string.Join(" · ", new[]
        {
            dateTxt.Length > 0 ? $"发布于 {dateTxt}" : "",
            r.AssetUrl.Length > 0 ? $"安装包 {r.AssetName}（{sizeTxt}）" : "未找到安装包资产，可前往发布页下载",
        }.Where(s => s.Length > 0));
        UpdateNotes.Text = r.Notes.Length > 0 ? MarkdownLite.ToPlainText(r.Notes) : "（这个版本没有填写更新说明）";
        UpdateHint.Text = "升级会保留现有配置与白/黑名单；安装程序会先让当前实例优雅退出（还原节流与刷新率）再覆盖安装。";
        UpdateProgress.Visibility = Visibility.Collapsed;
        UpdateProgress.IsIndeterminate = false;
        UpdateProgress.Value = 0;
        UpdateDialog.PrimaryButtonText = r.AssetUrl.Length > 0 ? "下载安装包" : "";
        UpdateDialog.SecondaryButtonText = "打开发布页";
        UpdateDialog.IsPrimaryButtonEnabled = r.AssetUrl.Length > 0;
        UpdateDialog.IsSecondaryButtonEnabled = r.ReleaseUrl.Length > 0;
        UpdateDialog.XamlRoot = Root.XamlRoot;
        try
        {
            await UpdateDialog.ShowAsync();
        }
        catch (Exception ex) { Log.Info("update dialog failed: " + ex.Message); }
        finally
        {
            try { _downloadCts?.Cancel(); } catch { }
            try { _downloadCts?.Dispose(); } catch { }
            _downloadCts = null;
            _downloadBusy = false;
            _updateDialogOpen = false;
        }
    }

    private async void OnUpdatePrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true; // 弹窗由我们控制何时关闭（下载中不关，下载完换成“运行安装包”）
        if (_updateInfo == null || _launchingInstaller || _downloadBusy) return;
        if (_installerPath.Length > 0 && File.Exists(_installerPath))
        {
            LaunchInstaller();
            return;
        }
        await StartDownloadAsync(_updateInfo);
    }

    private void OnUpdateSecondary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_downloadBusy)
        {
            args.Cancel = true; // 取消下载时保持弹窗打开，显示“已取消下载”
            try { _downloadCts?.Cancel(); } catch { }
            UpdateHint.Text = "正在取消下载…";
            return;
        }
        string url = _updateInfo?.ReleaseUrl ?? "";
        if (url.Length == 0) url = Updater.ReleasesPage;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Info("open release page failed: " + ex.Message); }
    }

    private void OnUpdateClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_downloadBusy) { try { _downloadCts?.Cancel(); } catch { } }
    }

    private async Task StartDownloadAsync(UpdateInfo info)
    {
        if (_downloadBusy || info.AssetUrl.Length == 0) return;
        _downloadBusy = true;
        var cts = new CancellationTokenSource();
        _downloadCts = cts;
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EnergyStarNext", "updates");
        string safeName = Path.GetFileName(info.AssetName);
        if (safeName.Length == 0 || !safeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            safeName = $"EnergyStarNext-Setup-{info.Latest}.exe";
        string dest = Path.Combine(dir, safeName);

        UpdateDialog.IsPrimaryButtonEnabled = false;
        UpdateDialog.SecondaryButtonText = "取消下载";
        UpdateDialog.IsSecondaryButtonEnabled = true;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateProgress.IsIndeterminate = info.AssetSize <= 0;
        UpdateProgress.Value = 0;
        UpdateHint.Text = "正在下载安装包…";

        var progress = new Progress<(long Done, long Total)>(p =>
        {
            if (!_downloadBusy || !ReferenceEquals(_downloadCts, cts)) return;
            if (p.Total > 0)
            {
                double pct = Math.Clamp(p.Done * 100.0 / p.Total, 0, 100);
                UpdateProgress.IsIndeterminate = false;
                UpdateProgress.Value = pct;
                UpdateHint.Text = $"正在下载安装包… {p.Done / 1048576.0:0.0} / {p.Total / 1048576.0:0.0} MB（{pct:0}%）";
            }
            else
            {
                UpdateHint.Text = $"正在下载安装包… 已下载 {p.Done / 1048576.0:0.0} MB";
            }
        });

        bool ok = await Updater.DownloadInstallerAsync(info.AssetUrl, dest, info.AssetSize, info.Sha256, progress, cts.Token);
        if (!ReferenceEquals(_downloadCts, cts)) return; // 弹窗已关闭/重开，旧任务结果不再碰界面
        _downloadBusy = false;
        if (cts.IsCancellationRequested)
        {
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateDialog.PrimaryButtonText = "下载安装包";
            UpdateDialog.IsPrimaryButtonEnabled = info.AssetUrl.Length > 0;
            UpdateDialog.SecondaryButtonText = "打开发布页";
            UpdateDialog.IsSecondaryButtonEnabled = info.ReleaseUrl.Length > 0;
            UpdateHint.Text = "已取消下载。";
            return;
        }
        if (!ok)
        {
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateHint.Text = "下载失败（网络中断、SHA-256 / 文件大小校验不一致，或 GitHub 无法访问）。可以重试，或点「打开发布页」手动下载。";
            UpdateDialog.PrimaryButtonText = "重试下载";
            UpdateDialog.IsPrimaryButtonEnabled = true;
            UpdateDialog.SecondaryButtonText = "打开发布页";
            UpdateDialog.IsSecondaryButtonEnabled = true;
            Log.Info("update: download failed");
            return;
        }
        _installerPath = dest;
        UpdateProgress.Visibility = Visibility.Collapsed;
        UpdateDialog.PrimaryButtonText = "运行安装包";
        UpdateDialog.IsPrimaryButtonEnabled = true;
        UpdateDialog.SecondaryButtonText = "打开发布页";
        UpdateDialog.IsSecondaryButtonEnabled = true;
        string verify = info.Sha256.Length > 0 ? "SHA-256 与发布页一致" : "未发布 SHA-256，仅校验了文件大小";
        UpdateHint.Text = $"下载完成（{verify}）。点「运行安装包」开始升级：会先退出当前程序，再自动覆盖安装（保留配置与规则）。\n如果 SmartScreen 提示“未知发布者”：安装包未签名，属预期，点「更多信息 → 仍要运行」即可。";
        Log.Info("update: downloaded " + dest);
    }

    private void LaunchInstaller()
    {
        if (_launchingInstaller) return;
        _launchingInstaller = true;
        Log.Info("update: launching installer " + _installerPath);
        try
        {
            Process.Start(new ProcessStartInfo(_installerPath) { UseShellExecute = true });
            _ctl.RequestExit();
        }
        catch (Exception ex)
        {
            _launchingInstaller = false;
            _installerPath = "";
            UpdateDialog.PrimaryButtonText = "重试下载";
            UpdateDialog.IsPrimaryButtonEnabled = true;
            UpdateHint.Text = "无法启动安装包：" + ex.Message + "。可以点「打开发布页」手动下载。";
            Log.Info("update: launch installer failed: " + ex.Message);
        }
    }
}
