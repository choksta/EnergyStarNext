using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace EnergyStarNext;

/// <summary>自绘开关（WinForms 没有原生的现代 ToggleSwitch）。</summary>
internal sealed class ToggleSwitch : Control
{
    private bool _checked;
    public event EventHandler? CheckedChanged;

    public ToggleSwitch()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        Size = new Size(46, 26);
        Cursor = Cursors.Hand;
        BackColor = Color.Transparent;
        TabStop = true;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            Invalidate();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        Checked = !Checked;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Space) { Checked = !Checked; e.Handled = true; }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var track = new Rectangle(0, 1, Width - 1, Height - 3);
        using var path = Rounded(track, track.Height / 2);
        using (var bg = new SolidBrush(_checked ? Color.FromArgb(46, 160, 82) : Color.FromArgb(196, 196, 200)))
            g.FillPath(bg, path);

        int d = track.Height - 4;
        int x = _checked ? track.Right - d - 2 : track.Left + 2;
        using var knob = new SolidBrush(Color.White);
        g.FillEllipse(knob, x, track.Top + 2, d, d);
        if (Focused)
        {
            using var pen = new Pen(Color.FromArgb(120, 46, 160, 82), 1f);
            g.DrawPath(pen, path);
        }
    }

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        int d = Math.Max(1, radius * 2);
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
