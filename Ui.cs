using System.Drawing.Drawing2D;

namespace Any2Hevc;

/// <summary>Colours and fonts of the dashboard, and the few small controls it is built from.</summary>
static class Ui
{
    public static readonly Color Accent = Color.FromArgb(14, 165, 233);     // sky blue, from the icon
    public static readonly Color Accent2 = Color.FromArgb(79, 70, 229);     // indigo, from the icon
    public static readonly Color Good = Color.FromArgb(74, 222, 128);
    public static readonly Color Warn = Color.FromArgb(251, 191, 36);
    public static readonly Color Bad = Color.FromArgb(248, 113, 113);
    public static readonly Color Card = Color.FromArgb(40, 40, 42);

    public static readonly Font Body = new("Segoe UI", 9.5f);
    public static readonly Font Small = new("Segoe UI", 8.5f);
    public static readonly Font Strong = new("Segoe UI Semibold", 10.5f);
    public static readonly Font Title = new("Segoe UI Semibold", 13f);
    public static readonly Font Big = new("Segoe UI Semibold", 20f);
    public static readonly Font Headline = new("Segoe UI Semibold", 14f);

    public static Label Text(string text, Font? font = null, Color? color = null, bool auto = true) => new()
    {
        Text = text, AutoSize = auto, Font = font ?? Body, ForeColor = color ?? DarkTheme.Text, BackColor = Color.Transparent,
        Margin = new Padding(0, 2, 0, 2), Tag = color == DarkTheme.SubtleText ? DarkTheme.Subtle : null, UseMnemonic = false,
    };

    public static Button Button(string text, EventHandler onClick, bool accent = false)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, Padding = new Padding(10, 3, 10, 3), Margin = new Padding(4, 2, 4, 2),
            Cursor = Cursors.Hand,
        };
        b.Click += onClick;
        if (accent)
        {
            b.Tag = DarkTheme.KeepColors;
            b.BackColor = Accent;
            b.ForeColor = Color.White;
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(56, 189, 248);
            b.Font = Strong;
        }
        return b;
    }

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        float d = radius * 2;
        var p = new GraphicsPath();
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static string Duration(TimeSpan t) => t.TotalDays >= 1
        ? $"{(int)t.TotalDays} d {t.Hours} h"
        : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{Math.Max(1, t.Minutes)} min";
}

/// <summary>A rounded dark panel that holds a section of the dashboard.</summary>
class CardPanel : Panel
{
    public CardPanel()
    {
        DoubleBuffered = true;
        Padding = new Padding(14, 12, 14, 12);
        Margin = new Padding(6);
        Tag = DarkTheme.KeepColors;
        BackColor = DarkTheme.Background;
        SetStyle(ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? DarkTheme.Background);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Ui.Rounded(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 10);
        using var fill = new SolidBrush(Ui.Card);
        e.Graphics.FillPath(fill, path);
    }

    protected override void OnControlAdded(ControlEventArgs e)
    {
        base.OnControlAdded(e);
        SetTransparentChildren(e.Control!);
    }

    static void SetTransparentChildren(Control c)
    {
        if (c is Label or FlowLayoutPanel or TableLayoutPanel or Panel and not CardPanel) c.BackColor = Ui.Card;
        foreach (Control child in c.Controls) SetTransparentChildren(child);
        c.ControlAdded += (_, e) => SetTransparentChildren(e.Control!);
    }
}

/// <summary>One big number with a caption, e.g. "1.24 TB / saved so far".</summary>
sealed class StatTile : CardPanel
{
    readonly Label _value = Ui.Text("—", Ui.Big);
    readonly Label _caption = Ui.Text("", Ui.Small, DarkTheme.SubtleText);
    readonly Label _detail = Ui.Text("", Ui.Small, DarkTheme.SubtleText);

    public StatTile(string caption, Color accent)
    {
        _caption.Text = caption.ToUpperInvariant();
        _value.ForeColor = accent;
        Dock = DockStyle.Fill;
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Ui.Card };
        t.Controls.Add(_caption, 0, 0);
        t.Controls.Add(_value, 0, 1);
        t.Controls.Add(_detail, 0, 2);
        Controls.Add(t);
    }

    public void Set(string value, string detail = "")
    {
        if (_value.Text != value) _value.Text = value;
        if (_detail.Text != detail) _detail.Text = detail;
    }
}

/// <summary>A thin rounded progress bar; a moving stripe while the amount can't be known.</summary>
sealed class ThinProgress : Control
{
    double _value = -2;
    int _phase;
    readonly System.Windows.Forms.Timer _anim = new() { Interval = 40 };

    public ThinProgress()
    {
        DoubleBuffered = true;
        Height = 8;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
        _anim.Tick += (_, _) => { _phase = (_phase + 6) % 1000; Invalidate(); };
        Disposed += (_, _) => _anim.Dispose();
    }

