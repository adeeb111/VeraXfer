using System.Drawing;
using System.Drawing.Drawing2D;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App.Controls;

/// <summary>
/// "What's happening": one download explained live. Speed in both units with the ×8 worked out on the
/// real number, the counters that matter, the transfer map (source, links, this PC, destinations), and the engine's own
/// story as it happens. Refreshes twice a second; only labels whose text changed repaint.
/// </summary>
internal sealed class InspectorForm : Form
{
    private readonly TransferJob _job;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly Label _name = new() { AutoSize = false, Font = Theme.PageTitle, ForeColor = Theme.Text, AutoEllipsis = true, BackColor = Theme.Background };
    private readonly Label _state = new() { AutoSize = true, Font = Theme.Body, ForeColor = Theme.Muted, BackColor = Theme.Background };

    private readonly TransferMap _map;
    private readonly Panel _mapHost = new() { Dock = DockStyle.Top, BackColor = Theme.Background };
    private readonly JourneyStrip _journey;
    private readonly CardPanel _liveCard = new() { Dock = DockStyle.Top };
    private readonly LiveView _live;
    private int _tick;
    private readonly ListBox _story = new()
    {
        BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawVariable, BackColor = Theme.Surface, IntegralHeight = false,
        SelectionMode = SelectionMode.None, Font = Theme.Body,
    };
    private readonly Dictionary<string, int> _linkIndex = new();
    private (DateTime At, string Text)? _lastShown;

    public InspectorForm(TransferJob job, JobManager manager)
    {
        _job = job;
        _map = new TransferMap(job, () => manager.Limiter.LimitMbps, () => manager.UploadLimiter.LimitMbps) { Dock = DockStyle.Fill, LinkIndex = IndexOfLink };
        _mapHost.Controls.Add(_map);
        _journey = new JourneyStrip(job) { Dock = DockStyle.Top };
        _live = new LiveView(job, IndexOfLink) { Dock = DockStyle.Fill, Polite = manager.Polite, Batch = () => manager.BatchOf(job) };
        _liveCard.Height = _live.PreferredHeight + _liveCard.Padding.Vertical + 8;
        _liveCard.Controls.Add(_live);
        _mapHost.Height = _map.PreferredHeight;
        Text = "What's happening - " + job.DisplayName;
        Font = Theme.Body;
        BackColor = Theme.Background;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Size = new Size(Math.Min(LogicalToDeviceUnits(880), area.Width - 40), Math.Min(LogicalToDeviceUnits(820), area.Height - 40));
        MinimumSize = new Size(Math.Min(LogicalToDeviceUnits(720), Width), Math.Min(LogicalToDeviceUnits(560), Height));
        Padding = new Padding(24, 18, 24, 20);
        AutoScroll = true;
        Theme.ApplyChrome(this, Theme.Background);                              /* short screens scroll instead of cutting the story off */
        AutoScrollMinSize = new Size(0, LogicalToDeviceUnits(1500));

        var storyCard = new CardPanel { Dock = DockStyle.Fill };
        var storyTitle = Title("What VeraXfer is doing");
        storyCard.Controls.AddRange(new Control[] { storyTitle, _story });
        storyCard.Resize += (_, _) =>
        {
            var title = LogicalToDeviceUnits(24);
            storyTitle.SetBounds(24, 14, storyCard.Width - 48, title);
            _story.SetBounds(24, title + 20, storyCard.Width - 48, Math.Max(40, storyCard.Height - title - 38));
        };
        _story.MeasureItem += (_, e) =>
        {
            var text = _story.Items[e.Index]?.ToString() ?? "";
            var size = TextRenderer.MeasureText(text, Theme.Body, new Size(_story.Width - TimeWidth - 18, 0), TextFormatFlags.WordBreak);
            e.ItemHeight = Math.Max(22, size.Height + 8);
        };
        _story.DrawItem += DrawStoryItem;
        /* Lines are measured when added: a new width measures them again, so wrapped lines are never cut off. */
        var measuredAt = 0;
        _story.Resize += (_, _) =>
        {
            if (_story.Width == measuredAt || _story.Items.Count == 0) { measuredAt = _story.Width; return; }
            measuredAt = _story.Width;
            var top = _story.TopIndex;
            var items = _story.Items.Cast<object>().ToArray();
            _story.BeginUpdate();
            _story.Items.Clear();
            _story.Items.AddRange(items);
            _story.TopIndex = Math.Min(top, Math.Max(0, items.Length - 1));
            _story.EndUpdate();
        };

        var head = new Panel { Dock = DockStyle.Top, Height = LogicalToDeviceUnits(64), BackColor = Theme.Background };
        head.Controls.AddRange(new Control[] { _name, _state });
        head.Resize += (_, _) => { _name.SetBounds(2, 0, head.Width - 4, LogicalToDeviceUnits(34)); _state.Location = new Point(2, LogicalToDeviceUnits(36)); };

        // Docked top-to-bottom: added in reverse.
        Controls.Add(storyCard);
        Controls.Add(Gap()); Controls.Add(_mapHost);
        Controls.Add(Gap()); Controls.Add(_journey);
        Controls.Add(Gap()); Controls.Add(_liveCard);
        Controls.Add(head);

        _timer.Tick += (_, _) => Refresh2Hz();
        Shown += (_, _) => { Refresh2Hz(); _timer.Start(); };
        FormClosed += (_, _) => _timer.Dispose();
    }

