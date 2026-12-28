using System.Drawing;
using System.Drawing.Drawing2D;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App.Controls;

/// <summary>
/// The selected transfer, beside the list: its pieces as a grid (colour = the network link that carried them), six
/// numbers, the Doctor's one line when something holds it back (the only amber on the screen), each link's speed,
/// each destination, and the checksum. Drawn, apart from three real buttons; refreshed twice a second.
/// </summary>
internal sealed class TransferDetails : Control
{
    private const int GridCols = 24, GridRows = 6;
    /* Sizes at 100% display scale, grown with the screen's scale so text never clips at 125% or 150%. */
    private int P(int px) => (int)Math.Round(px * DeviceDpi / 96f);
    private int Pad => P(16);
    private readonly JobManager _manager;
    private readonly PillButton _toggle = new() { Kind = PillKind.Secondary, Height = 34, IconGlyph = Glyph.Pause, Text = "Pause" };
    private readonly PillButton _folder = new() { Kind = PillKind.Secondary, Height = 34, IconGlyph = Glyph.Folder, Text = "Folder" };
    private readonly PillButton _more = new() { Kind = PillKind.Secondary, Height = 34, IconGlyph = Glyph.Info, Text = "What's happening", Compact = true };
    private readonly PillButton _close = new() { Kind = PillKind.Ghost, IconGlyph = Glyph.Cancel, Text = "Close details", Compact = true };
    public event EventHandler? CloseRequested;
    private readonly Dictionary<string, int> _linkIndex = new();
    private readonly float[] _fill = new float[GridCols * GridRows];
    private readonly int[] _link = new int[GridCols * GridRows];
    private TransferJob? _job;

    public TransferHandlers? Handlers { get; set; }

