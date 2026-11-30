using System.Drawing;
using System.Drawing.Drawing2D;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App.Controls;

/// <summary>
/// "What's happening": one download explained live. Speed in both units with the ×8 worked out on the
/// real number, the counters that matter, a large segment map with a colour per link, and the engine's own
/// story as it happens. Refreshes twice a second; only labels whose text changed repaint.
/// </summary>
internal sealed class InspectorForm : Form
{
    private readonly TransferJob _job;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly Label _name = new() { AutoSize = false, Font = Theme.PageTitle, ForeColor = Theme.Text, AutoEllipsis = true, BackColor = Theme.Background };
    private readonly Label _state = new() { AutoSize = true, Font = Theme.Body, ForeColor = Theme.Muted, BackColor = Theme.Background };

    private readonly Label _mbps = Num(Theme.Big);
    private readonly Label _mbpsCaption = Cap("megabits per second (Mbps)");
    private readonly Label _MBs = Num(Theme.Big);
    private readonly Label _MBsCaption = Cap("megabytes per second (MB/s)");
    private readonly Label _maths = new() { AutoSize = false, Font = Theme.BodyStrong, ForeColor = Theme.Accent, BackColor = Theme.Surface };
    private readonly Label _explain = new()
    {
        AutoSize = false, Font = Theme.Small, ForeColor = Theme.Muted, BackColor = Theme.Surface,
        Text = "A byte is 8 bits. Internet plans are sold in megabits (small b, Mbps), file sizes are in megabytes " +
               "(big B, MB). So a 100 Mbps plan moves at most 12.5 MB of file every second - before overhead.",
    };

    private readonly (Label value, Label caption)[] _stats;
    private readonly SegmentMapControl _map = new() { Height = 30 };
    private readonly FlowLayoutPanel _legend = new() { AutoSize = true, WrapContents = true, BackColor = Theme.Surface };
    private readonly ListBox _story = new()
    {
        BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawVariable, BackColor = Theme.Surface, IntegralHeight = false,
        SelectionMode = SelectionMode.None, Font = Theme.Body,
    };
    private readonly Dictionary<string, int> _linkIndex = new();
    private readonly Dictionary<string, Label> _legendSpeed = new();
    private int _storyCount;

    public InspectorForm(TransferJob job)
    {
        _job = job;
        Text = "What's happening - " + job.DisplayName;
        Font = Theme.Body;
        BackColor = Theme.Background;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Size = new Size(Math.Min(760, area.Width - 40), Math.Min(820, area.Height - 40));
        MinimumSize = new Size(600, 560);
        Padding = new Padding(24, 18, 24, 20);
        AutoScroll = true;
        Theme.ApplyChrome(this, Theme.Background);                              /* short screens scroll instead of cutting the story off */
        AutoScrollMinSize = new Size(0, 780);

        _stats = new[] { Stat("connections"), Stat("links helping"), Stat("checkpoints"), Stat("done"), Stat("left") };

        // Speed card: both units side by side, the maths under them.
        var speed = new CardPanel { Dock = DockStyle.Top, Height = 196 };
        speed.Controls.AddRange(new Control[] { _MBs, _MBsCaption, _mbps, _mbpsCaption, _maths, _explain });
        speed.Resize += (_, _) =>
        {
            var w = speed.Width - 48;
            _MBs.SetBounds(24, 18, w / 2, 40); _MBsCaption.SetBounds(24, 58, w / 2, 20);
            _mbps.SetBounds(24 + w / 2, 18, w / 2, 40); _mbpsCaption.SetBounds(24 + w / 2, 58, w / 2, 20);
            _maths.SetBounds(24, 92, w, 22);
            _explain.SetBounds(24, 120, w, 56);
        };

        var stats = new CardPanel { Dock = DockStyle.Top, Height = 92 };
        foreach (var (v, c) in _stats) stats.Controls.AddRange(new Control[] { v, c });
        stats.Resize += (_, _) =>
        {
            var w = (stats.Width - 48) / _stats.Length;
            for (var i = 0; i < _stats.Length; i++)
            {
                _stats[i].value.SetBounds(24 + i * w, 16, w - 8, 32);
                _stats[i].caption.SetBounds(24 + i * w, 50, w - 8, 20);
            }
        };

        var mapCard = new CardPanel { Dock = DockStyle.Top, Height = 132 };
        var mapTitle = Title("The file, piece by piece");
        var mapNote = Cap("Each cell is 1/96 of the file, coloured by the link that carried it. The dark line is a connection writing right now.");
        mapCard.Controls.AddRange(new Control[] { mapTitle, mapNote, _map, _legend });
        mapCard.Resize += (_, _) =>
        {
            var w = mapCard.Width - 48;
            mapTitle.SetBounds(24, 14, w, 22); mapNote.SetBounds(24, 36, w, 20);
            _map.SetBounds(24, 62, w, 30);
            _legend.Location = new Point(22, 98); _legend.MaximumSize = new Size(w, 0);
        };

        var storyCard = new CardPanel { Dock = DockStyle.Fill };
        var storyTitle = Title("What VeraXfer is doing");
        storyCard.Controls.AddRange(new Control[] { storyTitle, _story });
        storyCard.Resize += (_, _) =>
        {
            storyTitle.SetBounds(24, 14, storyCard.Width - 48, 22);
            _story.SetBounds(24, 42, storyCard.Width - 48, Math.Max(40, storyCard.Height - 60));
        };
        _story.MeasureItem += (_, e) =>
        {
            var text = _story.Items[e.Index]?.ToString() ?? "";
            var size = TextRenderer.MeasureText(text, Theme.Body, new Size(_story.Width - 70, 0), TextFormatFlags.WordBreak);
            e.ItemHeight = Math.Max(22, size.Height + 8);
        };
        _story.DrawItem += DrawStoryItem;

        var head = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Theme.Background };
        head.Controls.AddRange(new Control[] { _name, _state });
        head.Resize += (_, _) => { _name.SetBounds(2, 0, head.Width - 4, 34); _state.Location = new Point(2, 36); };

