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
    /* Partly delivered, and its passport written: not again until it has been tried again. Window's thread only. */
    private readonly HashSet<Guid> _partlySaid = new();
    /* What each watch is for: folder, when that folder was made, recipe. */
    private readonly Dictionary<string, FolderWatch> _watchOf = new(StringComparer.OrdinalIgnoreCase);
    private bool _checkingReleases;

    /// <summary>
    /// (Re)starts watching every enabled folder. One already watched goes on without a gap, so a file still settling there isn't
    /// lost. A folder that is gone or a recipe without servers is skipped and said once, and so are files nobody will send.
    /// </summary>
    internal void StartWatchFolders(bool quiet = false)
    {
        var missing = new List<string>();
        var before = new Dictionary<string, FolderWatch>(_watchOf, StringComparer.OrdinalIgnoreCase);
        _watchOf.Clear();
        _folderWatches.Clear();
        var problems = new List<string>();
        var left = new List<string>();
        foreach (var wf in _manager.Settings.WatchFolders.Where(w => w.Enabled))
        {
            var recipe = _manager.FindRecipe(wf.Recipe);
            var servers = recipe?.Destinations.Select(_manager.Destination).OfType<Engine.Delivery.DestinationProfile>().ToList() ?? new();
            if (!Directory.Exists(wf.Folder)) { problems.Add($"{wf.Folder}: not there now. Watching starts by itself when it is back."); missing.Add(wf.Folder); continue; }
            if (servers.Count == 0) { problems.Add($"{wf.Folder}: recipe \"{wf.Recipe}\" has no servers"); continue; }
            try
            {
                /* A folder made anew under the same name needs a new watch: Windows ended the old one with the old folder. */
                var folder = FullFolder(wf.Folder);
                var key = $"{folder}\n{Directory.GetCreationTimeUtc(wf.Folder).Ticks}\n{wf.Recipe}";
                if (_watchOf.ContainsKey(key)) continue;
                if (!before.Remove(key, out var watch))
                {
                    var name = wf.Recipe;
                    watch = new FolderWatch(folder, path => PostToWindow(() => Deliver(folder, name, path)));
                    _watchOf[key] = watch;
                    _folderWatches.Add(watch);
                    left.AddRange(AlreadyThere(folder, watch));
                    continue;
                }
                _watchOf[key] = watch;
                _folderWatches.Add(watch);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { problems.Add($"{wf.Folder}: {ex.Message}"); }
        }
        foreach (var w in before.Values) w.Dispose();
        if (left.Count > 0)
            SayWatch(left.Count == 1 ? "1 file in a watch folder hasn't been sent" : $"{left.Count} files in watch folders haven't been sent",
                string.Join("\n", left.Take(4).Select(Path.GetFileName)) + (left.Count > 4 ? "\n…" : "") + "\nThey were there before watching started. Copy them in again, or use Upload files.");
        _ = WaitForFoldersAsync(missing);
        if (problems.Count > 0 && !quiet)
            BeginInvoke(new Action(() => MessageBox.Show(this, "Some watch folders aren't running:\n\n" + string.Join("\n", problems), "VeraXfer",
                MessageBoxButtons.OK, MessageBoxIcon.Information)));
    }

    private int _waitingFor;

    /// <summary>A share or stick that wasn't there at the start: looked for every half minute, away from the window's thread.</summary>
    private async Task WaitForFoldersAsync(List<string> folders)
    {
        var mine = ++_waitingFor;
        while (folders.Count > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            if (IsDisposed || mine != _waitingFor) return;
            var back = await Task.Run(() => folders.Any(Directory.Exists));
            if (IsDisposed || mine != _waitingFor) return;
            if (back) { StartWatchFolders(quiet: true); return; }
        }
    }

    /// <summary>Runs on the window's thread; dropped quietly once the window is closing (a timer may still fire).</summary>
    private void PostToWindow(Action action) => Ui.Post(this, action);

    /// <summary>
    /// Files in a folder whose watch starts now. One that came in the last seconds, while watching was being set up, is taken like a
    /// new one. The others are not sent without being asked; those never sent before are returned, so that can be said.
    /// </summary>
    private List<string> AlreadyThere(string folder, FolderWatch watch)
    {
        var sent = _manager.History.All.Select(r => r.LocalPath).Concat(_manager.Jobs.Select(j => j.LocalPath)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var left = new List<string>();
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles().Where(f => !FolderWatch.Ignore(f.Name) && f.LinkTarget == null))
        {
            if (sent.Contains(f.FullName)) continue;
            if (f.CreationTimeUtc > DateTime.UtcNow.AddSeconds(-10)) watch.Saw(f.FullName);
            else left.Add(f.FullName);
        }
        return left;
    }

    /// <summary>Without a \ at the end: a watch compares it with the folder of each file.</summary>
    private static string FullFolder(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    private DateTime _watchSaid;

    /// <summary>A notification: the window may be behind others, and nobody pressed anything. Many files at once make one.</summary>
    private void SayWatch(string title, string text)
    {
        EngineLog.Error("watch folder", new InvalidOperationException(title + ". " + text.Replace("\n", ", ", StringComparison.Ordinal)));
        if (DateTime.UtcNow - _watchSaid < TimeSpan.FromSeconds(10)) return;
        _watchSaid = DateTime.UtcNow;
        var icon = new NotifyIcon { Icon = Icon ?? SystemIcons.Information, Visible = true, Text = "VeraXfer" };
        _balloons.Add(icon);
        icon.BalloonTipClosed += (_, _) => icon.Dispose();
        icon.ShowBalloonTip(10_000, title, text, ToolTipIcon.Warning);
        _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => Ui.Post(this, icon.Dispose), TaskScheduler.Default);
    }

    private void Deliver(string folder, string name, string path)
    {
        if (IsDisposed) return;
        if (_manager.FindRecipe(name) is not { } recipe) { SayWatch("Not sent: " + Path.GetFileName(path), $"The recipe {name} is gone. Choose another for {folder} in Settings."); return; }
        var servers = recipe.Destinations.Select(_manager.Destination).OfType<Engine.Delivery.DestinationProfile>().ToList();
        if (servers.Count == 0) { SayWatch("Not sent: " + Path.GetFileName(path), $"The servers of the recipe {name} are gone."); return; }
        var job = _manager.AddUpload(path, servers, keepBackup: recipe.KeepBackup);
        /* As ticked now: the watch may be older than the tick. */
        if (_manager.Settings.WatchFolders.Any(w => w.Enabled && w.Passport && w.Recipe == name && Directory.Exists(w.Folder) && string.Equals(FullFolder(w.Folder), folder, StringComparison.OrdinalIgnoreCase)))
            _passportFor[job.Id] = Path.Combine(folder, "passports");
    }

    /// <summary>Called on each job change: a watched upload that finished gets its signed passport.</summary>
    private void WritePassportIfDone(TransferJob job)
    {
        if (!_passportFor.TryGetValue(job.Id, out var folder)) return;
        /* Failed, or stopped, is not the end: tried again, it still gets its passport. Partly delivered gets one for what arrived, and another once the rest is there. */
        if (job.State == JobState.Completed) _passportFor.TryRemove(job.Id, out _);
        if (job.State != JobState.PartlyDelivered) _partlySaid.Remove(job.Id);
        else if (!_partlySaid.Add(job.Id)) return;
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
            _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => Ui.Post(this, icon.Dispose), TaskScheduler.Default);
        }
        /* Offline or a site error: try again next time. */
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { }
        finally { _checkingReleases = false; }
    }
}
