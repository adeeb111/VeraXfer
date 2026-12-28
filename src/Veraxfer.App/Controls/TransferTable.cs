using System.Drawing;
using System.Drawing.Drawing2D;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App.Controls;

/// <summary>
/// The transfers as one dense, drawn table: name and a short line, size, progress, speed, time left, connections and
/// state. Only the visible rows are painted, so hundreds of transfers cost the same as ten. Columns that don't fit
/// fold away from the least important (connections, then time left, then size) instead of clipping.
/// Keyboard: arrows move, Enter opens "What's happening", Space pauses or resumes, the menu key opens the menu.
/// </summary>
internal sealed class TransferTable : Control
{
    /* Sizes at 100% display scale, grown with the screen's scale (150% makes rows 66 px, so text never clips). */
    private int RowH => Px(44);
    private int HeadH => Px(30);
    private int ActionsW => Px(64);
    private int Px(int px) => (int)Math.Round(px * DeviceDpi / 96f);
    private int _wheel;
    private readonly VScrollBar _scroll = new() { Dock = DockStyle.Right, Visible = false };
    private readonly JobManager _manager;
    private IReadOnlyList<TransferJob> _rows = Array.Empty<TransferJob>();
    private int _hover = -1;
    private int _hoverButton;
    private bool _filtered;
    private RectangleF _showAll;

    public TransferJob? Selected { get; private set; }
    public string EmptyTitle { get; set; } = "No transfers yet";
    public string EmptyHint { get; set; } = "Paste a link above, drop a file here to send it, or copy a link in your browser.";
    public event EventHandler? SelectionChanged;
    public event EventHandler<TransferJob>? OpenRequested;
    public event EventHandler<(TransferJob Job, Point At)>? MenuRequested;
    public event EventHandler<TransferJob>? ToggleRequested;
    public event EventHandler? ShowAllRequested;

    private enum Col { Icon, Name, Size, Progress, Speed, Left, Conn, State }

    public TransferTable(JobManager manager)
    {
        _manager = manager;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                 | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        BackColor = Theme.Surface;
        Font = Theme.Body;
        TabStop = true;
        AccessibleRole = AccessibleRole.Table;
        AccessibleName = "Transfers";
        _scroll.ValueChanged += (_, _) => Invalidate();
        Controls.Add(_scroll);
    }

