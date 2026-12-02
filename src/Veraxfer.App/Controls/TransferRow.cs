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
internal sealed class TransferRow : CardPanel
{
    private readonly JobManager _manager;
    private readonly TransferJob _job;
    private readonly Label _name = new() { AutoSize = false, Font = Theme.Title, ForeColor = Theme.Text, AutoEllipsis = true };
    private readonly Label _detail = new() { AutoSize = false, Font = Theme.Small, ForeColor = Theme.Muted, AutoEllipsis = true };
    private readonly Label _speed = new() { AutoSize = false, Font = Theme.Numbers, ForeColor = Theme.Text, TextAlign = ContentAlignment.MiddleRight };
    private readonly LinkLabel _verdict = new() { AutoSize = false, Font = Theme.Small, LinkColor = Theme.Muted, ActiveLinkColor = Theme.Accent, LinkBehavior = LinkBehavior.HoverUnderline, AutoEllipsis = true };
    private readonly StatusPill _badge = new();
    private readonly PillButton _pause = new() { Kind = PillKind.Secondary, Height = 30 };
    private readonly PillButton _inspect = new() { Kind = PillKind.Ghost, Height = 30, Text = "What's happening", IconGlyph = Glyph.Info };
    private readonly PillButton _menu = new() { Kind = PillKind.Ghost, Height = 30, Text = "", IconGlyph = Glyph.More, AccessibleName = "More actions" };
    private readonly SegmentMapControl _map = new();
    private readonly Label _deliveries = new() { AutoSize = false, Font = Theme.Small, ForeColor = Theme.Text };
    private readonly Dictionary<string, int> _linkIndex = new();
    private int _ticks;
    private int _lastDeliveryCount = -1;

    public TransferJob Job => _job;
    public event EventHandler? DoctorRequested;
    /// <summary>"Refresh address": the next link from the browser continues this download.</summary>
    public event EventHandler? RefreshRequested;
    public event EventHandler? InspectRequested;

    public TransferRow(JobManager manager, TransferJob job)
    {
        _manager = manager;
        _job = job;
        Padding = new Padding(24, 14, 28, 22);
        Margin = new Padding(0, 0, 0, 6);
        _pause.Click += (_, _) => TogglePause();
        _inspect.Click += (_, _) => InspectRequested?.Invoke(this, EventArgs.Empty);
        DoubleClick += (_, _) => InspectRequested?.Invoke(this, EventArgs.Empty);
        _menu.Click += (_, _) => ShowMenu();
        _verdict.LinkClicked += (_, _) => DoctorRequested?.Invoke(this, EventArgs.Empty);

        Controls.AddRange(new Control[] { _name, _detail, _speed, _map, _verdict, _badge, _inspect, _pause, _menu, _deliveries });
        foreach (Control c in Controls) if (c is Label) c.BackColor = Theme.Surface;
        Resize += (_, _) => LayoutChildren();
        UpdateFromJob(force: true);
    }

    private void LayoutChildren()
    {
        var w = ClientSize.Width - Padding.Horizontal;
        if (w < 300) return; /* not laid out yet */
        var x = Padding.Left;
        var top = Padding.Top;
        /* Downloads show their segments; uploads their pieces (or plain progress), so every row shows the file. */
        var showMap = _job.Kind is JobKind.Download or JobKind.Upload;
        var inspectW = _inspect.PreferredWidthFor();
        _inspect.Visible = inspectW > 0;
        var right = x + w;
        _menu.SetBounds(right - 34, top, 34, 30);
        var pauseW = _pause.Visible ? 96 : 0;
        _pause.SetBounds(right - 34 - 8 - pauseW, top, pauseW, 30);
        _inspect.SetBounds(_pause.Left - (pauseW > 0 ? 8 : 0) - inspectW, top, inspectW, 30);
        _speed.SetBounds(_inspect.Left - 136, top + 4, 124, 24);
        var nameW = Math.Max(120, _speed.Left - x - 12);
        _name.SetBounds(x, top + 2, nameW, 26);
        _detail.SetBounds(x, top + 30, nameW, 20);
        _map.Visible = showMap;
        _map.SetBounds(x, top + 58, w, 14);
        var y = showMap ? top + 82 : top + 58;
        _verdict.SetBounds(x, y + 2, Math.Max(100, w - _badge.Width - 16), 20);
        _badge.Location = new Point(right - _badge.Width, y);
        var lines = _job.Deliveries.Count;
        _deliveries.Visible = lines > 0;
        _deliveries.SetBounds(x, y + 28, w, lines * 20);
        var height = y + 30 + lines * 20 + Padding.Bottom;
        if (Height != height) Height = height;
    }

    private void TogglePause()
    {
        if (_job.State is JobState.Running or JobState.Delivering or JobState.Queued) _manager.Pause(_job);
        else _manager.Resume(_job);
        UpdateFromJob(force: true);
    }

    /// <summary>The row was removed from the list (the form shows the empty state when needed).</summary>
    public event EventHandler? Removed;

