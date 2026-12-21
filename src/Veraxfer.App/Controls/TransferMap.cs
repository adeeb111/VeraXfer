using System.Drawing;
using System.Drawing.Drawing2D;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App.Controls;

/// <summary>
/// One transfer, left to right: where the file comes from, the links carrying it, the file being
/// assembled and checked on this PC, and each destination's five delivery steps.
///
/// Nothing moves on its own: each read (twice a second) shows the state as it is, and only the cards
/// whose figures changed are painted again. A finished or paused transfer paints nothing.
/// </summary>
internal sealed class TransferMap : Control
{
    private const int Cells = 96, Columns = 16;
    private static readonly string[] StepGlyphs = { Glyph.Lock, Glyph.Upload, Glyph.Shield, Glyph.Folder, Glyph.Check };
    private static readonly string[] StepNames = { "Connect", "Upload", "Verify there", "Back up", "Publish" };

    private readonly TransferJob _job;
    private readonly Func<double?> _downloadLimit, _uploadLimit;
    private readonly ToolTip _tip = new() { InitialDelay = 400, ReshowDelay = 0, AutoPopDelay = 8000 };

    private readonly Dictionary<string, double> _bars = new();
    private readonly double[] _cells = new double[Cells];
    private readonly int[] _cellLink = new int[Cells];
    private readonly int[] _painted = new int[4];
    private readonly List<(Rectangle Area, string Text)> _hits = new();
    private string? _tipShown;

    private enum StepState { Waiting, Now, Done, Skipped, Failed }

    public Func<string, int> LinkIndex { get; set; } = _ => 0;

    public TransferMap(TransferJob job, Func<double?> downloadLimit, Func<double?> uploadLimit)
    {
        _job = job;
        _downloadLimit = downloadLimit;
        _uploadLimit = uploadLimit;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Background;
        Font = Theme.Body;
        Disposed += (_, _) => _tip.Dispose();
    }

    private int P(int px) => LogicalToDeviceUnits(px);
    private float P(float px) => px * DeviceDpi / 96f;

    /// <summary>Height for this many destinations, so the window can size the map.</summary>
    public int PreferredHeight => P(216) + Math.Max(0, _job.Deliveries.Count - 2) * P(46);

    /// <summary>Reads the job (twice a second); repaints only the cards whose figures changed.</summary>
    public void Sync()
    {
        var d = _job.Downloader;
        if (d != null)
        {
            KeyValuePair<string, SpeedMeter>[] meters;
            lock (d.PerLinkSpeed) meters = d.PerLinkSpeed.ToArray();
            var dropped = d.DroppedLinks;
            foreach (var (id, meter) in meters) _bars[id] = dropped.Contains(id) ? 0 : meter.Current;
            if (d.Length is long length && length > 0)
            {
                var per = (double)length / Cells;
                Array.Clear(_cells);
                foreach (var s in d.Segments)
                {
                    for (var c = (int)(s.start / per); c < Cells && c * per < s.next; c++)
                    {
                        var from = Math.Max(s.start, c * per);
                        var to = Math.Min(s.next, (c + 1) * per);
                        if (to <= from) continue;
                        _cells[c] += (to - from) / per;
                        if (s.link != null) _cellLink[c] = LinkIndex(s.link);
                    }
                }
            }
        }
        else if (_job.Kind == JobKind.Upload) _bars["upload"] = UploadSpeed();

        var cols = ColumnRects();
        for (var i = 0; i < 4; i++)
        {
            var key = ColumnKey(i);
            if (key == _painted[i]) continue;
            _painted[i] = key;
            if (cols[i].Width > 0) Invalidate(Rectangle.Ceiling(cols[i]));
        }
    }

