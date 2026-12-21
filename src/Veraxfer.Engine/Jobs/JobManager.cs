using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Doctor;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;

namespace Veraxfer.Engine.Jobs;

public enum JobKind { Download, Upload, RemoteFetch }

public enum JobState { Queued, Running, Delivering, Completed, VerificationFailed, Failed, Paused, PartlyDelivered }

/// <summary>
/// A transfer row. Downloads may continue into delivery; uploads start from a local file;
/// remote fetches pull a file from a saved server (Explorer).
/// </summary>
public sealed class TransferJob
{
    internal CancellationTokenSource? Cts;

    public Guid Id { get; } = Guid.NewGuid();
    public required JobKind Kind { get; init; }
    public DownloadRequest? Request { get; internal set; }
    public SegmentedDownloader? Downloader { get; internal set; }
    public string? LocalPath { get; internal set; }
    public string? RemoteSource { get; init; }
    public DestinationProfile? RemoteSourceProfile { get; init; }
    private volatile List<DeliveryRun> _deliveries = new();
    /// <summary>
    /// Filled before the job is shown. A transfer thread that adds to it later swaps in a new list, so a
    /// window drawing the old one never sees it change underneath.
    /// </summary>
    public List<DeliveryRun> Deliveries => _deliveries;
    internal void AddDeliveriesLater(IEnumerable<DeliveryRun> more) => _deliveries = _deliveries.Concat(more).ToList();
    public JobState State { get; internal set; } = JobState.Queued;
    public string? Error { get; internal set; }
    public string? LocalSha256 { get; internal set; }
    /// <summary>For a file brought back after a restart: what it hashed to when it was checked, so a file changed since is never sent.</summary>
    public string? ExpectedLocalSha256 { get; internal set; }
    public VerificationResult? Verification { get; internal set; }
    public DateTime Added { get; } = DateTime.Now;
    public Task? Running { get; internal set; }

    /// <summary>
    /// True from the moment a run is started until it has fully finished (including History).
    /// A resumed job waits for this, so two runs never write the same .part file.
    /// </summary>
    internal bool Active { get; set; }

    /// <summary>Removed from the list: it is stopped and never recorded in History.</summary>
    public bool Removed { get; internal set; }
    public bool DryRun { get; init; }
    /// <summary>Most destinations at once (0 = all). Many devices share one link and often one jump host.</summary>
    public int MaxAtOnce { get; set; }
    /// <summary>Send to this many first; only if all of them succeed do the rest follow (0 = off).</summary>
    public int TryFirst { get; set; }
    public long ProgressBytes { get; internal set; }
    public long? TotalBytes { get; internal set; }
    /// <summary>Files sent together (a folder upload) share this, so the live view can show them as one grid.</summary>
    public Guid? Batch { get; init; }
    public string? BatchName { get; init; }

    public string DisplayName => Path.GetFileName(
        Downloader?.FinalPath ?? LocalPath ?? Request?.FileName
        ?? (RemoteSource != null ? RemoteSource : Request?.Url.AbsolutePath) ?? "transfer");

    public Verdict? CurrentVerdict() => Downloader == null ? null :
        TransferDoctor.Evaluate(Downloader.Ramp.Samples, Downloader.LinkCapacityBytesPerSecond, Downloader.DiskShare, Downloader.RetransmitRatio,
            Downloader.DroppedLinks.Count, Downloader.CanResume,
            Downloader.LinkLatencyMs.Values.DefaultIfEmpty().Min() is var rtt and > 0 ? (double?)rtt : null, Downloader.DiskBytesPerSecond);

    public void Pause() => Cts?.Cancel();

    /// <summary>Time Machine: events and speeds from every run so far (a resume adds a new run).</summary>
    internal List<TimelineEvent> TimelineSoFar { get; } = new();
    internal List<SpeedPoint> SpeedsSoFar { get; } = new();

    /// <summary>Automatic retries after the network came back (reset when you resume it yourself).</summary>
    public int AutoRetries { get; internal set; }

    /// <summary>Why a policy paused it (shown on the row), or null.</summary>
    public string? PausedFor { get; internal set; }

    /// <summary>When the last run ended (finished, failed or paused); null while it runs or waits.</summary>
    public DateTime? FinishedAt { get; internal set; }

    /// <summary>Time spent transferring in earlier runs: a resume adds to it, so Elapsed does not start again at 0.</summary>
    public TimeSpan EarlierRuns { get; internal set; }

    private FileCategory? _category;

    /// <summary>The tab it belongs in: by name while it transfers, by content once it is a finished file here.</summary>
    public FileCategory Category
    {
        get
        {
            if (_category is { } known) return known;
            if (State == JobState.Completed && LocalPath != null && File.Exists(LocalPath)) return (_category = FileTypes.FromFile(LocalPath)).Value;
            return FileTypes.FromName(DisplayName);
        }
    }

    /// <summary>Stopped because its time-limited link ran out.</summary>
    public bool LinkExpired => State == JobState.Failed && Downloader?.LinkExpired == true;
}

/// <summary>Queue, concurrency, delivery and history for every transfer. The UI only talks to this.</summary>
public sealed class JobManager : IDisposable
{
    private readonly List<TransferJob> _jobs = new();
    private readonly object _lock = new();

    public Settings Settings { get; }
    public LinkManager Links { get; } = new();
    /// <summary>Download speed limit for all transfers together (web downloads and downloads from servers).</summary>
    public RateLimiter Limiter { get; } = new();
    /// <summary>Upload speed limit for all deliveries together.</summary>
    public RateLimiter UploadLimiter { get; } = new();

    /// <summary>Polite network mode: fed once a second by the app with the adapters' total traffic.</summary>
    public PoliteMode Polite { get; } = new();
    /// <summary>Each running job's own byte count at the last step, so a job that starts or ends never looks like a burst.</summary>
    private readonly Dictionary<Guid, long> _ownBytes = new();

    /// <summary>
    /// One polite-mode step. totalBytes is all traffic on this PC's adapters since the last step;
    /// VeraXfer's own share is worked out here from its transfers. Off: any ceiling is removed.
    /// </summary>
    public void PoliteTick(long totalBytes, double seconds)
    {
        var delta = OwnBytesSinceLastTick();
        double? ceiling = null;
        if (Settings.PoliteNetwork && seconds > 0) ceiling = Polite.Update(totalBytes / seconds, delta / seconds);
        else if (Polite.Yielding) Polite.Reset();
        if (Limiter.CeilingBytesPerSecond != ceiling) Limiter.CeilingBytesPerSecond = ceiling;
        if (UploadLimiter.CeilingBytesPerSecond != ceiling) UploadLimiter.CeilingBytesPerSecond = ceiling;
    }

    /// <summary>
    /// What VeraXfer itself moved since the last step: downloaded bytes, bytes sent to every server and bytes fetched
    /// from servers, per job. A job seen for the first time only sets its starting point.
    /// </summary>
    internal long OwnBytesSinceLastTick()
    {
        var delta = 0L;
        var seen = new HashSet<Guid>();
        foreach (var j in Jobs.Where(j => j.State is JobState.Running or JobState.Delivering))
        {
            var now = (j.Downloader?.BytesDone ?? 0) + j.ProgressBytes + j.Deliveries.Sum(d => d.BytesSent);
            seen.Add(j.Id);
            lock (_ownBytes)
            {
                if (_ownBytes.TryGetValue(j.Id, out var was)) delta += Math.Max(0, now - was);
                _ownBytes[j.Id] = now;
            }
        }
        lock (_ownBytes)
            foreach (var gone in _ownBytes.Keys.Where(k => !seen.Contains(k)).ToList()) _ownBytes.Remove(gone);
        return delta;
    }

    public HistoryStore History { get; } = new();
    public ISecretStore Secrets { get; set; } = new MemorySecretStore();
    public HostKeyStore HostKeys { get; } = new();

