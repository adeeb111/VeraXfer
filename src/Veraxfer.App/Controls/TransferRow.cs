using System.Drawing;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Verify;

namespace Veraxfer.App.Controls;

/// <summary>Sizes as people read them; kept under this name because every view formats sizes through it.</summary>
internal static class TransferRow
{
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

/// <summary>The words and colours for one transfer, shared by the list and the details panel.</summary>
internal static class TransferText
{
    /// <summary>Bytes done and the size; while sending, the slowest destination (they run side by side).</summary>
    public static (long Done, long Total) Progress(TransferJob job)
    {
        var d = job.Downloader;
        if (d != null && job.State != JobState.Delivering) return (d.BytesDone, d.Length ?? 0);
        if (job.State == JobState.Delivering && job.Deliveries.Count > 0)
            return (job.Deliveries.Min(r => r.Succeeded ? job.TotalBytes ?? 0 : r.BytesSent), job.TotalBytes ?? 0);
        if (job.State == JobState.Completed && job.TotalBytes is { } t) return (t, t);
        return (job.ProgressBytes, job.TotalBytes ?? d?.Length ?? 0);
    }

    /// <summary>One short line under the name: where it is from or going, or what is wrong.</summary>
    public static string Detail(TransferJob job, JobManager manager)
    {
        var d = job.Downloader;
        var (done, total) = Progress(job);
        var source = job.Request?.Url.Host ?? job.RemoteSourceProfile?.Name ?? "";
        var targets = job.Deliveries.Count switch
        {
            0 => "",
            1 => job.Deliveries[0].Destination.Name,
            var n => $"{n} servers",
        };
        return job.State switch
        {
            JobState.Running when d?.State == DownloadState.Verifying => "Checking the file's SHA-256",
            JobState.Running when job.Kind == JobKind.Upload => "Checking the file before sending",
            JobState.Running when d?.State == DownloadState.Downloading && total == 0 => $"{source} · size unknown",
            JobState.Running when d?.State == DownloadState.Downloading => d!.MirrorsUsed.Count > 1 ? $"{source} + {d.MirrorsUsed.Count - 1} more" : source,
            JobState.Running => $"Connecting to {source}",
            JobState.Queued when job.Request?.WaitForSchedule == true && !manager.Settings.InScheduledHours(DateTime.Now)
                => $"Waits for {manager.Settings.ScheduleText}",
            JobState.Queued => targets.Length > 0 ? $"To {targets}" : source,
            JobState.Delivering => $"To {targets} · {job.Deliveries.Count(r => r.Succeeded)} of {job.Deliveries.Count} done",
            JobState.Paused when job.PausedFor != null => job.PausedFor,
            JobState.Paused when d?.CanResume == false => "Resume starts over (the server can't continue)",
            JobState.Paused => total > 0 ? $"{TransferRow.Format(done)} of {TransferRow.Format(total)}" : source,
            JobState.Completed => Checked(job) ?? (targets.Length > 0 ? $"To {targets}" : source),
            JobState.PartlyDelivered => "Some servers failed · Send the rest goes to those only",
            JobState.VerificationFailed when job.Verification?.State == VerificationState.VerificationFailed => "SHA-256 doesn't match · kept as .part, not delivered",
            /* Held back for another reason: no SHA-256 to check, or another signer. */
            JobState.VerificationFailed => job.Error ?? "Held back, not delivered",
            JobState.Failed => job.Error ?? "Failed",
            _ => "",
        };
    }

    private static string? Checked(TransferJob job) => job.Verification switch
    {
        { State: VerificationState.Verified, FromSameServer: true } => "Matches the server's own hash",
        { State: VerificationState.Verified } => "SHA-256 verified",
        { State: VerificationState.WeakMatch } => "Weaker match (MD5 or SHA-1)",
        _ => null,
    };

    public static bool IsProblem(TransferJob job) => job.State is JobState.Failed or JobState.VerificationFailed or JobState.PartlyDelivered;