    /// <summary>What a card shows, as one number: a card is painted again only when it changes.</summary>
    private int ColumnKey(int column)
    {
        var h = new HashCode();
        var d = _job.Downloader;
        h.Add(_job.State);
        switch (column)
        {
            case 0:
                h.Add(_job.RemoteSourceProfile?.Name);
                h.Add(d?.CanResume);
                break;
            case 1:
                foreach (var (id, v) in _bars) { h.Add(id); h.Add(Units.Speed(v)); }
                if (d != null)
                {
                    foreach (var (id, name) in d.LinkNames) { h.Add(id); h.Add(name); h.Add(d.DroppedLinks.Contains(id)); }
                    foreach (var (id, ms) in d.LinkLatencyMs) { h.Add(id); h.Add((int)ms); }
                    foreach (var s in d.Segments) if (s.active) h.Add(s.link);
                }
                h.Add(_job.Kind == JobKind.Upload ? _uploadLimit() : _downloadLimit());
                break;
            case 2:
                for (var c = 0; c < Cells; c++) { h.Add((int)(Math.Clamp(_cells[c], 0, 1) * 64)); h.Add(_cellLink[c]); }
                h.Add(d?.BytesDone);
                h.Add(d?.Length);
                h.Add(d?.State);
                h.Add(_job.Verification?.State);
                h.Add(_job.Verification?.Label);
                h.Add(_job.TotalBytes);
                break;
            default:
                foreach (var run in _job.Deliveries)
                {
                    h.Add(run.Destination.Name);
                    h.Add(run.Step);
                    h.Add(run.Skipped);
                    h.Add(run.Check);
                    h.Add(run.Attempts);
                    h.Add(run.BackupPath);
                    h.Add(run.Message);
                    h.Add(_job.TotalBytes is > 0 ? (int)(100.0 * run.BytesSent / _job.TotalBytes.Value) : 0);
                }
                break;
        }
        return h.ToHashCode();
    }

    private double _lastSent;
    private DateTime _lastSentAt = DateTime.UtcNow;
    private double _uploadSpeed;

    private double UploadSpeed()
    {
        /* Uploads have no speed meter of their own: the slowest destination's progress per second. */
        var sent = _job.Deliveries.Count == 0 ? 0 : _job.Deliveries.Min(r => (double)r.BytesSent);
        var now = DateTime.UtcNow;
        var dt = (now - _lastSentAt).TotalSeconds;
        if (dt >= 0.4)
        {
            var instant = Math.Max(0, (sent - _lastSent) / dt);
            _uploadSpeed = _uploadSpeed == 0 ? instant : 0.3 * instant + 0.7 * _uploadSpeed;
            _lastSent = sent;
            _lastSentAt = now;
        }
        return _job.State == JobState.Delivering ? _uploadSpeed : 0;
    }

    private static StepState StateOf(DeliveryRun run, int step)
    {
        var at = run.Step switch
        {
            DeliveryStep.Preflight or DeliveryStep.SkipIfPresent => 0,
            DeliveryStep.Stage => 1,
            DeliveryStep.VerifyRemote => 2,
            DeliveryStep.Backup => 3,
            DeliveryStep.Publish => 4,
            _ => -1,
        };
        if (run.Step == DeliveryStep.Done)
            return run.Skipped ? (step == 0 || step == 2 ? StepState.Done : StepState.Skipped)
                : step == 3 && run.BackupPath == null ? StepState.Skipped : StepState.Done;
        if (run.Step == DeliveryStep.Failed)
        {
            /* The step it stopped at is the last one the message talks about: mark the first not done. */
            return step == 0 && run.Attempts > 0 ? StepState.Failed : StepState.Waiting;
        }
        if (at < 0) return StepState.Waiting;
        return step < at ? (step == 3 && run.BackupPath == null ? StepState.Skipped : StepState.Done)
            : step == at ? StepState.Now : StepState.Waiting;
    }

    /// <summary>The four cards (source, links, this PC, destinations); the last is empty when nothing is delivered.</summary>
    private RectangleF[] ColumnRects()
    {
        var gap = P(10);
        var weights = new[] { 1.0, 1.3, 1.2, 1.4 };
        var hasDest = _job.Deliveries.Count > 0;
        if (!hasDest) weights[3] = 0;
        var total = weights.Sum();
        var usable = Width - gap * (hasDest ? 3 : 2);
        var x = 0f;
        var cols = new RectangleF[4];
        for (var i = 0; i < 4; i++)
        {
            var w = (float)(usable * weights[i] / total);
            cols[i] = new RectangleF(x, 0, w, Height - 1);
            if (weights[i] > 0) x += w + gap;
        }
        return cols;
    }

    // ---- drawing ---------------------------------------------------------------------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        _hits.Clear();

        const int gap = 10;
        var weights = new[] { 1.0, 1.3, 1.2, 1.4 };
        var hasDest = _job.Deliveries.Count > 0;
        if (!hasDest) weights[3] = 0;
        var total = weights.Sum();
        var usable = Width - gap * (hasDest ? 3 : 2);
        var x = 0f;
        var cols = new RectangleF[4];
        for (var i = 0; i < 4; i++)
        {
            var w = (float)(usable * weights[i] / total);
            cols[i] = new RectangleF(x, 0, w, Height - 1);
            if (weights[i] > 0) x += w + gap;
        }

