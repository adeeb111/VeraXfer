using System.Drawing;
using System.Drawing.Drawing2D;
using Veraxfer.Engine.Flows;

namespace Veraxfer.App.Controls;

/// <summary>
/// A flow from top to bottom: one card per step, joined by a line, with a + between them while it is being edited. While it
/// runs, each card shows its own state and only the card that changed is drawn again.
/// </summary>
internal sealed class FlowCanvas : ScrollableControl
{
    private FlowPlan? _plan;
    private FlowRun? _run;
    private int _selected = -1;
    private int _plus = -1;
    private readonly List<string> _drawn = new();

    public event EventHandler? SelectionChanged;
    /// <summary>The + before this position was pressed, at this point.</summary>
    public event EventHandler<(int At, Point Where)>? AddRequested;
    public event EventHandler<int>? MoveRequested;
    public event EventHandler? RemoveRequested;
    public event EventHandler? ToggleRequested;

    public FlowCanvas()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        AutoScroll = true;
        TabStop = true;
        BackColor = Theme.Surface;
        AccessibleRole = AccessibleRole.List;
        AccessibleName = "Steps";
    }

    private int P(int v) => LogicalToDeviceUnits(v);
    private int Card => P(54);
    private int Gap => P(24);
    private int Left0 => P(14);
    private int CardWidth => Math.Max(P(200), ClientSize.Width - Left0 * 2);
    private Rectangle Box(int i) => new(Left0, Gap + i * (Card + Gap) + AutoScrollPosition.Y, CardWidth, Card);
    private Rectangle PlusBox(int i) => new(Left0 + CardWidth / 2 - P(10), i * (Card + Gap) + (Gap - P(20)) / 2 + AutoScrollPosition.Y, P(20), P(20));
    private bool Editing => _run == null;
    private int Count => _plan?.Steps.Count ?? 0;

    public int Selected
    {
        get => _selected < Count ? _selected : -1;
        set
        {
            var to = Math.Clamp(value, -1, Count - 1);
            if (to == _selected) return;
            _selected = to;
            if (to >= 0) { Describe(); Reveal(to); }
            Invalidate();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The flow, or a run of it (its own copy of the flow, with each step's result).</summary>
    public void Show(FlowPlan? plan, FlowRun? run, int select)
    {
        _plan = run?.Plan ?? plan;
        _run = run;
        _selected = Math.Clamp(select, -1, Count - 1);
        _drawn.Clear();
        AutoScrollMinSize = new Size(0, Count * (Card + Gap) + Gap * 2);
        Describe();
        Invalidate();
    }

    /// <summary>After a report from a running flow: only cards whose text, state or bar changed are drawn.</summary>
    public void Changed()
    {
        if (_plan == null || _run == null) return;
        for (var i = 0; i < Count; i++)
        {
            var r = _run.For(_plan.Steps[i]);
            var now = $"{r.State}|{r.Note}|{(int)((r.Part ?? -1) * 200)}";
            if (i < _drawn.Count && _drawn[i] == now) continue;
            while (_drawn.Count <= i) _drawn.Add("");
            _drawn[i] = now;
            Invalidate(Rectangle.Inflate(Box(i), P(3), P(3)));
        }
        Describe();
    }

    private void Describe()
    {
        if (Selected < 0 || _plan == null) { AccessibleDescription = ""; return; }
        var s = _plan.Steps[_selected];
        AccessibleDescription = $"Step {_selected + 1} of {Count}, {s.Block.Name}, {(_run != null ? _run.For(s).State + ", " + _run.For(s).Note : s.On ? Brief(s) : "off")}";
    }

    private void Reveal(int i)
    {
        var b = Box(i);
        if (b.Top < 0) AutoScrollPosition = new Point(0, -AutoScrollPosition.Y + b.Top - Gap);
        else if (b.Bottom > ClientSize.Height) AutoScrollPosition = new Point(0, -AutoScrollPosition.Y + b.Bottom - ClientSize.Height + Gap);
    }

    public static string Icon(FlowKind k) => k switch
    {
        FlowKind.Files => Glyph.Folder, FlowKind.GitHubRelease => Glyph.Tag, FlowKind.GitHubBuild => Glyph.Settings, FlowKind.Download => Glyph.Download,
        FlowKind.Check => Glyph.Shield, FlowKind.Extract => Glyph.Unzip, FlowKind.Zip => Glyph.Zip, FlowKind.Checksums => Glyph.List, FlowKind.Approval => Glyph.Question,
        FlowKind.Deliver => Glyph.Cloud, FlowKind.Website => Glyph.Globe, FlowKind.GitHubPublish => Glyph.Upload, _ => Glyph.Eye,
    };

    /// <summary>What the step is set to, in one line; or what it does, while nothing is set.</summary>
    public static string Brief(FlowStep s)
    {
        var set = s.Block.Fields.Where(f => f.Kind != FieldKind.YesNo && f.Key != "wait" && s.Get(f.Key).Length > 0).Select(f => s.Get(f.Key).Replace("\r", "", StringComparison.Ordinal).Replace('\n', ' ')).ToList();
        return set.Count > 0 ? string.Join("  ·  ", set) : s.Block.Does;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (_plan == null) return;
        var mid = Left0 + CardWidth / 2;
        using (var line = new Pen(Theme.Border, P(2)))
            for (var i = 1; i < Count; i++) g.DrawLine(line, mid, Box(i - 1).Bottom, mid, Box(i).Top);
        if (Editing)
            for (var i = 0; i <= Count; i++) PaintPlus(g, i);
        for (var i = 0; i < Count; i++)
            if (e.ClipRectangle.IntersectsWith(Box(i))) PaintCard(g, i);
        if (Count == 0) TextRenderer.DrawText(g, "Press + to add the first step", Theme.Body, new Rectangle(0, P(36), ClientSize.Width, P(30)), Theme.Muted, TextFormatFlags.HorizontalCenter);
    }

    private void PaintPlus(Graphics g, int i)
    {
        var r = PlusBox(i);
        using (var b = new SolidBrush(_plus == i ? Theme.Accent : Theme.Surface)) g.FillEllipse(b, r);
        using (var p = new Pen(_plus == i ? Theme.Accent : Theme.Border, 1.4f)) g.DrawEllipse(p, r);
        using var cross = new Pen(_plus == i ? Color.White : Theme.Muted, P(1) * 1.5f);
        var (cx, cy, d) = (r.X + r.Width / 2f, r.Y + r.Height / 2f, r.Width / 4.4f);
        g.DrawLine(cross, cx - d, cy, cx + d, cy);
        g.DrawLine(cross, cx, cy - d, cx, cy + d);
    }

    private void PaintCard(Graphics g, int i)
    {
        var step = _plan!.Steps[i];
        var record = _run?.For(step);
        var box = Box(i);
        var on = record != null ? record.State != StepState.Skipped : step.On;
        var chosen = i == Selected;
        using (var path = Theme.Rounded(new RectangleF(box.X + 0.5f, box.Y + 0.5f, box.Width - 1, box.Height - 1), P(10)))
        {
            using (var b = new SolidBrush(chosen ? Theme.RowSelected : Theme.Surface)) g.FillPath(b, path);
            using var p = new Pen(chosen ? Theme.Accent : Theme.Border, chosen ? 1.6f : 1f);
            g.DrawPath(p, path);
        }
        var tile = new Rectangle(box.X + P(10), box.Y + (box.Height - P(36)) / 2, P(36), P(36));
        using (var path = Theme.Rounded(tile, P(8)))
        using (var b = new SolidBrush(on ? Theme.AccentTint : Theme.SurfaceSunken)) g.FillPath(b, path);
        TextRenderer.DrawText(g, Icon(step.Kind), Theme.Icon, tile, on ? Theme.Accent : Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

        var (mark, colour) = record?.State switch
        {
            StepState.Done when record!.IsUndone => (Glyph.Refresh, Theme.Warning),
            StepState.Done when record!.Added.ToArray().Any(f => f.Unchecked) => (Glyph.Check, Theme.Warning),
            StepState.Done => (Glyph.Check, Theme.Success), StepState.Failed => (Glyph.Cancel, Theme.Failure),
            StepState.Running => (step.Kind == FlowKind.Approval ? Glyph.Question : Glyph.Sync, Theme.Accent), _ => ("", Theme.Muted),
        };
        var room = P(34);
        if (mark.Length > 0) TextRenderer.DrawText(g, mark, Theme.Icon, new Rectangle(box.Right - room - P(6), box.Y, room, box.Height), colour, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        else if (!on) TextRenderer.DrawText(g, "Off", Theme.Small, new Rectangle(box.Right - room - P(10), box.Y, room, box.Height), Theme.Muted, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);

        var x = tile.Right + P(12);
        var w = box.Right - room - P(8) - x;
        var half = box.Height / 2;
        TextRenderer.DrawText(g, step.Block.Name, Theme.BodyStrong, new Rectangle(x, box.Y + P(6), w, half - P(4)), on ? Theme.Text : Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        var under = record is { Note.Length: > 0 } ? record.Note : Brief(step);
        TextRenderer.DrawText(g, under, Theme.Small, new Rectangle(x, box.Y + half, w, half - P(6)), record?.State == StepState.Failed ? Theme.Failure : Theme.Muted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if (record is { State: StepState.Running, Part: { } part })
        {
            var bar = new RectangleF(x, box.Bottom - P(6), w, P(3));
            using (var b = new SolidBrush(Theme.CellEmpty)) g.FillRectangle(b, bar);
            using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, bar.X, bar.Y, (float)(bar.Width * Math.Clamp(part, 0, 1)), bar.Height);
        }
    }

    private int PlusAt(Point p) => Editing && _plan != null ? Enumerable.Range(0, Count + 1).FirstOrDefault(i => Rectangle.Inflate(PlusBox(i), P(4), P(3)).Contains(p), -1) : -1;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        SetPlus(PlusAt(e.Location));
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); SetPlus(-1); }

    private void SetPlus(int i)
    {
        if (i == _plus) return;
        foreach (var k in new[] { _plus, i }) if (k >= 0) Invalidate(Rectangle.Inflate(PlusBox(k), 3, 3));
        _plus = i;
        Cursor = i >= 0 ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Left && PlusAt(e.Location) is var plus and >= 0) { AddRequested?.Invoke(this, (plus, new Point(PlusBox(plus).Right, PlusBox(plus).Top))); return; }
        for (var i = 0; i < Count; i++) if (Box(i).Contains(e.Location)) { Selected = i; return; }
    }

    protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); Invalidate(); }
    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Invalidate(); }
    protected override bool IsInputKey(Keys keyData) => (keyData & Keys.KeyCode) is Keys.Up or Keys.Down || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        e.Handled = true;
        switch (e.KeyCode)
        {
            case Keys.Up when e.Alt && Editing: MoveRequested?.Invoke(this, -1); break;
            case Keys.Down when e.Alt && Editing: MoveRequested?.Invoke(this, 1); break;
            case Keys.Up: Selected = Math.Max(0, Selected - 1); break;
            case Keys.Down: Selected = Math.Min(Count - 1, Selected + 1); break;
            case Keys.Space when Editing: ToggleRequested?.Invoke(this, EventArgs.Empty); break;
            case Keys.Delete when Editing: RemoveRequested?.Invoke(this, EventArgs.Empty); break;
            case Keys.Insert when Editing && _plan != null: AddRequested?.Invoke(this, (Selected + 1, new Point(PlusBox(Selected + 1).Right, PlusBox(Selected + 1).Top))); break;
            default: e.Handled = false; break;
        }
    }
}
