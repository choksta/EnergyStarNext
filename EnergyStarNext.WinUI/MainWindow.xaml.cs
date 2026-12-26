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
    private readonly List<ProcRow> _allRows = new();
    private string _procFilter = "";
    private StandbyDiagInfo? _standby;
    private bool _standbyAsked;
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
        AboutVersionText.Text = $"EnergyStar Next v{CurrentVersion}（WinUI 3 / Fluent，GPL-3.0）";

        _appWindow.Closing += (_, e) =>
        {
            if (_ctl.Exiting) return;
            e.Cancel = true;
            _appWindow.Hide();
            _ctl.NotifyHiddenToTrayOnce();
            _ctl.TrimWorkingSet(); // 隐藏到托盘后把工作集还给系统（下次打开自动换回）
        };

        _infoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _infoTimer.Tick += (_, _) => { _infoTimer.Stop(); RuleInfo.IsOpen = false; };

        // 弹窗打开时焦点会落到第一个可聚焦控件（测一测按钮）把内容滚下去；打开后把滚动位置拉回顶部，三块大数字先露出来
        EnergyDialog.Opened += (_, _) => DispatcherQueue.TryEnqueue(() => EnergyScroll.ChangeView(null, 0, null, true));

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
        // 启动提示：配置损坏被重建 / 上次没正常退出（被强杀）已按记录还原
        if (Settings.LoadRecoveryNote.Length > 0 && !_ctl.Settings.DryRun)
            ShowInfo($"配置文件损坏，已另存为 {Settings.LoadRecoveryNote} 并重置为默认规则（白/黑名单为空）", InfoBarSeverity.Warning);
        else if (_ctl.Engine.RecoveredOnStart > 0)
            ShowInfo($"上次未正常退出：已还原 {_ctl.Engine.RecoveredOnStart} 个被节流的后台进程", InfoBarSeverity.Informational);
        if (_ctl.Settings.FirstRunDone) return;
        DispatcherQueue.TryEnqueue(async () => await ShowOnboardingAsync());
    }

    private async Task ShowOnboardingAsync(bool force = false)
    {
        if (!force && _ctl.Settings.FirstRunDone) return;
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
        int w = (int)(1000 * scale), h = (int)(1000 * scale);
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

            string pauseDetail = _ctl.PauseDetail;
            StatusText.Text = pauseDetail.Length > 0 ? $"{eng.StatusLine}（{pauseDetail}）" : eng.StatusLine;
            StatusDot.Opacity = active ? 1.0 : 0.3;
            string fg = eng.ForegroundName;
            string holdDetail = _ctl.RefreshHoldDetail;
            SubText.Text = $"{(onBattery ? "离电" : "插电")} · 直流模式：{SysPower.OverlayName()} · 休眠{(SysPower.HibernateEnabled() ? "已启用" : "未启用")} · 熄屏深档{(eng.DeepActive ? "已激活" : "待命")} · 前台：{(fg.Length > 0 ? fg : "—")}"
                           + (holdDetail.Length > 0 ? " · " + holdDetail : "");

            var (online, watts) = _ctl.PowerNow();
            var book = _ctl.EnergyBook;
            string sessionTxt = book.SessionSec > 0 ? $"本次电池已耗 {book.SessionMWh:0} mWh" : "本次电池已耗 —";
            MetricsText.Text = $"{(online ? "电源已接入" : $"当前放电 {watts:0.0} W")} · {sessionTxt} · 本次已压后台 CPU {eng.ThrottledCpuMs / 1000.0:0.0} s · 主屏 {DisplayPower.CurrentRefreshHz()} Hz";

            OnBatterySwitch.IsOn = _ctl.Settings.ThrottleOnBattery;
            OnAcSwitch.IsOn = _ctl.Settings.ThrottleOnAc;
            RefreshSwitch.IsOn = _ctl.Settings.SwitchRefreshRateOnBattery;
            AudioSwitch.IsOn = _ctl.Settings.AudioExemption;
            AutoStartSwitch.IsOn = _ctl.IsAutoStartEnabled();
            AutoCheckSwitch.IsOn = _ctl.Settings.AutoCheckUpdates;
            InternalOnlyCheck.IsChecked = _ctl.Settings.RefreshInternalOnly;
            int combo = Array.IndexOf(RefreshChoices, _ctl.Settings.BatteryRefreshRate);
            if (RefreshCombo.SelectedIndex != (combo < 0 ? 0 : combo)) RefreshCombo.SelectedIndex = combo < 0 ? 0 : combo;
            PauseButton.Content = eng.Paused ? "恢复节流" : "暂停节流";

            var items = eng.ThrottledSnapshot();
            string sig = string.Join(",", items.Select(x => x.Pid)) + "|" + _procFilter;
            if (sig != _rowsSig)
            {
                _rowsSig = sig;
                _allRows.Clear();
                foreach (var (pid, name) in items.OrderBy(x => x.Name, StringComparer.Ordinal))
                    _allRows.Add(new ProcRow { Name = name, Display = $"{name}  ({pid})" });
                _rows.Clear();
                foreach (var r in _allRows.Where(MatchesProcFilter)) _rows.Add(r);
            }
            bool filtered = _procFilter.Length > 0 && _rows.Count != items.Count;
            CountText.Text = $"被节流的后台进程（{items.Count}）" + (filtered ? $" · 匹配 {_rows.Count}" : "");
            EmptyText.Text = items.Count == 0 ? "当前没有后台进程被节流" : "没有匹配的进程";
            EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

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

    private static string Wh(double mWh) => Math.Abs(mWh) >= 1000 ? $"{mWh / 1000.0:0.0} Wh" : $"{mWh:0} mWh";

    private void RefreshEnergyDialog()
    {
        if (!_energyOpen) return;
        var book = _ctl.EnergyBook;
        var ab = book.LastAbTest;
        var today = book.Today;
        double full = Metrics.FullCapacityMWh;

        // 三块大数字：本次会话 / 今日 / 今日约省
        if (book.SessionSec > 0)
        {
            double avgW = book.SessionMWh / (book.SessionSec / 3600.0) / 1000.0;
            TileSessionValue.Text = Wh(book.SessionMWh);
            TileSessionSub.Text = $"{Dur(book.SessionSec)} · 平均 {avgW:0.0} W" + (full > 0 ? $" · 占电池 {book.SessionMWh / full * 100:0.0}%" : "");
        }
        else
        {
            TileSessionValue.Text = "—";
            TileSessionSub.Text = "接电源中，或本次启动后还没离电过";
        }
        TileTodayValue.Text = today.BatterySec > 0 ? Wh(today.MWh) : "—";
        TileTodaySub.Text = today.BatterySec > 0
            ? $"离电 {Dur(today.BatterySec)} · 节流覆盖 {today.ThrottledSec / today.BatterySec * 100:0}%"
            : "今天还没有离电记录";

        // 约省（按可信对照实测 Δ% 的中位数、只对节流生效时段的耗电生效）
        double pct = book.EffectiveDeltaPct;
        int relN = book.ReliableAbCount;
        double saved = book.EstimateSavedMWh(DateTime.Now);
        if (ab != null && pct > 0 && saved > 0)
        {
            double min = EnergyBook.SavedMinutes(saved, ab.AvgOnW);
            TileSavedValue.Text = $"{Wh(saved)} ≈ {min:0.#} 分钟";
            TileSavedSub.Text = (relN > 1 ? $"按 {relN} 次可信实测中位数 −{pct:0.#}% 推算" : $"按可信实测 −{pct:0.#}% 推算") + "（仅节流时段）";
        }
        else
        {
            TileSavedValue.Text = "—";
            TileSavedSub.Text = ab == null ? "还没做过对照实测，点下方「测一测」"
                : pct > 0 ? "今天还没有离电记录"
                : "上次对照实测不可靠，可重测";
        }

        var health = _ctl.BatteryInfo;
        if (health != null)
        {
            string design = health.DesignMWh > 0 ? Wh(health.DesignMWh) : "—";
            string fullH = health.FullMWh > 0 ? Wh(health.FullMWh) : "—";
            string wear = health.DesignMWh > 0 && health.FullMWh > 0 ? $"{health.WearPct:0.0}%" : "—";
            string cyc = health.Cycles.HasValue ? $"{health.Cycles} 次" : "未提供";
            EnergyHealthText.Text = $"设计 {design} · 满充 {fullH} · 损耗 {wear} · 循环 {cyc}";
            EnergyChargeHintText.Text = "充电习惯：厂商控制中心若有「充电上限 / 养护模式（如 80%）」建议开启，长期插电更护电池。";
        }
        else
        {
            EnergyHealthText.Text = "读取中或当前设备不支持…";
            EnergyChargeHintText.Text = "";
        }

        AbResultText.Text = ab == null ? "还没有结果，点下面「测一测」跑一次（离电、约 6 分钟）。"
            : $"最近一次 {ab.Time}：节能生效 {ab.AvgOnW:0.0} W ｜ 全部暂停 {ab.AvgOffW:0.0} W → 省 {ab.DeltaW:0.0} W（−{ab.DeltaPct:0.#}%）· ±{ab.SeW:0.0} W · 样本 {ab.SamplesOn}/{ab.SamplesOff} · {ab.Note}";
        var hist = book.AbHistory;
        AbHistoryText.Text = hist.Count == 0 ? "" :
            $"历史 {hist.Count} 次（可信 {relN} 次）：" + string.Join("，", hist.Take(6).Select(a => $"{a.DeltaPct:0.#}%{(a.Reliable ? "" : "（不可信）")}"))
            + (relN == 1 ? " · 只测过 1 次，换不同负载再测几次更稳。" : "");
        AbStatusText.Text = _ctl.AbTestStatus;
        AbButton.IsEnabled = !_ctl.AbTestRunning;

        // 进程能耗影响排行（按 CPU 时间；只反映 CPU 占用，不是瓦数）+ 每行可一键加白
        RefreshProcessTop();
        RefreshStandbyText();

        // 近 7 天
        var h = new StringBuilder();
        foreach (var kv in book.RecentDays(7))
        {
            var d = kv.Value;
            double est = pct > 0 && pct < 100 && d.BatterySec > 0
                ? d.MWh * Math.Clamp(d.ThrottledSec / d.BatterySec, 0, 1) * (pct / (100.0 - pct)) : 0;
            string estTxt = est > 0 ? Wh(est) : "—";
            string cov = d.BatterySec > 0 ? $"{d.ThrottledSec / d.BatterySec * 100:0}%" : "—";
            h.AppendLine($"{kv.Key}  离电 {Dur(d.BatterySec),6}  耗电 {Wh(d.MWh),7}  节流覆盖 {cov,4}  约省 {estTxt}");
        }
        EnergyHistoryText.Text = h.Length > 0 ? h.ToString().TrimEnd() : "（暂无记录）";
    }

    private void RefreshProcessTop()
    {
        var top = _ctl.ProcessEnergy.Top(6);
        ProcessTopPanel.Children.Clear();
        Style? secondary = Application.Current.Resources.TryGetValue("SecondaryText", out var st) ? st as Style : null;
        if (top.Count == 0)
        {
            ProcessTopPanel.Children.Add(new TextBlock { Text = "（启动 10 秒后开始统计）", Style = secondary });
            return;
        }
        var throttledSet = new HashSet<string>(_ctl.Engine.ThrottledSnapshot().Select(x => $"{x.Pid}:{x.Name}"));
        double maxPct = Math.Max(0.1, top.Max(r => r.AvgCpuPct));
        foreach (var row in top)
        {
            // 名称 | 小条 + 指标 | 加入白名单
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock
            {
                Text = row.Name,
                FontFamily = new FontFamily("Consolas"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var mid = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            mid.Children.Add(new ProgressBar { Width = 90, Minimum = 0, Maximum = 100, Value = row.AvgCpuPct / maxPct * 100, VerticalAlignment = VerticalAlignment.Center });
            string mark = throttledSet.Contains($"{row.Pid}:{row.Name}") ? " · 已节流" : "";
            mid.Children.Add(new TextBlock
            {
                Text = $"CPU {row.CpuMs / 1000.0:0.0} s · 全机平均 {row.AvgCpuPct:0.0}%{mark}",
                Style = secondary,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
            });
            Grid.SetColumn(mid, 1);
            g.Children.Add(mid);
            string exe = row.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? row.Name : row.Name + ".exe";
            var btn = new HyperlinkButton { Content = "加入白名单", Padding = new Thickness(6, 2, 6, 2), FontSize = 12, Tag = exe };
            btn.Click += OnTopWhitelistClick;
            Grid.SetColumn(btn, 2);
            g.Children.Add(btn);
            ProcessTopPanel.Children.Add(g);
        }
    }

    private void OnTopWhitelistClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string exe) AppendNames(true, new[] { exe });
    }

    private void RefreshStandbyText()
    {
        if (!_standbyAsked)
        {
            _standbyAsked = true;
            EnergyStandbyText.Text = "正在读取睡眠状态与唤醒信息…";
            _ = Task.Run(() =>
            {
                var info = StandbyDiag.Read();
                DispatcherQueue.TryEnqueue(() => { _standby = info; RefreshStandbyText(); });
            });
            return;
        }
        var s = _standby;
        if (s == null) return;
        if (!s.Ok) { EnergyStandbyText.Text = "读取失败（powercfg 不可用）。"; return; }
        var sb = new StringBuilder();
        sb.Append("睡眠状态：");
        sb.Append(s.ModernStandby ? "新式待机（S0 低功耗空闲，合盖仍可能联网和后台活动）" : s.S3Supported ? "S3 睡眠" : "未知");
        sb.Append($" · 休眠{(s.HibernateSupported || SysPower.HibernateEnabled() ? "可用" : "未启用")}");
        sb.Append(" · 上次唤醒：");
        sb.Append(s.LastWakeCount < 0 ? "未知" : s.LastWakeCount == 0 ? "无记录" : $"{s.LastWakeCount} 次" + (s.LastWakeSource.Length > 0 ? $"（{s.LastWakeSource}）" : ""));
        sb.Append('\n');
        sb.Append("可唤醒设备：" + (s.WakeArmed.Count == 0 ? "无" : string.Join("、", s.WakeArmed.Take(4))) + (s.WakeArmed.Count > 4 ? $" 等 {s.WakeArmed.Count} 个" : ""));
        if (s.ModernStandby)
            sb.Append("。新式待机下合盖耗电的大头是网络与后台唤醒；建议启用休眠并设离电自动休眠，或点「待机报告」看是谁在唤醒。");
        EnergyStandbyText.Text = sb.ToString();
    }

    private async void OnSleepStudyClick(object sender, RoutedEventArgs e)
    {
        string path = Path.Combine(Path.GetTempPath(), $"energystar-standby-{DateTime.Now:yyyyMMdd-HHmmss}.html");
        StandbyReportButton.IsEnabled = false;
        AbStatusText.Text = "正在请求管理员权限生成待机报告…";
        try
        {
            bool ok = await Task.Run(() => SysPower.RunElevated($"powercfg /sleepstudy /output \"{path}\""));
            if (ok && File.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                AbStatusText.Text = "待机报告已生成并在浏览器中打开：" + path;
                Log.Info("sleepstudy report: " + path);
            }
            else AbStatusText.Text = "未生成待机报告（取消了管理员授权，或此设备/系统不支持 sleepstudy）。";
        }
        finally { StandbyReportButton.IsEnabled = true; }
    }

    private void OnBatterySettingsClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:batterysaver") { UseShellExecute = true }); } catch { }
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
        double pct = book.EffectiveDeltaPct;
        if (ab != null && pct > 0 && saved > 0)
            sb.AppendLine($"- 今日约省：{saved:0} mWh ≈ {EnergyBook.SavedMinutes(saved, ab.AvgOnW):0.#} 分钟续航（按 {book.ReliableAbCount} 次可信对照实测中位数 −{pct:0.#}% 推算，只算节流生效时段）");
        else sb.AppendLine("- 今日约省：—（无可靠对照实测）");
        sb.AppendLine();
        sb.AppendLine("## A/B 对照实测");
        sb.AppendLine(ab == null ? "还没有结果"
            : $"- 最近一次 {ab.Time}：节能生效 {ab.AvgOnW:0.0} W vs 全部暂停 {ab.AvgOffW:0.0} W → Δ{ab.DeltaW:0.0} W（{ab.DeltaPct:0.#}%）· 标准误 ±{ab.SeW:0.0} W · 样本 {ab.SamplesOn}/{ab.SamplesOff} · {ab.Note}");
        if (book.AbHistory.Count > 0)
            sb.AppendLine("- 历史：" + string.Join("，", book.AbHistory.Select(a => $"{a.Time} {a.DeltaPct:0.#}%{(a.Reliable ? "" : "（不可信）")}")));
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
        sb.AppendLine("> 口径：耗电 = 电池剩余容量之差（每 5 秒采样，覆盖待机/唤醒；读不到时退回放电功率×时间）；约省 = 节流时段耗电 × Δ/(100−Δ)；进程排行仅反映 CPU 时间相对整机容量，不是瓦数。");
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

    private void OnSkipVersionClick(object sender, RoutedEventArgs e)
    {
        if (_updateInfo == null) return;
        if (SkipVersionBox.IsChecked == true)
        {
            _ctl.Settings.SkippedVersion = _updateInfo.Latest;
            ShowInfo($"已跳过 v{_updateInfo.Latest}：自动检查不再提示（手动点「检查更新」仍可查看）");
        }
        else
        {
            if (string.Equals(_ctl.Settings.SkippedVersion, _updateInfo.Latest, StringComparison.OrdinalIgnoreCase))
                _ctl.Settings.SkippedVersion = "";
            ShowInfo("已取消跳过该版本");
        }
        _ctl.Settings.Save();
    }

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

    private bool MatchesProcFilter(ProcRow r)
        => _procFilter.Length == 0 || r.Name.Contains(_procFilter, StringComparison.OrdinalIgnoreCase);

    private void OnProcSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!_built) return;
        _procFilter = (ProcSearch.Text ?? "").Trim().ToLowerInvariant();
        _rowsSig = null; // 强制重建筛选后的列表
        RefreshState();
    }

    private void OnInternalOnlyClick(object sender, RoutedEventArgs e)
    {
        if (!_built) return;
        bool on = InternalOnlyCheck.IsChecked == true;
        _ctl.SetInternalOnly(on);
        ShowInfo(on ? "离电降刷新率只作用于内屏，外接显示器保持原刷新率" : "离电时所有显示器一起降刷新率");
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
        if (rc == -2) { ShowInfo("已取消（未获得管理员授权）", InfoBarSeverity.Informational); return; }
        if (rc != 0) { ShowInfo("设置休眠失败，详见日志", InfoBarSeverity.Error); return; }
        // powercfg /hibernate on 失败时后面那条 /change 仍会返回 0：以 hiberfil.sys 是否真的建出来为准
        if (SysPower.HibernateEnabled()) ShowInfo("已启用系统休眠，并设为离电 15 分钟后自动休眠");
        else ShowInfo("未能启用休眠：休眠文件没建出来（多半是 C 盘空间不足，需要约内存 40% 的空闲）。清点 C 盘后再点一次。", InfoBarSeverity.Error);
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
        var newWhite = Settings.ParseRules(WhitelistBox.Text);
        var newBlack = Settings.ParseRules(BlacklistBox.Text);
        if (!newBlack.SequenceEqual(_ctl.Settings.Blacklist) && newBlack.Count > 0)
        {
            if (!await ConfirmBlacklistAsync(newBlack)) return;
        }
        _ctl.SaveRules(WhitelistBox.Text, BlacklistBox.Text);
        var conflicts = Settings.FindConflicts(newWhite, newBlack);
        if (conflicts.Count > 0)
            ShowInfo($"规则已保存并应用；注意冲突（黑名单优先，白名单里这 {conflicts.Count} 条不会生效）：{string.Join("、", conflicts.Take(8))}" + (conflicts.Count > 8 ? " …" : ""), InfoBarSeverity.Warning);
        else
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
        var cf = Settings.FindConflicts(Settings.ParseRules(WhitelistBox.Text), Settings.ParseRules(BlacklistBox.Text));
        if (cf.Count > 0)
            ShowInfo($"已添加到{target}并立即生效：{string.Join("、", added)}；注意冲突（黑名单优先，白名单里这 {cf.Count} 条不会生效）：{string.Join("、", cf.Take(8))}", InfoBarSeverity.Warning);
        else
            ShowInfo($"已添加到{target}并立即生效：{string.Join("、", added)}");
    }

    // --- 配置导入 / 导出 ---

    private async void OnExportConfigClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"EnergyStarNext-config-{DateTime.Now:yyyyMMdd}",
            };
            picker.FileTypeChoices.Add("JSON 配置", new List<string> { ".json" });
            InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            // 导出前把文本框里的最新白/黑名单也算进去（尚未点保存的编辑也能带走）
            var cur = Settings.ParseJson(_ctl.Settings.ToJson()) ?? _ctl.Settings;
            cur.ExtraWhitelist = Settings.ParseRules(WhitelistBox.Text);
            cur.Blacklist = Settings.ParseRules(BlacklistBox.Text);
            File.WriteAllText(file.Path, cur.ToJson(), new UTF8Encoding(false));
            Log.Info("config exported: " + file.Path);
            ShowInfo("配置已导出：" + Path.GetFileName(file.Path));
        }
        catch (Exception ex)
        {
            Log.Info("export config failed: " + ex.Message);
            ShowInfo("导出配置失败：" + ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void OnImportConfigClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file == null) return;
            var parsed = Settings.ParseJson(File.ReadAllText(file.Path));
            if (parsed == null) { ShowInfo("导入失败：不是有效的 EnergyStar Next 配置文件（JSON 解析失败）", InfoBarSeverity.Error); return; }
            _ctl.ImportSettings(parsed);
            LoadRulesIntoBoxes();
            RefreshState();
            var cf = Settings.FindConflicts(_ctl.Settings.ExtraWhitelist, _ctl.Settings.Blacklist);
            Log.Info("config imported: " + file.Path);
            if (cf.Count > 0)
                ShowInfo($"已导入配置（白名单 +{_ctl.Settings.ExtraWhitelist.Count}，黑名单 {_ctl.Settings.Blacklist.Count}）；注意有 {cf.Count} 条规则同时在白/黑名单里（黑名单优先）", InfoBarSeverity.Warning);
            else
                ShowInfo($"已导入配置（白名单 +{_ctl.Settings.ExtraWhitelist.Count}，黑名单 {_ctl.Settings.Blacklist.Count}）");
        }
        catch (Exception ex)
        {
            Log.Info("import config failed: " + ex.Message);
            ShowInfo("导入配置失败：" + ex.Message, InfoBarSeverity.Error);
        }
    }

    // --- 关于与帮助 ---

    private void OnAboutClick(object sender, RoutedEventArgs e) => _ = ShowAboutAsync();

    internal void ShowAboutFromTray()
    {
        ShowFromTray();
        _ = ShowAboutAsync();
    }

    internal async Task ShowAboutAsync()
    {
        try
        {
            AboutDialog.XamlRoot = Root.XamlRoot;
            await AboutDialog.ShowAsync();
        }
        catch (Exception ex) { Log.Info("about dialog failed: " + ex.Message); }
    }

    private void OnOpenRepoClick(object sender, RoutedEventArgs e) => OpenUrl("https://github.com/choksta/EnergyStarNext");
    private void OnOpenReleasesClick(object sender, RoutedEventArgs e) => OpenUrl(Updater.ReleasesPage);

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private async void OnShowOnboardingAgainClick(object sender, RoutedEventArgs e)
    {
        AboutDialog.Hide();
        await Task.Delay(200); // 等 About 关闭动画收尾，WinUI 同时只能开一个 ContentDialog
        await ShowOnboardingAsync(force: true);
        await ShowAboutAsync();
    }

    private void OnOpenConfigFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EnergyStarNext");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Info("open config folder failed: " + ex.Message); }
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
            // 静默检查时尊重「跳过此版本」；手动检查始终弹出（用户主动点的）
            if (Updater.ShouldOffer(r.HasUpdate, r.Latest, silent ? _ctl.Settings.SkippedVersion : ""))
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
        SkipVersionBox.IsChecked = string.Equals(_ctl.Settings.SkippedVersion, r.Latest, StringComparison.OrdinalIgnoreCase);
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
