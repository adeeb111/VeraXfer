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
/// Motion is only where it carries meaning, and never loops:
/// - bars glide to a new speed (ease-out, about 200 ms) instead of jumping every half second;
/// - a piece of the file fades in when it arrives;
/// - a step icon crossfades when its state changes (about 180 ms).
/// With Windows animations turned off everything snaps. The frame timer runs only while
/// something is still moving and stops as soon as it has settled.
/// </summary>
internal sealed class TransferMap : Control
{
    private const int Cells = 96, Columns = 16;
    private const double GlideMs = 200, FadeMs = 180;
    private static readonly string[] StepGlyphs = { Glyph.Lock, Glyph.Upload, Glyph.Shield, Glyph.Folder, Glyph.Check };
    private static readonly string[] StepNames = { "Connect", "Upload", "Verify there", "Back up", "Publish" };

    private readonly TransferJob _job;
    private readonly Func<double?> _downloadLimit, _uploadLimit;
    private readonly System.Windows.Forms.Timer _frame = new() { Interval = 16 };
    private readonly ToolTip _tip = new() { InitialDelay = 400, ReshowDelay = 0, AutoPopDelay = 8000 };
    private DateTime _lastFrame = DateTime.UtcNow;

    /* Shown values (what is drawn) chase target values (what is true). */
    private readonly Dictionary<string, (double Shown, double Target)> _bars = new();
    private readonly double[] _cellShown = new double[Cells], _cellTarget = new double[Cells];
    private readonly int[] _cellLink = new int[Cells];
    private readonly Dictionary<(int Row, int Step), (StepState From, StepState To, double T)> _steps = new();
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
        _frame.Tick += (_, _) => Step();
        Disposed += (_, _) => { _frame.Dispose(); _tip.Dispose(); };
    }

    /// <summary>Height for this many destinations, so the window can size the map.</summary>
    public int PreferredHeight => 216 + Math.Max(0, _job.Deliveries.Count - 2) * 46;

    private static bool Motion => SystemInformation.UIEffectsEnabled;

    /// <summary>Reads the job (twice a second) and sets new targets; the frame timer does the rest.</summary>
    public void Sync()
    {
        var d = _job.Downloader;
        if (d != null)
        {
            KeyValuePair<string, SpeedMeter>[] meters;
            lock (d.PerLinkSpeed) meters = d.PerLinkSpeed.ToArray();
            var dropped = d.DroppedLinks;
            foreach (var (id, meter) in meters)
            {
                var target = dropped.Contains(id) ? 0 : meter.Current;
                _bars[id] = _bars.TryGetValue(id, out var b) ? (b.Shown, target) : (Motion ? 0 : target, target);
            }
            if (d.Length is long length && length > 0)
            {
                var per = (double)length / Cells;
                Array.Clear(_cellTarget);
                foreach (var s in d.Segments)
                {
                    for (var c = (int)(s.start / per); c < Cells && c * per < s.next; c++)
                    {
                        var from = Math.Max(s.start, c * per);
                        var to = Math.Min(s.next, (c + 1) * per);
                        if (to <= from) continue;
                        _cellTarget[c] += (to - from) / per;
                        if (s.link != null) _cellLink[c] = LinkIndex(s.link);
                    }
                }
            }
        }
        else if (_job.Kind == JobKind.Upload)
        {
            _bars["upload"] = _bars.TryGetValue("upload", out var b) ? (b.Shown, UploadSpeed()) : (0, UploadSpeed());
        }

        for (var row = 0; row < _job.Deliveries.Count; row++)
        {
            var run = _job.Deliveries[row];
            for (var step = 0; step < 5; step++)
            {
                var state = StateOf(run, step);
                if (!_steps.TryGetValue((row, step), out var s)) _steps[(row, step)] = (state, state, 1);
                else if (s.To != state) _steps[(row, step)] = (s.To, state, Motion ? 0 : 1);
            }
        }
        if (!Motion) Settle();
        Wake();
        Invalidate();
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

    private void Wake()
    {
        if (Motion && !_frame.Enabled) { _lastFrame = DateTime.UtcNow; _frame.Start(); }
    }

    /// <summary>One frame: everything moves toward its target with an ease-out (fast start, gentle landing).</summary>
    private void Step()
    {
        var now = DateTime.UtcNow;
        var dt = Math.Min(64, (now - _lastFrame).TotalMilliseconds);
        _lastFrame = now;
        var glide = 1 - Math.Exp(-dt / (GlideMs / 3));
        var moving = false;

        foreach (var key in _bars.Keys.ToList())
        {
            var (shown, target) = _bars[key];
            var next = shown + (target - shown) * glide;
            if (Math.Abs(target - next) < Math.Max(1, target * 0.002)) next = target; else moving = true;
            _bars[key] = (next, target);
        }
        for (var c = 0; c < Cells; c++)
        {
            var diff = _cellTarget[c] - _cellShown[c];
            if (Math.Abs(diff) < 0.01) { _cellShown[c] = _cellTarget[c]; continue; }
            /* Arrivals fade in; a reset (a fresh start) snaps instead of fading backwards. */
            _cellShown[c] = diff < 0 ? _cellTarget[c] : _cellShown[c] + diff * glide;
            moving = true;
        }
        foreach (var key in _steps.Keys.ToList())
        {
            var s = _steps[key];
            if (s.T >= 1) continue;
            _steps[key] = (s.From, s.To, Math.Min(1, s.T + dt / FadeMs));
            moving = true;
        }
        if (!moving) _frame.Stop();
        Invalidate();
    }

    private void Settle()
    {
        foreach (var key in _bars.Keys.ToList()) _bars[key] = (_bars[key].Target, _bars[key].Target);
        Array.Copy(_cellTarget, _cellShown, Cells);
        foreach (var key in _steps.Keys.ToList()) _steps[key] = (_steps[key].To, _steps[key].To, 1);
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
        using var path = Theme.Rounded(r, 12);
        using (var fill = new SolidBrush(Theme.Surface)) g.FillPath(fill, path);
        using (var pen = new Pen(Theme.Border)) g.DrawPath(pen, path);
        Write(g, label, Theme.Small, Theme.Muted, r.X + 14, r.Y + 12, r.Width - 28);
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
        Write(g, glyph, Theme.Icon, Theme.Text, r.X + 14, r.Y + 38, 22);
        Write(g, name, Theme.BodyStrong, Theme.Text, r.X + 38, r.Y + 38, r.Width - 52);
        if (d?.CanResume is { } canSplit)
        {
            Flag(g, r, 66, canSplit, canSplit ? "Sends pieces" : "One piece only",
                canSplit ? "The server sends parts of the file, so several connections can share it." : "The server sends the file only in one go.");
            Flag(g, r, 90, canSplit, canSplit ? "Can resume" : "Restarts on pause",
                canSplit ? "A stable version ID: a pause continues where it stopped." : "No reliable version ID: a pause means starting over.");
        }
    }

    private void Flag(Graphics g, RectangleF r, int y, bool ok, string text, string tip)
    {
        Write(g, ok ? Glyph.Check : Glyph.Info, Theme.IconSmall, ok ? Theme.Success : Theme.Muted, r.X + 14, r.Y + y + 2, 18);
        Write(g, text, Theme.Small, Theme.Muted, r.X + 34, r.Y + y, r.Width - 48);
        Hit(new RectangleF(r.X + 10, r.Y + y - 2, r.Width - 20, 22), tip);
    }

    private void DrawLinks(Graphics g, RectangleF r)
    {
        var upload = _job.Kind == JobKind.Upload;
        Card(g, r, upload ? "Sending" : "Links");
        var d = _job.Downloader;
        var lanes = upload
            ? new List<(string Id, string Name, bool Dropped)> { ("upload", "Upload", false) }
            : d == null ? new() : d.LinkNames.Select(kv => (kv.Key, kv.Value, d.DroppedLinks.Contains(kv.Key))).ToList();
        var max = Math.Max(1, _bars.Values.Select(b => Math.Max(b.Shown, b.Target)).DefaultIfEmpty(1).Max());
        var connections = d?.Segments.Where(s => s.active).GroupBy(s => s.link ?? "default").ToDictionary(gr => gr.Key, gr => gr.Count()) ?? new();
        var y = r.Y + 38;
        foreach (var (id, name, dropped) in lanes.Take(4))
        {
            var shown = _bars.TryGetValue(id, out var b) ? b.Shown : 0;
            var icon = upload ? Glyph.Upload : name.Contains("wi", StringComparison.OrdinalIgnoreCase) ? "" : Glyph.Globe;
            Write(g, icon, Theme.IconSmall, dropped ? Theme.Muted : Theme.Text, r.X + 14, y + 2, 18);
            Write(g, name, Theme.BodyStrong, dropped ? Theme.Muted : Theme.Text, r.X + 34, y, r.Width * 0.5f);
            var rtt = d != null && d.LinkLatencyMs.TryGetValue(id, out var ms) ? ms : (double?)null;
            var detail = dropped ? "dropped" : $"{Units.Speed(shown).Trim()}{(connections.TryGetValue(id, out var n) ? $" · {n}" : "")}{(rtt is { } lat ? $" · {lat:0} ms" : "")}";
            Write(g, detail, Theme.Small, Theme.Muted, r.X + 14, y + 1, r.Width - 28, right: true);
            var bar = new RectangleF(r.X + 14, y + 24, r.Width - 28, 6);
            using (var path = Theme.Rounded(bar, 3)) using (var empty = new SolidBrush(Theme.CellEmpty)) g.FillPath(empty, path);
            if (shown > 0 && !dropped)
            {
                var fill = new RectangleF(bar.X, bar.Y, Math.Max(6, (float)(bar.Width * shown / max)), bar.Height);
                using var path = Theme.Rounded(fill, 3);
                using var brush = new SolidBrush(upload ? Theme.Accent : Theme.LinkShade(LinkIndex(id)));
                g.FillPath(brush, path);
            }
            Hit(new RectangleF(r.X + 10, y - 2, r.Width - 20, 34), dropped ? $"{name} added less than 5% speed, so it was dropped."
                : (connections.TryGetValue(id, out var c) ? $"{name}: {c} connection{(c == 1 ? "" : "s")} right now" : name)
                  + (rtt is { } rt ? $", round trip {rt:0} ms." : "."));
            y += 42;
        }
        var limit = upload ? _uploadLimit() : _downloadLimit();
        if (limit is { } mbps)
        {
            Write(g, "", Theme.IconSmall, Theme.Muted, r.X + 14, r.Bottom - 26, 18);
            Write(g, $"Limit {mbps:0.#} Mbps", Theme.Small, Theme.Muted, r.X + 34, r.Bottom - 28, r.Width - 48);
        }
    }

    private void DrawPc(Graphics g, RectangleF r)
    {
        Card(g, r, _job.Kind == JobKind.Upload ? "File" : "This PC");
        var d = _job.Downloader;
        var gridTop = r.Y + 40;
        var inner = r.Width - 28;
        var cell = (inner - (Columns - 1) * 2f) / Columns;
        var rows = Cells / Columns;
        /* Wide windows make wide cells, not tall ones: the size and the two steps below keep their room. */
        var tall = Math.Min(cell, (r.Bottom - 30 - Theme.Small.Height - 12 - gridTop) / rows - 3);
        if (d?.Length is > 0)
        {
            for (var c = 0; c < Cells; c++)
            {
                var cx = r.X + 14 + (c % Columns) * (cell + 2);
                var cy = gridTop + (c / Columns) * (tall + 3);
                var rect = new RectangleF(cx, cy, cell, tall);
                using (var empty = new SolidBrush(Theme.CellEmpty)) g.FillRectangle(empty, rect);
                var f = Math.Clamp(_cellShown[c], 0, 1);
                if (f > 0)
                {
                    /* A piece fills in by opacity: a part-done cell is a lighter shade of its link. */
                    var colour = Theme.LinkShade(_cellLink[c]);
                    using var brush = new SolidBrush(Color.FromArgb((int)(60 + 195 * f), colour));
                    g.FillRectangle(brush, rect);
                }
            }
            var done = d.BytesDone * 100.0 / d.Length.Value;
            Write(g, $"{done:0}%  ·  {Units.Size(d.BytesDone)} of {Units.Size(d.Length.Value)}", Theme.Small, Theme.Muted,
                r.X + 14, gridTop + rows * (tall + 3) + 2, inner);
        }
        else if (d != null)
        {
            Write(g, $"{Units.Size(d.BytesDone)} so far", Theme.Small, Theme.Muted, r.X + 14, gridTop, inner);
        }
        else
        {
            Write(g, _job.DisplayName, Theme.BodyStrong, Theme.Text, r.X + 14, gridTop, inner);
            if (_job.TotalBytes is { } size) Write(g, Units.Size(size), Theme.Small, Theme.Muted, r.X + 14, gridTop + 22, inner);
        }

        /* Two steps on this PC: get the file, then prove it. */
        var verifying = d?.State == DownloadState.Verifying || (_job.Kind == JobKind.Upload && _job.State == JobState.Running);
        var verified = _job.Verification?.State is Engine.Verify.VerificationState.Verified or Engine.Verify.VerificationState.WeakMatch;
        var failed = _job.State == JobState.VerificationFailed;
        var gotIt = _job.Kind == JobKind.Upload || d?.State is DownloadState.Verifying or DownloadState.Completed;
        var y = r.Bottom - 30;
        StepIcon(g, r.X + 14, y, Glyph.Download, gotIt ? StepState.Done : _job.State == JobState.Running ? StepState.Now : StepState.Waiting, 1,
            StepState.Waiting, _job.Kind == JobKind.Upload ? "Your file" : "Download");
        StepIcon(g, r.X + 42, y, Glyph.Shield, failed ? StepState.Failed : verified ? StepState.Done : verifying ? StepState.Now : StepState.Waiting, 1,
            StepState.Waiting, _job.Verification?.Label ?? "Check the SHA-256");
    }

    private void DrawDestinations(Graphics g, RectangleF r)
    {
        Card(g, r, "To");
        var y = r.Y + 38;
        for (var row = 0; row < _job.Deliveries.Count && y < r.Bottom - 30; row++)
        {
            var run = _job.Deliveries[row];
            Write(g, "", Theme.IconSmall, Theme.Text, r.X + 14, y + 2, 18);
            Write(g, run.Destination.Name, Theme.BodyStrong, Theme.Text, r.X + 34, y, r.Width * 0.45f);
            var status = run.Step switch
            {
                DeliveryStep.Done => run.Skipped ? "already there" : run.Check == RemoteCheckLevel.Verified ? "verified" : "sent",
                DeliveryStep.Failed => "failed",
                DeliveryStep.Waiting => "waiting",
                DeliveryStep.Stage when _job.TotalBytes is > 0 => $"{100.0 * run.BytesSent / _job.TotalBytes.Value:0}%",
                _ => "working",
            };
            Write(g, status, Theme.Small, run.Step == DeliveryStep.Failed ? Theme.Failure : Theme.Muted, r.X + 14, y + 1, r.Width - 28, right: true);
            for (var step = 0; step < 5; step++)
            {
                (StepState From, StepState To, double T) s = _steps.TryGetValue((row, step), out var st) ? st : (StateOf(run, step), StateOf(run, step), 1.0);
                var tip = StepNames[step] + (s.To == StepState.Skipped ? " (not needed)" : "")
                          + (s.To is StepState.Now or StepState.Failed && run.Message.Length > 0 ? ": " + run.Message : "");
                StepIcon(g, r.X + 14 + step * 28, y + 22, StepGlyphs[step], s.To, s.T, s.From, tip);
            }
            y += 46;
        }
    }

    /// <summary>A step: muted when waiting, accent ring when running, green when done, red when it failed.</summary>
    private void StepIcon(Graphics g, float x, float y, string glyph, StepState to, double t, StepState from, string tip)
    {
        var box = new RectangleF(x, y, 22, 22);
        /* Crossfade: the old state underneath, the new one fading in on top. */
        if (t < 1) DrawStepState(g, box, glyph, from, 1 - t);
        DrawStepState(g, box, glyph, to, t);
        Hit(box, tip);
    }

    private static void DrawStepState(Graphics g, RectangleF box, string glyph, StepState state, double alpha)
    {
        var a = (int)(255 * Math.Clamp(alpha, 0, 1));
        if (a == 0) return;
        var (fg, bg) = state switch
        {
            StepState.Done => (Theme.Success, Theme.SuccessTint),
            StepState.Failed => (Theme.Failure, Theme.FailureTint),
            StepState.Now => (Theme.Accent, Theme.AccentTint),
            _ => (Theme.Muted, Theme.Surface),
        };
        using (var path = Theme.Rounded(box, 6))
        {
            using var fill = new SolidBrush(Color.FromArgb(a, bg));
            g.FillPath(fill, path);
            if (state == StepState.Now)
            {
                using var ring = new Pen(Color.FromArgb(a, Theme.Accent), 1.5f);
                g.DrawPath(ring, path);
            }
        }
        var colour = state == StepState.Skipped ? Color.FromArgb(a / 2, Theme.Muted) : Color.FromArgb(a, fg);
        /* Done shows a tick, failed a cross: the state reads even without colour. */
        var mark = state switch { StepState.Done => Glyph.Check, StepState.Failed => Glyph.Cancel, _ => glyph };
        TextRenderer.DrawText(g, mark, Theme.IconSmall, Rectangle.Round(box), colour,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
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