    /// <summary>The rows to show (already filtered and ordered); keeps the selection when its transfer is still there.</summary>
    public void SetRows(IReadOnlyList<TransferJob> rows, bool filtered)
    {
        /* The same rows as before: only the ones whose figures changed are painted again. */
        if (filtered == _filtered && rows.Count == _rows.Count && rows.SequenceEqual(_rows))
        {
            RefreshRows();
            return;
        }
        _rows = rows;
        _filtered = filtered;
        _painted.Clear();
        if (Selected != null && !rows.Contains(Selected))
        {
            Selected = null;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
        if (Selected == null && rows.Count > 0)
        {
            Selected = rows[0];
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
        UpdateScroll();
        Invalidate();
    }

    /// <summary>What each row showed when it was last repainted for a change, so a row whose figures are the same is left alone.</summary>
    private readonly Dictionary<TransferJob, RowLook> _painted = new();

    /// <summary>Repaints only the visible rows whose figures changed since they were painted.</summary>
    public void RefreshRows()
    {
        if (_rows.Count == 0) return;
        var first = Offset / RowH;
        for (var i = first; i < _rows.Count; i++)
        {
            var y = HeadH + i * RowH - Offset;
            if (y > Height) break;
            var look = Look(_rows[i]);
            if (_painted.TryGetValue(_rows[i], out var was) && was == look) continue;
            /* Noted when asked for, not while painting: a paint clipped to other rows doesn't show this one. */
            _painted[_rows[i]] = look;
            InvalidateRow(i);
        }
    }

    private void InvalidateRow(int index)
    {
        if (index < 0 || index >= _rows.Count) return;
        var y = HeadH + index * RowH - Offset;
        if (y + RowH < HeadH || y > Height) return;
        Invalidate(new Rectangle(0, y, Usable, RowH));
    }

    /// <summary>Everything a row shows that can change while it is on screen.</summary>
    private readonly record struct RowLook(JobState State, string Name, string Detail, bool Problem, bool Up, long Done, long Total,
        string Speed, string Left, int Connections, string Pill, string? Toggle);

    private RowLook Look(TransferJob job)
    {
        var d = job.Downloader;
        var (done, total) = TransferText.Progress(job);
        var speed = ShownSpeed.Of(job);
        var conn = d != null && job.State == JobState.Running ? d.ActiveWorkers : job.State == JobState.Delivering ? job.Deliveries.Count(r => !r.Succeeded) : 0;
        var left = job.State == JobState.Completed ? "" : TransferText.Left(done, total, speed);
        return new RowLook(job.State, job.DisplayName, TransferText.Detail(job, _manager), TransferText.IsProblem(job),
            job.Kind == JobKind.Upload || job.State == JobState.Delivering, done, total,
            speed > 0 ? Units.Speed(speed).Trim() : "", left, conn, TransferText.Pill(job).Text, TransferActions.ToggleText(job));
    }

    /// <summary>Selects this transfer if it is in the list (a new one, say).</summary>
    public void SelectJob(TransferJob job)
    {
        var i = IndexOf(job);
        if (i >= 0) Select(i);
    }

    private int Viewport => Math.Max(0, Height - HeadH);

    private void UpdateScroll()
    {
        var content = _rows.Count * RowH;
        var need = content > Viewport;
        if (_scroll.Visible != need) _scroll.Visible = need;
        if (!need) { _scroll.Value = 0; return; }
        _scroll.Minimum = 0;
        _scroll.SmallChange = RowH;
        _scroll.LargeChange = Math.Max(1, Viewport);
        _scroll.Maximum = content;
        if (_scroll.Value > content - Viewport + 1) _scroll.Value = Math.Max(0, content - Viewport + 1);
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); UpdateScroll(); }

    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); UpdateScroll(); Invalidate(); }

    private int Offset => _scroll.Visible ? _scroll.Value : 0;
    private int Usable => Width - (_scroll.Visible ? _scroll.Width : 0);

    /// <summary>Column rectangles for this width: fixed columns from the right, the name takes what is left.</summary>
    private Dictionary<Col, (float X, float W)> Columns()
    {
        var fixedCols = new List<(Col Col, float W)>
        {
            (Col.Size, Px(76)), (Col.Progress, Px(168)), (Col.Speed, Px(88)), (Col.Left, Px(70)), (Col.Conn, Px(48)), (Col.State, Px(108)),
        };
        float minName = Px(200), icon = Px(44), gap = Px(10);
        foreach (var drop in new[] { Col.Conn, Col.Left, Col.Size, Col.Speed })
        {
            var used = icon + minName + ActionsW + fixedCols.Sum(c => c.W + gap);
            if (used <= Usable) break;
            fixedCols.RemoveAll(c => c.Col == drop);
        }
        var map = new Dictionary<Col, (float, float)>();
        float right = Usable - ActionsW;
        for (var i = fixedCols.Count - 1; i >= 0; i--)
        {
            right -= fixedCols[i].W;
            map[fixedCols[i].Col] = (right, fixedCols[i].W);
            right -= gap;
        }
        map[Col.Icon] = (Px(12), Px(26));
        map[Col.Name] = (icon, Math.Max(60, right - icon));
        return map;
    }

    private static string Header(Col c) => c switch
    {
        Col.Name => "Name", Col.Size => "Size", Col.Progress => "Progress", Col.Speed => "Speed",
        Col.Left => "Left", Col.Conn => "Conn", Col.State => "Status", _ => "",
    };

    private static bool RightAligned(Col c) => c is Col.Size or Col.Speed or Col.Left or Col.Conn;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var cols = Columns();
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;

        /* Header strip */
        using (var head = new SolidBrush(Theme.SurfaceSunken)) g.FillRectangle(head, 0, 0, Usable, HeadH);
        using (var line = new Pen(Theme.Border)) g.DrawLine(line, 0, HeadH - 1, Usable, HeadH - 1);
        foreach (var (col, (x, w)) in cols)
        {
            var text = Header(col);
            if (text.Length == 0) continue;
            TextRenderer.DrawText(g, text, Theme.Tiny, new Rectangle((int)x, 0, (int)w, HeadH), Theme.Muted,
                flags | (RightAligned(col) ? TextFormatFlags.Right : TextFormatFlags.Left));
        }

        _showAll = RectangleF.Empty;
        if (_rows.Count == 0) { PaintEmpty(g); return; }

        g.SetClip(new Rectangle(0, HeadH, Usable, Viewport));
        var first = Offset / RowH;
        for (var i = first; i < _rows.Count; i++)
        {
            var y = HeadH + i * RowH - Offset;
            if (y > Height) break;
            PaintRow(g, _rows[i], i, y, cols, flags);
        }
        g.ResetClip();
    }

    private void PaintEmpty(Graphics g)
    {
        var area = new Rectangle(0, HeadH + Px(40), Usable, Px(28));
        var title = _filtered ? "Nothing matches this filter" : EmptyTitle;
        TextRenderer.DrawText(g, title, Theme.Title, area, Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
        if (_filtered)
        {
            var w = TextRenderer.MeasureText("Show all", Theme.BodyStrong).Width;
            _showAll = new RectangleF((Usable - w) / 2f, area.Bottom + Px(8), w, Px(24));
            TextRenderer.DrawText(g, "Show all", Theme.BodyStrong, Rectangle.Round(_showAll), Theme.AccentHover, TextFormatFlags.NoPrefix);
        }
        else
        {
            TextRenderer.DrawText(g, EmptyHint, Theme.Small,
                new Rectangle(0, area.Bottom + 8, Usable, 22), Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
        }
    }

    private void PaintRow(Graphics g, TransferJob job, int index, int y, Dictionary<Col, (float X, float W)> cols, TextFormatFlags flags)
    {
        var selected = job == Selected;
        var look = Look(job);
        var bg = selected ? Theme.RowSelected : index == _hover ? Theme.SurfaceHover : Theme.Surface;
        using (var b = new SolidBrush(bg)) g.FillRectangle(b, 0, y, Usable, RowH);
        if (selected && Focused && ShowFocusCues)
            using (var focus = new Pen(Theme.Accent)) g.DrawRectangle(focus, 1, y + 1, Usable - 3, RowH - 3);
        using (var line = new Pen(Theme.RowLine)) g.DrawLine(line, 0, y + RowH - 1, Usable, y + RowH - 1);

        var (done, total, up) = (look.Done, look.Total, look.Up);

        /* Direction tile: indigo down, slate up. */
        var (ix, _) = cols[Col.Icon];
        var tile = new RectangleF(ix, y + Px(9), Px(26), Px(26));
        using (var path = Theme.Rounded(tile, 7))
        using (var tb = new SolidBrush(up ? Theme.RowLine : Theme.AccentTint)) g.FillPath(tb, path);
        TextRenderer.DrawText(g, up ? "↑" : "↓", Theme.BodyStrong, Rectangle.Round(tile), up ? Theme.Muted : Theme.Accent,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

        var (nx, nw) = cols[Col.Name];
        TextRenderer.DrawText(g, look.Name, Theme.BodyStrong, new Rectangle((int)nx, y + Px(5), (int)nw, Px(20)), Theme.Text, flags);
        /* Why it stopped may use the size's place while there is no size. */
        var dw = look.Problem && total <= 0 && cols.TryGetValue(Col.Progress, out var upTo) ? upTo.X - nx - Px(10) : nw;
        TextRenderer.DrawText(g, look.Detail, Theme.Small, new Rectangle((int)nx, y + Px(23), (int)dw, Px(17)),
            look.Problem ? Theme.Failure : Theme.Muted, flags);

        void Cell(Col c, string text, Color colour, Font? font = null)
        {
            if (!cols.TryGetValue(c, out var r)) return;
            TextRenderer.DrawText(g, text, font ?? Theme.Body, new Rectangle((int)r.X, y, (int)r.W, RowH), colour,
                flags | (RightAligned(c) ? TextFormatFlags.Right : TextFormatFlags.Left));
        }

        Cell(Col.Size, total > 0 ? TransferRow.Format(total) : "", Theme.Muted);
        Cell(Col.Speed, look.Speed, Theme.Text, Theme.Numbers);
        Cell(Col.Left, look.Left, Theme.Muted);
        Cell(Col.Conn, look.Connections > 0 ? look.Connections.ToString() : "", Theme.Muted);

        if (cols.TryGetValue(Col.Progress, out var pr))
        {
            var share = job.State == JobState.Completed ? 1f : total > 0 ? (float)Math.Clamp((double)done / total, 0, 1) : 0f;
            var plain = !look.Problem;
            var bar = new RectangleF(pr.X, y + RowH / 2f - Px(3), pr.W - Px(44), Px(6));
            if (plain)
                using (var track = Theme.Rounded(bar, 3))
                using (var tb = new SolidBrush(Theme.CellEmpty)) g.FillPath(tb, track);
            if (plain && share > 0)
            {
                var colour = job.State switch
                {
                    JobState.Completed => Theme.Success,
                    JobState.Paused or JobState.Queued => Color.FromArgb(148, 163, 184),
                    _ => Theme.Accent,
                };
                using var fill = Theme.Rounded(new RectangleF(bar.X, bar.Y, Math.Max(6, bar.Width * share), bar.Height), 3);
                using var fb = new SolidBrush(colour);
                g.FillPath(fb, fill);
            }
            var pct = total > 0 || job.State == JobState.Completed ? $"{share * 100:0}%" : "";
            TextRenderer.DrawText(g, pct, Theme.Small, new Rectangle((int)(bar.Right + 4), y, Px(40), RowH), Theme.Muted, flags | TextFormatFlags.Right);
        }

        if (cols.TryGetValue(Col.State, out var sr))
        {
            var (text, fg, pillBg) = TransferText.Pill(job);
            if (text.Length > 0)
            {
                var w = Math.Min(sr.W, TextRenderer.MeasureText(text, Theme.Tiny).Width + Px(18));
                var pill = new RectangleF(sr.X, y + RowH / 2f - Px(10), w, Px(20));
                using (var path = Theme.Rounded(pill, Px(10)))
                using (var pb = new SolidBrush(pillBg)) g.FillPath(pb, path);
                TextRenderer.DrawText(g, text, Theme.Tiny, Rectangle.Round(pill), fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
        }

        /* What puts a stopped one right stands beside the reason, with its name, instead of the bar. */
        if (look.Problem && look.Toggle is { } fix && cols.TryGetValue(Col.Progress, out var fr))
        {
            var area = FixArea(y, fr.X, fix);
            using (var path = Theme.Rounded(area, area.Height / 2))
            {
                using var fb = new SolidBrush(index == _hover && _hoverButton == 1 ? Theme.SurfaceHover : Theme.Surface);
                g.FillPath(fb, path);
                using var fp = new Pen(Theme.Border);
                g.DrawPath(fp, path);
            }
            TextRenderer.DrawText(g, Glyph.Refresh, Theme.IconSmall, new Rectangle((int)area.X + Px(8), (int)area.Y, Px(18), (int)area.Height), Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, fix, Theme.Small, new Rectangle((int)area.X + Px(28), (int)area.Y, (int)area.Width - Px(32), (int)area.Height), Theme.Text, flags);
        }

        /* Row actions: pause/resume and the menu. Drawn quiet; the hovered one gets a tile. */
        var (toggle, more) = ActionAreas(y);
        var toggleText = look.Toggle;
        if (toggleText != null && !look.Problem)
            ActionGlyph(g, toggle, toggleText == "Pause" ? Glyph.Pause : Glyph.Play, index == _hover && _hoverButton == 1);
        ActionGlyph(g, more, Glyph.More, index == _hover && _hoverButton == 2);
    }

    private static void ActionGlyph(Graphics g, RectangleF area, string glyph, bool hot)
    {
        if (hot)
        {
            using var path = Theme.Rounded(area, 7);
            using var b = new SolidBrush(Theme.CellEmpty);
            g.FillPath(b, path);
        }
        TextRenderer.DrawText(g, glyph, Theme.IconSmall, Rectangle.Round(area), hot ? Theme.Text : Theme.Muted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    private (RectangleF Toggle, RectangleF More) ActionAreas(int y)
    {
        var right = Usable - Px(8);
        var b = Px(28);
        var more = new RectangleF(right - b, y + (RowH - b) / 2f, b, b);
        var toggle = new RectangleF(more.Left - b - Px(2), more.Top, b, b);
        return (toggle, more);
    }

    private RectangleF FixArea(int y, float x, string text) =>
        new(x, y + (RowH - Px(28)) / 2f, Math.Min(Px(156), TextRenderer.MeasureText(text, Theme.Small).Width + Px(38)), Px(28));

    /// <summary>Whether this point is on the row's own button: pause and resume by the menu, or what puts a stopped one right.</summary>
    private bool OnToggle(Point p, int row, RectangleF toggle)
    {
        var job = _rows[row];
        if (TransferActions.ToggleText(job) is not { } text) return false;
        return TransferText.IsProblem(job) ? FixArea(HeadH + row * RowH - Offset, Columns()[Col.Progress].X, text).Contains(p) : toggle.Contains(p);
    }

    private int RowAt(Point p)
    {
        if (p.Y < HeadH || p.X > Usable) return -1;
        var i = (p.Y - HeadH + Offset) / RowH;
        return i < _rows.Count ? i : -1;
    }

    private void Select(int index)
    {
        if (index < 0 || index >= _rows.Count) return;
        var job = _rows[index];
        var before = Selected is { } s ? IndexOf(s) : -1;
        if (job != Selected)
        {
            Selected = job;
            AccessibleDescription = RowText(index);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            /* Screen readers hear the newly chosen row. */
            if (IsHandleCreated)
            {
                AccessibilityNotifyClients(AccessibleEvents.Focus, index);
                AccessibilityNotifyClients(AccessibleEvents.Selection, index);
            }
        }
        /* Keep the chosen row in view. */
        var top = index * RowH;
        if (_scroll.Visible)
        {
            if (top < _scroll.Value) _scroll.Value = top;
            else if (top + RowH > _scroll.Value + Viewport) _scroll.Value = Math.Min(_scroll.Maximum, top + RowH - Viewport);
        }
        /* A scroll repaints everything by itself; otherwise only the row left and the row chosen. */
        InvalidateRow(before);
        InvalidateRow(index);
    }

    /// <summary>What a screen reader says for a row: name, state, progress and speed.</summary>
    internal string RowText(int index)
    {
        if (index < 0 || index >= _rows.Count) return "";
        var j = _rows[index];
        var parts = new List<string> { j.DisplayName, TransferText.Pill(j).Text };
        if (TransferText.Progress(j) is { Total: > 0 } p) parts.Add($"{p.Done * 100.0 / p.Total:0} percent");
        if (ShownSpeed.Of(j) is > 0 and var bps) parts.Add(Units.Speed(bps).Trim());
        return string.Join(", ", parts.Where(x => !string.IsNullOrWhiteSpace(x)));
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new TableAccess(this);

    /// <summary>The list as a table of rows a screen reader can walk, each with its own name, state and place on screen.</summary>
    private sealed class TableAccess(TransferTable table) : ControlAccessibleObject(table)
    {
        public override AccessibleRole Role => AccessibleRole.Table;
        public override int GetChildCount() => table._rows.Count;
        public override AccessibleObject? GetChild(int index) => index >= 0 && index < table._rows.Count ? new RowAccess(table, index, this) : null;
        public override AccessibleObject? GetFocused() =>
            table.Selected is { } s && table.IndexOf(s) is var i and >= 0 ? GetChild(i) : null;
        public override AccessibleObject? GetSelected() => GetFocused();
    }

    private sealed class RowAccess(TransferTable table, int index, AccessibleObject parent) : AccessibleObject
    {
        public override AccessibleObject Parent => parent;
        public override AccessibleRole Role => AccessibleRole.Row;
        public override string? Name => table.RowText(index);
        public override AccessibleStates State
        {
            get
            {
                var selected = index < table._rows.Count && table._rows[index] == table.Selected;
                return AccessibleStates.Selectable | AccessibleStates.Focusable | (selected ? AccessibleStates.Selected | AccessibleStates.Focused : 0);
            }
        }
        public override Rectangle Bounds =>
            table.RectangleToScreen(new Rectangle(0, table.HeadH + index * table.RowH - table.Offset, table.Usable, table.RowH));
        public override void Select(AccessibleSelection flags) { if (flags.HasFlag(AccessibleSelection.TakeSelection) || flags.HasFlag(AccessibleSelection.TakeFocus)) table.Select(index); }
        public override void DoDefaultAction() => table.Select(index);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var row = RowAt(e.Location);
        var button = 0;
        if (row >= 0)
        {
            var (toggle, more) = ActionAreas(HeadH + row * RowH - Offset);
            button = OnToggle(e.Location, row, toggle) ? 1 : more.Contains(e.Location) ? 2 : 0;
        }
        Cursor = _showAll.Contains(e.Location) || button > 0 ? Cursors.Hand : Cursors.Default;
        if (row != _hover || button != _hoverButton)
        {
            /* Only the row left and the row entered are painted again. */
            var was = _hover;
            _hover = row;
            _hoverButton = button;
            InvalidateRow(was);
            if (row != was) InvalidateRow(row);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != -1) { var was = _hover; _hover = -1; _hoverButton = 0; InvalidateRow(was); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (_showAll.Contains(e.Location)) { ShowAllRequested?.Invoke(this, EventArgs.Empty); return; }
        var row = RowAt(e.Location);
        if (row < 0) return;
        /* Which button was pressed is decided where the row was when clicked, before selecting scrolls it into view. */
        var (toggle, more) = ActionAreas(HeadH + row * RowH - Offset);
        var onToggle = OnToggle(e.Location, row, toggle);
        Select(row);
        var job = _rows[row];
        if (e.Button == MouseButtons.Left && onToggle) ToggleRequested?.Invoke(this, job);
        else if (e.Button == MouseButtons.Left && more.Contains(e.Location))
        {
            var (_, moreNow) = ActionAreas(HeadH + row * RowH - Offset);
            MenuRequested?.Invoke(this, (job, new Point((int)moreNow.Left, (int)moreNow.Bottom)));
        }
        else if (e.Button == MouseButtons.Right) MenuRequested?.Invoke(this, (job, e.Location));
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        var row = RowAt(e.Location);
        if (row < 0) return;
        var (toggle, more) = ActionAreas(HeadH + row * RowH - Offset);
        if (!toggle.Contains(e.Location) && !more.Contains(e.Location) && !OnToggle(e.Location, row, toggle)) OpenRequested?.Invoke(this, _rows[row]);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!_scroll.Visible) return;
        var max = Math.Max(0, _scroll.Maximum - _scroll.LargeChange + 1);
        /* Touchpads send small steps (under one notch): they add up instead of being lost. */
        /* Kept in 1/120 of a pixel, so what is used is taken off exactly and nothing is lost or counted twice. */
        _wheel += e.Delta * RowH * 3;
        var pixels = _wheel / 120;
        if (pixels == 0) return;
        _wheel -= pixels * 120;
        _scroll.Value = Math.Clamp(_scroll.Value - pixels, 0, max);
    }

    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var index = Selected == null ? -1 : IndexOf(Selected);
        var page = Math.Max(1, Viewport / RowH - 1);
        switch (e.KeyCode)
        {
            case Keys.Down: Select(Math.Min(_rows.Count - 1, index + 1)); break;
            case Keys.Up: Select(Math.Max(0, index - 1)); break;
            case Keys.Home: Select(0); break;
            case Keys.End: Select(_rows.Count - 1); break;
            case Keys.PageDown: Select(Math.Min(_rows.Count - 1, index + page)); break;
            case Keys.PageUp: Select(Math.Max(0, index - page)); break;
            case Keys.Enter when Selected != null: OpenRequested?.Invoke(this, Selected); break;
            case Keys.Space when Selected != null && TransferActions.ToggleText(Selected) != null: ToggleRequested?.Invoke(this, Selected); break;
            case Keys.Apps when Selected != null:
            case Keys.F10 when e.Shift && Selected != null:
                MenuRequested?.Invoke(this, (Selected!, new Point(60, HeadH + (index + 1) * RowH - Offset)));
                break;
            default: return;
        }
        e.Handled = true;
    }

    private int IndexOf(TransferJob job)
    {
        for (var i = 0; i < _rows.Count; i++) if (_rows[i] == job) return i;
        return -1;
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); if (Selected != null) InvalidateRow(IndexOf(Selected)); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); if (Selected != null) InvalidateRow(IndexOf(Selected)); }
}
