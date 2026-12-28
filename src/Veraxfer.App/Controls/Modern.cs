using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Veraxfer.App.Controls;

/// <summary>White rounded card with a soft offset shadow. Children sit inside its padding.</summary>
internal class CardPanel : Panel
{
    public int Radius { get; set; } = 18;
    public Color Fill { get; set; } = Theme.Surface;

    public CardPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Background;
        Padding = new Padding(22, 16, 22, 18);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Theme.Background);
        var r = new RectangleF(4, 2, Width - 9, Height - 10);
        Theme.SoftShadow(g, r, Radius);
        using var path = Theme.Rounded(r, Radius);
        using var fill = new SolidBrush(Fill);
        g.FillPath(fill, path);
        // a hairline lighter at the top than at the bottom: the card reads as lit from above
        using var border = new LinearGradientBrush(new PointF(0, r.Top), new PointF(0, r.Bottom + 1), Color.FromArgb(236, 239, 246), Color.FromArgb(220, 224, 234));
        using var pen = new Pen(border, 1f);
        g.DrawPath(pen, path);
    }

    /// <summary>Children with a plain surface colour sit on the card without a box of their own.</summary>
    protected override void OnControlAdded(ControlEventArgs e)
    {
        base.OnControlAdded(e);
        if (e.Control is Label or CheckBox or FlowLayoutPanel && e.Control.BackColor == Theme.Background) e.Control.BackColor = Fill;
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
    public bool Compact { get => _compact; set { if (_compact == value) return; _compact = value; Width = value ? LogicalToDeviceUnits(42) : PreferredWidthFor(); _tip.SetToolTip(this, value ? Text : null); Invalidate(); } }
    private bool _compact;
    private static readonly ToolTip _tip = new();

    public PillButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Height = LogicalToDeviceUnits(38);
        Font = Theme.BodyStrong;
        Cursor = Cursors.Hand;
    }

    /// <summary>The shared tooltip must not keep a closed window's buttons alive.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) _tip.SetToolTip(this, null);
        base.Dispose(disposing);
    }

    protected override void OnMouseEnter(EventArgs e) { Hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { Hover = false; Down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { Down = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { Down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    public int PreferredWidthFor() => TextRenderer.MeasureText(Text, Font).Width + LogicalToDeviceUnits(40 + (IconGlyph != null ? 22 : 0));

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

        var raised = Kind is PillKind.Primary or PillKind.Secondary or PillKind.Danger && Enabled;
        var r = new RectangleF(1.5f, Down ? 1.5f : 0.5f, Width - 3.5f, Height - 3.5f);   /* pressed: sinks 1 px, shadow tightens */
        var radius = r.Height / 2f;                                                         /* fully round ends */
        if (raised && !Down)
        {
            using var sh = Theme.Rounded(new RectangleF(r.X + 1, r.Y + 2, r.Width - 2, r.Height), radius);
            using var sb = new SolidBrush(Color.FromArgb(Kind == PillKind.Secondary ? 16 : 60, Kind == PillKind.Secondary ? Theme.Shadow : fill));
            g.FillPath(sb, sh);
        }
        using var path = Theme.Rounded(r, radius);
        if (fill != Color.Empty)
        {
            if (Kind is PillKind.Primary or PillKind.Danger && Enabled)
            {
                // lit from above: a touch lighter at the top edge
                using var grad = new LinearGradientBrush(new PointF(0, r.Top), new PointF(0, r.Bottom), ControlPaint.Light(fill, 0.18f), fill);
                g.FillPath(grad, path);
                using var hi = new Pen(Color.FromArgb(60, Color.White), 1f);
                g.DrawLine(hi, r.X + radius, r.Y + 1, r.Right - radius, r.Y + 1);
            }
            else { using var b = new SolidBrush(fill); g.FillPath(b, path); }
        }
        if (border != Color.Empty) { using var p = new Pen(border); g.DrawPath(p, path); }
        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(Kind == PillKind.Primary ? Color.FromArgb(190, 190, 255) : Theme.Accent, 2f);
            using var ring = Theme.Rounded(new RectangleF(r.X + 1.5f, r.Y + 1.5f, r.Width - 3, r.Height - 3), radius - 1.5f);
            g.DrawPath(focus, ring);
        }

        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        var textRect = Rectangle.Round(r);
        if (_compact && IconGlyph != null)
        {
            TextRenderer.DrawText(g, IconGlyph, Theme.Icon, textRect, text, flags | TextFormatFlags.HorizontalCenter);
            return;
        }
        var textSize = TextRenderer.MeasureText(g, Text, Font, Size.Empty, flags);
        var iconW = IconGlyph != null ? LogicalToDeviceUnits(20) : 0;
        var x = Math.Max(4, (Width - textSize.Width - iconW) / 2);
        if (IconGlyph != null)
            TextRenderer.DrawText(g, IconGlyph, Theme.IconSmall, new Rectangle(x, textRect.Y, LogicalToDeviceUnits(18), textRect.Height), text, flags | TextFormatFlags.HorizontalCenter);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(x + iconW, textRect.Y, Width - x - iconW, textRect.Height), text, flags);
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

/// <summary>A segmented switch (MB/s | Mbps, or the tools) made of real buttons. Instant, no animation.</summary>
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

    public SegmentedToggle(params string[] options) : this(72, "Show speeds in ", options) { }

    /// <param name="each">Width of one option at 100%.</param>
    /// <param name="says">What a screen reader says before the option's name.</param>
    public SegmentedToggle(int each, string says, params string[] options)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        /* Sizes at 100%, grown with this screen's scale. */
        int P(int v) => LogicalToDeviceUnits(v);
        Size = new Size(P(each) * options.Length + P(6), P(38));
        BackColor = Theme.Background;
        _buttons = options.Select((o, i) => new SegButton { Text = o, On = i == 0, AccessibleName = says + o }).ToArray();
        for (var i = 0; i < _buttons.Length; i++)
        {
            var index = i;
            _buttons[i].SetBounds(P(3) + i * P(each), P(3), P(each), Height - P(6));
            _buttons[i].Click += (_, _) => SelectedIndex = index;
            Controls.Add(_buttons[i]);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Theme.Background);
        using var track = Theme.Rounded(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), (Height - 1.5f) / 2f);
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
            /* The first and last stand on the track's round ends: what is outside them is the window's colour. */
            g.Clear(Parent?.Parent?.BackColor ?? Theme.Background);
            if (Parent is { } track)
            {
                using var whole = Theme.Rounded(new RectangleF(0.5f - Left, 0.5f - Top, track.Width - 1.5f, track.Height - 1.5f), (track.Height - 1.5f) / 2f);
                using var under = new SolidBrush(Theme.CellEmpty);
                g.FillPath(under, whole);
            }
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 2.5f);
            if (_on)
            {
                using var shadow = Theme.Rounded(new RectangleF(r.X, r.Y + 1.5f, r.Width, r.Height), r.Height / 2f);
                using (var sb = new SolidBrush(Color.FromArgb(22, Theme.Shadow))) g.FillPath(sb, shadow);
                using var path = Theme.Rounded(r, r.Height / 2f);
                using var b = new SolidBrush(Theme.Surface);
                g.FillPath(b, path);
            }
            if (Focused && ShowFocusCues) { using var p = new Pen(Theme.Accent, 1.5f); using var path = Theme.Rounded(r, r.Height / 2f); g.DrawPath(p, path); }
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


