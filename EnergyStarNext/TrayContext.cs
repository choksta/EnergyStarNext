using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Win32;

namespace EnergyStarNext;

internal sealed class TrayContext : ApplicationContext
{
    private readonly Settings _s;
    private readonly Engine _engine;
    private readonly DisplayPower _display = new();
    private readonly NotifyIcon _icon;
    private readonly Icon _icoActive = MakeIcon(true);
    private readonly Icon _icoIdle = MakeIcon(false);
    private readonly Control _invoker = new();
    private readonly System.Threading.Timer _scan;
    private readonly ContextMenuStrip _menu = new();

    private readonly ToolStripMenuItem _head = new() { Enabled = false };
    private readonly ToolStripMenuItem _info = new() { Enabled = false };
    private readonly ToolStripMenuItem _pause;
    private readonly ToolStripMenuItem _ac;
    private readonly ToolStripMenuItem _rr;

    private MainForm? _form;
    private bool _exiting;

    internal Settings Settings => _s;
    internal Engine Engine => _engine;
    internal bool Exiting => _exiting;

    public TrayContext(Settings s)
    {
        _s = s;
        _invoker.CreateControl();
        _ = _invoker.Handle;

        bool onBattery = SysPower.IsOnBattery();
        _engine = new Engine(_s, useHook: true, startTimer: true);
        _engine.Changed = PostUi;

        _pause = new ToolStripMenuItem("暂停节流（本次运行）", null, (_, _) => TogglePause());
        _ac = new ToolStripMenuItem("插电时也节流", null, (_, _) => SetThrottleOnAc(!_s.ThrottleOnAc));
        _rr = new ToolStripMenuItem("离电时自动降到 60Hz", null, (_, _) => SetSwitchRefresh(!_s.SwitchRefreshRateOnBattery));

        _menu.Items.AddRange(new ToolStripItem[]
        {
            _head,
            _info,
            new ToolStripSeparator(),
            new ToolStripMenuItem("打开主界面", null, (_, _) => ShowMain()),
            _pause,
            _ac,
            _rr,
            new ToolStripSeparator(),
            new ToolStripMenuItem("电源优化：启用休眠 + 离电 15 分钟自动休眠…", null, (_, _) => TunePower()),
            new ToolStripMenuItem("打开日志", null, (_, _) => OpenLog()),
            new ToolStripSeparator(),
            new ToolStripMenuItem("退出", null, (_, _) => RequestExit()),
        });
        _menu.Opening += (_, _) => UpdateUi();

        _icon = new NotifyIcon { Icon = _icoIdle, ContextMenuStrip = _menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowMain(); };

        _engine.Init(onBattery);
        ApplyDisplayPolicy(onBattery);
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _scan = new System.Threading.Timer(_ => _engine.RequestPass(0), null, 30_000, 30_000);
        UpdateUi();
    }

    // --- 供主界面/菜单调用 ---

    internal void TogglePause()
    {
        _engine.SetPaused(!_engine.Paused);
        UpdateUi();
    }

    internal void SetThrottleOnAc(bool on)
    {
        _s.ThrottleOnAc = on;
        _s.Save();
        _engine.RequestPass(0);
        UpdateUi();
    }

    internal void SetSwitchRefresh(bool on)
    {
        _s.SwitchRefreshRateOnBattery = on;
        _s.Save();
        ApplyDisplayPolicy(SysPower.IsOnBattery());
        UpdateUi();
    }

    internal void SaveRules(string whitelistText, string blacklistText)
    {
        _s.ExtraWhitelist = Settings.ParseRules(whitelistText);
        _s.Blacklist = Settings.ParseRules(blacklistText);
        _s.Save();
        _engine.ApplySettings();
        UpdateUi();
    }

    internal void TunePower()
    {
        int rc = SysPower.RunPowerTune();
        if (rc == 0) Log.Info("powertune: hibernate on, hibernate-timeout-dc=15min");
        else if (rc == -2) Log.Info("powertune: cancelled by user");
        else Log.Info("powertune failed rc=" + rc);
        UpdateUi();
    }

    internal void RequestExit()
    {
        _exiting = true;
        try { _form?.Close(); } catch { }
        ExitThread();
    }

    internal void ShowMain()
    {
        if (_form == null || _form.IsDisposed) _form = new MainForm(this);
        if (!_form.Visible) _form.Show();
        if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
        _form.TopMost = true;   // 托盘点击时把窗口强拉到最前
        _form.TopMost = false;
        _form.Activate();
        _form.BringToFront();
        _form.RefreshState();
    }

    // --- 内部 ---

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        try
        {
            if (e.Mode == PowerModes.Resume)
            {
                _engine.OnForeground(Native.GetForegroundWindow());
                _engine.RequestPass(1000);
            }
            bool onBattery = SysPower.IsOnBattery();
            _engine.SetOnBattery(onBattery);
            ApplyDisplayPolicy(onBattery);
            PostUi();
        }
        catch (Exception ex) { Log.Info("power event error: " + ex.Message); }
    }

    private void ApplyDisplayPolicy(bool onBattery)
    {
        if (_s.DryRun) return;
        if (!_s.SwitchRefreshRateOnBattery) { _display.Restore(); return; }
        if (onBattery) _display.LowerTo(_s.BatteryRefreshRate);
        else _display.Restore();
    }

    private void PostUi()
    {
        try { if (!_exiting) _invoker.BeginInvoke((Action)UpdateUi); } catch { }
    }

    private void UpdateUi()
    {
        if (_exiting) return;
        _head.Text = "EnergyStar Next · " + _engine.StatusLine;
        _info.Text = $"{(SysPower.IsOnBattery() ? "离电" : "插电")} · {SysPower.OverlayName()} · 休眠{(SysPower.HibernateEnabled() ? "已启用" : "未启用")}";
        _pause.Checked = _engine.Paused;
        _ac.Checked = _s.ThrottleOnAc;
        _rr.Checked = _s.SwitchRefreshRateOnBattery;

        string tip = "EnergyStar Next · " + _engine.StatusLine;
        _icon.Text = tip.Length > 63 ? tip[..63] : tip;
        _icon.Icon = _engine.ActiveNow && !_engine.Paused ? _icoActive : _icoIdle;

        try { _form?.RefreshState(); } catch { }
    }

    internal static void OpenLog()
    {
        try { Process.Start(new ProcessStartInfo(Log.FilePath) { UseShellExecute = true, Verb = "open" }); } catch { }
    }

    private static Icon MakeIcon(bool active)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var brush = new SolidBrush(active ? Color.FromArgb(46, 160, 82) : Color.FromArgb(128, 128, 128));
            g.FillEllipse(brush, 4, 4, 24, 24);
            using var pen = new Pen(Color.White, 2.5f);
            g.DrawLine(pen, 16, 8, 16, 24);
            g.DrawLine(pen, 16, 14, 22, 10);
            g.DrawLine(pen, 16, 19, 10, 15);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            try { _scan?.Dispose(); } catch { }
            try { _engine.Dispose(); } catch { }
            try { _display.Restore(); } catch { }
            try { _form?.Dispose(); } catch { }
            try { _icon.Visible = false; _icon.Dispose(); } catch { }
            _menu.Dispose();
            _invoker.Dispose();
            _icoActive.Dispose();
            _icoIdle.Dispose();
        }
        base.Dispose(disposing);
    }
}
