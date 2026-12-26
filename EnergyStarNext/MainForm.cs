using System.Drawing;
using System.Windows.Forms;

namespace EnergyStarNext;

/// <summary>前台主界面：状态 + 开关 + 被节流进程 + 白/黑名单编辑。关窗只是隐藏，程序仍在托盘运行。</summary>
internal sealed class MainForm : Form
{
    private static readonly Color Accent = Color.FromArgb(46, 160, 82);
    private static readonly Color AccentHover = Color.FromArgb(38, 142, 72);
    private static readonly Color PageBg = Color.FromArgb(243, 243, 245);
    private static readonly Color CardBg = Color.White;
    private static readonly Color TextDark = Color.FromArgb(28, 28, 30);
    private static readonly Color Muted = Color.FromArgb(106, 106, 114);
    private static readonly Color BorderCol = Color.FromArgb(214, 214, 220);

    private readonly TrayContext _ctx;
    private readonly Label _status = new() { AutoSize = true, Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold), ForeColor = TextDark };
    private readonly Label _sub = new() { AutoSize = true, ForeColor = Muted, Margin = new Padding(2, 4, 0, 0) };
    private readonly Button _pauseBtn;
    private readonly ToggleSwitch _onBatterySw = new();
    private readonly ToggleSwitch _onAcSw = new();
    private readonly ToggleSwitch _refreshSw = new();
    private readonly Label _countLabel = new() { AutoSize = true, Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold), ForeColor = TextDark, Margin = new Padding(0, 0, 0, 8) };
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = Color.FromArgb(250, 250, 252), Font = new Font("Microsoft YaHei UI", 9.5f), IntegralHeight = false };
    private readonly TextBox _whiteBox = new() { Multiline = true, ScrollBars = ScrollBars.Vertical, WordWrap = false, Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 9.5f), BackColor = Color.White, Margin = new Padding(0, 6, 8, 0) };
    private readonly TextBox _blackBox = new() { Multiline = true, ScrollBars = ScrollBars.Vertical, WordWrap = false, Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 9.5f), BackColor = Color.White, Margin = new Padding(8, 6, 0, 0) };
    private readonly Label _rulesStatus = new() { AutoSize = true, ForeColor = Muted, Margin = new Padding(0, 8, 12, 0) };
    private readonly Button _saveBtn;
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };
    private readonly ToolTip _tips = new();
    private bool _updating;
    private string? _listSig;

    public MainForm(TrayContext ctx)
    {
        _ctx = ctx;
        Text = "EnergyStar Next";
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        ClientSize = new Size(920, 720);
        MinimumSize = new Size(860, 640);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = PageBg;
        Font = new Font("Microsoft YaHei UI", 9f);
        DoubleBuffered = true;

        _pauseBtn = PrimaryButton("暂停节流");
        _pauseBtn.MinimumSize = new Size(120, 36);
        _pauseBtn.Anchor = AnchorStyles.Right;
        _pauseBtn.Margin = new Padding(16, 10, 0, 0);
        _pauseBtn.Click += (_, _) => _ctx.TogglePause();

        _saveBtn = PrimaryButton("保存并应用规则");
        _saveBtn.MinimumSize = new Size(120, 30);
        _saveBtn.Click += (_, _) => SaveRules();

        var tuneBtn = SecondaryButton("启用休眠");
        tuneBtn.Click += (_, _) => _ctx.TunePower();
        _tips.SetToolTip(tuneBtn, "启用系统休眠，并设为离电 15 分钟后自动休眠（会弹 UAC）");
        var logBtn = SecondaryButton("打开日志");
        logBtn.Click += (_, _) => TrayContext.OpenLog();
        var exitBtn = SecondaryButton("退出程序");
        exitBtn.Click += (_, _) => _ctx.RequestExit();

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(14), BackColor = PageBg };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 1) 头部状态卡
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 2, BackColor = CardBg, Padding = new Padding(20, 14, 18, 14), Margin = new Padding(0, 0, 0, 10) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.Controls.Add(_status, 0, 0);
        header.Controls.Add(_sub, 0, 1);
        header.Controls.Add(_pauseBtn, 1, 0);
        header.SetRowSpan(_pauseBtn, 2);

        // 2) 中间：左开关卡 + 右进程列表卡
        var mid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = PageBg, Margin = new Padding(0, 0, 0, 10) };
        mid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 372f));
        mid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        mid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, BackColor = CardBg, Padding = new Padding(18, 14, 16, 12), Margin = new Padding(0, 0, 10, 0) };
        left.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int i = 0; i < 4; i++) left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        left.Controls.Add(TitleLabel("节能开关"), 0, 0);
        left.Controls.Add(ToggleRow("离电时节流后台", "省电主力，只在用电池时生效", _onBatterySw), 0, 1);
        left.Controls.Add(ToggleRow("插电时也节流", "风扇更安静、前台更跟手", _onAcSw), 0, 2);
        left.Controls.Add(ToggleRow("离电自动降到 60Hz", "主屏 120→60，插电自动还原", _refreshSw), 0, 3);
        var leftBtns = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0) };
        leftBtns.Controls.Add(tuneBtn);
        leftBtns.Controls.Add(logBtn);
        leftBtns.Controls.Add(exitBtn);
        left.Controls.Add(leftBtns, 0, 4);

        var right = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = false, ColumnCount = 1, RowCount = 2, BackColor = CardBg, Padding = new Padding(18, 14, 14, 12), Margin = new Padding(0) };
        right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        right.Controls.Add(_countLabel, 0, 0);
        right.Controls.Add(_list, 0, 1);

        mid.Controls.Add(left, 0, 0);
        mid.Controls.Add(right, 1, 0);

        // 3) 规则卡：白名单 / 黑名单
        var rules = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 3, BackColor = CardBg, Padding = new Padding(18, 14, 18, 12), Margin = new Padding(0) };
        rules.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        rules.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        rules.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rules.RowStyles.Add(new RowStyle(SizeType.Absolute, 128f));
        rules.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rules.Controls.Add(RuleHeader("白名单（永不节流）", "每行一个，支持 * ? 与 // 注释"), 0, 0);
        rules.Controls.Add(RuleHeader("黑名单（强制节流）", "每行一个；优先级高于白名单和前台豁免"), 1, 0);
        rules.Controls.Add(_whiteBox, 0, 1);
        rules.Controls.Add(_blackBox, 1, 1);
        var ruleBar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Margin = new Padding(0, 6, 0, 0) };
        ruleBar.Controls.Add(_saveBtn);
        ruleBar.Controls.Add(_rulesStatus);
        rules.Controls.Add(ruleBar, 0, 2);
        rules.SetColumnSpan(ruleBar, 2);

        root.Controls.Add(header, 0, 0);
        root.Controls.Add(mid, 0, 1);
        root.Controls.Add(rules, 0, 2);
        Controls.Add(root);

        // 事件
        _onBatterySw.CheckedChanged += (_, _) =>
        {
            if (_updating) return;
            _ctx.Settings.ThrottleOnBattery = _onBatterySw.Checked;
            _ctx.Settings.Save();
            _ctx.Engine.RequestPass(0);
        };
        _onAcSw.CheckedChanged += (_, _) => { if (!_updating) _ctx.SetThrottleOnAc(_onAcSw.Checked); };
        _refreshSw.CheckedChanged += (_, _) => { if (!_updating) _ctx.SetSwitchRefresh(_refreshSw.Checked); };

        // 载入当前规则
        _whiteBox.Text = string.Join(Environment.NewLine, _ctx.Settings.ExtraWhitelist);
        _blackBox.Text = string.Join(Environment.NewLine, _ctx.Settings.Blacklist);

        _tick.Tick += (_, _) => { if (Visible) RefreshState(); };
        Shown += (_, _) => { RefreshState(); _tick.Start(); };
        FormClosing += (_, args) =>
        {
            if (args.CloseReason == CloseReason.UserClosing && !_ctx.Exiting)
            {
                args.Cancel = true;
                Hide();
            }
        };
    }

    private void SaveRules()
    {
        _ctx.SaveRules(_whiteBox.Text, _blackBox.Text);
        _rulesStatus.Text = "已保存并应用 " + DateTime.Now.ToString("HH:mm:ss");
    }

    internal void RefreshState()
    {
        if (IsDisposed || !IsHandleCreated) return;
        _updating = true;
        try
        {
            _status.Text = _ctx.Engine.StatusLine;
            string fg = _ctx.Engine.ForegroundName;
            _sub.Text = $"{(SysPower.IsOnBattery() ? "离电" : "插电")} · 直流模式：{SysPower.OverlayName()} · 休眠{(SysPower.HibernateEnabled() ? "已启用" : "未启用")} · 前台：{(fg.Length > 0 ? fg : "—")}";
            _onBatterySw.Checked = _ctx.Settings.ThrottleOnBattery;
            _onAcSw.Checked = _ctx.Settings.ThrottleOnAc;
            _refreshSw.Checked = _ctx.Settings.SwitchRefreshRateOnBattery;
            _pauseBtn.Text = _ctx.Engine.Paused ? "恢复节流" : "暂停节流";
            _pauseBtn.BackColor = _ctx.Engine.Paused ? Color.FromArgb(90, 90, 98) : Accent;

            var items = _ctx.Engine.ThrottledSnapshot();
            string sig = string.Join(",", items.Select(x => x.Pid));
            if (sig != _listSig)
            {
                _listSig = sig;
                _list.BeginUpdate();
                _list.Items.Clear();
                if (items.Count == 0) _list.Items.Add("（暂无）");
                else foreach (var (pid, name) in items.OrderBy(x => x.Name, StringComparer.Ordinal)) _list.Items.Add($"{name}  ({pid})");
                _list.EndUpdate();
            }
            _countLabel.Text = $"被节流的后台进程（{items.Count}）";
        }
        finally { _updating = false; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tick.Dispose(); _tips.Dispose(); }
        base.Dispose(disposing);
    }

    // --- 小控件工厂 ---

    private static Label TitleLabel(string text) => new()
    {
        Text = text, AutoSize = true, Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold), ForeColor = TextDark, Margin = new Padding(0, 0, 0, 4),
    };

    private static TableLayoutPanel ToggleRow(string title, string desc, ToggleSwitch sw)
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 7, 0, 7) };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var texts = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0) };
        texts.Controls.Add(new Label { Text = title, AutoSize = true, Font = new Font("Microsoft YaHei UI", 10f), ForeColor = TextDark, Margin = new Padding(0) }, 0, 0);
        texts.Controls.Add(new Label { Text = desc, AutoSize = true, ForeColor = Muted, Margin = new Padding(0, 2, 0, 0) }, 0, 1);
        sw.Anchor = AnchorStyles.Right | AnchorStyles.Top;
        sw.Margin = new Padding(8, 5, 0, 0);
        row.Controls.Add(texts, 0, 0);
        row.Controls.Add(sw, 1, 0);
        return row;
    }

    private static TableLayoutPanel RuleHeader(string title, string desc)
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = new Padding(0) };
        t.Controls.Add(new Label { Text = title, AutoSize = true, Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold), ForeColor = TextDark, Margin = new Padding(0) }, 0, 0);
        t.Controls.Add(new Label { Text = desc, AutoSize = true, ForeColor = Muted, Margin = new Padding(0, 2, 0, 0) }, 0, 1);
        return t;
    }

    private static Button PrimaryButton(string text)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold), Cursor = Cursors.Hand, Padding = new Padding(10, 4, 10, 4),
            UseVisualStyleBackColor = false,
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = AccentHover;
        return b;
    }

    private static Button SecondaryButton(string text)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = TextDark,
            Font = new Font("Microsoft YaHei UI", 9f), Cursor = Cursors.Hand, Padding = new Padding(8, 3, 8, 3),
            Margin = new Padding(0, 0, 8, 6), UseVisualStyleBackColor = false,
        };
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.BorderColor = BorderCol;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(242, 242, 245);
        return b;
    }
}