/// <summary>
/// A text box whose lines are as tall as their letters (with several lines it keeps the height it is given). Windows draws Barlow taller than the height .NET reports for it, so an
/// ordinary text box cuts off the bottom of g, p and y.
/// </summary>
internal sealed class TextField : TextBox
{
    public TextField() => AutoSize = false;

    /// <summary>Room for the letters, and for the border when there is one.</summary>
    public int FittedHeight => Multiline ? Height : PreferredHeight - Font.Height + Math.Max(Font.Height, TextRenderer.MeasureText("Ag", Font).Height);

    protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified) =>
        base.SetBoundsCore(x, y, width, Multiline ? height : FittedHeight, Multiline ? specified : specified | BoundsSpecified.Height);

    public override Size GetPreferredSize(Size proposedSize) => new(Width, FittedHeight);

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        Height = FittedHeight;
    }
}

/// <summary>
/// A text box in a rounded field: soft fill, hairline border, accent ring while typing. The real TextBox stays inside,
/// so typing, paste, password masking and accessibility are all native.
/// </summary>
internal sealed class RoundedInput : Panel
{
    public TextField Box { get; }

    public RoundedInput(TextField box)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Box = box;
        box.BorderStyle = BorderStyle.None;
        box.BackColor = Color.FromArgb(248, 249, 252);
        box.ForeColor = Theme.Text;
        Height = Math.Max(38, box.FittedHeight + 14);
        Width = Math.Max(box.Width + 28, 200);
        Margin = box.Margin;
        box.Dock = DockStyle.Top;
        Controls.Add(box);
        Centre();
        /* The box grows with its font and the screen's scale: centred again each time. */
        box.SizeChanged += (_, _) => Centre();
        box.GotFocus += (_, _) => Invalidate();
        box.LostFocus += (_, _) => Invalidate();
        box.EnabledChanged += (_, _) => Invalidate();
        Click += (_, _) => box.Focus();
    }

    /// <summary>Never shorter than the text box plus its border (a layout that asks for less, at 150%, gets enough).</summary>
    protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
    {
        if (Box != null) height = Math.Max(height, Box.FittedHeight + 8);
        base.SetBoundsCore(x, y, width, height, specified);
    }

    /* The text stays centred in whatever height the layout gives, inside the rounded border. */
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (Box != null) Centre();
    }

    private void Centre() => Padding = new Padding(14, Math.Max(3, (Height - Box.FittedHeight) / 2), 14, 0);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Theme.Surface);
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        using var path = Theme.Rounded(r, 12);
        using (var b = new SolidBrush(Box.Enabled ? Box.BackColor : Theme.Background)) g.FillPath(b, path);
        if (Box.Focused)
        {
            using var ring = Theme.Rounded(new RectangleF(0.5f, 0.5f, Width - 2, Height - 2), 12.5f);
            using var halo = new Pen(Color.FromArgb(70, Theme.Accent), 3f);
            g.DrawPath(halo, ring);
            using var p = new Pen(Theme.Accent, 1.2f);
            g.DrawPath(p, path);
        }
        else
        {
            using var p = new Pen(Theme.Border, 1f);
            g.DrawPath(p, path);
        }
    }
}

/// <summary>Shown over the window while something is dragged onto it: a dashed outline and what dropping will do.</summary>
internal sealed class DropOverlay : Control
{
    public DropOverlay()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Background;
        Font = Theme.PageTitle;
    }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = new System.Drawing.RectangleF(24, 24, Width - 48, Height - 48);
        using (var fill = new System.Drawing.SolidBrush(Theme.AccentTint))
        using (var path = Theme.Rounded(r, 18)) g.FillPath(fill, path);
        using (var pen = new System.Drawing.Pen(Theme.Accent, 2.5f) { DashPattern = new[] { 6f, 5f } })
        using (var path = Theme.Rounded(r, 18)) g.DrawPath(pen, path);
        TextRenderer.DrawText(g, Text, Font, System.Drawing.Rectangle.Round(r), Theme.Accent,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}
