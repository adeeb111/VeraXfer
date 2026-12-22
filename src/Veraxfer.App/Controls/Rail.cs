using System.Drawing;
using System.Drawing.Drawing2D;

namespace Veraxfer.App.Controls;

/// <summary>
/// One section on the slim ink rail: icon over a short label, a tinted tile when selected. A real Button underneath
/// (Tab, Enter, Space, screen readers); switching is instant.
/// </summary>
internal sealed class RailItem : PillButton
{
    private bool _selected;
    public string Glyph { get; set; } = "";
    public bool Selected { get => _selected; set { if (_selected == value) return; _selected = value; Invalidate(); } }

    /// <summary>A dot beside the icon: something in this section waits for you.</summary>
    public bool Waiting { get => _waiting; set { if (_waiting == value) return; _waiting = value; AccessibleDescription = value ? "Waiting for your answer" : ""; Invalidate(); } }
    private bool _waiting;

    public RailItem()
    {
        Size = new Size(68, 58);
        Font = Theme.Tiny;
        BackColor = Theme.Sidebar;
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        AccessibleName = Text;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Theme.Sidebar);
        var r = new RectangleF(6, 2, Width - 12, Height - 4);
        if (_selected || Hover)
        {
            using var path = Theme.Rounded(r, 10);
            using var b = new SolidBrush(_selected ? Theme.SidebarSelected : Theme.SidebarHover);
            g.FillPath(b, path);
        }
        if (Focused && ShowFocusCues)
        {
            using var path = Theme.Rounded(r, 10);
            using var p = new Pen(Theme.Accent, 1.5f);
            g.DrawPath(p, path);
        }
        var iconColor = _selected ? Color.FromArgb(165, 165, 255) : Theme.SidebarText;
        var textColor = _selected ? Color.White : Color.FromArgb(148, 163, 184);
        if (_waiting)
        {
            var d = Width * 8 / 68f;
            using var dot = new SolidBrush(Color.FromArgb(165, 165, 255));
            g.FillEllipse(dot, Width * 44 / 68f, Height * 10 / 58f, d, d);
        }
        /* Icon in the upper part, label in the lower: proportions, so it stays right at any display scale. */
        TextRenderer.DrawText(g, Glyph, Theme.IconRail, new Rectangle(0, Height * 9 / 58, Width, Height * 24 / 58), iconColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(0, Height * 33 / 58, Width, Height * 19 / 58), textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
    }
}

/// <summary>
/// Total speed for the last 60 seconds: download as a soft indigo area, upload as a slate line, and the two
/// numbers beside it. One new sample a second; clicking switches MB/s and Mbps.
/// </summary>
internal sealed class SpeedGraph : Control
{
    private const int Samples = 60;
    private readonly double[] _down = new double[Samples];
    private readonly double[] _up = new double[Samples];
    private double _lastDown, _lastUp;
    private static readonly Color UpLine = Color.FromArgb(100, 116, 139);

    public SpeedGraph()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Size = new Size(330, 44);
        BackColor = Theme.Surface;
        Cursor = Cursors.Hand;
        AccessibleRole = AccessibleRole.Graphic;
        AccessibleName = "Speed, last minute";
    }

    private int P(int v) => (int)Math.Round(v * DeviceDpi / 96f);

    /* Sized for this screen's scaling, so the two figures never clip at 125% or 150%. */
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Size = new Size(P(330), P(44)); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); Size = new Size(P(330), P(44)); }

    public void Push(double down, double up)
    {
        Array.Copy(_down, 1, _down, 0, Samples - 1);
        Array.Copy(_up, 1, _up, 0, Samples - 1);
        _down[Samples - 1] = down;
        _up[Samples - 1] = up;
        _lastDown = down;
        _lastUp = up;
        AccessibleDescription = $"Download {Units.Speed(down).Trim()}, upload {Units.Speed(up).Trim()}";
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        /* The text column fits the widest figure it can show, at this screen's scaling. */
        var textW = Math.Max(P(118), TextRenderer.MeasureText("↓ 999.9 Mbps", Theme.BodyStrong).Width + P(6));
        var area = new RectangleF(0, P(6), Math.Max(P(40), Width - textW - P(12)), Height - P(12));
        var max = Math.Max(1d, Math.Max(_down.Max(), _up.Max()) * 1.15);
        PointF At(double[] series, int i) =>
            new(area.Left + i * area.Width / (Samples - 1), area.Bottom - (float)(series[i] / max * area.Height));

        using (var baseLine = new Pen(Theme.Border)) g.DrawLine(baseLine, area.Left, area.Bottom, area.Right, area.Bottom);
        var down = Enumerable.Range(0, Samples).Select(i => At(_down, i)).ToArray();
        using (var fillPath = new GraphicsPath())
        {
            fillPath.AddLines(down);
            fillPath.AddLine(area.Right, area.Bottom, area.Left, area.Bottom);
            fillPath.CloseFigure();
            using var fill = new SolidBrush(Theme.AccentTint);
            g.FillPath(fill, fillPath);
        }
        using (var line = new Pen(Theme.Accent, 1.6f)) g.DrawLines(line, down);
        using (var upPen = new Pen(UpLine, 1.3f)) g.DrawLines(upPen, Enumerable.Range(0, Samples).Select(i => At(_up, i)).ToArray());

        var x = (int)area.Right + P(12);
        var half = Height / 2;
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        TextRenderer.DrawText(g, "↓", Theme.BodyStrong, new Rectangle(x, 0, P(14), half), Theme.Accent, flags);
        TextRenderer.DrawText(g, Units.Speed(_lastDown).Trim(), Theme.BodyStrong, new Rectangle(x + P(14), 0, Width - x - P(14), half), Theme.Text, flags);
        TextRenderer.DrawText(g, "↑", Theme.Small, new Rectangle(x + 1, half, P(14), Height - half), UpLine, flags);
        TextRenderer.DrawText(g, Units.Speed(_lastUp).Trim(), Theme.Small, new Rectangle(x + P(14), half, Width - x - P(14), Height - half), Theme.Muted, flags);
    }
}

