using System.Drawing;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>Watch folders (new files delivered with a recipe) and the opt-in release watcher.</summary>
internal sealed partial class MainForm
{
    private readonly List<FolderWatch> _folderWatches = new();
    /* Uploads started by a watch folder that asked for a passport: job id → passports folder. */
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> _passportFor = new();
    private bool _checkingReleases;

    /// <summary>(Re)starts watching every enabled folder. A folder that is gone or a recipe without servers is skipped and said once.</summary>
    internal void StartWatchFolders()
    {
        foreach (var w in _folderWatches) w.Dispose();
        _folderWatches.Clear();
        var problems = new List<string>();
        foreach (var wf in _manager.Settings.WatchFolders.Where(w => w.Enabled))
        {
            var recipe = _manager.FindRecipe(wf.Recipe);
            var servers = recipe?.Destinations.Select(_manager.Destination).OfType<Engine.Delivery.DestinationProfile>().ToList() ?? new();
            if (!Directory.Exists(wf.Folder)) { problems.Add($"{wf.Folder}: folder not found"); continue; }
            if (servers.Count == 0) { problems.Add($"{wf.Folder}: recipe \"{wf.Recipe}\" has no servers"); continue; }
            try
            {
                var watch = wf;
                _folderWatches.Add(new FolderWatch(wf.Folder, path => PostToWindow(() => Deliver(watch, path))));
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { problems.Add($"{wf.Folder}: {ex.Message}"); }
        }
        if (problems.Count > 0)
            BeginInvoke(new Action(() => MessageBox.Show(this, "Some watch folders aren't running:\n\n" + string.Join("\n", problems), "VeraXfer",
                MessageBoxButtons.OK, MessageBoxIcon.Information)));
    }

    /// <summary>Runs on the window's thread; dropped quietly once the window is closing (a timer may still fire).</summary>
    private void PostToWindow(Action action)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        try { BeginInvoke(action); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }

    private void Deliver(WatchFolder wf, string path)
    {
        if (IsDisposed || _manager.FindRecipe(wf.Recipe) is not { } recipe) return;
        var servers = recipe.Destinations.Select(_manager.Destination).OfType<Engine.Delivery.DestinationProfile>().ToList();
        if (servers.Count == 0) return;
        var job = _manager.AddUpload(path, servers);
        if (wf.Passport) _passportFor[job.Id] = Path.Combine(wf.Folder, "passports");
    }

    /// <summary>Called on each job change: a watched upload that finished gets its signed passport.</summary>
    private void WritePassportIfDone(TransferJob job)
    {
        if (!_passportFor.TryGetValue(job.Id, out var folder)) return;
        if (job.State is JobState.Queued or JobState.Running or JobState.Delivering or JobState.Paused) return;
        _passportFor.TryRemove(job.Id, out _);
        if (job.State is not (JobState.Completed or JobState.PartlyDelivered)) return;
        /* The history record is written as the job ends; give it a moment. */
        _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ =>
        {
            try
            {
                var record = _manager.History.All.FirstOrDefault(r => r.Id == job.Id);
                if (record == null) return;
                Directory.CreateDirectory(folder);
                var file = Engine.Download.SegmentedDownloader.UniquePath(
                    Engine.Download.SegmentedDownloader.PathInside(folder, record.FileName + ".passport.json"));
                File.WriteAllText(file, Receipts.Sign(record, SigningKey.Get()));
            }
            /* A passport that can't be written (disk, key) doesn't undo the delivery; the History one still works. */
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { }
        }, TaskScheduler.Default);
    }

    /// <summary>Off unless turned on. At most every few days; says what's new, never downloads.</summary>
    private async Task CheckReleasesAsync()
    {
        var s = _manager.Settings;
        if (!s.WatchReleases || _checkingReleases || !ReleaseWatch.Due(s.ReleasesCheckedAt, DateTime.UtcNow, s.ReleaseCheckDays)) return;
        _checkingReleases = true;
        try
        {
            using var http = SoftwareCheck.CreateClient();
            var news = await ReleaseWatch.RunAsync(http, _manager.History.All, s.ReleasesShown, CancellationToken.None);
            s.ReleasesCheckedAt = DateTime.UtcNow;
            foreach (var n in news) s.ReleasesShown.Add(n.Key);
            /* Keep the "already shown" list from growing without end. */
            if (s.ReleasesShown.Count > 500) s.ReleasesShown.RemoveRange(0, s.ReleasesShown.Count - 500);
            _manager.SaveSettings();
            if (news.Count == 0 || IsDisposed) return;
            var icon = new NotifyIcon { Icon = Icon ?? SystemIcons.Information, Visible = true, Text = "VeraXfer" };
            _balloons.Add(icon);
            icon.BalloonTipClicked += (_, _) => { ShowSection("History"); Activate(); };
            icon.BalloonTipClosed += (_, _) => icon.Dispose();
            icon.ShowBalloonTip(10_000, news.Count == 1 ? "A newer version is out" : $"{news.Count} newer versions are out",
                string.Join("\n", news.Take(4).Select(n => $"{n.Record.FileName}: {n.Result.NewTag ?? "changed"}")) + (news.Count > 4 ? "\n…" : "") +
                "\nCheck it in History before downloading.", ToolTipIcon.Info);
            _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => { if (!IsDisposed) BeginInvoke(new Action(icon.Dispose)); }, TaskScheduler.Default);
        }
        /* Offline or a site error: try again next time. */
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { }
        finally { _checkingReleases = false; }
    }
}