    /// <summary>A fresh link from the clipboard; the part already saved is kept when the server shows it is the same file.</summary>
    private void ContinueWithCopiedLink()
    {
        var text = Ui.TryClipboardText()?.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show(this, "Copy the new download link first (right-click the link on the page › Copy link), then choose this again.", "VeraXfer");
            return;
        }
        if (_job.Request is { } old && !string.Equals(old.Url.AbsolutePath, url.AbsolutePath, StringComparison.Ordinal)
            && MessageBox.Show(this, "The copied link points to a different file name. Use it anyway? If the server's file is not the same, the download starts again.",
                "VeraXfer", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        _manager.UseNewLink(_job, url);
    }

    private void ShowMenu()
    {
        var menu = new ContextMenuStrip();
        if (_job.LocalPath != null && File.Exists(_job.LocalPath))
            menu.Items.Add("Show in folder", null, (_, _) =>
                Shell.Reveal(_job.LocalPath));
        if (_job.LocalSha256 != null)
            menu.Items.Add("Copy SHA-256", null, (_, _) => Ui.TrySetClipboard(_job.LocalSha256));
        if (_job.State == JobState.Queued)
        {
            menu.Items.Add("Start now", null, (_, _) => _manager.StartNow(_job));
            menu.Items.Add("Start next", null, (_, _) => _manager.StartNext(_job));
            menu.Items.Add("Start last", null, (_, _) => _manager.StartLast(_job));
        }
        if (_job.Kind == JobKind.Download && _job.State is JobState.Failed or JobState.Paused)
            menu.Items.Add(_job.LinkExpired ? "Continue with copied link" : "Continue with a new link (copied)", null, (_, _) => ContinueWithCopiedLink());
        if (_job.Kind == JobKind.Download && _job.State is not (JobState.Completed or JobState.PartlyDelivered or JobState.Delivering))
            menu.Items.Add("Refresh address…", null, (_, _) =>
            {
                /* Stopped first, so the fresh link continues it from where it got to. */
                if (_job.State is JobState.Running or JobState.Queued) _manager.Pause(_job);
                RefreshRequested?.Invoke(this, EventArgs.Empty);
            });
        if (_job.Downloader != null)
            menu.Items.Add("Transfer Doctor…", null, (_, _) => DoctorRequested?.Invoke(this, EventArgs.Empty));
        var removeText = JobManager.Leftovers(_job).Count > 0 ? "Remove and delete the unfinished file" : "Remove from list";
        menu.Items.Add(removeText, null, (_, _) => { _manager.Remove(_job); Removed?.Invoke(this, EventArgs.Empty); Parent?.Controls.Remove(this); Dispose(); });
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
        else if (_job.State == JobState.Delivering && _job.Deliveries.Count > 0)
        {
            /* Uploading: the slowest destination's progress (they run side by side). */
            done = _job.Deliveries.Min(r => r.Succeeded ? _job.TotalBytes ?? 0 : r.BytesSent);
            total = _job.TotalBytes ?? 0;
        }
        else { done = _job.ProgressBytes; total = _job.TotalBytes ?? 0; }

        _detail.Text = _job.State switch
        {
            JobState.Running when d?.State == DownloadState.Verifying => "Checking the file's SHA-256",
            JobState.Running when total > 0 => $"{Format(done)} of {Format(total)}{Eta(done, total, d?.Speed.Current ?? 0)}",
            JobState.Running when _job.Kind == JobKind.Upload => "Checking the file before sending",
            JobState.Running when d?.State == DownloadState.Downloading => $"{Format(done)} so far (size unknown)",
            JobState.Running => "Connecting",
            JobState.Queued when _job.Request?.WaitForSchedule == true && !_manager.Settings.InScheduledHours(DateTime.Now)
                => $"Waits for scheduled hours ({_manager.Settings.ScheduleText})",
            JobState.Queued => "Waiting in queue",
            JobState.Delivering when total > 0 => $"Sending: {Format(done)} of {Format(total)}",
            JobState.Delivering => $"Delivering to {_job.Deliveries.Count} destination{(_job.Deliveries.Count == 1 ? "" : "s")}",
            JobState.Paused when _job.PausedFor != null => _job.PausedFor,
            JobState.Paused when _job.Downloader?.CanResume == false => "Paused · Resume starts over (server can't continue)",
            JobState.Paused => total > 0 ? $"Paused at {Format(done)} of {Format(total)}" : "Paused",
            JobState.Completed => total > 0 ? $"{Format(total)} · done" : "Done",
            JobState.PartlyDelivered => "Some destinations failed · Resume retries those",
            JobState.VerificationFailed => "SHA-256 doesn't match · kept as .part, not delivered",
            JobState.Failed => _job.Error ?? "Failed",
            _ => "",
        };
        _detail.ForeColor = _job.State is JobState.Failed or JobState.VerificationFailed ? Theme.Failure : Theme.Muted;

        if (force || _ticks % 5 == 0 || d?.State != DownloadState.Downloading)
            _speed.Text = d?.State == DownloadState.Downloading ? Units.Speed(d.Speed.Current).Trim() : "";

        if (d != null && total > 0) _map.SetSegments(total, d.Segments, IndexOfLink);
        else if (_job.Kind == JobKind.Upload) UploadStrip(done, total);

        // The Doctor speaks while a transfer runs or when it failed; finished rows stay quiet
        // (the verdict is kept in History).
        var showDoctor = _job.State is JobState.Running or JobState.Failed or JobState.Paused;
        var verdict = showDoctor ? _job.CurrentVerdict() : null;
        _verdict.Text = verdict?.ToString() ?? "";
        _verdict.Visible = verdict != null;

        SetBadge();
        var running = _job.State is JobState.Running or JobState.Delivering or JobState.Queued;
        var pauseText = running ? "Pause" : _job.State == JobState.VerificationFailed ? "Download again" : "Resume";
        if (_pause.Text != pauseText) { _pause.Text = pauseText; _pause.IconGlyph = running ? Glyph.Pause : Glyph.Play; }
        var showPause = _job.State is not JobState.Completed;
        if (_pause.Visible != showPause) { _pause.Visible = showPause; force = true; }

        if (_job.Deliveries.Count > 0)
            _deliveries.Text = string.Join("\n", _job.Deliveries.Select(DeliveryLine));

        if (_lastDeliveryCount != _job.Deliveries.Count || force)
        {
            _lastDeliveryCount = _job.Deliveries.Count;
            LayoutChildren();
        }
        else
        {
            _badge.Location = new Point(Padding.Left + ClientSize.Width - Padding.Horizontal - _badge.Width, _verdict.Top - 2);
        }
    }

    /// <summary>The slowest destination's pieces when it sends in parallel; otherwise how far it has got.</summary>
    private void UploadStrip(long done, long total)
    {
        var slowest = _job.Deliveries.Where(r => !r.Succeeded).OrderBy(r => r.BytesSent).FirstOrDefault();
        if (slowest?.Parallel is { Pieces: > 0 } p)
        {
            _map.SetFill(p.Fill, k => p.Fill[k] is > 0 and < 1);
            return;
        }
        var finished = _job.State == JobState.Completed;
        var share = finished ? 1f : total > 0 ? (float)Math.Clamp((double)done / total, 0, 1) : 0f;
        var cells = new float[SegmentMapControl.CellCount];
        for (var c = 0; c < cells.Length; c++) cells[c] = Math.Clamp(share * cells.Length - c, 0f, 1f);
        var edge = (int)(share * cells.Length);
        _map.SetFill(cells, c => _job.State == JobState.Delivering && c == edge);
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
        /* A skipped delivery was skipped because the hash matched: it is verified too. */
        var check = r.Step == DeliveryStep.Done
            ? r.Check switch { RemoteCheckLevel.Verified => " · verified", RemoteCheckLevel.SizeOnly => " · size only", _ => "" }
            : "";
        var plain = r.Destination.Protocol == DeliveryProtocol.Ftp ? " · unencrypted FTP" : "";
        return $"  {mark}  {r.Destination.Name} — {r.Message}{check}{plain}";
    }

    private void SetBadge()
    {
        var v = _job.Verification;
        (string text, Color fg, Color bg) = _job.State switch
        {
            JobState.VerificationFailed => ("Verification failed", Theme.Failure, Theme.FailureTint),
            JobState.Completed or JobState.PartlyDelivered or JobState.Delivering when v is { State: VerificationState.Verified, FromSameServer: true } => ("Matches server's hash", Theme.Accent, Theme.AccentTint),
            JobState.Completed or JobState.PartlyDelivered or JobState.Delivering when v?.State == VerificationState.Verified => ("Verified", Theme.Success, Theme.SuccessTint),
            JobState.Completed or JobState.PartlyDelivered or JobState.Delivering when v?.State == VerificationState.WeakMatch => ("Weaker match", Theme.Warning, Theme.WarningTint),
            JobState.Completed when _job.Kind == JobKind.Upload => ("Sent", Theme.Accent, Theme.AccentTint),
            JobState.Completed => ("Not checked", Theme.Muted, Theme.Background),
            JobState.Failed => ("Stopped", Theme.Failure, Theme.FailureTint),
            JobState.Paused => ("Paused", Theme.Muted, Theme.Background),
            _ => ("", Theme.Muted, Theme.Background),
        };
        _badge.Set(text, fg, bg, text == "Verified" ? Glyph.Check : null);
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

    /// <summary>
    /// Decimal units everywhere (1 MB = 1,000,000 bytes), the same as speeds (MB/s) and the
    /// website, so sizes and speeds always add up. Rounds up to the next unit at 999.5.
    /// </summary>
    public static string Format(long bytes) => bytes switch
    {
        >= 999_500_000 => $"{bytes / 1e9:0.0} GB",
        >= 999_500 => $"{bytes / 1e6:0.0} MB",
        >= 1000 => $"{bytes / 1e3:0} KB",
        _ => $"{bytes} B",
    };
}
