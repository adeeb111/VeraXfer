using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.Engine.Remote;

/// <summary>
/// Joins the remote window to VeraXfer's own transfers. Your PCs become servers like any other, what you ask for in the
/// window becomes jobs in the queue, and the window shows those jobs as they go. Nothing is sent any other way.
/// </summary>
public sealed class RemoteTransfers : IDisposable
{
    private const int MostFiles = 10_000, Deepest = 32, MostShown = 60;
    private readonly JobManager _manager;
    private readonly RemoteLink _link;
    private readonly string _dropped;
    private readonly Timer _telling;
    private int _toTell;

    /// <summary>Runs something on the window's own thread, which owns the list of servers.</summary>
    public Action<Action> OnWindow { get; set; } = act => act();
    /// <summary>Asks for files (false) or one folder (true) on this PC; nothing when you cancel.</summary>
    public Func<bool, IReadOnlyList<string>>? Pick { get; set; }
    /// <summary>The files and folders copied in Windows on this PC.</summary>
    public Func<IReadOnlyList<string>>? Copied { get; set; }
    /// <summary>Opens a server in Explorer.</summary>
    public Action<DestinationProfile>? Browse { get; set; }
    /// <summary>Something to tell you that isn't about one transfer.</summary>
    public event EventHandler<string>? Said;

    public RemoteTransfers(JobManager manager, RemoteLink link, string droppedFolder)
    {
        (_manager, _link, _dropped) = (manager, link, Path.GetFullPath(droppedFolder));
        _telling = new Timer(_ => TellJobs());
        link.PcsChanged += (_, pcs) => OnWindow(() => { KeepServers(pcs); TellSoon(); });
        link.Wanted += (_, w) => OnWindow(() => _ = DoAsync(w));
        manager.JobAdded += OnJob;
        manager.JobChanged += OnJob;
    }

    private void OnJob(object? sender, TransferJob job)
    {
        if (job.Removed || job.State == JobState.Completed) Tidy(job);
        if (IsOurs(job)) TellSoon();
    }

    // ---- servers ---------------------------------------------------------------------------------

    /// <summary>One server per PC, under its name there. A PC you removed takes its server and those behind it along.</summary>
    internal void KeepServers(IReadOnlyList<RemotePc> pcs)
    {
        var all = _manager.Settings.Destinations;
        var changed = all.RemoveAll(d => (d.Protocol == DeliveryProtocol.RemotePc && pcs.All(p => p.Id != d.Host)) || (d.ViaPc != null && pcs.All(p => p.Id != d.ViaPc))) > 0;
        foreach (var pc in pcs.Where(p => all.All(d => d.Protocol != DeliveryProtocol.RemotePc || d.Host != p.Id)))
        {
            all.Add(new DestinationProfile { Name = FreeName(pc.Name), Protocol = DeliveryProtocol.RemotePc, Host = pc.Id, Port = Port, RemoteFolder = pc.Home.StartsWith('/') ? pc.Home : "/" });
            changed = true;
        }
        if (changed) _manager.SaveSettings();
    }

    private const int Port = 7444;

    private string FreeName(string name)
    {
        for (var i = 1; ; i++)
            if ((i == 1 ? name : $"{name} ({i})") is var n && _manager.Destination(n) == null) return n;
    }

    private DestinationProfile? PcServer(string id) => _manager.Settings.Destinations.Find(d => d.Protocol == DeliveryProtocol.RemotePc && d.Host == id);

    /// <summary>The saved server for this router, made the first time: so a large file continues after a restart, and Explorer knows it too.</summary>
    internal DestinationProfile RouterServer(RemoteRouter r)
    {
        var protocol = r.With switch { "scp" => DeliveryProtocol.Scp, "ftp" => DeliveryProtocol.Ftp, _ => DeliveryProtocol.Sftp };
        var d = _manager.Settings.Destinations.Find(d => d.ViaPc == r.ViaId && d.Port == r.Port && d.Protocol == protocol && d.Username == r.User && string.Equals(d.Host, r.Host, StringComparison.OrdinalIgnoreCase));
        if (d == null)
        {
            d = new DestinationProfile
            {
                Name = FreeName(r.ViaName == null ? r.Host : $"{r.Host} via {r.ViaName}"), Protocol = protocol, Host = r.Host, Port = r.Port, Username = r.User,
                ViaPc = r.ViaId, ViaPcName = r.ViaName, AllowLegacySsh = r.Old, RemoteFolder = r.Folder.Length > 0 ? r.Folder : "/",
                /* Said on the window's button: FTP isn't encrypted beyond that PC. */
                PlainFtpAccepted = protocol == DeliveryProtocol.Ftp,
            };
            _manager.Settings.Destinations.Add(d);
            _manager.SaveSettings();
        }
        return r.Folder.Length > 0 && r.Folder != d.RemoteFolder ? JobManager.WithFolder(d, r.Folder) : d;
    }