    private static Panel Gap() => new() { Dock = DockStyle.Top, Height = 12, BackColor = Theme.Background };
    private static Label Title(string t) => new() { AutoSize = false, Font = Theme.Title, ForeColor = Theme.Text, BackColor = Theme.Surface, Text = t };

    private static void Set(Label l, string text) { if (l.Text != text) l.Text = text; }   /* unchanged text never repaints */

    private void Refresh2Hz()
    {
        var d = _job.Downloader;
        Set(_name, _job.DisplayName);
        Set(_state, _job.State switch
        {
            JobState.Running when d?.State == DownloadState.Probing => "Asking the server about the file",
            JobState.Running when d?.State == DownloadState.Verifying => "Checking the SHA-256 fingerprint",
            JobState.Running when _job.Kind == JobKind.Upload => "Checking your file",
            JobState.Running => "Downloading",
            JobState.Paused when d?.CanResume == false => "Paused · Resume starts over",
            JobState.Paused => "Paused · safe to close, resumes from the checkpoint",
            JobState.Completed => "Finished",
            JobState.Failed => "Stopped: " + (_job.Error ?? "failed"),
            JobState.VerificationFailed => "Verification failed",
            JobState.PartlyDelivered => "Partly delivered",
            JobState.Delivering => "Delivering",
            _ => _job.State.ToString(),
        });
        _map.Sync();
        _journey.Sync();
        if (_mapHost.Height != _map.PreferredHeight) _mapHost.Height = _map.PreferredHeight;
        if (_liveCard.Height != _live.PreferredHeight + _liveCard.Padding.Vertical + 8) _liveCard.Height = _live.PreferredHeight + _liveCard.Padding.Vertical + 8;
        /* The live view reads once a second, so its CPU figures cover a whole second. */
        if (_tick++ % 2 == 0) _live.Sync();
        if (d == null) return;

        var story = d.Story;
        /* The engine keeps the last 200 lines (dropping old ones), so the count stops changing: new lines are found
           after the last one shown, not by count. */
        var from = 0;
        if (_lastShown is { } last)
        {
            var at = -1;
            for (var i = story.Count - 1; i >= 0; i--) if (story[i] == last) { at = i; break; }
            from = at >= 0 ? at + 1 : story.Count(x => x.At <= last.At) is var older ? older : 0;
        }
        if (from < story.Count)
        {
            /* Follows the newest line only when you are already at the bottom: scrolling up to
               read an earlier line is never interrupted. */
            var visible = Math.Max(1, _story.ClientSize.Height / Math.Max(1, _story.ItemHeight));
            var atBottom = _story.TopIndex + visible >= _story.Items.Count - 1;
            _story.BeginUpdate();
            for (var i = from; i < story.Count; i++) _story.Items.Add($"{story[i].At:HH:mm:ss}|{story[i].Text}");
            /* The last 200 lines, like the engine keeps: a long download never grows the list (or the re-measure on resize) without end. */
            var over = _story.Items.Count - StoryLines;
            if (over > 0)
            {
                var top = _story.TopIndex;
                for (var i = 0; i < over; i++) _story.Items.RemoveAt(0);
                if (!atBottom) _story.TopIndex = Math.Max(0, top - over);
            }
            _story.EndUpdate();
            _lastShown = story[^1];
            if (atBottom) _story.TopIndex = Math.Max(0, _story.Items.Count - 1);
        }
    }

    private const int StoryLines = 200;

    private int IndexOfLink(string? linkId)
    {
        var key = linkId ?? "default";
        if (!_linkIndex.TryGetValue(key, out var i)) _linkIndex[key] = i = _linkIndex.Count;
        return i;
    }

    private int TimeWidth => LogicalToDeviceUnits(62);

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
        TextRenderer.DrawText(g, time, Theme.Small, new Rectangle(e.Bounds.X + 16, e.Bounds.Y + 3, TimeWidth, LogicalToDeviceUnits(18)), Theme.Muted, TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, text, Theme.Body, new Rectangle(e.Bounds.X + 16 + TimeWidth, e.Bounds.Y + 2, e.Bounds.Width - 18 - TimeWidth, e.Bounds.Height - 4),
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
        /* Logo B: a check whose long stroke becomes an arrow (verified, and moving). Same shape as veraxfer.svg. */
        var s = Width / 28f;
        using var pen = new Pen(Color.White, (Width < 24 ? 3.2f : 2.6f) * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(pen, new[] { new PointF(6.5f * s, 13.5f * s), new PointF(12f * s, 20.5f * s), new PointF(21.5f * s, 7.5f * s) });
        g.DrawLines(pen, new[] { new PointF(16.5f * s, 7.2f * s), new PointF(21.8f * s, 7.2f * s), new PointF(21.8f * s, 12.5f * s) });
    }
}
