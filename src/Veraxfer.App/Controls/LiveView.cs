using System.Drawing;
using System.Drawing.Drawing2D;
using Veraxfer.Engine.Doctor;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App.Controls;

/// <summary>
/// One transfer, live: speed, the file as 96 pieces filling as bytes reach the disk (coloured by the
/// link that carried them), the disk, speed against what the link can carry, the path from server to
/// disk with the limiting stage in amber, and what VeraXfer and the PC are using. Indigo for normal,
/// amber only for the limit. The only motion is the flow along the pipe while data moves.
/// </summary>
internal sealed class LiveView : Control
{
    public const int Pieces = 96, Columns = 24, HistorySeconds = 120;
    private static readonly Color[] LinkShades = { Theme.Accent, Color.FromArgb(139, 139, 249), Color.FromArgb(100, 116, 139), Color.FromArgb(67, 56, 202) };
    private static readonly Color Amber = Color.FromArgb(239, 159, 39);
    private static readonly Color AmberTint = Color.FromArgb(250, 199, 117);
    private static readonly Color AccentSoft = Color.FromArgb(228, 226, 251);
    private static readonly Color RestOfPc = Color.FromArgb(175, 169, 236);

    private readonly TransferJob _job;
    private readonly ResourceSampler _sampler = new();
    private readonly Queue<double> _history = new();
    private readonly System.Windows.Forms.Timer _flow = new() { Interval = 66 };
    private readonly float[] _fill = new float[Pieces];
    private readonly int[] _owner = new int[Pieces];
    private readonly bool[] _active = new bool[Pieces];
    private readonly Func<string?, int> _linkIndex;
    private ResourceReading _res;
    private LiveLimitResult _limit = new(Stage.None, "", Confidence.Inferred);
    private (double Source, double Link, double Pc, double Disk) _loads;
    private double _bps, _rtt, _loss, _diskShare;
    private double? _capacity, _diskBps;
    private long _done, _total, _lastSent;
    private DateTime _lastSentAt;
    private DriveInfo? _drive;
    private volatile bool _readingDrive;
    private long _diskSize, _diskFree;
    private float _phase;
    private bool _flowing, _upload;
    private int _connections;

    /// <summary>Polite mode, when on, so the limit line can say it is the reason.</summary>
    public Veraxfer.Engine.Download.PoliteMode? Polite { get; init; }

    public LiveView(TransferJob job, Func<string?, int> linkIndex)
    {
        _job = job;
        _linkIndex = linkIndex;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
        Font = Theme.Body;
        Height = PreferredHeight;
        _flow.Tick += (_, _) => { _phase = (_phase + 1.2f) % 12f; Invalidate(PipeRect()); };
        Disposed += (_, _) => { _flow.Dispose(); _sampler.Dispose(); };
    }

    /// <summary>At least what the last painting needed: text is taller at 125% and 150%. It never shrinks, so nothing below jumps.</summary>
    public int PreferredHeight => Math.Max(_needed, (_job.Deliveries.Count > 1 ? 760 : 660) + (Batch?.Invoke().Count > 1 ? 130 : 0));
    private int _needed;

    /// <summary>The files sent together with this one (a folder upload), for the file grid.</summary>
    public Func<IReadOnlyList<TransferJob>>? Batch { get; init; }
    private IReadOnlyList<TransferJob> _batch = Array.Empty<TransferJob>();

