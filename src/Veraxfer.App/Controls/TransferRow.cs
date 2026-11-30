using System.Drawing;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Verify;

namespace Veraxfer.App.Controls;

/// <summary>
/// One transfer: name, progress line, segment map, smoothed speed, the Doctor's line, the badge,
/// and one line per delivery destination. Pause/resume are instant; hover tint is instant.
/// </summary>
internal sealed class TransferRow : Panel
{
    private readonly JobManager _manager;
    private readonly TransferJob _job;
    private readonly Label _name = new() { AutoSize = false, Font = Theme.Title, ForeColor = Theme.Text, AutoEllipsis = true };
    private readonly Label _detail = new() { AutoSize = false, Font = Theme.Small, ForeColor = Theme.Muted, AutoEllipsis = true };
    private readonly Label _speed = new() { AutoSize = false, Font = Theme.Numbers, ForeColor = Theme.Text, TextAlign = ContentAlignment.MiddleRight };
    private readonly LinkLabel _verdict = new() { AutoSize = false, Font = Theme.Small, LinkColor = Theme.Muted, ActiveLinkColor = Theme.Accent, LinkBehavior = LinkBehavior.HoverUnderline, AutoEllipsis = true };
    private readonly Label _badge = new() { AutoSize = true, Font = Theme.Small };
    private readonly Button _pause = new() { FlatStyle = FlatStyle.Flat, Font = Theme.Small };
    private readonly Button _menu = new() { FlatStyle = FlatStyle.Flat, Font = Theme.Small, Text = "⋯" };
    private readonly SegmentMapControl _map = new();
    private readonly Label _deliveries = new() { AutoSize = false, Font = Theme.Small, ForeColor = Theme.Text };
    private readonly Dictionary<string, int> _linkIndex = new();
    private int _ticks;
    private int _lastDeliveryCount = -1;

    public TransferJob Job => _job;
    public event EventHandler? DoctorRequested;

    public TransferRow(JobManager manager, TransferJob job)
    {
        _manager = manager;
        _job = job;
        BackColor = Theme.Surface;
        Padding = new Padding(14, 10, 14, 10);
        foreach (var b in new[] { _pause, _menu }) { b.FlatAppearance.BorderColor = Theme.Border; b.BackColor = Theme.Surface; }
        _pause.Click += (_, _) => TogglePause();
        _menu.Click += (_, _) => ShowMenu();
        _verdict.LinkClicked += (_, _) => DoctorRequested?.Invoke(this, EventArgs.Empty);

        Controls.AddRange(new Control[] { _name, _detail, _speed, _map, _verdict, _badge, _pause, _menu, _deliveries });
        Resize += (_, _) => LayoutChildren();
        MouseEnter += (_, _) => BackColor = Theme.Background;
        MouseLeave += (_, _) => BackColor = Theme.Surface;
        UpdateFromJob(force: true);
    }

    private void LayoutChildren()
    {
        var w = ClientSize.Width - Padding.Horizontal;
        if (w < 300) return; // not laid out yet
        var x = Padding.Left;
        var showMap = _job.Kind == JobKind.Download;
        _name.SetBounds(x, 8, w - 260, 22);
        _speed.SetBounds(x + w - 250, 8, 120, 22);
        _pause.SetBounds(x + w - 120, 6, 80, 26);
        _menu.SetBounds(x + w - 34, 6, 34, 26);
        _detail.SetBounds(x, 30, w - 260, 18);
        _map.Visible = showMap;
        _map.SetBounds(x, 52, w, 12);
        var y = showMap ? 68 : 52;
        _verdict.SetBounds(x, y, w - 220, 18);
        _badge.Location = new Point(x + w - _badge.PreferredWidth, y);
        var lines = _job.Deliveries.Count;
        _deliveries.Visible = lines > 0;
        _deliveries.SetBounds(x, y + 22, w, lines * 18);
        var height = y + 26 + lines * 18 + 6;
        if (Height != height) Height = height;
    }

    private void TogglePause()
    {
        if (_job.State is JobState.Running or JobState.Delivering or JobState.Queued) _job.Pause();
        else _manager.Resume(_job);
        UpdateFromJob(force: true);
    }

    private void ShowMenu()
    {
        var menu = new ContextMenuStrip();
        if (_job.LocalPath != null && File.Exists(_job.LocalPath))
            menu.Items.Add("Show in folder", null, (_, _) =>
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{_job.LocalPath}\""));
        if (_job.LocalSha256 != null)
            menu.Items.Add("Copy SHA-256", null, (_, _) => Clipboard.SetText(_job.LocalSha256));
        if (_job.Downloader != null)
            menu.Items.Add("Transfer Doctor…", null, (_, _) => DoctorRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add("Remove from list", null, (_, _) => { _manager.Remove(_job); Parent?.Controls.Remove(this); Dispose(); });
        menu.Show(_menu, new Point(0, _menu.Height));
    }

