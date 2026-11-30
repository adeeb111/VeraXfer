using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Veraxfer.App.Controls;

/// <summary>White rounded card with a soft offset shadow. Children sit inside its padding.</summary>
internal class CardPanel : Panel
{
    public int Radius { get; set; } = 12;
    public Color Fill { get; set; } = Theme.Surface;

    public CardPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Background;
        Padding = new Padding(18, 14, 18, 14);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(3, 1, Width - 7, Height - 7);
        Theme.SoftShadow(g, r, Radius);
        using var path = Theme.Rounded(r, Radius);
        using var fill = new SolidBrush(Fill);
        g.FillPath(fill, path);
        using var border = new Pen(Theme.Border);
        g.DrawPath(border, path);
    }
}

public enum PillKind { Primary, Secondary, Ghost, Danger }

/// <summary>
/// Rounded button with hover, pressed, focus and disabled states. A real Button underneath (keyboard, Enter/Space,
/// DialogResult, UI Automation Invoke), painted by us. Press darkens instantly - frequent action, no animation.
/// </summary>
internal class PillButton : Button
{
    protected bool Hover, Down;
    public PillKind Kind { get; set; } = PillKind.Secondary;
    public string? IconGlyph { get; set; }
    /// <summary>Icon only (narrow windows). The text stays as the accessible name and tooltip.</summary>
    public bool Compact { get => _compact; set { if (_compact == value) return; _compact = value; Width = value ? 40 : PreferredWidthFor(); _tip.SetToolTip(this, value ? Text : null); Invalidate(); } }
    private bool _compact;
    private static readonly ToolTip _tip = new();

    public PillButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Height = 34;
        Font = Theme.BodyStrong;
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseEnter(EventArgs e) { Hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { Hover = false; Down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { Down = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { Down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    public int PreferredWidthFor() => TextRenderer.MeasureText(Text, Font).Width + 32 + (IconGlyph != null ? 22 : 0);

    protected Color ParentBack => Parent?.BackColor is { } c && c != Color.Transparent ? c : Theme.Background;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(ParentBack);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var (fill, border, text) = Kind switch
        {
            PillKind.Primary => (Down ? Theme.AccentPressed : Hover ? Theme.AccentHover : Theme.Accent, Color.Empty, Color.White),
            PillKind.Danger => (Down ? Color.FromArgb(160, 20, 20) : Hover ? Color.FromArgb(200, 30, 30) : Theme.Failure, Color.Empty, Color.White),
            PillKind.Ghost => (Down ? Theme.Border : Hover ? Theme.AccentTint : Color.Empty, Color.Empty, Theme.Text),
            _ => (Down ? Theme.Border : Hover ? Theme.SurfaceHover : Theme.Surface, Theme.Border, Theme.Text),
        };
        if (!Enabled) { fill = Theme.Background; border = Theme.Border; text = Theme.Muted; }

        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = Theme.Rounded(r, Math.Min(10, Height / 2f - 1));
        if (fill != Color.Empty) { using var b = new SolidBrush(fill); g.FillPath(b, path); }
        if (border != Color.Empty) { using var p = new Pen(border); g.DrawPath(p, path); }
        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(Kind == PillKind.Primary ? Color.FromArgb(180, 180, 255) : Theme.Accent, 2f);
            using var ring = Theme.Rounded(new RectangleF(2f, 2f, Width - 4.5f, Height - 4.5f), Math.Min(8, Height / 2f - 3));
            g.DrawPath(focus, ring);
        }

        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        if (_compact && IconGlyph != null)
        {
            TextRenderer.DrawText(g, IconGlyph, Theme.Icon, ClientRectangle, text, flags | TextFormatFlags.HorizontalCenter);
            return;
        }
        var textSize = TextRenderer.MeasureText(g, Text, Font, Size.Empty, flags);
        var iconW = IconGlyph != null ? 20 : 0;
        var x = Math.Max(4, (Width - textSize.Width - iconW) / 2);
        if (IconGlyph != null)
            TextRenderer.DrawText(g, IconGlyph, Theme.IconSmall, new Rectangle(x, 0, 18, Height), text, flags | TextFormatFlags.HorizontalCenter);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(x + iconW, 0, Width - x - iconW, Height), text, flags);
    }
}

/// <summary>Sidebar item on the ink background: icon + label, tinted pill when selected. A Button underneath.</summary>
internal sealed class NavItem : PillButton
{
    private bool _selected;
    public string Glyph { get; set; } = "";
    public bool Selected { get => _selected; set { _selected = value; Invalidate(); } }