    /// <summary>Creates SFTP/SCP/FTP targets; supplied by the Veraxfer.Delivery assembly.</summary>
    public Func<DestinationProfile, IDeliveryTarget>? TargetFactory { get; set; }

    public event EventHandler<TransferJob>? JobAdded;
    public event EventHandler<TransferJob>? JobChanged;

    public JobManager(Settings? settings = null)
    {
        Settings = settings ?? Settings.Load();
        foreach (var id in Settings.MeteredAllowed) Links.AllowMetered(id, true);
        Limiter.LimitMbps = Settings.SpeedLimitMbps;
        UploadLimiter.LimitMbps = Settings.UploadLimitMbps;
        Links.PreferWired = Settings.PreferWired;
        ApplyProxy();
        Links.LinksChanged += (_, _) => NetworkChanged();
        _scheduleTimer = new Timer(_ => EngineLog.Guard("schedule", ScheduleTick), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    private readonly Timer _scheduleTimer;
    private readonly HashSet<Guid> _pausedForSchedule = new();

    /// <summary>Set when the app closes: nothing new starts after this, whatever finishes.</summary>
    private volatile bool _closing;
    /// <summary>Set while the PC goes to sleep: queued jobs wait instead of starting into a network that is going away.</summary>
    private volatile bool _holding;

    /// <summary>Stops queued jobs from starting (sleep) or lets them start again (wake).</summary>
    public void Hold(bool hold)
    {
        _holding = hold;
        if (!hold) Pump();
    }

    /// <summary>
    /// After waking: continues what sleep paused, unless the PC is now on battery with "pause on
    /// battery" on, in which case they wait for power like anything else.
    /// </summary>
    public void ResumeAfterSleep(IEnumerable<TransferJob> jobs, bool onBattery)
    {
        foreach (var job in jobs)
        {
            if (onBattery && Settings.PauseOnBattery)
            {
                lock (_lock) _pausedForBattery.Add(job.Id);
                job.PausedFor = "Paused on battery · continues on power";
                if (job.State == JobState.Queued) Pause(job);
                Changed(job);
            }
            else Resume(job);
        }
        Hold(false);
    }

    /// <summary>
    /// Twice a minute: scheduled transfers start when their hours begin, pause (checkpoint saved)
    /// when they end, and continue at the next start.
    /// </summary>
    internal void ScheduleTick()
    {
        if (_closing) return;
        var inHours = Settings.InScheduledHours(DateTime.Now);
        if (inHours)
        {
            List<Guid> ids;
            lock (_lock) { ids = _pausedForSchedule.ToList(); _pausedForSchedule.Clear(); }
            foreach (var job in Jobs.Where(j => ids.Contains(j.Id) && j.State == JobState.Paused && j.PausedFor != null))
            {
                job.PausedFor = null;
                ResumeCore(job);
            }
            Pump();
            return;
        }
        foreach (var job in Jobs.Where(j => j.Request?.WaitForSchedule == true && j.State is JobState.Running))
        {
            lock (_lock) _pausedForSchedule.Add(job.Id);
            job.PausedFor = $"Paused outside scheduled hours · continues at {Settings.ScheduleFrom:hh\\:mm}";
            Pause(job);
        }
    }

    // ---- policies ---------------------------------------------------------------------

    private readonly HashSet<Guid> _pausedForBattery = new();
    private int _networkChange;

    /// <summary>Retries in a row a download gets from "the network is back"; after that it waits for you.</summary>
    public const int MaxAutoRetries = 3;

    /// <summary>
    /// The network changed: after it has settled (5 s, so a flapping Wi-Fi does not trigger a storm),
    /// downloads that stopped only because the network went away are continued.
    /// </summary>
    private void NetworkChanged()
    {
        if (!Settings.ResumeWhenOnline) return;
        var mine = Interlocked.Increment(ref _networkChange);
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (_closing || mine != Volatile.Read(ref _networkChange) || !System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable()) return;
            foreach (var job in Jobs.Where(j => j.State == JobState.Failed && j.Downloader?.FailedOnNetwork == true && j.AutoRetries < MaxAutoRetries))
            {
                job.AutoRetries++;
                ResumeCore(job);
            }
        });
    }

    /// <summary>On battery: pause what is running or waiting, and remember which ones to continue.</summary>
    public void PowerChanged(bool onBattery)
    {
        if (onBattery && Settings.PauseOnBattery)
        {
            foreach (var job in Jobs.Where(j => j.State is JobState.Queued or JobState.Running or JobState.Delivering))
            {
                lock (_lock) _pausedForBattery.Add(job.Id);
                job.PausedFor = "Paused on battery · continues on power";
                Pause(job);
            }
        }
        else if (!onBattery)
        {
            List<Guid> ids;
            lock (_lock) { ids = _pausedForBattery.ToList(); _pausedForBattery.Clear(); }
            foreach (var job in Jobs.Where(j => ids.Contains(j.Id) && j.State == JobState.Paused && j.PausedFor != null))
            {
                job.PausedFor = null;
                ResumeCore(job);
            }
        }
    }

    public IReadOnlyList<TransferJob> Jobs
    {
        get { lock (_lock) return _jobs.ToList(); }
    }

