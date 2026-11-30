using System.Drawing;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Verify;

namespace Veraxfer.App.Controls;

/// <summary>
/// One transfer: name, progress line, segment map, smoothed speed, the Doctor's line and the badge.
/// Pause/resume are instant (no animation); hover tint is instant too.
/// </summary>
internal sealed class TransferRow : Panel
{
    private readonly JobManager _manager;
    private TransferJob _job;
    private readonly Label _name = new() { AutoSize = false, Font = Theme.Title, ForeColor = Theme.Text };
    private readonly Label _detail = new() { AutoSize = false, Font = Theme.Small, ForeColor = Theme.Muted };
    private readonly Label _speed = new() { AutoSize = false, Font = Theme.Numbers, ForeColor = Theme.Text, TextAlign = ContentAlignment.MiddleRight };
    private readonly Label _verdict = new() { AutoSize = false, Font = Theme.Small, ForeColor = Theme.Muted };
    private readonly Label _badge = new() { AutoSize = true, Font = Theme.Small, Padding = new Padding(6, 2, 6, 2) };
    private readonly Button _pause = new() { FlatStyle = FlatStyle.Flat, Font = Theme.Small, Width = 72, Height = 24 };
    private readonly SegmentMapControl _map = new();
    private readonly Dictionary<string, int> _linkIndex = new();
    private int _ticks;

    public TransferJob Job => _job;

    public TransferRow(JobManager manager, TransferJob job)
    {
        _manager = manager;
        _job = job;
        Height = 92;
        BackColor = Theme.Surface;
        Padding = new Padding(14, 10, 14, 10);
        _pause.FlatAppearance.BorderColor = Theme.Border;
        _pause.Click += (_, _) => TogglePause();

        Controls.AddRange(new Control[] { _name, _detail, _speed, _map, _verdict, _badge, _pause });
        Resize += (_, _) => LayoutChildren();
        MouseEnter += (_, _) => BackColor = Theme.Background;
        MouseLeave += (_, _) => BackColor = Theme.Surface;
        LayoutChildren();
        UpdateFromJob(force: true);
    }

    private void LayoutChildren()
    {
        var w = ClientSize.Width - Padding.Horizontal;
        if (w < 300) return; // not laid out yet
        var x = Padding.Left;
        _name.SetBounds(x, 8, w - 220, 22);
        _speed.SetBounds(x + w - 210, 8, 120, 22);
        _pause.SetBounds(x + w - 76, 6, 76, 24);
        _detail.SetBounds(x, 30, w - 220, 18);
        _map.SetBounds(x, 52, w, 12);
        _verdict.SetBounds(x, 68, w - 200, 18);
        _badge.Location = new Point(x + w - _badge.PreferredWidth, 67);
    }

    private void TogglePause()
    {
        var state = _job.Downloader.State;
        if (state is DownloadState.Downloading or DownloadState.Probing) _job.Pause();
        else if (state is DownloadState.Paused or DownloadState.Failed)
        {
            _manager.Resume(_job);
            _job = _manager.Jobs.FirstOrDefault(j => j.Request == _job.Request) ?? _job;
        }
        UpdateFromJob(force: true);
    }

    /// <summary>Called at 10 Hz by the view while transfers are active. Speed text changes at 2 Hz.</summary>
    public void UpdateFromJob(bool force = false)
    {
        var d = _job.Downloader;
        _ticks++;

        _name.Text = _job.DisplayName;
        var done = d.Segments.Sum(s => s.next - s.start);
        var total = d.Length ?? 0;
        _detail.Text = total > 0
            ? $"{Format(done)} of {Format(total)}{Eta(done, total, d.Speed.Current)}"
            : StateText(d.State);

        if (force || _ticks % 5 == 0)
            _speed.Text = d.State == DownloadState.Downloading ? $"{d.Speed.Current / 1_048_576,6:0.0} MB/s" : "";

        if (total > 0)
            _map.SetSegments(total, d.Segments, IndexOfLink);

        var verdict = _job.CurrentVerdict();
        _verdict.Text = verdict?.ToString() ?? d.Error ?? "";
        _verdict.ForeColor = d.State == DownloadState.Failed ? Theme.Failure : Theme.Muted;

        SetBadge(d);
        _pause.Text = d.State is DownloadState.Paused or DownloadState.Failed ? "Resume" : "Pause";
        _pause.Visible = d.State is not (DownloadState.Completed or DownloadState.VerificationFailed or DownloadState.Verifying);
        LayoutChildren();
    }

    private void SetBadge(SegmentedDownloader d)
    {
        var v = d.Verification;
        (string text, Color color) = d.State switch
        {
            DownloadState.VerificationFailed => ("Verification failed", Theme.Failure),
            DownloadState.Completed when v?.State == VerificationState.Verified => ("Verified", Theme.Accent),
            DownloadState.Completed when v?.State == VerificationState.WeakMatch => ("Weaker match", Theme.Warning),
            DownloadState.Completed => ("Not checked", Theme.Muted),
            DownloadState.Verifying => ("Verifying…", Theme.Muted),
            _ => ("", Theme.Muted),
        };
        _badge.Text = text;
        _badge.ForeColor = color;
        _badge.Visible = text.Length > 0;
    }

    private int IndexOfLink(string? linkId)
    {
        var key = linkId ?? "default";
        if (!_linkIndex.TryGetValue(key, out var i)) _linkIndex[key] = i = _linkIndex.Count;
        return i;
    }

    private static string StateText(DownloadState s) => s switch
    {
        DownloadState.Queued => "Waiting in queue",
        DownloadState.Probing => "Connecting",
        DownloadState.Paused => "Paused",
        DownloadState.Failed => "Failed",
        _ => s.ToString(),
    };

    private static string Eta(long done, long total, double bps)
    {
        if (bps <= 0 || done >= total) return "";
        var seconds = (total - done) / bps;
        return seconds switch
        {
            < 60 => " · under a minute left",
            < 3600 => $" · about {Math.Ceiling(seconds / 60)} min left",
            _ => $" · about {seconds / 3600:0.0} h left",
        };
    }

    private static string Format(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} B",
    };
}