    public NavItem()
    {
        Height = 40;
        Font = Theme.Nav;
        BackColor = Theme.Sidebar;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Theme.Sidebar);
        var r = new RectangleF(10, 2, Width - 20, Height - 4);
        if (_selected || Hover)
        {
            using var path = Theme.Rounded(r, 9);
            using var b = new SolidBrush(_selected ? Theme.SidebarSelected : Theme.SidebarHover);
            g.FillPath(b, path);
        }
        if (Focused && ShowFocusCues)
        {
            using var path = Theme.Rounded(r, 9);
            using var p = new Pen(Theme.Accent, 1.5f);
            g.DrawPath(p, path);
        }
        var fg = _selected ? Color.White : Theme.SidebarText;
        var iconColor = _selected ? Color.FromArgb(165, 165, 255) : Theme.SidebarMuted;
        TextRenderer.DrawText(g, Glyph, Theme.Icon, new Rectangle(24, 0, 22, Height), iconColor, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(54, 0, Width - 60, Height), fg, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}

/// <summary>Small rounded state pill (Verified, Paused...). Colour only ever means a state.</summary>
internal sealed class StatusPill : Control
{
    private Color _fg = Theme.Muted, _bg = Theme.Background;
    private string? _glyph;

    public StatusPill()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        Font = Theme.BodyStrong;
        Height = 24;
        BackColor = Theme.Surface;
        AccessibleRole = AccessibleRole.StaticText;
    }

    public void Set(string text, Color fg, Color bg, string? glyph)
    {
        if (Text == text && _fg == fg) return;
        Text = text; _fg = fg; _bg = bg; _glyph = glyph; AccessibleName = text;
        Width = TextRenderer.MeasureText(text, Font).Width + 22 + (glyph != null ? 16 : 0);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);
        using (var path = Theme.Rounded(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), (Height - 1) / 2f))
        using (var b = new SolidBrush(_bg)) g.FillPath(b, path);
        var x = 11;
        if (_glyph != null)
        {
            TextRenderer.DrawText(g, _glyph, Theme.IconSmall, new Rectangle(x - 1, 0, 16, Height), _fg, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            x += 16;
        }
        TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, Width - x, Height), _fg, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}

/// <summary>Two-option segmented switch (MB/s | Mbps) made of real buttons. Instant, no animation.</summary>
internal sealed class SegmentedToggle : Panel
{
    private readonly SegButton[] _buttons;
    private int _selected;
    public event EventHandler? SelectionChanged;

    public int SelectedIndex
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            for (var i = 0; i < _buttons.Length; i++) _buttons[i].On = i == value;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public SegmentedToggle(params string[] options)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Size = new Size(70 * options.Length + 6, 34);
        BackColor = Theme.Background;
        _buttons = options.Select((o, i) => new SegButton { Text = o, On = i == 0, AccessibleName = "Show speeds in " + o }).ToArray();
        for (var i = 0; i < _buttons.Length; i++)
        {
            var index = i;
            _buttons[i].SetBounds(3 + i * 70, 3, 70, Height - 6);
            _buttons[i].Click += (_, _) => SelectedIndex = index;
            Controls.Add(_buttons[i]);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Theme.Background);
        using var track = Theme.Rounded(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 10);
        using var b = new SolidBrush(Theme.CellEmpty);
        g.FillPath(b, track);
    }

    private sealed class SegButton : Button
    {
        private bool _on;
        public bool On { get => _on; set { _on = value; Invalidate(); } }

        public SegButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0;
            Font = Theme.BodyStrong; Cursor = Cursors.Hand;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.CellEmpty);
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 2.5f);
            if (_on)
            {
                using var shadow = Theme.Rounded(new RectangleF(r.X, r.Y + 1, r.Width, r.Height), 8);
                using (var sb = new SolidBrush(Color.FromArgb(18, Theme.Shadow))) g.FillPath(sb, shadow);
                using var path = Theme.Rounded(r, 8);
                using var b = new SolidBrush(Theme.Surface);
                g.FillPath(b, path);
            }
            if (Focused && ShowFocusCues) { using var p = new Pen(Theme.Accent, 1.5f); using var path = Theme.Rounded(r, 8); g.DrawPath(p, path); }
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, _on ? Theme.Text : Theme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }
}

/// <summary>Speed units. Internet plans are sold in megabits (Mbps); files are measured in megabytes (MB/s).</summary>
internal static class Units
{
    public static bool Bits { get; set; }

    public static string Speed(double bytesPerSecond) => Bits
        ? $"{bytesPerSecond * 8 / 1_000_000,6:0.0} Mbps"
        : $"{bytesPerSecond / 1_000_000,6:0.0} MB/s";

    public static string Mbps(double bytesPerSecond) => $"{bytesPerSecond * 8 / 1_000_000:0.0} Mbps";
    public static string MBps(double bytesPerSecond) => $"{bytesPerSecond / 1_000_000:0.0} MB/s";

    public static string Size(long bytes) => bytes switch
    {
        >= 1_000_000_000 => $"{bytes / 1e9:0.00} GB",
        >= 1_000_000 => $"{bytes / 1e6:0.0} MB",
        >= 1_000 => $"{bytes / 1e3:0} KB",
        _ => $"{bytes} B",
    };

    public static string Duration(double seconds) => seconds switch
    {
        < 1 => "under a second",
        < 60 => $"{seconds:0} s",
        < 3600 => $"{(int)(seconds / 60)} min {(int)(seconds % 60)} s",
        _ => $"{seconds / 3600:0.0} h",
    };
}