    public DestinationProfile? Destination(string name) =>
        Settings.Destinations.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));

    public Recipe? FindRecipe(string? name) => string.IsNullOrWhiteSpace(name) ? null :
        Settings.Recipes.FirstOrDefault(r => string.Equals(r.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Reads a file's code signature (Windows only; supplied by the app). Null = not available.</summary>
    public Func<string, SignatureInfo?>? ReadSignature { get; set; }

    /// <summary>Apply each category's default recipe (Settings) to new downloads; the command line turns it off.</summary>
    public bool ApplyCategoryRecipes { get; set; } = true;

    public TransferJob AddDownload(DownloadRequest request)
    {
        /* A cloud share link becomes the file's own address. The browser's cookies were for the share page,
           a different site, so they don't go along. */
        if (CloudLinks.ToDirect(request.Url) is { } direct)
            request = request with { Url = direct.Direct, CookieHeader = null, Authorization = null, Referrer = null };
        /* A sign-in you chose to remember (or Windows sign-in you allowed) for this site goes with it. */
        if (request.SignIn == null)
        {
            var origin = WebSignIn.OriginOf(request.Url);
            if (Settings.WindowsSignInSites.Contains(origin.GetLeftPart(UriPartial.Authority), StringComparer.OrdinalIgnoreCase))
                request = request with { SignIn = WebSignIn.Windows(origin) };
            /* The vault is only opened for a site known to have a remembered sign-in, so other downloads never ask for the master password. */
            else if (Settings.RememberedSignInSites.Contains(origin.GetLeftPart(UriPartial.Authority), StringComparer.OrdinalIgnoreCase)
                     && Secrets.Get(WebSignIn.SecretKey(origin)) is { } saved && saved.IndexOf('\n') is var nl and > 0)
                request = request with { SignIn = WebSignIn.Password(origin, new[] { "Basic", "Digest", "NTLM", "Negotiate" }, saved[..nl], saved[(nl + 1)..]) };
        }
        /* A download with no recipe of its own gets its category's default one (Software → its folder, SHA-256 rule...). */
        if (ApplyCategoryRecipes && request.Recipe == null && !request.AsAsked)
        {
            var name = request.FileName ?? Path.GetFileName(Uri.UnescapeDataString(request.Url.AbsolutePath));
            if (Settings.CategoryRecipes.TryGetValue(FileTypes.FromName(name).ToString(), out var recipeName) && FindRecipe(recipeName) is { } recipe)
                request = recipe.ApplyTo(request);
        }
        var job = new TransferJob { Kind = JobKind.Download, Request = request };
        /* The servers it goes on to are known now: filled before anyone can see the job, never while the window draws it. */
        if (request.DeliverTo is { Count: > 0 })
            foreach (var d in request.DeliverTo.Select(Destination).OfType<DestinationProfile>().Distinct())
                job.Deliveries.Add(new DeliveryRun { Destination = d, KeepBackup = request.KeepBackup, RunAfterCommand = d.AfterCommand != null && d.AfterCommandNoAsk });
        Track(job);
        return job;
    }

    public TransferJob AddUpload(string localPath, IEnumerable<DestinationProfile> destinations, bool dryRun = false, string? remoteName = null,
        int maxAtOnce = 0, int tryFirst = 0, bool runAfterCommands = false, Guid? batch = null, string? batchName = null)
    {
        if (remoteName != null) RemotePath.CheckText(remoteName, "file name");
        var job = new TransferJob
        {
            Kind = JobKind.Upload, DryRun = dryRun, MaxAtOnce = Math.Max(0, maxAtOnce), TryFirst = Math.Max(0, tryFirst),
            Batch = batch, BatchName = batchName,
        };
        job.LocalPath = localPath;
        /* The same server twice would mean two uploads racing over one remote file. */
        /* A server's after-delivery command runs only when it was approved for this job, or set to run without asking. */
        foreach (var d in destinations.Distinct())
            job.Deliveries.Add(new DeliveryRun { Destination = d, RemoteName = remoteName, RunAfterCommand = d.AfterCommand != null && (runAfterCommands || d.AfterCommandNoAsk) });
        Track(job);
        return job;
    }

    /// <summary>The jobs sent together with this one (itself included), in the order they were added.</summary>
    public IReadOnlyList<TransferJob> BatchOf(TransferJob job) =>
        job.Batch is { } id ? Jobs.Where(j => j.Batch == id).ToList() : new[] { job };

    public TransferJob AddRemoteFetch(DestinationProfile from, string remotePath, string localFolder)
    {
        var job = new TransferJob { Kind = JobKind.RemoteFetch, RemoteSource = remotePath, RemoteSourceProfile = from };
        // The remote name is untrusted: cleaned, kept inside the folder, never overwriting a file already there.
        /* Held for this job until it ends, so a second fetch of the same name into the same folder gets its own .part. */
        job.LocalPath = SegmentedDownloader.UniquePath(SegmentedDownloader.PathInside(localFolder, remotePath), reserve: true, partsTaken: true);
        Track(job);
        return job;
    }

    private void Track(TransferJob job)
    {
        lock (_lock) _jobs.Add(job);
        SaveQueueSoon();
        /* A dry run is a check, not a transfer: it gets no row in Transfers. */
        if (!job.DryRun) JobAdded?.Invoke(this, job);
        Pump();
    }

    /// <summary>Continues a job you chose to continue (resets the automatic-retry count and any policy pause).</summary>
    public void Resume(TransferJob job)
    {
        job.AutoRetries = 0;
        job.PausedFor = null;
        ResumeCore(job);
    }

    private void ResumeCore(TransferJob job)
    {
        if (_closing) return;
        if (job.State is not (JobState.Paused or JobState.Failed or JobState.PartlyDelivered
            or JobState.VerificationFailed)) return;
        job.State = JobState.Queued;
        job.FinishedAt = null;
        job.Error = null;
        foreach (var d in job.Deliveries.Where(d => !d.Succeeded)) { d.Step = DeliveryStep.Waiting; d.Attempts = 0; d.Message = ""; }
        Changed(job);
        Pump();
    }

    /// <summary>Retries a download that stopped at a sign-in, now with one (for its own site only).</summary>
    public bool SignInAndRetry(TransferJob job, System.Net.ICredentials signIn)
    {
        if (job.Kind != JobKind.Download || job.Request == null) return false;
        lock (_lock)
        {
            if (job.Active || job.State is not JobState.Failed) return false;
            job.Request = job.Request with { SignIn = signIn };
        }
        Resume(job);
        return true;
    }

    /// <summary>
    /// Continues a paused or failed download from a fresh address. Cookies and sign-ins stay only when the site
    /// is the same; a link to another site gets the fresh link's own cookie (from the browser) or none.
    /// </summary>
    public bool UseNewLink(TransferJob job, Uri url, string? cookie = null)
    {
        if (job.Kind != JobKind.Download || job.Request == null) return false;
        if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) return false;
        lock (_lock)
        {
            if (job.Active || job.State is not (JobState.Failed or JobState.Paused)) return false;
            var sameSite = string.Equals(job.Request.Url.GetLeftPart(UriPartial.Authority), url.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
            job.Request = sameSite
                ? job.Request with { Url = url, CookieHeader = cookie ?? job.Request.CookieHeader }
                : job.Request with { Url = url, CookieHeader = cookie, Authorization = null, SignIn = null };
        }
        Resume(job);
        return true;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RateLimiter> _linkLimiters = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The shared limiter for one link (all downloads on it together), or null when it has no limit.</summary>
    public RateLimiter? LinkLimiter(string linkId) =>
        Settings.LinkLimitsMbps.TryGetValue(linkId, out var mbps) && mbps > 0
            ? _linkLimiters.GetOrAdd(linkId, _ => new RateLimiter { LimitMbps = mbps })
            : null;

    /// <summary>Sets (or with null removes) one link's download limit; running downloads follow at once.</summary>
    public void SetLinkLimit(string linkId, double? mbps)
    {
        if (mbps is > 0) Settings.LinkLimitsMbps[linkId] = mbps.Value; else Settings.LinkLimitsMbps.Remove(linkId);
        _linkLimiters.GetOrAdd(linkId, _ => new RateLimiter()).LimitMbps = mbps is > 0 ? mbps : null;
    }

    /// <summary>Queue order: this waiting transfer starts before the others still waiting.</summary>
    public void StartNext(TransferJob job) => MoveInQueue(job, toFront: true);

    /// <summary>Queue order: this waiting transfer starts after the others still waiting.</summary>
    public void StartLast(TransferJob job) => MoveInQueue(job, toFront: false);

    private void MoveInQueue(TransferJob job, bool toFront)
    {
        lock (_lock)
        {
            if (!_jobs.Remove(job)) return;
            if (toFront)
            {
                var firstWaiting = _jobs.FindIndex(j => j.State == JobState.Queued && !j.Active);
                _jobs.Insert(firstWaiting < 0 ? _jobs.Count : firstWaiting, job);
            }
            else _jobs.Add(job);
        }
        SaveQueueSoon();
        Changed(job);
    }

    /// <summary>Starts a waiting transfer now, even when the "transfers at once" limit is reached.</summary>
    public void StartNow(TransferJob job)
    {
        lock (_lock)
        {
            if (job.State != JobState.Queued || job.Active) return;
            job.Active = true;
            job.Cts = new CancellationTokenSource();
            job.State = JobState.Running;
            job.Running = Task.Run(() => RunAsync(job, job.Cts.Token));
        }
        Changed(job);
    }

    /// <summary>
    /// Pauses a job; one still waiting in the queue is simply held back. That includes one waiting for its previous run
    /// to finish: Pump would start it as soon as that run ends.
    /// </summary>
    public void Pause(TransferJob job)
    {
        var held = false;
        lock (_lock)
        {
            if (job.State == JobState.Queued) { job.State = JobState.Paused; held = true; }
        }
        if (held) Changed(job);
        else job.Pause();
    }

    /// <summary>
    /// Takes a job off the list. An unfinished download's partial file and its resume data (which holds the
    /// source address) are deleted too, once the job has stopped writing; a finished file is never touched.
    /// </summary>
    public void Remove(TransferJob job)
    {
        /* Under the queue's lock: the job can't be started between being marked removed and leaving the list. */
        lock (_lock)
        {
            job.Removed = true;
            _jobs.Remove(job);
        }
        job.Pause();
        SaveQueueSoon();
        if (job.Kind == JobKind.RemoteFetch) SegmentedDownloader.ReleasePath(job.LocalPath);
        var leftovers = Leftovers(job).Where(p => !InUseByAnother(job, p)).ToList();
        if (leftovers.Count == 0) return;
        _ = Task.Run(async () =>
        {
            /* Wait for the job to let go of the file, at most a short while. */
            if (job.Running is { } running)
            {
                /* However it ended (or not yet, after 15 seconds), the leftovers are tried next. */
                try { await running.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
                catch (Exception) { }
            }
            foreach (var path in leftovers)
            {
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    /* Asked again right before deleting: a newer run of the same address may have taken the file since. */
                    if (InUseByAnother(job, path)) break;
                    try { if (File.Exists(path) && !LocalFiles.IsLink(path)) File.Delete(path); break; }
                    catch (IOException) { await Task.Delay(500).ConfigureAwait(false); }
                    catch (UnauthorizedAccessException) { break; }
                }
            }
        });
    }

    /// <summary>A partial file another job on the list is using is that job's, not this one's.</summary>
    private bool InUseByAnother(TransferJob job, string p) => Jobs.Any(o => o != job && !o.Removed
        && (string.Equals(o.Downloader?.PartPath, p, StringComparison.OrdinalIgnoreCase)
            || string.Equals(o.Downloader?.PartPath is { } op ? Checkpoint.PathFor(op) : null, p, StringComparison.OrdinalIgnoreCase)
            || (o.Kind == JobKind.RemoteFetch && o.LocalPath != null && p.StartsWith(o.LocalPath + ".part", StringComparison.OrdinalIgnoreCase))));

    /// <summary>The partial file and its resume data of an unfinished download or server fetch; empty otherwise.</summary>
    public static List<string> Leftovers(TransferJob job)
    {
        var list = new List<string>();
        if (job.State == JobState.Completed || job.State == JobState.PartlyDelivered) return list;
        if (job.Kind == JobKind.Download && job.Downloader?.PartPath is { } part
            && part.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(part);
            list.Add(Checkpoint.PathFor(part));
        }
        else if (job.Kind == JobKind.RemoteFetch && job.LocalPath is { } local)
        {
            list.Add(local + ".part");
            list.Add(local + ".part.vxfetch");
        }
        return list;
    }

    private void Pump()
    {
        if (_closing || _holding) return;
        lock (_lock)
        {
            var running = _jobs.Count(j => j.State is JobState.Running or JobState.Delivering);
            /* A job whose previous run is still finishing waits; its own end calls Pump again. */
            var inHours = Settings.InScheduledHours(DateTime.Now);
            foreach (var job in _jobs.Where(j => j.State == JobState.Queued && !j.Active && !j.Removed))
            {
                if (job.Request?.WaitForSchedule == true && !inHours) continue;
                if (running >= Math.Max(1, Settings.MaxConcurrentJobs)) break;
                job.Active = true;
                job.Cts = new CancellationTokenSource();
                job.State = JobState.Running;
                job.Running = Task.Run(() => RunAsync(job, job.Cts.Token));
                running++;
            }
        }
    }

    /// <summary>Tells every listener on its own: one that throws never keeps the others from hearing, nor stops the transfer.</summary>
    private void Changed(TransferJob job)
    {
        if (JobChanged is { } handlers)
            foreach (var h in handlers.GetInvocationList().Cast<EventHandler<TransferJob>>())
                EngineLog.Guard("a transfer's change listener", () => h(this, job));
        SaveQueueSoon();
    }

    // ---- the list survives a restart --------------------------------------------------------

    /// <summary>Save the transfer list between runs (the app turns it on; the command line doesn't).</summary>
    public bool KeepQueue { get; set; }
    private Timer? _saveTimer;
    private int _saveQueued;

    /// <summary>Saves within two seconds of a change, at most once per two seconds.</summary>
    private void SaveQueueSoon()
    {
        if (!KeepQueue || Interlocked.Exchange(ref _saveQueued, 1) == 1) return;
        _saveTimer ??= new Timer(_ => EngineLog.Guard("saving the transfer list", () => { Volatile.Write(ref _saveQueued, 0); if (!_closing) SaveQueue(); }));
        _saveTimer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Writes every unfinished transfer (no cookies, sign-ins or passwords).</summary>
    private readonly object _saveLock = new();

    public void SaveQueue()
    {
        /* One save at a time: a late timer save never lands after (and over) the final one at close. */
        lock (_saveLock) SaveQueueCore();
    }

    private void SaveQueueCore()
    {
        if (!KeepQueue) return;
        /* Transfers with a one-off server (quick connect) aren't kept: after a restart its name could point at a saved
           server, and the file would go somewhere you didn't choose. */
        var saved = Jobs.Where(j => !j.DryRun && !j.Removed && j.State != JobState.Completed && !OneOff(j)).Select(Snapshot).OfType<SavedJob>().ToList();
        try { QueueStore.Save(saved); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The folder a restored delivery goes to: its own saved folder; older saves (one folder for all) only when there was one server.</summary>
    private static string? FolderFor(SavedJob s, string name) =>
        s.Folders != null ? s.Folders.GetValueOrDefault(name) : s.DeliverTo.Count == 1 ? s.RemoteFolder : null;

    private static bool OneOff(TransferJob j) =>
        j.RemoteSourceProfile?.OneOffId != null || j.Deliveries.Any(d => d.Destination.OneOffId != null);

    private static SavedJob? Snapshot(TransferJob j)
    {
        var s = new SavedJob
        {
            Id = j.Id, Kind = j.Kind.ToString(), State = j.State.ToString(), Added = j.Added, LocalPath = j.LocalPath,
            RemoteServer = j.RemoteSourceProfile?.Name, RemoteSource = j.RemoteSource,
            DeliverTo = j.Deliveries.Select(d => d.Destination.Name).ToList(),
            Delivered = j.Deliveries.Where(d => d.Succeeded).Select(d => d.Destination.Name).ToList(),
            RemoteName = j.Deliveries.Select(d => d.RemoteName).FirstOrDefault(n => n != null),
            RemoteFolder = j.Deliveries.Select(d => d.Destination.RemoteFolder).FirstOrDefault(),
            /* Each server's own folder: a send to several servers resumes into each one's folder, not the first one's. */
            Folders = j.Deliveries.GroupBy(d => d.Destination.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Destination.RemoteFolder, StringComparer.OrdinalIgnoreCase),
            RunAfter = j.Deliveries.Where(d => d.RunAfterCommand).Select(d => d.Destination.Name).ToList() is { Count: > 0 } ra ? ra : null,
            RunAfterKept = true,
            MaxAtOnce = j.MaxAtOnce, TryFirst = j.TryFirst, Batch = j.Batch, BatchName = j.BatchName,
        };
        /* Downloaded but not yet delivered everywhere: comes back as delivering the finished file, never as a second download. */
        if (j.Kind == JobKind.Download && j.Downloader?.State == DownloadState.Completed && j.LocalPath is { } done && File.Exists(done))
        {
            /* Only a file that passed every check (hash, signer, the recipe's SHA-256 rule) may come back
               as ready to deliver, and only as the exact bytes that passed. One that was held back stays
               held back: it is not brought back at all. */
            if (j.State is JobState.VerificationFailed || j.LocalSha256 == null) return null;
            if (j.State is JobState.Failed && j.Deliveries.All(d => d.Step == DeliveryStep.Waiting)) return null;
            s.Kind = JobKind.Upload.ToString();
            s.ExpectedSha256 = j.LocalSha256;
            return s.DeliverTo.Count > s.Delivered.Count ? s : null;
        }
        if (j.Kind == JobKind.Upload)
        {
            /* A file that changed after it was checked stays held back: never brought back as something to resume. */
            if (j.State is JobState.VerificationFailed) return null;
            /* Kept through every restart, so a file changed since it was checked is never sent. */
            s.ExpectedSha256 = j.ExpectedLocalSha256;
        }
        if (j.Request is { } r)
        {
            s.Url = QueueStore.Hide(r.Url.ToString());
            s.OutputFolder = r.OutputFolder;
            s.FileName = r.FileName ?? (j.Downloader?.FinalPath is { } fp ? Path.GetFileName(fp) : null);
            s.ExpectedSha256 = r.ExpectedSha256;
            s.ExpectedSha256Source = r.ExpectedSha256Source.ToString();
            s.AutoFindHash = r.AutoFindHash;
            s.PinnedLinks = r.PinnedLinks?.ToList();
            s.MaxConnectionsPerLink = r.MaxConnectionsPerLink;
            s.RequireSha256 = r.RequireSha256;
            s.KeepBackup = r.KeepBackup;
            s.Recipe = r.Recipe;
            s.Mirrors = r.Mirrors?.Select(m => QueueStore.Hide(m.ToString())).ToList();
            s.WaitForSchedule = r.WaitForSchedule;
            s.Referrer = r.Referrer is { } referrer ? QueueStore.Hide(referrer.ToString()) : null;
            s.UserAgent = r.UserAgent;
            /* Cookies and sign-ins are never written: note that they were there. */
            s.NeededSession = r.CookieHeader != null || r.Authorization != null || r.SignIn != null;
            if (s.Url.Length > 8000) return null;
        }
        return s;
    }

    /// <summary>
    /// Brings back the transfers that were unfinished when VeraXfer closed. Downloads continue from
    /// their saved part (the checkpoint proves which bytes are good); ones that needed a browser
    /// session come back paused. Returns how many came back.
    /// </summary>
    public int RestoreQueue()
    {
        if (!KeepQueue) return 0;
        var count = 0;
        foreach (var s in QueueStore.Load().Take(1000))
        {
            try
            {
                if (Restore(s) is { } job) { Track(job); count++; }
            }
            catch (Exception ex) when (ex is ArgumentException or UriFormatException or InvalidOperationException) { }
        }
        return count;
    }

    /// <summary>The same server with another folder (the server's security choices go with it).</summary>
    public static DestinationProfile WithFolder(DestinationProfile p, string folder) => new()
    {
        Name = p.Name, Protocol = p.Protocol, Host = p.Host, Port = p.Port, Username = p.Username, Auth = p.Auth,
        KeyPath = p.KeyPath, RemoteFolder = folder, JumpHost = p.JumpHost, JumpPort = p.JumpPort, JumpUser = p.JumpUser,
        LinkId = p.LinkId, MinimumCheck = p.MinimumCheck, KeepBackup = p.KeepBackup,
        PlainFtpAccepted = p.PlainFtpAccepted, AllowLegacySsh = p.AllowLegacySsh,
        AllowRemoteHashCommand = p.AllowRemoteHashCommand, RememberSecret = p.RememberSecret,
        DeviceCheckCommand = p.DeviceCheckCommand, DeviceCheckHash = p.DeviceCheckHash, FtpActive = p.FtpActive,
        Proxy = p.Proxy, ProxyHost = p.ProxyHost, ProxyPort = p.ProxyPort, SendChangedBlocks = p.SendChangedBlocks,
        AfterCommand = p.AfterCommand, AfterCommandNoAsk = p.AfterCommandNoAsk, Bookmarks = p.Bookmarks, OneOffId = p.OneOffId, ViaPc = p.ViaPc, ViaPcName = p.ViaPcName,
    };

    private TransferJob? Restore(SavedJob s)
    {
        if (!Enum.TryParse<JobKind>(s.Kind, out var kind)) return null;
        TransferJob job;
        switch (kind)
        {
            case JobKind.Download:
                if (!Uri.TryCreate(QueueStore.Reveal(s.Url), UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
                    || string.IsNullOrWhiteSpace(s.OutputFolder)) return null;
                job = new TransferJob
                {
                    Kind = kind, Batch = s.Batch, BatchName = s.BatchName,
                    Request = new DownloadRequest
                    {
                        Url = url, OutputFolder = s.OutputFolder, FileName = s.FileName, ExpectedSha256 = s.ExpectedSha256,
                        /* An unknown or missing source is never taken for one you supplied. */
                        ExpectedSha256Source = Enum.TryParse<HashSource>(s.ExpectedSha256Source, out var hs) && Enum.IsDefined(hs) ? hs : HashSource.Sidecar,
                        AutoFindHash = s.AutoFindHash, PinnedLinks = s.PinnedLinks, MaxConnectionsPerLink = s.MaxConnectionsPerLink,
                        RequireSha256 = s.RequireSha256, KeepBackup = s.KeepBackup, Recipe = s.Recipe, WaitForSchedule = s.WaitForSchedule,
                        Mirrors = s.Mirrors?.Select(m => Uri.TryCreate(QueueStore.Reveal(m), UriKind.Absolute, out var u) ? u : null).OfType<Uri>().ToList(),
                        Referrer = Uri.TryCreate(QueueStore.Reveal(s.Referrer), UriKind.Absolute, out var refUri) ? refUri : null, UserAgent = s.UserAgent,
                    },
                };
                break;
            case JobKind.Upload:
                if (s.LocalPath == null || !File.Exists(s.LocalPath)) return null;
                job = new TransferJob { Kind = kind, LocalPath = s.LocalPath, Batch = s.Batch, BatchName = s.BatchName, ExpectedLocalSha256 = s.ExpectedSha256 };
                break;
            case JobKind.RemoteFetch:
                if (Destination(s.RemoteServer ?? "") is not { } from || s.RemoteSource == null || s.LocalPath == null) return null;
                job = new TransferJob { Kind = kind, RemoteSource = s.RemoteSource, RemoteSourceProfile = from, LocalPath = s.LocalPath };
                break;
            default:
                return null;
        }
        /* The saved file is yours, but checked like anything that reaches a server's command line. */
        if (s.RemoteFolder != null) RemotePath.CheckText(s.RemoteFolder, "folder");
        if (s.RemoteName != null) RemotePath.CheckText(s.RemoteName, "file name");
        /* An older save (no RunAfterKept): an upload with a pinned SHA-256 came from a download, which may not have earned the
           server's "run without asking". */
        var noAskAllowed = !s.RunAfterKept && !(kind == JobKind.Upload && s.ExpectedSha256 != null);
        job.MaxAtOnce = Math.Max(0, s.MaxAtOnce);
        job.TryFirst = Math.Max(0, s.TryFirst);
        foreach (var name in s.DeliverTo.Distinct(StringComparer.OrdinalIgnoreCase))
            if (Destination(name) is { } saved)
                job.Deliveries.Add(new DeliveryRun
                {
                    /* Explorer uploads go to the folder that was open, not the server's default folder. */
                    Destination = FolderFor(s, name) is { } folder && folder != saved.RemoteFolder ? WithFolder(saved, folder) : saved,
                    KeepBackup = job.Request?.KeepBackup, RemoteName = s.RemoteName,
                    /* As it was decided for this delivery before the restart: approved, set to run without asking, or
                       turned off because the downloaded file had no SHA-256 from you. */
                    RunAfterCommand = saved.AfterCommand != null
                                      && (s.RunAfter?.Contains(name, StringComparer.OrdinalIgnoreCase) == true || (noAskAllowed && saved.AfterCommandNoAsk)),
                    Step = s.Delivered.Contains(name, StringComparer.OrdinalIgnoreCase) ? DeliveryStep.Done : DeliveryStep.Waiting,
                });
        if (kind == JobKind.Upload && job.Deliveries.Count == 0) return null;
        /* What was running or waiting continues; what you had paused, or what stopped, stays as it was. */
        var was = Enum.TryParse<JobState>(s.State, out var st) ? st : JobState.Paused;
        /* An upload held back because its file changed is never made resumable (older saves kept it). */
        if (kind == JobKind.Upload && was == JobState.VerificationFailed) return null;
        if (s.NeededSession)
        {
            job.State = JobState.Paused;
            job.PausedFor = "Paused after restart · its sign-in or cookies aren't kept; start it again from the browser if it fails";
        }
        else job.State = was is JobState.Running or JobState.Delivering or JobState.Queued ? JobState.Queued
            : was is JobState.Failed or JobState.VerificationFailed or JobState.PartlyDelivered ? JobState.Failed
            : JobState.Paused;
        if (job.State == JobState.Failed) job.Error = "Stopped before VeraXfer closed. Resume to try again.";
        /* Held like a new fetch's, so a second fetch of the same name never shares its .part. */
        if (kind == JobKind.RemoteFetch) job.LocalPath = SegmentedDownloader.ReserveForResume(job.LocalPath!);
        return job;
    }

    private async Task RunAsync(TransferJob job, CancellationToken ct)
    {
        try
        {
            switch (job.Kind)
            {
                case JobKind.Download:
                    await RunDownloadAsync(job, ct).ConfigureAwait(false);
                    break;
                case JobKind.Upload:
                    job.TotalBytes = new FileInfo(job.LocalPath!).Length;
                    var hashed = await HashVerifier.VerifyAsync(job.LocalPath!, null, ct).ConfigureAwait(false);
                    job.LocalSha256 = hashed.ActualSha256;
                    if (job.ExpectedLocalSha256 != null && !string.Equals(job.ExpectedLocalSha256, job.LocalSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        job.State = JobState.VerificationFailed;
                        job.Error = "This file changed on this PC after it was checked, so it was not sent. Download it again.";
                    }
                    break;
                case JobKind.RemoteFetch:
                    await RunRemoteFetchAsync(job, ct).ConfigureAwait(false);
                    break;
            }

            if (job.State is JobState.Running && job.Deliveries.Count > 0 && job.LocalPath != null && job.LocalSha256 != null)
                await RunDeliveriesAsync(job, ct).ConfigureAwait(false);

            if (job.State is JobState.Running or JobState.Delivering)
            {
                job.State = job.Deliveries.Count == 0 || job.Deliveries.All(d => d.Succeeded) ? JobState.Completed
                    : job.Deliveries.Any(d => d.Succeeded) ? JobState.PartlyDelivered : JobState.Failed;
                if (job.State == JobState.Failed) job.Error ??= job.Deliveries.FirstOrDefault(d => !d.Succeeded)?.Message;
            }
        }
        catch (OperationCanceledException)
        {
            job.State = JobState.Paused;
        }
        catch (Exception ex)
        {
            job.Error = ex.Message;
            job.State = JobState.Failed;
        }
        finally
        {
            /* History and the change event must never stop the queue: whatever they throw,
               the next queued job still starts. */
            try { if (!job.Removed) Record(job); }
            finally
            {
                lock (_lock)
                {
                    job.Running = null; job.Active = false; job.FinishedAt = DateTime.Now;
                    /* A dry run is a check with no row: once it has its answer it leaves the list (the caller keeps the job). */
                    if (job.DryRun && job.State is not (JobState.Queued or JobState.Running or JobState.Delivering)) _jobs.Remove(job);
                }
                try { Changed(job); }
                finally { Pump(); }
            }
        }
    }

    private async Task RunDownloadAsync(TransferJob job, CancellationToken ct)
    {
        var request = job.Request!;
        var downloader = new SegmentedDownloader(request, Links, Limiter) { LinkLimiter = LinkLimiter };
        if (job.Downloader is { Started: var was } old && was != default)
            job.EarlierRuns += ((old.Finished ?? job.FinishedAt ?? DateTime.Now) - was) is { Ticks: > 0 } ran ? ran : TimeSpan.Zero;
        job.Downloader = downloader;
        downloader.Changed += (_, _) => Changed(job);
        if (request.DeliverTo is { Count: > 0 } && job.Deliveries.Count == 0)
            job.AddDeliveriesLater(request.DeliverTo.Select(Destination).OfType<DestinationProfile>().Distinct()
                .Select(d => new DeliveryRun { Destination = d, KeepBackup = request.KeepBackup, RunAfterCommand = d.AfterCommand != null && d.AfterCommandNoAsk }));

        await downloader.RunAsync(ct).ConfigureAwait(false);
        /* Every run (each pause and resume) adds to the job's Time Machine record. */
        lock (job.TimelineSoFar)
        {
            job.TimelineSoFar.AddRange(downloader.Timeline);
            job.SpeedsSoFar.AddRange(downloader.Speeds);
        }
        job.Verification = downloader.Verification;
        job.LocalSha256 = downloader.Verification?.ActualSha256;
        job.LocalPath = downloader.State == DownloadState.Completed ? downloader.FinalPath : downloader.PartPath;
        job.TotalBytes = downloader.Length;
        switch (downloader.State)
        {
            case DownloadState.Paused: throw new OperationCanceledException();
            case DownloadState.VerificationFailed when downloader.MirrorsUsed.Count > 0 && request.Mirrors is { Count: > 0 }:
                /* One of the servers sent a different file. The bad bytes were thrown away, so try
                   once more from the main source alone; the next attempt has no mirrors to retry with. */
                job.Request = request with { Mirrors = null };
                await RunDownloadAsync(job, ct).ConfigureAwait(false);
                if (job.State == JobState.VerificationFailed)
                    job.Error += $" (Mirrors {string.Join(", ", downloader.MirrorsUsed)} were also tried first.)";
                return;
            case DownloadState.VerificationFailed:
                job.State = JobState.VerificationFailed;
                job.Error = "The downloaded file does not match the expected hash.";
                break;
            case DownloadState.Failed:
                job.State = JobState.Failed;
                job.Error = downloader.Error;
                break;
        }
        /* An update must come from the same signer as the version you have: a taken-over account or
           repository can publish a file whose listed hash matches, but not one signed with the publisher's key. */
        if (request.ExpectSigner is { Status: "Valid" } expected && job.State == JobState.Running && job.LocalPath != null && ReadSignature != null)
        {
            var now = ReadSignature(job.LocalPath);
            var problem = now switch
            {
                null or { Status: "Unsigned" } => $"The version you have is signed by {expected.Subject}, but this one is not signed.",
                { Status: not "Valid" } => $"This file's signature is not valid (the version you have is signed by {expected.Subject}).",
                _ when !string.Equals(now.Subject, expected.Subject, StringComparison.Ordinal) => $"Signed by {now.Subject}, but the version you have is signed by {expected.Subject}.",
                _ => null,
            };
            if (problem != null)
            {
                job.State = JobState.VerificationFailed;
                job.Error = problem + " Held back: not delivered. Don't run it unless you know why the signer changed.";
            }
            else if (!string.Equals(now!.Issuer, expected.Issuer, StringComparison.Ordinal))
            {
                /* Same publisher, different certificate authority: normal on some renewals, so it is shown, not blocked. */
                lock (job.TimelineSoFar)
                    job.TimelineSoFar.Add(new TimelineEvent(DateTime.Now, "Problem",
                        $"Same publisher ({now.Subject}), but its certificate now comes from {now.Issuer} instead of {expected.Issuer}. Usual after a renewal; check if unsure."));
            }
        }
        /* A recipe that requires a SHA-256 delivers nothing on a weaker check or none at all. */
        /* A hash served by the same site as the file proves the copy is whole, not that the site is honest. */
        var trusted = job.Verification is { State: VerificationState.Verified, FromSameServer: false };
        if (request.RequireSha256 && job.State == JobState.Running && !trusted)
        {
            job.State = JobState.VerificationFailed;
            job.Error = job.Verification?.State == VerificationState.Verified
                ? "Its only SHA-256 came from the same site as the file, and its recipe needs one you supplied. The file was kept but not delivered."
                : "No SHA-256 to check this file against, and its recipe needs one. The file was kept but not delivered.";
        }
        /* A web download (any site can start one) only runs a server's command unasked when you vouched for the file with a hash. */
        if (job.State == JobState.Running && !trusted && job.Deliveries.Any(d => d.RunAfterCommand))
        {
            foreach (var d in job.Deliveries) d.RunAfterCommand = false;
            lock (job.TimelineSoFar)
                job.TimelineSoFar.Add(new TimelineEvent(DateTime.Now, "Problem",
                    "The after-delivery command won't run by itself: this download has no SHA-256 from you or a recipe. Run it from the server if you trust the file."));
        }
    }

    /// <summary>How often a fetch from a server tells the window about its progress.</summary>
    internal const int ProgressEveryMs = 250;

    private async Task RunRemoteFetchAsync(TransferJob job, CancellationToken ct)
    {
        if (TargetFactory == null) throw new InvalidOperationException("Delivery support is not loaded.");
        await using var target = TargetFactory(job.RemoteSourceProfile!);
        await target.PreflightAsync(0, ct).ConfigureAwait(false);
        var part = job.LocalPath! + ".part";
        LocalFiles.EnsureNotLink(part, Path.GetDirectoryName(job.LocalPath!));
        var size = await target.RemoteSizeAsync(job.RemoteSource!, ct).ConfigureAwait(false);
        var modified = await target.RemoteModifiedAsync(job.RemoteSource!, ct).ConfigureAwait(false);
        job.TotalBytes = size;
        var folder = Path.GetDirectoryName(job.LocalPath!)!;

        /* Resume only when the remote file is provably the same one (same size and modified time
           as when the .part was started); otherwise start over. */
        var marker = part + ".vxfetch";
        var resumeFrom = 0L;
        var expectedMarker = size is { } sz && modified is { } mt
            ? $"{job.RemoteSourceProfile!.Host}|{job.RemoteSource}|{sz}|{mt.Ticks}" : null;
        if (expectedMarker != null && File.Exists(part) && File.Exists(marker))
        {
            try
            {
                var have = new FileInfo(part).Length;
                if (File.ReadAllText(marker) == expectedMarker && have > 0 && have < size) resumeFrom = have;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (expectedMarker != null) SafeFile.WriteAllBytesAtomic(marker, System.Text.Encoding.UTF8.GetBytes(expectedMarker));
        else if (File.Exists(marker)) File.Delete(marker);

        using var disk = size is { } known ? SegmentedDownloader.ReserveDiskSpace(folder, known - resumeFrom) : SegmentedDownloader.DiskReservation.None;

        /* The copy may never grow past the size the server reported, and when the size is
           unknown free space is re-checked as it grows: a server cannot fill the disk. */
        const long recheckEvery = 256L * 1024 * 1024;
        string? stopReason = null;
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lastShown = 0L;
        var progress = new SyncProgress(b =>
        {
            job.ProgressBytes = b;
            if (b % (16 * 1024 * 1024) < 256 * 1024) disk.Written(b - resumeFrom);
            /* Every chunk would redraw the row and queue a save: at most four times a second, and at the last byte. */
            var now = Environment.TickCount64;
            if (now - lastShown >= ProgressEveryMs || b == size)
            {
                lastShown = now;
                Changed(job);
            }
            if (stopReason != null) return;
            if (size is { } s && b > s)
                stopReason = $"The server sent more than the {s:N0} bytes it reported.";
            else if (size == null && b / recheckEvery != (b - 1) / recheckEvery)
            {
                try { SegmentedDownloader.EnsureDiskSpace(folder, recheckEvery); }
                catch (IOException ex) { stopReason = ex.Message; }
            }
            if (stopReason != null) guard.Cancel();
        });
        try
        {
            await target.DownloadAsync(job.RemoteSource!, part, progress, guard.Token, resumeFrom).ConfigureAwait(false);
        }
        catch (Exception) when (stopReason != null && !ct.IsCancellationRequested)
        {
            throw new IOException(stopReason);
        }
        if (stopReason != null) throw new IOException(stopReason);
        var received = new FileInfo(part).Length;
        if (size is { } expected && received != expected)
            throw new IOException($"The copy is {received:N0} bytes but the server reported {expected:N0}.");

        var remoteHash = await target.RemoteSha256Async(job.RemoteSource!, ct).ConfigureAwait(false);
        job.Verification = await HashVerifier.VerifyAsync(part, remoteHash, ct, HashSource.Sidecar).ConfigureAwait(false);
        job.LocalSha256 = job.Verification.ActualSha256;
        var minimum = job.RemoteSourceProfile!.MinimumCheck;
        var reached = remoteHash != null ? RemoteCheckLevel.Verified
                    : size != null ? RemoteCheckLevel.SizeOnly : RemoteCheckLevel.NotChecked;
        if (job.Verification.State != VerificationState.VerificationFailed && reached < minimum)
        {
            /* Same rule as delivering to this server: below its minimum check, never call it done. */
            job.State = JobState.VerificationFailed;
            job.Error = $"{job.RemoteSourceProfile.Name} could not confirm the copy (reached {reached}, minimum {minimum}). It was kept as .part.";
            return;
        }
        if (job.Verification.State == VerificationState.VerificationFailed)
        {
            /* Untrusted bytes are never resumed: Download again starts over. */
            try { File.Delete(marker); } catch (IOException) { }
            job.State = JobState.VerificationFailed;
            job.Error = "The copy does not match the server's hash.";
            return;
        }
        try { File.Delete(marker); } catch (IOException) { }
        SegmentedDownloader.ReleasePath(job.LocalPath);
        var final = SegmentedDownloader.UniquePath(job.LocalPath!);
        File.Move(part, final);
        job.LocalPath = final;
    }

    private async Task RunDeliveriesAsync(TransferJob job, CancellationToken ct)
    {
        if (TargetFactory == null) throw new InvalidOperationException("Delivery support is not loaded.");
        job.State = JobState.Delivering;
        Changed(job);
        var coordinator = new DeliveryCoordinator(TargetFactory);
        // Destinations run side by side, at most MaxAtOnce together; one failing never repeats the ones that succeeded.
        var pending = job.Deliveries.Where(d => !d.Succeeded).ToList();
        var limit = job.MaxAtOnce > 0 ? job.MaxAtOnce : Math.Max(1, pending.Count);
        async Task Some(IReadOnlyList<DeliveryRun> runs)
        {
            using var gate = new SemaphoreSlim(limit);
            await Task.WhenAll(runs.Select(async run =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try { await coordinator.DeliverAsync(run, job.LocalPath!, job.LocalSha256!, () => Changed(job), ct, job.DryRun).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    /* One server's failure is that server's row; the others' results still count (PartlyDelivered). */
                    run.Step = DeliveryStep.Failed;
                    run.Message = DeliveryCoordinator.Describe(ex);
                    Changed(job);
                }
                finally { gate.Release(); }
            })).ConfigureAwait(false);
        }
        if (job.TryFirst > 0 && pending.Count > job.TryFirst)
        {
            var first = pending.Take(job.TryFirst).ToList();
            await Some(first).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (first.Any(r => !r.Succeeded))
            {
                /* The first devices didn't all take it: the rest wait, untouched, for you to look. */
                foreach (var r in pending.Skip(job.TryFirst)) { r.Step = DeliveryStep.Failed; r.Message = "Held: the first devices didn't all succeed"; }
                Changed(job);
                return;
            }
            pending = pending.Skip(job.TryFirst).ToList();
        }
        await Some(pending).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private void Record(TransferJob job)
    {
        if (job.State is JobState.Queued or JobState.Running or JobState.Delivering) return;
        /* A dry run sends nothing, so it is never a transfer in History or a receipt. */
        if (job.DryRun) return;
        try
        {
            var d = job.Downloader;
            History.Upsert(new TransferRecord
            {
                Id = job.Id,
                Source = job.Request != null ? TransferRecord.Redact(job.Request.Url)
                    : job.RemoteSource != null ? $"{job.RemoteSourceProfile?.Name}:{job.RemoteSource}" : job.LocalPath ?? "",
                FileName = job.DisplayName,
                LocalPath = job.LocalPath,
                Size = job.TotalBytes ?? (job.LocalPath != null && File.Exists(job.LocalPath) ? new FileInfo(job.LocalPath).Length : 0),
                Received = job.State == JobState.Completed || job.Kind == JobKind.Upload ? null
                         : d?.BytesDone ?? job.ProgressBytes,
                Started = d?.Started ?? job.Added,
                Finished = DateTime.Now,
                State = job.State.ToString(),
                Verification = job.Kind == JobKind.Upload && job.Deliveries.Count > 0
                               && job.Deliveries.All(r => r.Succeeded && r.Check == RemoteCheckLevel.Verified)
                    ? "Verified at every destination"
                    : job.Verification?.Label ?? "Not checked",
                HashSource = job.Verification?.Source.ToString(),
                Sha256 = job.LocalSha256,
                Doctor = job.CurrentVerdict()?.ToString(),
                TimeSaved = d != null ? TransferDoctor.TimeSavedEstimate(d.Ramp.Samples, d.AverageBytesPerSecond) : null,
                LinksUsed = d?.PerLinkSpeed.Keys.Select(k => d.LinkNames.TryGetValue(k, out var n) ? n : k).ToList() ?? new(),
                Deliveries = job.Deliveries.Select(r => new DeliveryRecord
                {
                    Destination = r.Destination.Name,
                    RemotePath = r.RemotePath ?? "",
                    Outcome = r.Skipped ? "Skipped (already there)" : r.Succeeded ? "Delivered" : $"Failed: {r.Message}",
                    Verification = r.Check.ToString(),
                    AtomicPublish = r.AtomicPublish,
                    BackupPath = r.BackupPath,
                    Protocol = r.Destination.Protocol.ToString().ToUpperInvariant(),
                    HostKey = string.IsNullOrEmpty(r.HostKey) ? null : r.HostKey,
                    Attempts = r.Attempts,
                    At = r.FinishedAt ?? DateTime.Now,
                    AfterCommand = r.AfterOutput != null ? r.Destination.AfterCommand : null,
                    AfterOutput = r.AfterOutput,
                    ReusedBlocks = r.ReusedBlocks,
                }).ToList(),
                Error = job.Error,
                Recipe = job.Request?.Recipe,
                Proof = Proof(job),
                Transport = Transport(job),
                Signature = job.State == JobState.Completed && job.LocalPath is { } signed && job.Category == FileCategory.Software ? ReadSignature?.Invoke(signed) : null,
                Timeline = TimelineOf(job),
                Speeds = SpeedsOf(job),
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            EngineLog.Error("recording " + job.DisplayName + " in History", ex);
        }
    }

    /// <summary>
    /// What the hash check proves, in words. A hash calculated here proves only that the file has
    /// not changed since; a match proves as much as its source deserves.
    /// </summary>
    internal static string Proof(TransferJob job)
    {
        if (job.Kind == JobKind.Upload)
            return job.Deliveries.Count > 0 && job.Deliveries.All(r => r.Succeeded && r.Check == RemoteCheckLevel.Verified)
                ? "Your file's SHA-256, checked again on every server."
                : "Your file's SHA-256, calculated here.";
        var v = job.Verification;
        return v?.State switch
        {
            VerificationState.Verified => v!.Source switch
            {
                HashSource.UserPasted => "Matched a SHA-256 you supplied.",
                HashSource.Manifest => "Matched the SHA-256 in an imported list.",
                HashSource.Release => "Matched the SHA-256 GitHub lists for this release file: the copy is intact; it is the file that GitHub account published.",
                _ => "Matched a SHA-256 from the same server: the copy is intact, but that does not prove the server is honest.",
            },
            VerificationState.WeakMatch => "Matched an MD5 or SHA-1 you supplied (weaker than SHA-256).",
            VerificationState.VerificationFailed => "Did not match the expected SHA-256.",
            _ when job.LocalSha256 != null => "SHA-256 calculated here only: shows the file has not changed since, not who made it.",
            _ => "Not checked.",
        };
    }

    /// <summary>The job's events plus one per delivery, newest 150 kept.</summary>
    private static List<TimelineEvent> TimelineOf(TransferJob job)
    {
        List<TimelineEvent> events;
        lock (job.TimelineSoFar) events = job.TimelineSoFar.ToList();
        foreach (var r in job.Deliveries.Where(r => r.FinishedAt != null))
            events.Add(new TimelineEvent(r.FinishedAt!.Value, r.Succeeded ? "Done" : "Problem",
                r.Skipped ? $"{r.Destination.Name}: already there" : r.Succeeded ? $"Delivered to {r.Destination.Name} ({r.Check})" : $"{r.Destination.Name} failed: {r.Message}"));
        return events.OrderBy(e => e.At).TakeLast(150).ToList();
    }

    /// <summary>At most 240 points, evenly thinned, so a record stays small.</summary>
    private static List<SpeedPoint> SpeedsOf(TransferJob job)
    {
        List<SpeedPoint> all;
        lock (job.TimelineSoFar) all = job.SpeedsSoFar.ToList();
        if (all.Count <= 240) return all;
        var step = all.Count / 240.0;
        return Enumerable.Range(0, 240).Select(i => all[(int)(i * step)]).ToList();
    }

    private static string Transport(TransferJob job)
    {
        var from = job.Kind switch
        {
            JobKind.Upload => "This PC",
            JobKind.RemoteFetch => job.RemoteSourceProfile?.Protocol.ToString().ToUpperInvariant() ?? "Server",
            _ => job.Request?.Url.Scheme.ToUpperInvariant() ?? "Web",
        };
        var to = job.Deliveries.Select(r => r.Destination.Protocol.ToString().ToUpperInvariant()).Distinct().ToList();
        return to.Count == 0 ? from + " → This PC" : from + " → " + string.Join(", ", to);
    }

    /// <summary>Records a file another tool fetched (winget) in History, with the SHA-256 calculated here.</summary>
    public TransferRecord RecordExternal(string source, string path, string sha256, string proof, DateTime started)
    {
        var record = new TransferRecord
        {
            Id = Guid.NewGuid(), Source = source, FileName = Path.GetFileName(path), LocalPath = path, Size = new FileInfo(path).Length,
            Started = started, Finished = DateTime.Now, State = JobState.Completed.ToString(), Verification = "Not checked", Sha256 = sha256,
            Proof = proof, Transport = "Windows Package Manager → This PC", Signature = ReadSignature?.Invoke(path),
        };
        History.Upsert(record);
        return record;
    }

    /// <summary>Makes the saved proxy choice the one new connections use.</summary>
    public void ApplyProxy()
    {
        NetworkProxy.Mode = Settings.Proxy;
        NetworkProxy.Address = Settings.Proxy == ProxyMode.Manual && NetworkProxy.TryParse(Settings.ProxyAddress, out var a, out _) ? a : null;
        if (Settings.Proxy == ProxyMode.Manual && NetworkProxy.Address == null) NetworkProxy.Mode = ProxyMode.System;
    }

    public void SaveSettings()
    {
        Settings.MeteredAllowed = new HashSet<string>(Links.AllowedMetered, StringComparer.OrdinalIgnoreCase);
        Settings.SpeedLimitMbps = Limiter.LimitMbps;
        Settings.UploadLimitMbps = UploadLimiter.LimitMbps;
        Links.PreferWired = Settings.PreferWired;
        Settings.Save();
        /* A higher "transfers at once" starts waiting jobs straight away. */
        Pump();
    }

    public void Dispose()
    {
        /* First: a job that stops below must not start the next queued one while the app exits. */
        _closing = true;
        _scheduleTimer.Dispose();
        _saveTimer?.Dispose();
        /* Saved before pausing, so what was running comes back running. */
        SaveQueue();
        KeepQueue = false;
        foreach (var j in Jobs) j.Pause();
    }
}

/// <summary>Reports progress on the calling thread, so a limit is enforced as bytes arrive.</summary>
internal sealed class SyncProgress(Action<long> report) : IProgress<long>
{
    public void Report(long value) => report(value);
}