    /// <summary>The state pill. Colour only ever means a state; indigo is "moving".</summary>
    public static (string Text, Color Fg, Color Bg) Pill(TransferJob job)
    {
        var v = job.Verification;
        return job.State switch
        {
            JobState.Running when job.Downloader?.State == DownloadState.Verifying => ("Checking", Theme.Accent, Theme.AccentTint),
            JobState.Running when job.Downloader?.State == DownloadState.Downloading => ("Downloading", Theme.Accent, Theme.AccentTint),
            JobState.Running => ("Starting", Theme.Accent, Theme.AccentTint),
            JobState.Delivering => ("Sending", Theme.Accent, Theme.AccentTint),
            JobState.Queued => ("Queued", Theme.Muted, Theme.RowLine),
            JobState.Paused => ("Paused", Theme.Muted, Theme.RowLine),
            JobState.Completed when v?.State == VerificationState.Verified => ("Verified", Theme.Success, Theme.SuccessTint),
            JobState.Completed when v?.State == VerificationState.WeakMatch => ("Weak match", Theme.Warning, Theme.WarningTint),
            JobState.Completed when job.Kind == JobKind.Upload => ("Sent", Theme.Success, Theme.SuccessTint),
            JobState.Completed => ("Done", Theme.Success, Theme.SuccessTint),
            JobState.PartlyDelivered => ("Partly sent", Theme.Failure, Theme.FailureTint),
            JobState.VerificationFailed => ("Check failed", Theme.Failure, Theme.FailureTint),
            JobState.Failed => ("Failed", Theme.Failure, Theme.FailureTint),
            _ => ("", Theme.Muted, Theme.RowLine),
        };
    }

    /// <summary>Time left in a compact form ("1m 02s", "2h 10m"); empty when not moving.</summary>
    public static string Left(long done, long total, double bps)
    {
        if (bps <= 1 || total <= 0 || done >= total) return "";
        var s = (total - done) / bps;
        return s switch
        {
            < 60 => $"{s:0}s",
            < 3600 => $"{(int)(s / 60)}m {(int)(s % 60):00}s",
            < 360_000 => $"{(int)(s / 3600)}h {(int)(s % 3600 / 60):00}m",
            _ => "a long time",
        };
    }

    public static string Elapsed(TimeSpan t) => t.TotalSeconds switch
    {
        < 60 => $"{t.TotalSeconds:0}s",
        < 3600 => $"{(int)t.TotalMinutes}m {t.Seconds:00}s",
        _ => $"{(int)t.TotalHours}h {t.Minutes:00}m",
    };

    public static string DeliveryLine(DeliveryRun r)
    {
        var check = r.Step == DeliveryStep.Done
            ? r.Check switch { RemoteCheckLevel.Verified => " · verified", RemoteCheckLevel.SizeOnly => " · size only", _ => "" }
            : "";
        var plain = r.Destination.Protocol == DeliveryProtocol.Ftp ? " · unencrypted FTP" : "";
        return $"{r.Message}{check}{plain}";
    }
}

/// <summary>What the list and the details panel ask the window to do for a transfer.</summary>
internal sealed record TransferHandlers(Action<TransferJob> Inspect, Action<TransferJob> Doctor, Action<TransferJob> AwaitRefresh, Action Changed);

/// <summary>Everything you can do to one transfer, in one menu (right-click, the ⋯ button, or the keyboard menu key).</summary>
internal static class TransferActions
{
    public static void TogglePause(JobManager manager, TransferJob job)
    {
        if (job.State is JobState.Running or JobState.Delivering or JobState.Queued) manager.Pause(job);
        else if (job.State != JobState.Completed) manager.Resume(job);
    }

    /// <summary>The button on its row: pauses, goes on, or puts right what stopped it.</summary>
    public static void Toggle(JobManager manager, TransferJob job, TransferHandlers? h)
    {
        /* The old link would only be refused again. */
        if (job.LinkExpired && h != null) h.AwaitRefresh(job);
        else TogglePause(manager, job);
    }

    /// <summary>Pause, Resume, what puts a stopped one right, or nothing for a finished transfer.</summary>
    public static string? ToggleText(TransferJob job) => job.State switch
    {
        JobState.Running or JobState.Delivering or JobState.Queued => "Pause",
        JobState.Completed => null,
        JobState.Failed when job.LinkExpired => "Refresh link",
        /* The file itself was wrong, so it is fetched (or sent) anew; after a partly sent one only the servers without it get it. */
        JobState.VerificationFailed => job.Kind == JobKind.Upload ? "Send again" : "Download again",
        JobState.PartlyDelivered => "Send the rest",
        JobState.Failed => "Retry",
        _ => "Resume",
    };