    // ---- what you ask for ------------------------------------------------------------------------

    internal async Task DoAsync(RemoteWant w)
    {
        try
        {
            switch (w.What)
            {
                case "pause": if (Job(w.Id) is { } p) _manager.Pause(p); return;
                case "resume": if (Job(w.Id) is { } r) _manager.Resume(r); return;
                case "remove": if (Job(w.Id) is { } x) { _manager.Remove(x); Tidy(x); TellSoon(); } return;
            }
            foreach (var r in w.Routers) RemotePath.CheckText(r.Folder, "folder");
            var to = w.PcIds.Select(PcServer).OfType<DestinationProfile>().Concat(w.Routers.Select(RouterServer)).ToList();
            if (to.Count == 0) return;
            if (w.What == "browse") { Browse?.Invoke(to[0]); return; }
            if (w.What == "fetch") { await Task.Run(() => FetchAsync(to[0], w.Paths)).ConfigureAwait(false); return; }
            var paths = w.What switch
            {
                "files" => Pick?.Invoke(false),
                "folder" => Pick?.Invoke(true),
                "paste" => Copied?.Invoke(),
                _ => w.Paths,
            } ?? Array.Empty<string>();
            if (w.What == "paste" && paths.Count == 0) { Say("Copy files in Windows first."); return; }
            await Task.Run(() => SendAsync(paths, to)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Say(DeliveryCoordinator.Describe(ex)); }
    }

    private void Say(string words) => Said?.Invoke(this, words);
    private TransferJob? Job(string id) => Guid.TryParse(id, out var g) ? _manager.Jobs.FirstOrDefault(j => j.Id == g) : null;

    private IDeliveryTarget Open(DestinationProfile p) => (_manager.TargetFactory ?? throw new InvalidOperationException("Delivery support is not loaded."))(p);

    internal async Task SendAsync(IReadOnlyList<string> paths, IReadOnlyList<DestinationProfile> to)
    {
        var many = paths.Count > 1 || paths.Any(Directory.Exists);
        var batch = many ? Guid.NewGuid() : (Guid?)null;
        foreach (var path in paths)
        {
            if (File.Exists(path)) { _manager.AddUpload(path, to, batch: batch); continue; }
            if (!Directory.Exists(path)) continue;
            /* The folders first, on each; then every file is a job of its own, so one that fails doesn't stop the rest. */
            var root = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            var folders = new List<string> { "" };
            var files = new List<(string File, string In)>();
            void Walk(string at, string inside, int depth)
            {
                foreach (var f in new DirectoryInfo(at).EnumerateFileSystemInfos())
                {
                    if (files.Count >= MostFiles || folders.Count >= MostFiles) throw new InvalidOperationException($"{root} holds more than {MostFiles:N0} files. Zip it first: one large file also goes faster.");
                    /* A link could lead out of the folder you chose, or round in circles. */
                    if (f.LinkTarget != null) continue;
                    if (f is FileInfo) files.Add((f.FullName, inside));
                    else if (depth < Deepest) { folders.Add(inside + "/" + f.Name); Walk(f.FullName, inside + "/" + f.Name, depth + 1); }
                }
            }
            Walk(root, "", 0);
            var name = Path.GetFileName(root);
            foreach (var d in to)
            {
                await using var target = Open(d);
                await target.PreflightAsync(0, CancellationToken.None).ConfigureAwait(false);
                foreach (var f in folders) await target.CreateFolderAsync(Under(d.RemoteFolder, name + f), CancellationToken.None).ConfigureAwait(false);
            }
            foreach (var (file, inside) in files)
                _manager.AddUpload(file, to.Select(d => JobManager.WithFolder(d, Under(d.RemoteFolder, name + inside))).ToList(), batch: batch, batchName: name);
        }
    }

    private static string Under(string folder, string path) => path.Split('/').Aggregate(folder, RemotePath.Combine);

    internal async Task FetchAsync(DestinationProfile from, IReadOnlyList<string> paths)
    {
        var here = _manager.Settings.DefaultFolder;
        Directory.CreateDirectory(here);
        await using var target = Open(from);
        await target.PreflightAsync(0, CancellationToken.None).ConfigureAwait(false);
        var count = 0;
        async Task Walk(string remote, string local, int depth)
        {
            Directory.CreateDirectory(local);
            if (depth > Deepest) return;
            foreach (var e in await target.ListAsync(remote, CancellationToken.None).ConfigureAwait(false))
            {
                if (e.IsLink) continue;
                if (++count > MostFiles) throw new InvalidOperationException($"More than {MostFiles:N0} files: zip them there first.");
                if (e.IsDirectory) await Walk(e.FullPath, SegmentedDownloader.PathInside(local, e.Name), depth + 1).ConfigureAwait(false);
                else _manager.AddRemoteFetch(from, e.FullPath, local);
            }
        }
        foreach (var path in paths)
        {
            RemotePath.CheckText(path, "path");
            if (await target.ExistsAsync(path, CancellationToken.None).ConfigureAwait(false)) _manager.AddRemoteFetch(from, path, here);
            else await Walk(path, SegmentedDownloader.UniquePath(SegmentedDownloader.PathInside(here, path[(path.LastIndexOf('/') + 1)..])), 0).ConfigureAwait(false);
        }
    }

    // ---- what the window shows -------------------------------------------------------------------

    private static bool Remote(DestinationProfile? d) => d != null && (d.Protocol == DeliveryProtocol.RemotePc || d.ViaPc != null);
    /// <summary>The rest is in Transfers.</summary>
    private static bool IsOurs(TransferJob j) => !j.DryRun && !j.Removed && (Remote(j.RemoteSourceProfile) || j.Deliveries.Any(d => Remote(d.Destination)));

    private void TellSoon()
    {
        if (Interlocked.Exchange(ref _toTell, 1) == 0) _telling.Change(250, Timeout.Infinite);
    }

    internal static List<object> Rows(IEnumerable<TransferJob> jobs)
    {
        var rows = new List<object>();
        foreach (var j in jobs.Where(IsOurs).TakeLast(MostShown))
        {
            var name = Path.GetFileName(j.LocalPath ?? j.RemoteSource ?? "");
            var state = j.State switch
            {
                JobState.Completed => "done",
                JobState.Paused => "paused",
                JobState.Failed or JobState.VerificationFailed or JobState.PartlyDelivered => "failed",
                JobState.Queued => "waiting",
                _ => "going",
            };
            if (j.Kind == JobKind.RemoteFetch)
            {
                rows.Add(new { id = j.Id.ToString("N"), name, with = "from " + j.RemoteSourceProfile?.Name, state, size = j.TotalBytes ?? 0, done = state == "done" ? j.TotalBytes ?? 0 : j.ProgressBytes, say = j.Error ?? (state == "done" ? j.Verification?.State == Verify.VerificationState.Verified ? "Saved and checked" : "Saved, not checked" : "") });
                continue;
            }
            long size = 0;
            try { if (j.LocalPath != null) size = new FileInfo(j.LocalPath).Length; } catch (IOException) { }
            foreach (var d in j.Deliveries.ToList())
            {
                var own = d.Step switch { DeliveryStep.Done => "done", DeliveryStep.Failed => "failed", _ => state is "done" or "failed" ? "waiting" : state };
                rows.Add(new
                {
                    id = j.Id.ToString("N"), name, with = "to " + d.Destination.Name, state = own, size, done = own == "done" ? size : d.BytesSent,
                    say = own switch { "done" => d.Skipped ? "Already there, the same file" : d.Check == RemoteCheckLevel.Verified ? "Sent and checked" : "Sent, size checked", "failed" => d.Message, _ => d.Step is DeliveryStep.VerifyRemote or DeliveryStep.Publish or DeliveryStep.Backup ? "Checking the copy" : "" },
                });
            }
        }
        return rows;
    }

    private void TellJobs()
    {
        Interlocked.Exchange(ref _toTell, 0);
        _link.ShowJobs(Rows(_manager.Jobs));
    }

    // ---- dropped files ---------------------------------------------------------------------------

    private bool IsDropped(string? path) => path != null && path.StartsWith(_dropped + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>The copy of a dropped file has done its work.</summary>
    private void Tidy(TransferJob job)
    {
        if (!IsDropped(job.LocalPath)) return;
        Delete(job.LocalPath!);
    }

    private static void Delete(string file)
    {
        try { File.Delete(file); Directory.Delete(Path.GetDirectoryName(file)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Once, after the queue is back: copies no transfer needs any more.</summary>
    public void TidyAtStart()
    {
        if (!Directory.Exists(_dropped)) return;
        var needed = _manager.Jobs.Select(j => j.LocalPath).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var place in new DirectoryInfo(_dropped).EnumerateDirectories().Where(d => d.LinkTarget == null))
            foreach (var f in place.EnumerateFiles().Where(f => !needed.Contains(f.FullName)).ToList()) Delete(f.FullName);
    }

    public void Dispose()
    {
        _manager.JobAdded -= OnJob;
        _manager.JobChanged -= OnJob;
        _telling.Dispose();
    }
}