    /// <summary>0..1, negative = busy without a known amount, below -1 = hidden.</summary>
    public double Value
    {
        get => _value;
        set
        {
            if (Math.Abs(value - _value) < 0.0005) return;
            _value = value;
            _anim.Enabled = value is < 0 and >= -1;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Ui.Card);
        if (_value < -1) return;
        var r = new RectangleF(0, 0, Width - 1, Height - 1);
        using (var track = Ui.Rounded(r, Height / 2f))
        using (var b = new SolidBrush(Color.FromArgb(60, 60, 64)))
            g.FillPath(b, track);
        RectangleF fill;
        if (_value >= 0) fill = new RectangleF(0, 0, (float)(r.Width * Math.Clamp(_value, 0, 1)), r.Height);
        else
        {
            float w = r.Width * 0.25f, x = (r.Width + w) * _phase / 1000f - w;
            fill = RectangleF.Intersect(new RectangleF(x, 0, w, r.Height), r);
        }
        if (fill.Width < 1) return;
        using var path = Ui.Rounded(fill, Height / 2f);
        using var grad = new LinearGradientBrush(new RectangleF(0, 0, Math.Max(2, r.Width), r.Height), Ui.Accent, Ui.Accent2, 0f);
        g.FillPath(grad, path);
    }
}

/// <summary>Lines of small text, each cut to fit; the ones that don't fit are counted on the last line.</summary>
sealed class LineList : Control
{
    IReadOnlyList<string> _lines = Array.Empty<string>();

    public LineList()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
        Font = Ui.Small;
        ForeColor = DarkTheme.SubtleText;
        Tag = DarkTheme.KeepColors;
    }

    public void Set(IReadOnlyList<string> lines)
    {
        if (lines.SequenceEqual(_lines)) return;
        _lines = lines;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Ui.Card);
        int h = Font.Height + 2, fit = Math.Max(1, Height / h);
        for (int i = 0; i < _lines.Count && i < fit; i++)
            TextRenderer.DrawText(e.Graphics, i == fit - 1 && _lines.Count > fit ? $"and {_lines.Count - i} more (see Waiting below)" : _lines[i],
                Font, new Rectangle(0, i * h, Width, h), ForeColor, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }
}

/// <summary>Bars of space saved per day over the last weeks.</summary>
sealed class SavingsGraph : Control
{
    List<(DateTime Day, long Saved)> _days = new();
    readonly ToolTip _tip = new();
    int _hover = -1;

    public SavingsGraph()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
        Disposed += (_, _) => _tip.Dispose();
    }

    public void Set(List<(DateTime Day, long Saved)> days)
    {
        _days = days;
        Invalidate();
    }

    RectangleF Plot => new(4, 22, Width - 8, Height - 40);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_days.Count == 0) return;
        var p = Plot;
        int i = (int)((e.X - p.X) / (p.Width / _days.Count));
        i = i >= 0 && i < _days.Count ? i : -1;
        if (i == _hover) return;
        _hover = i;
        Invalidate();
        if (i >= 0) _tip.Show($"{_days[i].Day:ddd d MMM}: {Tools.Size(_days[i].Saved)} saved", this, e.X + 12, e.Y + 12, 3000);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        _tip.Hide(this);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Ui.Card);
        TextRenderer.DrawText(g, "SPACE SAVED PER DAY", Ui.Small, new Point(0, 0), DarkTheme.SubtleText);
        if (_days.Count == 0) return;
        var p = Plot;
        long max = Math.Max(1, _days.Max(d => d.Saved));
        float slot = p.Width / _days.Count, bar = Math.Max(2, slot * 0.7f);
        using var baseline = new Pen(Color.FromArgb(70, 70, 74));
        g.DrawLine(baseline, p.Left, p.Bottom, p.Right, p.Bottom);
        for (int i = 0; i < _days.Count; i++)
        {
            float h = (float)(p.Height * _days[i].Saved / (double)max);
            if (h < 1 && _days[i].Saved > 0) h = 1;
            var r = new RectangleF(p.X + i * slot + (slot - bar) / 2, p.Bottom - h, bar, h);
            if (r.Height <= 0) continue;
            using var path = Ui.Rounded(r, Math.Min(3, bar / 2));
            using var b = new SolidBrush(i == _hover ? Color.FromArgb(125, 211, 252) : Ui.Accent);
            g.FillPath(b, path);
        }
        TextRenderer.DrawText(g, _days[0].Day.ToString("d MMM"), Ui.Small, new Point((int)p.X, (int)p.Bottom + 3), DarkTheme.SubtleText);
        TextRenderer.DrawText(g, "today", Ui.Small, new Rectangle((int)p.X, (int)p.Bottom + 3, (int)p.Width, 16), DarkTheme.SubtleText,
            TextFormatFlags.Right);
        TextRenderer.DrawText(g, "best day " + Tools.Size(max), Ui.Small, new Rectangle((int)p.X, 0, (int)p.Width, 16), DarkTheme.SubtleText,
            TextFormatFlags.Right);
    }
}