    /// <summary>Called once a second: reads the transfer and the PC, then repaints.</summary>
    public void Sync()
    {
        var d = _job.Downloader;
        _upload = _job.Kind == JobKind.Upload || (_job.State == JobState.Delivering && d?.State == DownloadState.Completed);
        _batch = Batch?.Invoke() ?? Array.Empty<TransferJob>();
        _res = _sampler.Sample();
        if (!_upload && d != null)
        {
            _bps = d.State == DownloadState.Downloading ? d.Speed.Current : 0;
            _done = d.BytesDone;
            _total = d.Length ?? 0;
            _capacity = d.LinkCapacityBytesPerSecond;
            _diskShare = d.DiskShare;
            _diskBps = d.DiskBytesPerSecond;
            _loss = d.RetransmitRatio;
            var lat = d.LinkLatencyMs.Values.ToList();
            _rtt = lat.Count > 0 ? lat.Average() : 0;
            MapSegments(d);
            _drive ??= Drive(d.PartPath ?? d.FinalPath);
            _limit = LiveLimit.Classify(_bps, _capacity, _diskShare, _res.AppCpuOneCore, _loss, d.CanResume, _rtt > 0 ? _rtt : null,
                LiveLimit.MoreConnectionsHelped(d.Ramp.Samples));
        }
        else
        {
            /* Uploads and deliveries: the slowest server sets the pace; one connection fills the pieces in order. */
            var sent = _job.Deliveries.Count > 0 ? _job.Deliveries.Min(r => r.Succeeded ? _job.TotalBytes ?? 0 : r.BytesSent) : _job.ProgressBytes;
            var now = DateTime.UtcNow;
            if (_lastSentAt != default && now > _lastSentAt) _bps = Math.Max(0, (sent - _lastSent) / (now - _lastSentAt).TotalSeconds);
            (_lastSent, _lastSentAt) = (sent, now);
            _done = sent;
            _total = _job.TotalBytes ?? 0;
            _capacity = null;
            _diskShare = 0;
            var parallel = _job.Deliveries.Select(r => r.Parallel).FirstOrDefault(p => p != null && p.Fill.Any(f => f < 1)) ?? _job.Deliveries.Select(r => r.Parallel).FirstOrDefault(p => p != null);
            _connections = parallel?.Connections ?? (_bps > 0 ? 1 : 0);
            for (var i = 0; i < Pieces; i++)
            {
                if (parallel is { Pieces: > 0 } p)
                {
                    /* The upload's own pieces, folded onto the 96 cells. */
                    var a = i * p.Pieces / Pieces;
                    var b = Math.Max(a + 1, (i + 1) * p.Pieces / Pieces);
                    _fill[i] = (float)Enumerable.Range(a, b - a).Average(k => p.Fill[k]);
                    _owner[i] = p.Owner[a];
                    _active[i] = Enumerable.Range(a, b - a).Any(k => p.Fill[k] is > 0 and < 1);
                    continue;
                }
                var start = _total * (double)i / Pieces;
                var end = _total * (double)(i + 1) / Pieces;
                _fill[i] = _total <= 0 ? 0 : (float)Math.Clamp((_done - start) / Math.Max(1, end - start), 0, 1);
                _owner[i] = 0;
                _active[i] = _fill[i] is > 0 and < 1;
            }
            _drive ??= Drive(_job.LocalPath);
            _limit = LiveLimit.Classify(_bps, null, 0, _res.AppCpuOneCore, 0, null, null, null);
        }
        /* Polite mode holding VeraXfer back is the real limit while it lasts; say so plainly. */
        if (_bps > 0 && Polite?.Yielding == true)
            _limit = new LiveLimitResult(Stage.Link, $"Polite mode: making room for other apps ({Polite.Others * 8 / 1_000_000:0.#} Mbps).", Confidence.Tested);
        _loads = LiveLimit.Loads(_limit, _bps, _capacity, _diskShare, _res.AppCpuOneCore);
        _history.Enqueue(_bps);
        while (_history.Count > HistorySeconds) _history.Dequeue();

        /* Disk size and free space are read here, once a second, never while painting (a network drive can be slow). */
        /* Read off the window's thread: a mapped drive that has gone away can take many seconds to answer. The last
           answer is shown until the next one arrives. */
        if (_drive is { } drive && !_readingDrive)
        {
            _readingDrive = true;
            _ = Task.Run(() =>
            {
                try { return drive.IsReady ? (drive.TotalSize, drive.AvailableFreeSpace) : (0L, 0L); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (0L, 0L); }
            }).ContinueWith(t =>
            {
                _readingDrive = false;
                if (t.IsCompletedSuccessfully) (_diskSize, _diskFree) = t.Result;
            }, TaskScheduler.Default);
        }
        _flowing = _bps > 0 && SystemInformation.UIEffectsEnabled && _job.State is JobState.Running or JobState.Delivering;
        if (_flowing && !_flow.Enabled) _flow.Start();
        if (!_flowing && _flow.Enabled) _flow.Stop();
        Invalidate();
    }