        // Docked top-to-bottom: added in reverse.
        Controls.Add(storyCard);
        Controls.Add(Gap()); Controls.Add(mapCard);
        Controls.Add(Gap()); Controls.Add(stats);
        Controls.Add(Gap()); Controls.Add(speed);
        Controls.Add(head);

        _timer.Tick += (_, _) => Refresh2Hz();
        Shown += (_, _) => { Refresh2Hz(); _timer.Start(); };
        FormClosed += (_, _) => _timer.Dispose();
    }

    private static Panel Gap() => new() { Dock = DockStyle.Top, Height = 12, BackColor = Theme.Background };
    private static Label Num(Font f) => new() { AutoSize = false, Font = f, ForeColor = Theme.Text, BackColor = Theme.Surface };
    private static Label Cap(string t) => new() { AutoSize = false, Font = Theme.Small, ForeColor = Theme.Muted, BackColor = Theme.Surface, Text = t, AutoEllipsis = true };
    private static Label Title(string t) => new() { AutoSize = false, Font = Theme.Title, ForeColor = Theme.Text, BackColor = Theme.Surface, Text = t };
    private static (Label, Label) Stat(string caption) => (Num(Theme.NumbersBig), Cap(caption));

    private static void Set(Label l, string text) { if (l.Text != text) l.Text = text; }   /* unchanged text never repaints */

    private void Refresh2Hz()
    {
        var d = _job.Downloader;
        Set(_name, _job.DisplayName);
        Set(_state, _job.State switch
        {
            JobState.Running when d?.State == DownloadState.Probing => "Asking the server about the file",
            JobState.Running when d?.State == DownloadState.Verifying => "Checking the SHA-256 fingerprint",
            JobState.Running => "Downloading",
            JobState.Paused when d?.CanResume == false => "Paused - this server cannot continue part-way, so Resume starts again",
            JobState.Paused => "Paused - safe to close, Resume continues from the checkpoint",
            JobState.Completed => "Finished",
            JobState.Failed => "Stopped: " + (_job.Error ?? "failed"),
            JobState.VerificationFailed => "Verification failed",
            JobState.PartlyDelivered => "Partly delivered",
            _ => _job.State.ToString(),
        });
        if (d == null) return;

        var bps = d.State == DownloadState.Downloading ? d.Speed.Current : 0;
        if (d.State is DownloadState.Completed or DownloadState.Verifying) bps = d.AverageBytesPerSecond;
        var megabytes = bps / 1e6;
        var megabits = bps * 8 / 1e6;
        Set(_MBs, $"{megabytes:0.0} MB/s");
        Set(_mbps, $"{megabits:0.0} Mbps");
        Set(_MBsCaption, d.State == DownloadState.Downloading ? "megabytes of file per second (MB/s)" : "average, megabytes per second (MB/s)");
        Set(_maths, $"{megabytes:0.0} MB/s  ×  8 bits per byte  =  {megabits:0.0} Mbps");

        var total = d.Length ?? 0;
        var helping = Math.Max(1, d.LinkNames.Count - d.DroppedLinks.Count);
        Set(_stats[0].value, d.Connections.ToString());
        Set(_stats[1].value, helping.ToString());
        Set(_stats[2].value, d.Checkpoints.ToString());
        Set(_stats[3].value, total > 0 ? $"{100.0 * d.BytesDone / total:0}%" : Units.Size(d.BytesDone));
        Set(_stats[4].value, bps > 0 && total > d.BytesDone && d.State == DownloadState.Downloading ? Units.Duration((total - d.BytesDone) / bps) : "-");

        if (total > 0) _map.SetSegments(total, d.Segments, IndexOfLink);
        UpdateLegend(d);

        var story = d.Story;
        if (story.Count != _storyCount)
        {
            /* Follows the newest line only when you are already at the bottom: scrolling up to
               read an earlier line is never interrupted. */
            var visible = Math.Max(1, _story.ClientSize.Height / Math.Max(1, _story.ItemHeight));
            var atBottom = _story.TopIndex + visible >= _story.Items.Count - 1;
            _story.BeginUpdate();
            for (var i = _storyCount; i < story.Count; i++) _story.Items.Add($"{story[i].At:HH:mm:ss}|{story[i].Text}");
            _story.EndUpdate();
            _storyCount = story.Count;
            if (atBottom) _story.TopIndex = Math.Max(0, _story.Items.Count - 1);
        }
    }

    private void UpdateLegend(SegmentedDownloader d)
    {
        foreach (var (id, name) in d.LinkNames)
        {
            if (!_legendSpeed.TryGetValue(id, out var speed))
            {
                var swatch = new Panel { Size = new Size(12, 12), BackColor = Theme.LinkShade(IndexOfLink(id)), Margin = new Padding(2, 5, 6, 0) };
                var label = new Label { AutoSize = true, Font = Theme.BodyStrong, ForeColor = Theme.Text, Text = name, Margin = new Padding(0, 2, 6, 0), BackColor = Theme.Surface };
                speed = new Label { AutoSize = true, Font = Theme.Numbers, ForeColor = Theme.Muted, Margin = new Padding(0, 2, 18, 0), BackColor = Theme.Surface };
                _legend.Controls.AddRange(new Control[] { swatch, label, speed });
                _legendSpeed[id] = speed;
            }
            double now;
            lock (d.PerLinkSpeed) now = d.PerLinkSpeed.TryGetValue(id, out var m) ? m.Current : 0;
            var dropped = d.DroppedLinks.Contains(id);
            Set(speed, dropped ? "dropped - added no speed" : Units.Speed(now).Trim());
        }
    }

    private int IndexOfLink(string? linkId)
    {
        var key = linkId ?? "default";
        if (!_linkIndex.TryGetValue(key, out var i)) _linkIndex[key] = i = _linkIndex.Count;
        return i;
    }

    private void DrawStoryItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        var g = e.Graphics;
        using (var bg = new SolidBrush(Theme.Surface)) g.FillRectangle(bg, e.Bounds);
        var raw = _story.Items[e.Index]?.ToString() ?? "";
        var bar = raw.IndexOf('|');
        var time = bar > 0 ? raw[..bar] : "";
        var text = bar > 0 ? raw[(bar + 1)..] : raw;
        var latest = e.Index == _story.Items.Count - 1;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var dot = new SolidBrush(latest ? Theme.Accent : Theme.Border)) g.FillEllipse(dot, e.Bounds.X + 2, e.Bounds.Y + 8, 8, 8);
        TextRenderer.DrawText(g, time, Theme.Small, new Rectangle(e.Bounds.X + 16, e.Bounds.Y + 3, 60, 18), Theme.Muted, TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, text, Theme.Body, new Rectangle(e.Bounds.X + 74, e.Bounds.Y + 2, e.Bounds.Width - 76, e.Bounds.Height - 4),
            latest ? Theme.Text : Color.FromArgb(51, 65, 85), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
    }
}

/// <summary>The app mark: indigo rounded square with a down arrow split into three link-coloured lanes.</summary>
internal sealed class LogoMark : Control
{
    public LogoMark()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        Size = new Size(28, 28);
        BackColor = Theme.Sidebar;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);
        using (var path = Theme.Rounded(new RectangleF(0, 0, Width - 1, Height - 1), 7))
        using (var b = new SolidBrush(Theme.Accent)) g.FillPath(b, path);
        var s = Width / 28f;
        for (var i = 0; i < 3; i++)
        {
            using var lane = new Pen(i == 1 ? Color.White : Color.FromArgb(i == 0 ? 190 : 150, 255, 255, 255), 2.4f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            var x = (8 + i * 6) * s;
            g.DrawLine(lane, x, 6 * s, x, (i == 1 ? 18 : 14) * s);
        }
        using var arrow = new Pen(Color.White, 2.4f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(arrow, new[] { new PointF(8 * s, 16 * s), new PointF(14 * s, 22 * s), new PointF(20 * s, 16 * s) });
    }
}