    /// <summary>Called at 10 Hz by the view while transfers are active. Speed text changes at 2 Hz.</summary>
    public void UpdateFromJob(bool force = false)
    {
        _ticks++;
        var d = _job.Downloader;
        _name.Text = _job.DisplayName;

        long done, total;
        if (d != null) { done = d.BytesDone; total = d.Length ?? 0; }
        else { done = _job.ProgressBytes; total = _job.TotalBytes ?? 0; }

        _detail.Text = _job.State switch
        {
            JobState.Running when d?.State == DownloadState.Verifying => "Checking the file's SHA-256",
            JobState.Running when total > 0 => $"{Format(done)} of {Format(total)}{Eta(done, total, d?.Speed.Current ?? 0)}",
            JobState.Running when _job.Kind == JobKind.Upload => "Hashing the file before sending",
            JobState.Running => "Connecting",
            JobState.Queued => "Waiting in queue",
            JobState.Delivering => $"Delivering to {_job.Deliveries.Count} destination{(_job.Deliveries.Count == 1 ? "" : "s")}",
            JobState.Paused => total > 0 ? $"Paused at {Format(done)} of {Format(total)}" : "Paused",
            JobState.Completed => total > 0 ? $"{Format(total)} · done" : "Done",
            JobState.PartlyDelivered => "Some destinations failed — Resume retries only those",
            JobState.VerificationFailed => "The file does not match the expected SHA-256. It was kept as .part and not delivered.",
            JobState.Failed => _job.Error ?? "Failed",
            _ => "",
        };
        _detail.ForeColor = _job.State is JobState.Failed or JobState.VerificationFailed ? Theme.Failure : Theme.Muted;

        if (force || _ticks % 5 == 0)
            _speed.Text = d?.State == DownloadState.Downloading ? $"{d.Speed.Current / 1_048_576,6:0.0} MB/s" : "";

        if (d != null && total > 0) _map.SetSegments(total, d.Segments, IndexOfLink);

        // The Doctor speaks while a transfer runs or when it failed; finished rows stay quiet
        // (the verdict is kept in History).
        var showDoctor = _job.State is JobState.Running or JobState.Failed or JobState.Paused;
        var verdict = showDoctor ? _job.CurrentVerdict() : null;
        _verdict.Text = verdict?.ToString() ?? "";
        _verdict.Visible = verdict != null;

        SetBadge();
        _pause.Text = _job.State is JobState.Running or JobState.Delivering or JobState.Queued ? "Pause" : "Resume";
        _pause.Visible = _job.State is not (JobState.Completed or JobState.VerificationFailed);

        if (_job.Deliveries.Count > 0)
            _deliveries.Text = string.Join("\n", _job.Deliveries.Select(DeliveryLine));

        if (_lastDeliveryCount != _job.Deliveries.Count || force)
        {
            _lastDeliveryCount = _job.Deliveries.Count;
            LayoutChildren();
        }
        else
        {
            _badge.Location = new Point(Padding.Left + ClientSize.Width - Padding.Horizontal - _badge.PreferredWidth, _verdict.Top);
        }
    }

    private static string DeliveryLine(DeliveryRun r)
    {
        var mark = r.Step switch
        {
            DeliveryStep.Done => "✓",
            DeliveryStep.Failed => "✕",
            DeliveryStep.Waiting => "·",
            _ => "›",
        };
        var check = r.Step == DeliveryStep.Done && !r.Skipped
            ? r.Check switch { RemoteCheckLevel.Verified => " · verified", RemoteCheckLevel.SizeOnly => " · size only", _ => "" }
            : "";
        var plain = r.Destination.Protocol == DeliveryProtocol.Ftp ? " · unencrypted FTP" : "";
        return $"  {mark}  {r.Destination.Name} — {r.Message}{check}{plain}";
    }

    private void SetBadge()
    {
        var v = _job.Verification;
        (string text, Color color) = _job.State switch
        {
            JobState.VerificationFailed => ("Verification failed", Theme.Failure),
            JobState.Completed or JobState.PartlyDelivered or JobState.Delivering when v?.State == VerificationState.Verified => ("Verified", Theme.Accent),
            JobState.Completed or JobState.PartlyDelivered or JobState.Delivering when v?.State == VerificationState.WeakMatch => ("Weaker match", Theme.Warning),
            JobState.Completed when _job.Kind == JobKind.Upload => ("Sent", Theme.Accent),
            JobState.Completed => ("Not checked", Theme.Muted),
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

    public static string Format(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} B",
    };
}