    private static DriveInfo? Drive(string? path)
    {
        try { return path != null && Path.GetPathRoot(Path.GetFullPath(path)) is { Length: > 0 } root ? new DriveInfo(root) : null; }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    private void MapSegments(SegmentedDownloader d)
    {
        Array.Clear(_fill);
        Array.Fill(_owner, -1);
        Array.Clear(_active);
        var len = d.Length ?? 0;
        if (len <= 0) return;
        var cell = len / (double)Pieces;
        var done = new double[Pieces];
        foreach (var s in d.Segments)
        {
            /* Bytes from start to next are on disk; spread them over the cells they cover. */
            for (var i = (int)(s.start / cell); i < Pieces && i * cell < s.next; i++)
            {
                var a = Math.Max(s.start, i * cell);
                var b = Math.Min(s.next, (i + 1) * cell);
                if (b > a) { done[i] += b - a; _owner[i] = _linkIndex(s.link); }
                if (s.active && s.next >= i * cell && s.next < (i + 1) * cell) _active[i] = true;
            }
        }
        for (var i = 0; i < Pieces; i++) _fill[i] = (float)Math.Clamp(done[i] / cell, 0, 1);
    }

    // ---- painting ---------------------------------------------------------------------------

    private const int Pad = 20;
    private int W => Width - Pad * 2;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        /* The flow timer repaints only the pipe, 15 times a second: draw just that, not the whole view. */
        if (_pipe.Height > 0 && _pipe.Contains(e.ClipRectangle))
        {
            using (var bg = new SolidBrush(BackColor)) g.FillRectangle(bg, _pipe);
            Pipe(g, _pipe.Y);
            return;
        }
        var y = 16;
        y = Header(g, y);
        y = LimitLine(g, y);
        y = PiecesGrid(g, y + 6);
        if (_job.Deliveries.Count > 1) y = Destinations(g, y + 12);
        if (_batch.Count > 1) y = Files(g, y + 12);
        y = Disk(g, y + 14);
        y = Graph(g, y + 16);
        Pipe(g, y + 14);
        Resources(g, PipeRect().Bottom + 12);
    }

    private int Header(Graphics g, int y)
    {
        var speed = Units.MBps(_bps);
        var size = TextRenderer.MeasureText(g, speed, Theme.Big, Size.Empty, TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, speed, Theme.Big, new Point(Pad, y), Theme.Text, TextFormatFlags.NoPadding);
        var sub = _upload ? $"{Units.Mbps(_bps)} · upload" : $"{Units.Mbps(_bps)}";
        TextRenderer.DrawText(g, sub, Theme.Small, new Point(Pad + size.Width + 10, y + size.Height - 20), Theme.Muted, TextFormatFlags.NoPadding);
        var left = _bps > 0 && _total > _done ? " · " + Units.Duration((_total - _done) / _bps) + " left" : "";
        var right = _total > 0 ? $"{Units.Size(_done)} of {Units.Size(_total)}{left}" : Units.Size(_done);
        TextRenderer.DrawText(g, right, Theme.Body, new Rectangle(Pad, y + 8, W, 24), Theme.Muted, TextFormatFlags.Right | TextFormatFlags.NoPadding);
        y += size.Height + 8;
        Bar(g, new Rectangle(Pad, y, W, 6), _total > 0 ? (double)_done / _total : 0, Theme.Accent);
        return y + 14;
    }