/// <summary>
/// The dark strip at the bottom of the window: what's going on everywhere, in one line. The lab server shows here while
/// it runs, with its own Stop, so it is never forgotten in another section.
/// </summary>
internal sealed class AppStatusBar : Control
{
    private string _left = "";
    private string? _lab;
    private RectangleF _labArea, _stopArea;
    private bool _hoverStop;
    public event EventHandler? LabClicked;
    public event EventHandler? StopLabClicked;

    public AppStatusBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw
                 | ControlStyles.Selectable, true);
        Height = 30;
        TabStop = false;
        Dock = DockStyle.Bottom;
        BackColor = Theme.Sidebar;
        Font = Theme.Small;
        AccessibleRole = AccessibleRole.StatusBar;
    }

    /// <summary>Repaints only when the words change.</summary>
    public void Set(string left, string? lab)
    {
        if (left == _left && lab == _lab) return;
        _left = left;
        _lab = lab;
        AccessibleName = lab == null ? left : $"{left}. {lab}. Press Enter to stop the lab server.";
        /* Reachable with Tab only while there is something to stop. */
        TabStop = lab != null;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
        var right = Width - 12f;
        _labArea = _stopArea = RectangleF.Empty;
        if (_lab != null)
        {
            var stopW = 48f * DeviceDpi / 96f;
            _stopArea = new RectangleF(right - stopW, Height * 0.17f, stopW, Height * 0.66f);
            using (var path = Theme.Rounded(_stopArea, 5))
            {
                using var b = new SolidBrush(_hoverStop ? Color.FromArgb(52, 64, 90) : Theme.Sidebar);
                g.FillPath(b, path);
                using var p = new Pen(Color.FromArgb(51, 65, 85));
                g.DrawPath(p, path);
            }
            TextRenderer.DrawText(g, "Stop", Theme.Small, Rectangle.Round(_stopArea), Color.White, TextFormatFlags.HorizontalCenter | flags);
            if (Focused)
            {
                using var ring = Theme.Rounded(new RectangleF(_stopArea.X - 2, _stopArea.Y - 2, _stopArea.Width + 4, _stopArea.Height + 4), 6);
                using var rp = new Pen(Color.FromArgb(165, 165, 255), 1.5f);
                g.DrawPath(rp, ring);
            }
            var textW = TextRenderer.MeasureText(_lab, Font).Width;
            var textX = _stopArea.Left - 10 - textW;
            TextRenderer.DrawText(g, _lab, Font, new Rectangle((int)textX, 0, textW + 2, Height), Theme.SidebarText, flags);
            using (var dot = new SolidBrush(Color.FromArgb(34, 197, 94))) g.FillEllipse(dot, textX - 14, Height / 2f - 3.5f, 7, 7);
            _labArea = new RectangleF(textX - 18, 0, textW + 20, Height);
            right = textX - 28;
        }
        TextRenderer.DrawText(g, _left, Font, new Rectangle(14, 0, (int)Math.Max(0, right - 14), Height), Theme.SidebarText, flags);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var stop = _stopArea.Contains(e.Location);
        Cursor = stop || _labArea.Contains(e.Location) ? Cursors.Hand : Cursors.Default;
        if (stop != _hoverStop) { _hoverStop = stop; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverStop) { _hoverStop = false; Invalidate(); }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_lab != null && e.KeyCode is Keys.Enter or Keys.Space) { StopLabClicked?.Invoke(this, EventArgs.Empty); e.Handled = true; }
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (_stopArea.Contains(e.Location)) StopLabClicked?.Invoke(this, EventArgs.Empty);
        else if (_labArea.Contains(e.Location)) LabClicked?.Invoke(this, EventArgs.Empty);
    }
}