    public static ContextMenuStrip Menu(Control owner, JobManager manager, TransferJob job, TransferHandlers h)
    {
        var menu = Ui.OneShot();
        if (ToggleText(job) is { } toggle)
            menu.Items.Add(toggle, null, (_, _) => { Toggle(manager, job, h); h.Changed(); });
        if (job.LinkExpired) menu.Items.Add("Retry with the old link", null, (_, _) => { TogglePause(manager, job); h.Changed(); });
        menu.Items.Add("What's happening", null, (_, _) => h.Inspect(job));
        /* Looked for when pressed, off the window's thread: a sleeping share would hold the menu back for seconds. */
        if (job.LocalPath is { } file)
            menu.Items.Add("Show in folder", null, async (_, _) =>
            {
                if (await Task.Run(() => File.Exists(file))) Shell.Reveal(file);
                else if (!owner.IsDisposed) MessageBox.Show(owner, "The file isn't there any more.", "VeraXfer");
            });
        if (job.LocalSha256 is { } sha)
            menu.Items.Add("Copy SHA-256", null, (_, _) => { if (!Ui.TrySetClipboard(sha)) MessageBox.Show(owner, Ui.ClipboardBusy, "VeraXfer"); });
        if (job.State == JobState.Queued)
        {
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Start now", null, (_, _) => { manager.StartNow(job); h.Changed(); });
            menu.Items.Add("Start next", null, (_, _) => { manager.StartNext(job); h.Changed(); });
            menu.Items.Add("Start last", null, (_, _) => { manager.StartLast(job); h.Changed(); });
        }
        if (job.Kind == JobKind.Download && job.State is JobState.Failed or JobState.Paused)
            menu.Items.Add(job.LinkExpired ? "Continue with copied link" : "Continue with a new link (copied)", null,
                (_, _) => { ContinueWithCopiedLink(owner, manager, job); h.Changed(); });
        if (job.Kind == JobKind.Download && !job.LinkExpired && job.State is not (JobState.Completed or JobState.PartlyDelivered or JobState.Delivering))
            menu.Items.Add("Refresh link…", null, (_, _) =>
            {
                /* Stopped first, so the fresh link continues it from where it got to. */
                if (job.State is JobState.Running or JobState.Queued) manager.Pause(job);
                h.AwaitRefresh(job);
            });
        if (job.Downloader != null)
            menu.Items.Add("Transfer Doctor…", null, (_, _) => h.Doctor(job));
        menu.Items.Add(new ToolStripSeparator());
        var removeText = JobManager.Leftovers(job).Count > 0 ? "Remove and delete the unfinished file" : "Remove from list";
        menu.Items.Add(removeText, null, (_, _) =>
        {
            /* Hours of a download can be in that file: asked first, once something has arrived. */
            if (JobManager.Leftovers(job).Count > 0 && TransferText.Progress(job).Done is > 0 and var arrived
                && MessageBox.Show(owner, $"Remove {job.DisplayName} and delete the {TransferRow.Format(arrived)} already downloaded?\n\nThis can't be undone.", "Remove transfer",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            manager.Remove(job);
            h.Changed();
        });
        return menu;
    }

    /// <summary>A fresh link from the clipboard; the part already saved is kept when the server shows it is the same file.</summary>
    private static void ContinueWithCopiedLink(Control owner, JobManager manager, TransferJob job)
    {
        var text = Ui.TryClipboardText()?.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show(owner, "Copy the new download link first (right-click the link on the page › Copy link), then choose this again.", "VeraXfer");
            return;
        }
        if (job.Request is { } old && !string.Equals(old.Url.AbsolutePath, url.AbsolutePath, StringComparison.Ordinal)
            && MessageBox.Show(owner, "The copied link points to a different file name. Use it anyway? If the server's file is not the same, the download starts again.",
                "VeraXfer", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        manager.UseNewLink(job, url);
    }
}