    private int LimitLine(Graphics g, int y)
    {
        if (_limit.Stage == Stage.None) return y;
        var text = _limit.Text + _limit.Confidence switch { Confidence.Tested => "  · tested", Confidence.Suspected => "  · suspected", _ => "  · inferred" };
        var r = new Rectangle(Pad, y, W, 30);
        using (var path = Theme.Rounded(r, 9))
        using (var fill = new SolidBrush(Theme.WarningTint)) g.FillPath(fill, path);
        TextRenderer.DrawText(g, "\uE7BA", Theme.IconSmall, new Rectangle(r.X + 10, r.Y, 20, r.Height), Theme.Warning, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, text, Theme.Body, new Rectangle(r.X + 32, r.Y, r.Width - 40, r.Height), Theme.Warning,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        return y + 38;
    }

    private int PiecesGrid(Graphics g, int y)
    {
        Label(g, !_upload ? "The file, 96 pieces" : _connections > 1 ? $"The file, 96 pieces · {_connections} connections" : "The file, 96 pieces · one connection", y);
        y += 22;
        const int gap = 4, h = 18;
        var cw = (W - gap * (Columns - 1)) / (float)Columns;
        using var empty = new SolidBrush(Theme.CellEmpty);
        using var ring = new Pen(Theme.Text, 1.2f);
        for (var i = 0; i < Pieces; i++)
        {
            var r = new RectangleF(Pad + i % Columns * (cw + gap), y + i / Columns * (h + gap), cw, h);
            using (var path = Theme.Rounded(r, 4)) g.FillPath(empty, path);
            if (_fill[i] > 0)
            {
                var top = r.Bottom - r.Height * _fill[i];
                var part = new RectangleF(r.X, top, r.Width, r.Bottom - top);
                using var clip = Theme.Rounded(r, 4);
                var state = g.Save();
                g.SetClip(clip);
                using (var b = new SolidBrush(LinkShades[Math.Max(0, _owner[i]) % LinkShades.Length])) g.FillRectangle(b, part);
                g.Restore(state);
            }
            if (_active[i]) using (var path = Theme.Rounded(RectangleF.Inflate(r, -0.6f, -0.6f), 4)) g.DrawPath(ring, path);
        }
        var bottom = y + 4 * (h + gap);
        if (!_upload && _job.Downloader is { } d && d.State == DownloadState.Verifying)
            TextRenderer.DrawText(g, "Checking the SHA-256 fingerprint…", Theme.Small, new Point(Pad, bottom + 2), Theme.Muted, TextFormatFlags.NoPadding);
        return bottom + 4;
    }

    /// <summary>One cell per destination: filling while it sends, solid when verified, amber when it failed or is held.</summary>
    private int Destinations(Graphics g, int y)
    {
        var runs = _job.Deliveries;
        var done = runs.Count(r => r.Succeeded);
        var failed = runs.Count(r => r.Step == Engine.Delivery.DeliveryStep.Failed);
        Label(g, $"{runs.Count} destinations · {done} verified" + (failed > 0 ? $" · {failed} failed or held" : "") + (_job.MaxAtOnce > 0 ? $" · {_job.MaxAtOnce} at once" : ""), y);
        y += 22;
        const int size = 22, gap = 6;
        var perRow = Math.Max(1, (W + gap) / (size + gap));
        var total = Math.Max(1, _job.TotalBytes ?? 1);
        using var empty = new SolidBrush(Theme.CellEmpty);
        using var fill = new SolidBrush(Theme.Accent);
        using var warn = new Pen(Amber, 2f);
        var shown = Math.Min(runs.Count, perRow * 3);
        for (var i = 0; i < shown; i++)
        {
            var r = runs[i];
            var rect = new RectangleF(Pad + i % perRow * (size + gap), y + i / perRow * (size + gap), size, size);
            using (var path = Theme.Rounded(rect, 5)) g.FillPath(empty, path);
            var share = r.Succeeded ? 1f : (float)Math.Clamp((double)r.BytesSent / total, 0, 1);
            if (share > 0)
            {
                var state = g.Save();
                using (var clip = Theme.Rounded(rect, 5)) g.SetClip(clip);
                g.FillRectangle(fill, rect.X, rect.Bottom - rect.Height * share, rect.Width, rect.Height * share);
                g.Restore(state);
            }
            if (r.Succeeded)
                TextRenderer.DrawText(g, "\uE73E", Theme.IconSmall, Rectangle.Round(rect), Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            if (r.Step == Engine.Delivery.DeliveryStep.Failed)
                using (var path = Theme.Rounded(RectangleF.Inflate(rect, -1, -1), 5)) g.DrawPath(warn, path);
        }
        var rows = (shown + perRow - 1) / perRow;
        if (runs.Count > shown)
            TextRenderer.DrawText(g, $"+{runs.Count - shown} more", Theme.Small, new Point(Pad, y + rows * (size + gap)), Theme.Muted, TextFormatFlags.NoPadding);
        return y + rows * (size + gap) + (runs.Count > shown ? 18 : 0);
    }

    /// <summary>
    /// A folder upload: one cell per file, filling as it is sent, solid with a tick when verified, an amber ring when it
    /// failed. This file has a dark ring. Hover isn't needed: the counts are in the label.
    /// </summary>
    private int Files(Graphics g, int y)
    {
        var done = _batch.Count(j => j.State == JobState.Completed);
        var failed = _batch.Count(j => j.State is JobState.Failed or JobState.PartlyDelivered or JobState.VerificationFailed);
        var name = _job.BatchName is { Length: > 0 } n ? n + " · " : "";
        Label(g, $"{name}{_batch.Count} files · {done} done" + (failed > 0 ? $" · {failed} failed" : ""), y);
        y += 22;
        const int size = 14, gap = 4;
        var perRow = Math.Max(1, (W + gap) / (size + gap));
        var shown = Math.Min(_batch.Count, perRow * 5);
        using var empty = new SolidBrush(Theme.CellEmpty);
        using var fill = new SolidBrush(Theme.Accent);
        using var warn = new Pen(Amber, 2f);
        using var self = new Pen(Theme.Text, 1.4f);
        for (var i = 0; i < shown; i++)
        {
            var j = _batch[i];
            var rect = new RectangleF(Pad + i % perRow * (size + gap), y + i / perRow * (size + gap), size, size);
            using (var path = Theme.Rounded(rect, 3)) g.FillPath(empty, path);
            var share = j.State == JobState.Completed ? 1f
                : j.TotalBytes is > 0 && j.State == JobState.Delivering && j.Deliveries.Count > 0
                    ? (float)Math.Clamp((double)j.Deliveries.Min(r => r.Succeeded ? j.TotalBytes.Value : r.BytesSent) / j.TotalBytes.Value, 0, 1)
                    : 0f;
            if (share > 0)
            {
                var state = g.Save();
                using (var clip = Theme.Rounded(rect, 3)) g.SetClip(clip);
                g.FillRectangle(fill, rect.X, rect.Bottom - rect.Height * share, rect.Width, rect.Height * share);
                g.Restore(state);
            }
            if (j.State is JobState.Failed or JobState.PartlyDelivered or JobState.VerificationFailed)
                using (var path = Theme.Rounded(RectangleF.Inflate(rect, -1, -1), 3)) g.DrawPath(warn, path);
            else if (ReferenceEquals(j, _job))
                using (var path = Theme.Rounded(RectangleF.Inflate(rect, -0.7f, -0.7f), 3)) g.DrawPath(self, path);
        }
        var rows = (shown + perRow - 1) / perRow;
        if (_batch.Count > shown)
            TextRenderer.DrawText(g, $"+{_batch.Count - shown} more", Theme.Small, new Point(Pad, y + rows * (size + gap)), Theme.Muted, TextFormatFlags.NoPadding);
        return y + rows * (size + gap) + (_batch.Count > shown ? 18 : 0);
    }

    private int Disk(Graphics g, int y)
    {
        if (_drive is not { } drive) return y;
        var (size, free) = (_diskSize, _diskFree);
        if (size <= 0) return y;
        Label(g, $"{drive.Name.TrimEnd('\\')}  ·  {Units.Size(free)} free" + (_upload ? "  ·  reading from here" : $"  ·  {Units.Size(Math.Max(0, _total - _done))} held for the rest"), y);
        y += 22;
        var r = new Rectangle(Pad, y, W, 14);
        using (var path = Theme.Rounded(r, 5))
        using (var bg = new SolidBrush(Theme.CellEmpty)) g.FillPath(bg, path);
        var written = _upload ? 0 : _done;
        var held = _upload ? 0 : Math.Max(0, _total - _done);
        var other = Math.Max(0, size - free - written);
        float x = r.X;
        void Seg(long bytes, Brush b)
        {
            var w = (float)(r.Width * (double)bytes / size);
            if (w <= 0) return;
            g.FillRectangle(b, x, r.Y, Math.Max(w, 1.5f), r.Height);
            x += w;
        }
        var state = g.Save();
        using (var clip = Theme.Rounded(r, 5)) g.SetClip(clip);
        using (var o = new SolidBrush(Color.FromArgb(180, 178, 169))) Seg(other, o);
        using (var a = new SolidBrush(Theme.Accent)) Seg(written, a);
        using (var hb = new HatchBrush(HatchStyle.WideUpwardDiagonal, Color.FromArgb(175, 169, 236), AccentSoft)) Seg(held, hb);
        g.Restore(state);
        y += 20;
        /* The file alone, full width: on a big disk its slice is too thin to watch fill. */
        if (!_upload && _total > 0)
        {
            var z = new Rectangle(Pad, y, W, 6);
            using (var hb = new HatchBrush(HatchStyle.WideUpwardDiagonal, Color.FromArgb(175, 169, 236), AccentSoft))
            using (var p = Theme.Rounded(z, 3)) g.FillPath(hb, p);
            Bar(g, z, (double)_done / _total, Theme.Accent, drawTrack: false);
            y += 12;
        }
        return y;
    }

    private int Graph(Graphics g, int y)
    {
        Label(g, "Speed, last 2 minutes", y);
        y += 22;
        var r = new Rectangle(Pad, y, W, 110);
        var values = _history.ToArray();
        var top = Math.Max(_capacity ?? 0, values.DefaultIfEmpty(0).Max()) * 1.1;
        if (top <= 0) top = 1;
        float Y(double v) => (float)(r.Bottom - r.Height * v / top);
        if (_capacity is > 0 and var cap)
        {
            using var dash = new Pen(Theme.Border, 1.2f) { DashStyle = DashStyle.Dash };
            g.DrawLine(dash, r.X, Y(cap), r.Right, Y(cap));
            TextRenderer.DrawText(g, $"Link can carry {Units.MBps(cap)}", Theme.Small, new Rectangle(r.X, (int)Y(cap) - 20, r.Width, 18), Theme.Muted, TextFormatFlags.Right | TextFormatFlags.NoPadding);
            if (_limit.Stage != Stage.Link && values.Length > 1)
                using (var gap = new SolidBrush(Color.FromArgb(18, Amber))) g.FillRectangle(gap, r.X, Y(cap), r.Width, Math.Max(0, Y(values[^1]) - Y(cap)));
        }
        if (values.Length > 1)
        {
            var step = r.Width / (float)(HistorySeconds - 1);
            var x0 = r.Right - step * (values.Length - 1);
            var pts = values.Select((v, i) => new PointF(x0 + i * step, Y(v))).ToArray();
            using (var area = new GraphicsPath())
            {
                area.AddLines(pts);
                area.AddLine(pts[^1], new PointF(pts[^1].X, r.Bottom));
                area.AddLine(new PointF(pts[^1].X, r.Bottom), new PointF(pts[0].X, r.Bottom));
                area.CloseFigure();
                using var fill = new SolidBrush(Color.FromArgb(32, Theme.Accent));
                g.FillPath(fill, area);
            }
            using var line = new Pen(Theme.Accent, 1.8f) { LineJoin = LineJoin.Round };
            g.DrawLines(line, pts);
        }
        using (var axis = new Pen(Theme.Border)) g.DrawLine(axis, r.X, r.Bottom, r.Right, r.Bottom);
        return r.Bottom + 4;
    }

    private Rectangle _pipe;
    private Rectangle PipeRect() => _pipe;

    private void Pipe(Graphics g, int y)
    {
        _pipe = new Rectangle(0, y, Width, 96);
        var stages = _upload
            ? new[] { (Stage.Disk, "\uEDA2", "Disk", _loads.Disk), (Stage.Pc, "\uE977", "This PC", _loads.Pc), (Stage.Link, "\uE839", "Link", _loads.Link), (Stage.Source, "\uE753", "Server", _loads.Source) }
            : new[] { (Stage.Source, "\uE753", "Server", _loads.Source), (Stage.Link, "\uE839", "Link", _loads.Link), (Stage.Pc, "\uE977", "This PC", _loads.Pc), (Stage.Disk, "\uEDA2", "Disk", _loads.Disk) };
        var cy = y + 30;
        const int r = 26;
        var xs = Enumerable.Range(0, 4).Select(i => Pad + r + i * (W - 2 * r) / 3f).ToArray();
        for (var i = 0; i < 3; i++)
        {
            var hot = _limit.Stage != Stage.None && (stages[i].Item1 == _limit.Stage || stages[i + 1].Item1 == _limit.Stage);
            var load = Math.Max(stages[i].Item4, stages[i + 1].Item4);
            var thick = 4 + 8 * (float)Math.Clamp(load, 0.15, 1);
            using (var band = new Pen(hot ? AmberTint : AccentSoft, thick) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLine(band, xs[i] + r, cy, xs[i + 1] - r, cy);
            if (_flowing)
                using (var dots = new Pen(hot ? Amber : Theme.Accent, 2f) { DashPattern = new[] { 1.5f, 4.5f }, DashOffset = -_phase / 2f, StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawLine(dots, xs[i] + r + 4, cy, xs[i + 1] - r - 4, cy);
        }
        for (var i = 0; i < 4; i++)
        {
            var (stage, glyph, name, load) = stages[i];
            var hot = stage == _limit.Stage;
            var circle = new RectangleF(xs[i] - r, cy - r, 2 * r, 2 * r);
            using (var fill = new SolidBrush(Theme.Surface)) g.FillEllipse(fill, circle);
            using (var edge = new Pen(hot ? Amber : Theme.Border, hot ? 2f : 1.2f)) g.DrawEllipse(edge, circle);
            TextRenderer.DrawText(g, glyph, Theme.Icon, Rectangle.Round(circle), hot ? Color.FromArgb(186, 117, 23) : Theme.Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            var pct = stage == Stage.Source ? (hot ? "limit" : "") : $"{load * 100:0}%";
            var label = pct.Length > 0 ? $"{name} · {pct}" : name;
            TextRenderer.DrawText(g, label, Theme.Small, new Rectangle((int)xs[i] - 70, (int)(cy + r + 6), 140, 18), hot ? Theme.Warning : Theme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
        }
    }

    private void Resources(Graphics g, int y)
    {
        var rows = new (string Name, double A, double B, string Value, string Note)[]
        {
            ("Disk busy", _diskShare, 0, $"{_diskShare * 100:0}%", _diskBps is > 0 and var db ? $"writing {Units.MBps(db)}" : ""),
            ("CPU", _res.AppCpu, Math.Max(0, _res.PcCpu - _res.AppCpu), $"{_res.AppCpu * 100:0}%", $"PC {_res.PcCpu * 100:0}%"),
            ("Memory", _res.PcMemoryTotal > 0 ? (double)_res.AppMemory / _res.PcMemoryTotal : 0,
                _res.PcMemoryTotal > 0 ? Math.Max(0, _res.PcMemoryUsed - (double)_res.AppMemory / _res.PcMemoryTotal) : 0,
                Units.Size(_res.AppMemory), $"PC {_res.PcMemoryUsed * 100:0}%"),
            ("Network", _capacity is > 0 and var c ? Math.Clamp(_bps / c, 0, 1) : 0, 0,
                _rtt > 0 ? $"{_rtt:0} ms" : "-", _loss > 0 ? $"{_loss * 100:0.#}% loss" : "0% loss"),
        };
        int note = LogicalToDeviceUnits(116), value = LogicalToDeviceUnits(80);
        foreach (var row in rows)
        {
            using (var line = new Pen(Theme.Border)) g.DrawLine(line, Pad, y, Pad + W, y);
            TextRenderer.DrawText(g, row.Name, Theme.Body, new Rectangle(Pad, y, 130, 28), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            var bar = new Rectangle(Pad + 140, y + 12, Math.Max(40, W - 140 - note - value - 12), 4);
            using (var track = new SolidBrush(Theme.CellEmpty)) g.FillRectangle(track, bar);
            var aw = (float)(bar.Width * Math.Clamp(row.A, 0, 1));
            using (var a = new SolidBrush(Theme.Accent)) g.FillRectangle(a, bar.X, bar.Y, aw, bar.Height);
            using (var b = new SolidBrush(RestOfPc)) g.FillRectangle(b, bar.X + aw, bar.Y, (float)(bar.Width * Math.Clamp(row.B, 0, 1 - Math.Clamp(row.A, 0, 1))), bar.Height);
            TextRenderer.DrawText(g, row.Value, Theme.Numbers, new Rectangle(Pad + W - note - value, y, value, 28), Theme.Text, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, row.Note, Theme.Small, new Rectangle(Pad + W - note, y, note, 28), Theme.Muted, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            y += 30;
        }
        /* Legend for the two shades. */
        y += 4;
        using (var a = new SolidBrush(Theme.Accent)) g.FillRectangle(a, Pad, y + 4, 8, 8);
        TextRenderer.DrawText(g, "VeraXfer", Theme.Small, new Point(Pad + 12, y), Theme.Muted, TextFormatFlags.NoPadding);
        using (var b = new SolidBrush(RestOfPc)) g.FillRectangle(b, Pad + LogicalToDeviceUnits(80), y + 4, 8, 8);
        TextRenderer.DrawText(g, "Rest of PC", Theme.Small, new Point(Pad + LogicalToDeviceUnits(80) + 12, y), Theme.Muted, TextFormatFlags.NoPadding);
        _needed = Math.Max(_needed, y + LogicalToDeviceUnits(18) + 12);
    }

    private static void Label(Graphics g, string text, int y) =>
        TextRenderer.DrawText(g, text, Theme.Small, new Point(Pad, y), Theme.Muted, TextFormatFlags.NoPadding);

    private static void Bar(Graphics g, Rectangle r, double share, Color color, bool drawTrack = true)
    {
        if (drawTrack) using (var track = new SolidBrush(Theme.CellEmpty)) using (var p = Theme.Rounded(r, r.Height / 2f)) g.FillPath(track, p);
        var w = (int)(r.Width * Math.Clamp(share, 0, 1));
        if (w < 2) return;
        using var fill = new SolidBrush(color);
        using var path = Theme.Rounded(new Rectangle(r.X, r.Y, w, r.Height), r.Height / 2f);
        g.FillPath(fill, path);
    }
}