        DrawSource(g, cols[0]);
        DrawLinks(g, cols[1]);
        DrawPc(g, cols[2]);
        if (hasDest) DrawDestinations(g, cols[3]);
    }

    private void Card(Graphics g, RectangleF r, string label)
    {
        using var path = Theme.Rounded(r, P(12f));
        using (var fill = new SolidBrush(Theme.Surface)) g.FillPath(fill, path);
        using (var pen = new Pen(Theme.Border)) g.DrawPath(pen, path);
        Write(g, label, Theme.Small, Theme.Muted, r.X + P(14), r.Y + P(12), r.Width - P(28));
    }

    private static void Write(Graphics g, string s, Font f, Color c, float x, float y, float w, bool right = false)
    {
        var flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | (right ? TextFormatFlags.Right : TextFormatFlags.Left);
        TextRenderer.DrawText(g, s, f, new Rectangle((int)x, (int)y, (int)Math.Max(1, w), f.Height + 2), c, flags);
    }

    private void Hit(RectangleF r, string text) => _hits.Add((Rectangle.Round(r), text));

    private void DrawSource(Graphics g, RectangleF r)
    {
        Card(g, r, "From");
        var d = _job.Downloader;
        var (glyph, name) = _job.Kind switch
        {
            JobKind.Upload => (Glyph.Folder, "This PC"),
            JobKind.RemoteFetch => (Glyph.Cloud, _job.RemoteSourceProfile?.Name ?? "Server"),
            _ => (Glyph.Globe, _job.Request?.Url.Host ?? "Web"),
        };
        Write(g, glyph, Theme.Icon, Theme.Text, r.X + P(14), r.Y + P(38), P(22));
        Write(g, name, Theme.BodyStrong, Theme.Text, r.X + P(38), r.Y + P(38), r.Width - P(52));
        if (d?.CanResume is { } canSplit)
        {
            Flag(g, r, P(66), canSplit, canSplit ? "Sends pieces" : "One piece only",
                canSplit ? "The server sends parts of the file, so several connections can share it." : "The server sends the file only in one go.");
            Flag(g, r, P(90), canSplit, canSplit ? "Can resume" : "Restarts on pause",
                canSplit ? "A stable version ID: a pause continues where it stopped." : "No reliable version ID: a pause means starting over.");
        }
    }

    private void Flag(Graphics g, RectangleF r, int y, bool ok, string text, string tip)
    {
        Write(g, ok ? Glyph.Check : Glyph.Info, Theme.IconSmall, ok ? Theme.Success : Theme.Muted, r.X + P(14), r.Y + y + P(2), P(18));
        Write(g, text, Theme.Small, Theme.Muted, r.X + P(34), r.Y + y, r.Width - P(48));
        Hit(new RectangleF(r.X + P(10), r.Y + y - P(2), r.Width - P(20), P(22)), tip);
    }

    private void DrawLinks(Graphics g, RectangleF r)
    {
        var upload = _job.Kind == JobKind.Upload;
        Card(g, r, upload ? "Sending" : "Links");
        var d = _job.Downloader;
        var lanes = upload
            ? new List<(string Id, string Name, bool Dropped)> { ("upload", "Upload", false) }
            : d == null ? new() : d.LinkNames.Select(kv => (kv.Key, kv.Value, d.DroppedLinks.Contains(kv.Key))).ToList();
        var max = Math.Max(1, _bars.Values.DefaultIfEmpty(1).Max());
        var connections = d?.Segments.Where(s => s.active).GroupBy(s => s.link ?? "default").ToDictionary(gr => gr.Key, gr => gr.Count()) ?? new();
        var y = r.Y + P(38);
        foreach (var (id, name, dropped) in lanes.Take(4))
        {
            var shown = _bars.GetValueOrDefault(id);
            var icon = upload ? Glyph.Upload : name.Contains("wi", StringComparison.OrdinalIgnoreCase) ? "\uE701" : Glyph.Globe;
            Write(g, icon, Theme.IconSmall, dropped ? Theme.Muted : Theme.Text, r.X + P(14), y + P(2), P(18));
            Write(g, name, Theme.BodyStrong, dropped ? Theme.Muted : Theme.Text, r.X + P(34), y, r.Width * 0.5f);
            var rtt = d != null && d.LinkLatencyMs.TryGetValue(id, out var ms) ? ms : (double?)null;
            var detail = dropped ? "dropped" : $"{Units.Speed(shown).Trim()}{(connections.TryGetValue(id, out var n) ? $" · {n}" : "")}{(rtt is { } lat ? $" · {lat:0} ms" : "")}";
            Write(g, detail, Theme.Small, Theme.Muted, r.X + P(14), y + P(1), r.Width - P(28), right: true);
            var bar = new RectangleF(r.X + P(14), y + P(24), r.Width - P(28), P(6));
            using (var path = Theme.Rounded(bar, P(3f))) using (var empty = new SolidBrush(Theme.CellEmpty)) g.FillPath(empty, path);
            if (shown > 0 && !dropped)
            {
                var fill = new RectangleF(bar.X, bar.Y, Math.Max(P(6), (float)(bar.Width * shown / max)), bar.Height);
                using var path = Theme.Rounded(fill, P(3f));
                using var brush = new SolidBrush(upload ? Theme.Accent : Theme.LinkShade(LinkIndex(id)));
                g.FillPath(brush, path);
            }
            Hit(new RectangleF(r.X + P(10), y - P(2), r.Width - P(20), P(34)), dropped ? $"{name} added less than 5% speed, so it was dropped."
                : (connections.TryGetValue(id, out var c) ? $"{name}: {c} connection{(c == 1 ? "" : "s")} right now" : name)
                  + (rtt is { } rt ? $", round trip {rt:0} ms." : "."));
            y += P(42);
        }
        var limit = upload ? _uploadLimit() : _downloadLimit();
        if (limit is { } mbps)
        {
            Write(g, "\uEC4A", Theme.IconSmall, Theme.Muted, r.X + P(14), r.Bottom - P(26), P(18));
            Write(g, $"Limit {mbps:0.#} Mbps", Theme.Small, Theme.Muted, r.X + P(34), r.Bottom - P(28), r.Width - P(48));
        }
    }

    private void DrawPc(Graphics g, RectangleF r)
    {
        Card(g, r, _job.Kind == JobKind.Upload ? "File" : "This PC");
        var d = _job.Downloader;
        var gridTop = r.Y + P(40);
        var inner = r.Width - P(28);
        var cell = (inner - (Columns - 1) * P(2f)) / Columns;
        var rows = Cells / Columns;
        /* Wide windows make wide cells, not tall ones: the size and the two steps below keep their room. */
        var tall = Math.Min(cell, (r.Bottom - P(30) - Theme.Small.Height - P(12) - gridTop) / rows - P(3));
        if (d?.Length is > 0)
        {
            using var empty = new SolidBrush(Theme.CellEmpty);
            for (var c = 0; c < Cells; c++)
            {
                var cx = r.X + P(14) + (c % Columns) * (cell + P(2f));
                var cy = gridTop + (c / Columns) * (tall + P(3));
                var rect = new RectangleF(cx, cy, cell, tall);
                g.FillRectangle(empty, rect);
                var f = Math.Clamp(_cells[c], 0, 1);
                if (f > 0)
                {
                    /* A part-done cell is a lighter shade of its link. */
                    using var brush = new SolidBrush(Color.FromArgb((int)(60 + 195 * f), Theme.LinkShade(_cellLink[c])));
                    g.FillRectangle(brush, rect);
                }
            }
            var done = d.BytesDone * 100.0 / d.Length.Value;
            Write(g, $"{done:0}%  ·  {Units.Size(d.BytesDone)} of {Units.Size(d.Length.Value)}", Theme.Small, Theme.Muted,
                r.X + P(14), gridTop + rows * (tall + P(3)) + P(2), inner);
        }
        else if (d != null)
        {
            Write(g, $"{Units.Size(d.BytesDone)} so far", Theme.Small, Theme.Muted, r.X + P(14), gridTop, inner);
        }
        else
        {
            Write(g, _job.DisplayName, Theme.BodyStrong, Theme.Text, r.X + P(14), gridTop, inner);
            if (_job.TotalBytes is { } size) Write(g, Units.Size(size), Theme.Small, Theme.Muted, r.X + P(14), gridTop + P(22), inner);
        }

        /* Two steps on this PC: get the file, then prove it. */
        var verifying = d?.State == DownloadState.Verifying || (_job.Kind == JobKind.Upload && _job.State == JobState.Running);
        var verified = _job.Verification?.State is Engine.Verify.VerificationState.Verified or Engine.Verify.VerificationState.WeakMatch;
        var failed = _job.State == JobState.VerificationFailed;
        var gotIt = _job.Kind == JobKind.Upload || d?.State is DownloadState.Verifying or DownloadState.Completed;
        var y = r.Bottom - P(30);
        StepIcon(g, r.X + P(14), y, Glyph.Download, gotIt ? StepState.Done : _job.State == JobState.Running ? StepState.Now : StepState.Waiting,
            _job.Kind == JobKind.Upload ? "Your file" : "Download");
        StepIcon(g, r.X + P(42), y, Glyph.Shield, failed ? StepState.Failed : verified ? StepState.Done : verifying ? StepState.Now : StepState.Waiting,
            _job.Verification?.Label ?? "Check the SHA-256");
    }

    private void DrawDestinations(Graphics g, RectangleF r)
    {
        Card(g, r, "To");
        var y = r.Y + P(38);
        for (var row = 0; row < _job.Deliveries.Count && y < r.Bottom - P(30); row++)
        {
            var run = _job.Deliveries[row];
            Write(g, "\uE968", Theme.IconSmall, Theme.Text, r.X + P(14), y + P(2), P(18));
            Write(g, run.Destination.Name, Theme.BodyStrong, Theme.Text, r.X + P(34), y, r.Width * 0.45f);
            var status = run.Step switch
            {
                DeliveryStep.Done => run.Skipped ? "already there" : run.Check == RemoteCheckLevel.Verified ? "verified" : "sent",
                DeliveryStep.Failed => "failed",
                DeliveryStep.Waiting => "waiting",
                DeliveryStep.Stage when _job.TotalBytes is > 0 => $"{100.0 * run.BytesSent / _job.TotalBytes.Value:0}%",
                _ => "working",
            };
            Write(g, status, Theme.Small, run.Step == DeliveryStep.Failed ? Theme.Failure : Theme.Muted, r.X + P(14), y + P(1), r.Width - P(28), right: true);
            for (var step = 0; step < 5; step++)
            {
                var state = StateOf(run, step);
                var tip = StepNames[step] + (state == StepState.Skipped ? " (not needed)" : "")
                          + (state is StepState.Now or StepState.Failed && run.Message.Length > 0 ? ": " + run.Message : "");
                StepIcon(g, r.X + P(14) + step * P(28), y + P(22), StepGlyphs[step], state, tip);
            }
            y += P(46);
        }
    }

    /// <summary>A step: muted when waiting, accent ring when running, green when done, red when it failed.</summary>
    private void StepIcon(Graphics g, float x, float y, string glyph, StepState state, string tip)
    {
        var box = new RectangleF(x, y, P(22), P(22));
        var (fg, bg) = state switch
        {
            StepState.Done => (Theme.Success, Theme.SuccessTint),
            StepState.Failed => (Theme.Failure, Theme.FailureTint),
            StepState.Now => (Theme.Accent, Theme.AccentTint),
            _ => (Theme.Muted, Theme.Surface),
        };
        using (var path = Theme.Rounded(box, P(6f)))
        {
            using var fill = new SolidBrush(bg);
            g.FillPath(fill, path);
            if (state == StepState.Now)
            {
                using var ring = new Pen(Theme.Accent, 1.5f);
                g.DrawPath(ring, path);
            }
        }
        var colour = state == StepState.Skipped ? Color.FromArgb(128, Theme.Muted) : fg;
        /* Done shows a tick, failed a cross: the state reads even without colour. */
        var mark = state switch { StepState.Done => Glyph.Check, StepState.Failed => Glyph.Cancel, _ => glyph };
        TextRenderer.DrawText(g, mark, Theme.IconSmall, Rectangle.Round(box), colour,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        Hit(box, tip);
    }

    // ---- hover ---------------------------------------------------------------------

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = _hits.LastOrDefault(h => h.Area.Contains(e.Location));
        var text = hit.Text;
        if (text == _tipShown) return;
        _tipShown = text;
        if (text == null) _tip.Hide(this);
        else _tip.Show(text, this, hit.Area.Left, hit.Area.Bottom + 4);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _tipShown = null;
        _tip.Hide(this);
    }
}
