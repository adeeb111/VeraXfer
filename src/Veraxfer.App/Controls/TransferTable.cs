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
    private const int RowH = 44, HeadH = 30, ActionsW = 64;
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
    /// <summary>Speed of an upload, worked out by the window from bytes sent (deliveries have no meter of their own).</summary>
    public Func<TransferJob, double>? UploadSpeed { get; set; }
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
        _rows = rows;
        _filtered = filtered;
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

    private int Offset => _scroll.Visible ? _scroll.Value : 0;
    private int Usable => Width - (_scroll.Visible ? _scroll.Width : 0);

    /// <summary>Column rectangles for this width: fixed columns from the right, the name takes what is left.</summary>
    private Dictionary<Col, (float X, float W)> Columns()
    {
        var fixedCols = new List<(Col Col, float W)>
        {
            (Col.Size, 76), (Col.Progress, 168), (Col.Speed, 88), (Col.Left, 70), (Col.Conn, 48), (Col.State, 108),
        };
        const float minName = 200, icon = 44, gap = 10;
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
        map[Col.Icon] = (12, 26);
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
        var area = new Rectangle(0, HeadH + 40, Usable, 28);
        var title = _filtered ? "Nothing matches this filter" : EmptyTitle;
        TextRenderer.DrawText(g, title, Theme.Title, area, Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
        if (_filtered)
        {
            var w = TextRenderer.MeasureText("Show all", Theme.BodyStrong).Width;
            _showAll = new RectangleF((Usable - w) / 2f, area.Bottom + 8, w, 24);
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
        var bg = selected ? Theme.RowSelected : index == _hover ? Theme.SurfaceHover : Theme.Surface;
        using (var b = new SolidBrush(bg)) g.FillRectangle(b, 0, y, Usable, RowH);
        if (selected && Focused && ShowFocusCues)
            using (var focus = new Pen(Theme.Accent)) g.DrawRectangle(focus, 1, y + 1, Usable - 3, RowH - 3);
        using (var line = new Pen(Theme.RowLine)) g.DrawLine(line, 0, y + RowH - 1, Usable, y + RowH - 1);

        var d = job.Downloader;
        var (done, total) = TransferText.Progress(job);
        var up = job.Kind == JobKind.Upload || job.State == JobState.Delivering;
        var speed = job.State switch
        {
            JobState.Running when d?.State == DownloadState.Downloading => d!.Speed.Current,
            JobState.Delivering => UploadSpeed?.Invoke(job) ?? 0,
            _ => 0,
        };

        /* Direction tile: indigo down, slate up. */
        var (ix, _) = cols[Col.Icon];
        var tile = new RectangleF(ix, y + 9, 26, 26);
        using (var path = Theme.Rounded(tile, 7))
        using (var tb = new SolidBrush(up ? Theme.RowLine : Theme.AccentTint)) g.FillPath(tb, path);
        TextRenderer.DrawText(g, up ? "↑" : "↓", Theme.BodyStrong, Rectangle.Round(tile), up ? Theme.Muted : Theme.Accent,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

        var (nx, nw) = cols[Col.Name];
        TextRenderer.DrawText(g, job.DisplayName, Theme.BodyStrong, new Rectangle((int)nx, y + 5, (int)nw, 20), Theme.Text, flags);
        var detail = TransferText.Detail(job, _manager);
        TextRenderer.DrawText(g, detail, Theme.Small, new Rectangle((int)nx, y + 23, (int)nw, 17),
            TransferText.IsProblem(job) ? Theme.Failure : Theme.Muted, flags);

        void Cell(Col c, string text, Color colour, Font? font = null)
        {
            if (!cols.TryGetValue(c, out var r)) return;
            TextRenderer.DrawText(g, text, font ?? Theme.Body, new Rectangle((int)r.X, y, (int)r.W, RowH), colour,
                flags | (RightAligned(c) ? TextFormatFlags.Right : TextFormatFlags.Left));
        }

        Cell(Col.Size, total > 0 ? TransferRow.Format(total) : "", Theme.Muted);
        Cell(Col.Speed, speed > 0 ? Units.Speed(speed).Trim() : "", Theme.Text, Theme.Numbers);
        Cell(Col.Left, job.State == JobState.Completed && job.FinishedAt is { } at ? When(at) : TransferText.Left(done, total, speed), Theme.Muted);
        var conn = d != null && job.State == JobState.Running ? d.ActiveWorkers : job.State == JobState.Delivering ? job.Deliveries.Count(r => !r.Succeeded) : 0;
        Cell(Col.Conn, conn > 0 ? conn.ToString() : "", Theme.Muted);

        if (cols.TryGetValue(Col.Progress, out var pr))
        {
            var share = job.State == JobState.Completed ? 1f : total > 0 ? (float)Math.Clamp((double)done / total, 0, 1) : 0f;
            var bar = new RectangleF(pr.X, y + RowH / 2f - 3, pr.W - 44, 6);
            using (var track = Theme.Rounded(bar, 3))
            using (var tb = new SolidBrush(Theme.CellEmpty)) g.FillPath(tb, track);
            if (share > 0)
            {
                var colour = job.State switch
                {
                    JobState.Completed => Theme.Success,
                    JobState.Failed or JobState.VerificationFailed or JobState.PartlyDelivered => Color.FromArgb(240, 163, 163),
                    JobState.Paused or JobState.Queued => Color.FromArgb(148, 163, 184),
                    _ => Theme.Accent,
                };
                using var fill = Theme.Rounded(new RectangleF(bar.X, bar.Y, Math.Max(6, bar.Width * share), bar.Height), 3);
                using var fb = new SolidBrush(colour);
                g.FillPath(fb, fill);
            }
            var pct = total > 0 || job.State == JobState.Completed ? $"{share * 100:0}%" : "";
            TextRenderer.DrawText(g, pct, Theme.Small, new Rectangle((int)(bar.Right + 4), y, 40, RowH), Theme.Muted, flags | TextFormatFlags.Right);
        }

        if (cols.TryGetValue(Col.State, out var sr))
        {
            var (text, fg, pillBg) = TransferText.Pill(job);
            if (text.Length > 0)
            {
                var w = Math.Min(sr.W, TextRenderer.MeasureText(text, Theme.Tiny).Width + 18);
                var pill = new RectangleF(sr.X, y + RowH / 2f - 10, w, 20);
                using (var path = Theme.Rounded(pill, 10))
                using (var pb = new SolidBrush(pillBg)) g.FillPath(pb, path);
                TextRenderer.DrawText(g, text, Theme.Tiny, Rectangle.Round(pill), fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
        }

        /* Row actions: pause/resume and the menu. Drawn quiet; the hovered one gets a tile. */
        var (toggle, more) = ActionAreas(y);
        var toggleText = TransferActions.ToggleText(job);
        if (toggleText != null)
            ActionGlyph(g, toggle, toggleText == "Pause" ? Glyph.Pause : toggleText == "Resume" ? Glyph.Play : Glyph.Refresh, index == _hover && _hoverButton == 1);
        ActionGlyph(g, more, Glyph.More, index == _hover && _hoverButton == 2);
    }

    private static string When(DateTime at) =>
        at.Date == DateTime.Today ? at.ToString("HH:mm") : at.Year == DateTime.Today.Year ? at.ToString("MMM d") : at.ToString("yyyy-MM-dd");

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
        var right = Usable - 8f;
        var more = new RectangleF(right - 28, y + 8, 28, 28);
        var toggle = new RectangleF(more.Left - 30, y + 8, 28, 28);
        return (toggle, more);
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
        if (job != Selected)
        {
            Selected = job;
            AccessibleDescription = job.DisplayName;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
        /* Keep the chosen row in view. */
        var top = index * RowH;
        if (_scroll.Visible)
        {
            if (top < _scroll.Value) _scroll.Value = top;
            else if (top + RowH > _scroll.Value + Viewport) _scroll.Value = Math.Min(_scroll.Maximum, top + RowH - Viewport);
        }
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var row = RowAt(e.Location);
        var button = 0;
        if (row >= 0)
        {
            var (toggle, more) = ActionAreas(HeadH + row * RowH - Offset);
            button = toggle.Contains(e.Location) && TransferActions.ToggleText(_rows[row]) != null ? 1 : more.Contains(e.Location) ? 2 : 0;
        }
        Cursor = _showAll.Contains(e.Location) || button > 0 ? Cursors.Hand : Cursors.Default;
        if (row != _hover || button != _hoverButton) { _hover = row; _hoverButton = button; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != -1) { _hover = -1; _hoverButton = 0; Invalidate(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (_showAll.Contains(e.Location)) { ShowAllRequested?.Invoke(this, EventArgs.Empty); return; }
        var row = RowAt(e.Location);
        if (row < 0) return;
        Select(row);
        var job = _rows[row];
        var (toggle, more) = ActionAreas(HeadH + row * RowH - Offset);
        if (e.Button == MouseButtons.Left && toggle.Contains(e.Location) && TransferActions.ToggleText(job) != null) ToggleRequested?.Invoke(this, job);
        else if (e.Button == MouseButtons.Left && more.Contains(e.Location)) MenuRequested?.Invoke(this, (job, new Point((int)more.Left, (int)more.Bottom)));
        else if (e.Button == MouseButtons.Right) MenuRequested?.Invoke(this, (job, e.Location));
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        var row = RowAt(e.Location);
        if (row < 0) return;
        var (toggle, more) = ActionAreas(HeadH + row * RowH - Offset);
        if (!toggle.Contains(e.Location) && !more.Contains(e.Location)) OpenRequested?.Invoke(this, _rows[row]);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!_scroll.Visible) return;
        var max = Math.Max(0, _scroll.Maximum - _scroll.LargeChange + 1);
        _scroll.Value = Math.Clamp(_scroll.Value - e.Delta / 120 * RowH * 3, 0, max);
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

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
}