    public TransferDetails(JobManager manager)
    {
        _manager = manager;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
        Font = Theme.Body;
        AccessibleRole = AccessibleRole.Pane;
        AccessibleName = "Selected transfer";
        _toggle.Click += (_, _) =>
        {
            if (_job == null) return;
            TransferActions.Toggle(_manager, _job, Handlers);
            Handlers?.Changed();
            Refresh(_job);
        };
        _folder.Click += (_, _) =>
        {
            if (_job?.LocalPath is { } p && File.Exists(p)) Shell.Reveal(p);
            else if (_job?.Request?.OutputFolder is { } f && Directory.Exists(f)) Shell.OpenFolder(f);
        };
        _more.Click += (_, _) => { if (_job != null) Handlers?.Inspect(_job); };
        _close.Click += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);
        foreach (var b in new[] { _close, _toggle, _folder, _more }) { b.BackColor = Theme.Surface; Controls.Add(b); }
        LayoutButtons();
    }

    public TransferJob? Job => _job;
    private (TransferJob?, JobState) _folderCheckedFor;

    /// <summary>Show this transfer (or nothing); called on selection and twice a second while it moves.</summary>
    public void Refresh(TransferJob? job)
    {
        if (job != _job) { _job = job; _linkIndex.Clear(); }
        foreach (var b in new[] { _toggle, _folder, _more }) b.Visible = job != null;
        if (job != null)
        {
            var toggle = TransferActions.ToggleText(job);
            _toggle.Enabled = toggle != null;
            _toggle.Text = toggle ?? "Done";
            LayoutButtons();
            _toggle.IconGlyph = toggle == "Pause" ? Glyph.Pause : toggle == null ? Glyph.Check : toggle == "Resume" ? Glyph.Play : Glyph.Refresh;
            /* Asked of the disk only when the transfer or its state changes, not twice a second (a sleeping share can take seconds). */
            if (_folderCheckedFor != (job, job.State))
            {
                _folderCheckedFor = (job, job.State);
                _folder.Enabled = job.LocalPath is { } p ? File.Exists(p) : job.Request?.OutputFolder is { } f && Directory.Exists(f);
            }
            ComputeGrid(job);
        }
        /* Painted again only when something it shows has changed: a finished transfer costs nothing twice a second. */
        var look = job == null ? 0 : Fingerprint(job);
        if (look == _paintedLook && job == _paintedJob) return;
        (_paintedLook, _paintedJob) = (look, job);
        Invalidate();
    }

    private int _paintedLook;
    private TransferJob? _paintedJob;

    /// <summary>What holds it back or stopped it, whole: the list has room for the first words only.</summary>
    private static string? HeldBackBy(TransferJob job) => job.State switch
    {
        JobState.Running or JobState.Paused => job.CurrentVerdict()?.Text,
        JobState.Failed => job.CurrentVerdict()?.Text ?? job.Error,
        JobState.VerificationFailed => job.Verification?.State == Veraxfer.Engine.Verify.VerificationState.VerificationFailed
            ? "SHA-256 doesn't match. The file is kept as .part and was not delivered." : job.Error,
        _ => null,
    };

    /// <summary>Everything the panel draws for this transfer, as one number.</summary>
    private int Fingerprint(TransferJob job)
    {
        var h = new HashCode();
        h.Add(job.State);
        h.Add(job.DisplayName);
        h.Add(Route(job));
        var (done, total) = TransferText.Progress(job);
        h.Add(done);
        h.Add(total);
        foreach (var f in _fill) h.Add((int)(f * 256));
        foreach (var l in _link) h.Add(l);
        foreach (var (_, v) in Stats(job, done, total)) h.Add(v);
        h.Add(HeldBackBy(job));
        if (job.Downloader is { } d)
            foreach (var (id, bps) in ShownSpeed.LinksOf(job)) { h.Add(id); h.Add(Units.Speed(bps)); }
        foreach (var r in job.Deliveries) { h.Add(r.Step); h.Add(r.Destination.Name); h.Add(TransferText.DeliveryLine(r)); }
        h.Add(job.LocalSha256);
        h.Add(job.Request?.ExpectedSha256);
        return h.ToHashCode();
    }

    /// <summary>The six figures in the middle of the panel.</summary>
    private (string K, string V)[] Stats(TransferJob job, long done, long total)
    {
        var d = job.Downloader;
        var speed = ShownSpeed.Of(job);
        var started = d?.Started is { } s && s != default ? s : job.Added;
        /* Counts only while it runs, or up to when it stopped. Back from a restart and not started again there is no such run:
           what is left is the time it took before, and never the time since. */
        var moving = job.State is JobState.Running or JobState.Delivering;
        var elapsed = job.EarlierRuns + (job.FinishedAt is { } stopped && job.State != JobState.Queued ? stopped - started : moving ? DateTime.Now - started : TimeSpan.Zero);
        return new (string K, string V)[]
        {
            ("SPEED", speed > 0 ? Units.Speed(speed).Trim() : "—"),
            ("TIME LEFT", TransferText.Left(done, total, speed) is { Length: > 0 } left ? left : "—"),
            ("CONNECTIONS", d != null && job.State == JobState.Running ? $"{d.ActiveWorkers}" : job.State == JobState.Delivering ? $"{job.Deliveries.Count(r => !r.Succeeded)}" : "—"),
            ("RETRIES", job.AutoRetries.ToString()),
            ("ELAPSED", elapsed <= TimeSpan.Zero && !moving ? "—" : TransferText.Elapsed(elapsed)),
            ("DISK WRITE", d?.DiskBytesPerSecond is { } disk && disk > 0 ? $"{disk / 1e6:0} MB/s" : "—"),
        };
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); LayoutButtons(); }

    private void LayoutButtons()
    {
        var w = Width - Pad * 2;
        int y = Pad + P(48), gap = P(8), moreW = P(42), h = P(34);
        var both = w - moreW - gap * 2;
        /* Equal halves, unless the first one's words ("Download again") need more; the second always keeps room for its own. */
        var first = Math.Max(both / 2, Math.Min(_toggle.PreferredWidthFor(), both - _folder.PreferredWidthFor() + P(16)));
        _close.SetBounds(Width - P(38), P(8), P(30), P(30));
        _toggle.SetBounds(Pad, y, first, h);
        _folder.SetBounds(Pad + first + gap, y, both - first, h);
        _more.SetBounds(Pad + w - moreW, y, moreW, h);
    }

    private int LinkIndex(string? id)
    {
        var key = id ?? "default";
        if (!_linkIndex.TryGetValue(key, out var i)) _linkIndex[key] = i = _linkIndex.Count;
        return i;
    }

    /// <summary>Folds the file onto 144 cells: how much of each cell's bytes is done and which link carried it.</summary>
    private void ComputeGrid(TransferJob job)
    {
        Array.Clear(_fill);
        Array.Fill(_link, 0);
        var cells = _fill.Length;
        var d = job.Downloader;
        if (d is { Length: > 0 } && job.State is not JobState.Delivering)
        {
            var length = d.Length!.Value;
            var cellBytes = length / (double)cells;
            foreach (var s in d.Segments)
            {
                if (s.next <= s.start) continue;
                var li = LinkIndex(s.link);
                var c = (int)(s.start / cellBytes);
                var from = s.start;
                while (from < s.next && c < cells)
                {
                    var cellEnd = (long)((c + 1) * cellBytes);
                    var chunk = Math.Min(s.next, cellEnd) - from;
                    if (chunk > 0) { _fill[c] += (float)(chunk / cellBytes); _link[c] = li; }
                    from = Math.Max(from, cellEnd);
                    c++;
                }
            }
            for (var c = 0; c < cells; c++) _fill[c] = Math.Clamp(_fill[c], 0f, 1f);
            return;
        }
        var slowest = job.Deliveries.Where(r => !r.Succeeded).OrderBy(r => r.BytesSent).FirstOrDefault();
        if (slowest?.Parallel is { Pieces: > 0 } p)
        {
            for (var c = 0; c < cells; c++)
            {
                var a = c * p.Fill.Length / cells;
                var b = Math.Max(a + 1, (c + 1) * p.Fill.Length / cells);
                var f = 0f;
                for (var k = a; k < b && k < p.Fill.Length; k++) f += p.Fill[k];
                _fill[c] = Math.Clamp(f / (b - a), 0f, 1f);
            }
            return;
        }
        var (done, total) = TransferText.Progress(job);
        var share = job.State == JobState.Completed ? 1f : total > 0 ? (float)Math.Clamp((double)done / total, 0, 1) : 0f;
        for (var c = 0; c < cells; c++) _fill[c] = Math.Clamp(share * cells - c, 0f, 1f);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        var w = Width - Pad * 2;
        if (_job is not { } job)
        {
            TextRenderer.DrawText(g, "Select a transfer to see its details.", Theme.Small, new Rectangle(Pad, Pad + P(10), w - P(30), P(40)), Theme.Muted, flags | TextFormatFlags.WordBreak);
            return;
        }

        /* Header: direction tile, name, from → to. */
        var up = job.Kind == JobKind.Upload || job.State == JobState.Delivering;
        var tile = new RectangleF(Pad, Pad, P(36), P(36));
        using (var path = Theme.Rounded(tile, P(9)))
        using (var tb = new SolidBrush(up ? Theme.RowLine : Theme.AccentTint)) g.FillPath(tb, path);
        TextRenderer.DrawText(g, up ? "↑" : "↓", Theme.Title, Rectangle.Round(tile), up ? Theme.Muted : Theme.Accent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, job.DisplayName, Theme.Title, new Rectangle(Pad + P(46), Pad - 1, w - P(74), P(22)), Theme.Text, flags);
        TextRenderer.DrawText(g, Route(job), Theme.Small, new Rectangle(Pad + P(46), Pad + P(20), w - P(74), P(18)), Theme.Muted, flags | TextFormatFlags.PathEllipsis);

        var y = Pad + P(48) + P(34) + P(18);

        /* Pieces */
        var (done, total) = TransferText.Progress(job);
        Label(g, "PIECES", Pad, y);
        var summary = total > 0 ? $"{TransferRow.Format(done)} of {TransferRow.Format(total)}" : "";
        TextRenderer.DrawText(g, summary, Theme.Small, new Rectangle(Pad, y - 2, w, P(16)), Theme.Muted, flags | TextFormatFlags.Right);
        y += P(18);
        var cell = (w - (GridCols - 1) * 2f) / GridCols;
        using (var empty = new SolidBrush(Theme.CellEmpty))
            for (var i = 0; i < _fill.Length; i++)
            {
                var r = new RectangleF(Pad + i % GridCols * (cell + 2), y + i / GridCols * (cell + 2), cell, cell);
                g.FillRectangle(empty, r);
                if (_fill[i] <= 0) continue;
                using var b = new SolidBrush(_fill[i] >= 0.999f ? Theme.LinkShade(_link[i]) : Color.FromArgb(150, Theme.LinkShade(_link[i])));
                g.FillRectangle(b, r);
            }
        y += (int)(GridRows * (cell + 2)) + P(14);

        /* Six numbers */
        var d = job.Downloader;
        var stats = Stats(job, done, total);
        var boxW = w / 2f;
        var boxH = P(44);
        var grid = new RectangleF(Pad, y, w, boxH * 3);
        using (var path = Theme.Rounded(grid, P(8)))
        using (var pen = new Pen(Theme.Border))
        {
            g.DrawPath(pen, path);
            g.DrawLine(pen, Pad + boxW, y, Pad + boxW, y + boxH * 3);
            g.DrawLine(pen, Pad, y + boxH, Pad + w, y + boxH);
            g.DrawLine(pen, Pad, y + boxH * 2, Pad + w, y + boxH * 2);
        }
        for (var i = 0; i < stats.Length; i++)
        {
            var x = Pad + (i % 2) * boxW + P(10);
            var top = y + (i / 2) * boxH + P(6);
            Label(g, stats[i].K, (int)x, top);
            TextRenderer.DrawText(g, stats[i].V, Theme.BodyStrong, new Rectangle((int)x, top + P(14), (int)boxW - P(14), P(20)), Theme.Text, flags);
        }
        y += boxH * 3 + P(14);

        /* The Doctor, only when something is holding it back. */
        if (HeldBackBy(job) is { Length: > 0 } verdict)
        {
            var size = TextRenderer.MeasureText(g, verdict, Theme.Small, new Size(w - P(40), P(200)), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            var verdictH = Math.Min(P(96), size.Height + P(18));
            /* On a short window the Doctor's verdict is kept in view, drawn over the bottom of the figures above it. */
            if (y + verdictH > Height - Pad) y = Math.Max(P(48), Height - Pad - verdictH);
            var textRect = new Rectangle(Pad + P(30), y + P(9), w - P(40), 0);
            var box = new RectangleF(Pad, y, w, verdictH);
            using (var path = Theme.Rounded(box, P(8)))
            {
                using var b = new SolidBrush(Color.FromArgb(255, 247, 235));
                g.FillPath(b, path);
                using var p = new Pen(Color.FromArgb(251, 217, 166));
                g.DrawPath(p, path);
            }
            TextRenderer.DrawText(g, Glyph.Info, Theme.IconSmall, new Rectangle(Pad + P(8), y + P(9), P(18), P(18)), Theme.Warning, TextFormatFlags.HorizontalCenter);
            TextRenderer.DrawText(g, verdict, Theme.Small, new Rectangle(textRect.X, textRect.Y, textRect.Width, (int)box.Height - P(14)), Theme.Text,
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            y += (int)box.Height + P(14);
        }

        /* Network links, each in its colour */
        if (d != null)
        {
            var links = ShownSpeed.LinksOf(job);
            if (links.Length > 0)
            {
                Label(g, "LINKS", Pad, y);
                y += P(18);
                foreach (var (id, linkSpeed) in links)
                {
                    using (var dot = new SolidBrush(Theme.LinkShade(LinkIndex(id)))) g.FillEllipse(dot, Pad, y + P(5), P(8), P(8));
                    var name = d.LinkNames.GetValueOrDefault(id, id);
                    TextRenderer.DrawText(g, name, Theme.Small, new Rectangle(Pad + P(14), y, w - P(110), P(18)), Theme.Text, flags);
                    TextRenderer.DrawText(g, linkSpeed > 0 ? Units.Speed(linkSpeed).Trim() : "idle", Theme.Numbers, new Rectangle(Pad, y, w, P(18)), Theme.Text, flags | TextFormatFlags.Right);
                    y += P(20);
                    if (y > Height - P(40)) break;
                }
                y += P(10);
            }
        }

        /* Destinations */
        if (job.Deliveries.Count > 0 && y < Height - P(40))
        {
            Label(g, "SERVERS", Pad, y);
            y += P(18);
            foreach (var r in job.Deliveries)
            {
                var (mark, colour) = r.Step switch
                {
                    DeliveryStep.Done => ("✓", Theme.Success),
                    DeliveryStep.Failed => ("✕", Theme.Failure),
                    DeliveryStep.Waiting => ("·", Theme.Muted),
                    _ => ("›", Theme.Accent),
                };
                TextRenderer.DrawText(g, mark, Theme.BodyStrong, new Rectangle(Pad, y, P(14), P(18)), colour, flags);
                TextRenderer.DrawText(g, r.Destination.Name, Theme.Small, new Rectangle(Pad + P(16), y, P(110), P(18)), Theme.Text, flags);
                TextRenderer.DrawText(g, TransferText.DeliveryLine(r), Theme.Small, new Rectangle(Pad + P(128), y, w - P(128), P(18)), Theme.Muted, flags);
                y += P(20);
                if (y > Height - P(40)) break;
            }
            y += P(10);
        }

        /* Checksum */
        if (y < Height - P(24))
        {
            Label(g, "SHA-256", Pad, y);
            var hash = job.LocalSha256 is { Length: > 16 } h ? $"{h[..8]}…{h[^8..]}"
                : job.Request?.ExpectedSha256 is { Length: > 16 } want ? $"{want[..6]}…{want[^6..]} expected"
                : job.State == JobState.Completed ? "not checked" : "worked out when done";
            TextRenderer.DrawText(g, hash, Theme.Small, new Rectangle(Pad + P(70), y - 2, w - P(70), P(18)), Theme.Muted, flags | TextFormatFlags.Right);
        }
    }

    private static string Route(TransferJob job)
    {
        var from = job.Request?.Url.Host ?? job.RemoteSourceProfile?.Name ?? (job.LocalPath != null ? Path.GetDirectoryName(job.LocalPath) : null) ?? "";
        var to = job.Deliveries.Count switch
        {
            0 => job.LocalPath != null ? Path.GetDirectoryName(job.LocalPath) : job.Request?.OutputFolder,
            1 => job.Deliveries[0].Destination.Name,
            var n => $"{n} servers",
        };
        return string.IsNullOrEmpty(to) ? from : $"{from} → {to}";
    }

    private static void Label(Graphics g, string text, int x, int y) =>
        TextRenderer.DrawText(g, text, Theme.Tiny, new Point(x, y), Theme.Muted, TextFormatFlags.NoPrefix);
}
