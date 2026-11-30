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
    public DownloadRequest? Request { get; init; }
    public SegmentedDownloader? Downloader { get; internal set; }
    public string? LocalPath { get; internal set; }
    public string? RemoteSource { get; init; }
    public DestinationProfile? RemoteSourceProfile { get; init; }
    public List<DeliveryRun> Deliveries { get; } = new();
    public JobState State { get; internal set; } = JobState.Queued;
    public string? Error { get; internal set; }
    public string? LocalSha256 { get; internal set; }
    public VerificationResult? Verification { get; internal set; }
    public DateTime Added { get; } = DateTime.Now;
    public Task? Running { get; internal set; }
    public bool DryRun { get; init; }
    public long ProgressBytes { get; internal set; }
    public long? TotalBytes { get; internal set; }

    public string DisplayName => Path.GetFileName(
        Downloader?.FinalPath ?? LocalPath ?? Request?.FileName
        ?? (RemoteSource != null ? RemoteSource : Request?.Url.AbsolutePath) ?? "transfer");

    public Verdict? CurrentVerdict() => Downloader == null ? null :
        TransferDoctor.Evaluate(Downloader.Ramp.Samples, null, Downloader.DiskShare, Downloader.RetransmitRatio, Downloader.DroppedLinks.Count);

    public void Pause() => Cts?.Cancel();
}

/// <summary>Queue, concurrency, delivery and history for every transfer. The UI only talks to this.</summary>
public sealed class JobManager : IDisposable
{
    private readonly List<TransferJob> _jobs = new();
    private readonly object _lock = new();

    public Settings Settings { get; }
    public LinkManager Links { get; } = new();
    public RateLimiter Limiter { get; } = new();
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
    }

    public IReadOnlyList<TransferJob> Jobs
    {
        get { lock (_lock) return _jobs.ToList(); }
    }

    public DestinationProfile? Destination(string name) =>
        Settings.Destinations.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));

    public TransferJob AddDownload(DownloadRequest request)
    {
        var job = new TransferJob { Kind = JobKind.Download, Request = request };
        Track(job);
        return job;
    }

    public TransferJob AddUpload(string localPath, IEnumerable<DestinationProfile> destinations, bool dryRun = false)
    {
        var job = new TransferJob { Kind = JobKind.Upload, DryRun = dryRun };
        job.LocalPath = localPath;
        foreach (var d in destinations) job.Deliveries.Add(new DeliveryRun { Destination = d });
        Track(job);
        return job;
    }

    public TransferJob AddRemoteFetch(DestinationProfile from, string remotePath, string localFolder)
    {
        var job = new TransferJob { Kind = JobKind.RemoteFetch, RemoteSource = remotePath, RemoteSourceProfile = from };
        // The remote name is untrusted: cleaned, kept inside the folder, never overwriting a file already there.
        job.LocalPath = SegmentedDownloader.UniquePath(SegmentedDownloader.PathInside(localFolder, remotePath));
        Track(job);
        return job;
    }

    private void Track(TransferJob job)
    {
        lock (_lock) _jobs.Add(job);
        JobAdded?.Invoke(this, job);
        Pump();
    }

    public void Resume(TransferJob job)
    {
        if (job.State is not (JobState.Paused or JobState.Failed or JobState.PartlyDelivered
            or JobState.VerificationFailed)) return;
        job.State = JobState.Queued;
        job.Error = null;
        job.Running = null;
        foreach (var d in job.Deliveries.Where(d => !d.Succeeded)) { d.Step = DeliveryStep.Waiting; d.Attempts = 0; d.Message = ""; }
        Changed(job);
        Pump();
    }

    public void Remove(TransferJob job)
    {
        job.Pause();
        lock (_lock) _jobs.Remove(job);
    }

    private void Pump()
    {
        lock (_lock)
        {
            var running = _jobs.Count(j => j.State is JobState.Running or JobState.Delivering);
            foreach (var job in _jobs.Where(j => j.State == JobState.Queued && j.Running == null))
            {
                if (running >= Math.Max(1, Settings.MaxConcurrentJobs)) break;
                job.Cts = new CancellationTokenSource();
                job.State = JobState.Running;
                job.Running = Task.Run(() => RunAsync(job, job.Cts.Token));
                running++;
            }
        }
    }

    private void Changed(TransferJob job) => JobChanged?.Invoke(this, job);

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
            job.Running = null;
            /* History and the change event must never stop the queue: whatever they throw,
               the next queued job still starts. */
            try { Record(job); }
            finally
            {
                try { Changed(job); }
                finally { Pump(); }
            }
        }
    }

    private async Task RunDownloadAsync(TransferJob job, CancellationToken ct)
    {
        var request = job.Request!;
        var downloader = new SegmentedDownloader(request, Links, Limiter);
        job.Downloader = downloader;
        downloader.Changed += (_, _) => Changed(job);
        if (request.DeliverTo is { Count: > 0 } && job.Deliveries.Count == 0)
            foreach (var name in request.DeliverTo)
                if (Destination(name) is { } d) job.Deliveries.Add(new DeliveryRun { Destination = d });

        await downloader.RunAsync(ct).ConfigureAwait(false);
        job.Verification = downloader.Verification;
        job.LocalSha256 = downloader.Verification?.ActualSha256;
        job.LocalPath = downloader.State == DownloadState.Completed ? downloader.FinalPath : downloader.PartPath;
        job.TotalBytes = downloader.Length;
        switch (downloader.State)
        {
            case DownloadState.Paused: throw new OperationCanceledException();
            case DownloadState.VerificationFailed:
                job.State = JobState.VerificationFailed;
                job.Error = "The downloaded file does not match the expected hash.";
                break;
            case DownloadState.Failed:
                job.State = JobState.Failed;
                job.Error = downloader.Error;
                break;
        }
    }

    private async Task RunRemoteFetchAsync(TransferJob job, CancellationToken ct)
    {
        if (TargetFactory == null) throw new InvalidOperationException("Delivery support is not loaded.");
        await using var target = TargetFactory(job.RemoteSourceProfile!);
        await target.PreflightAsync(0, ct).ConfigureAwait(false);
        var part = job.LocalPath! + ".part";
        LocalFiles.EnsureNotLink(part, Path.GetDirectoryName(job.LocalPath!));
        job.TotalBytes = await target.RemoteSizeAsync(job.RemoteSource!, ct).ConfigureAwait(false);
        var progress = new Progress<long>(b => { job.ProgressBytes = b; Changed(job); });
        await target.DownloadAsync(job.RemoteSource!, part, progress, ct).ConfigureAwait(false);
        var remoteHash = await target.RemoteSha256Async(job.RemoteSource!, ct).ConfigureAwait(false);
        job.Verification = await HashVerifier.VerifyAsync(part, remoteHash, ct, HashSource.Sidecar).ConfigureAwait(false);
        job.LocalSha256 = job.Verification.ActualSha256;
        if (job.Verification.State == VerificationState.VerificationFailed)
        {
            job.State = JobState.VerificationFailed;
            job.Error = "The copy does not match the server's hash.";
            return;
        }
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
        // Destinations run side by side; one failing never repeats the ones that succeeded.
        var pending = job.Deliveries.Where(d => !d.Succeeded).ToList();
        await Task.WhenAll(pending.Select(run =>
            coordinator.DeliverAsync(run, job.LocalPath!, job.LocalSha256!, () => Changed(job), ct, job.DryRun))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private void Record(TransferJob job)
    {
        if (job.State is JobState.Queued or JobState.Running or JobState.Delivering) return;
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
                Started = d?.Started ?? job.Added,
                Finished = DateTime.Now,
                State = job.State.ToString(),
                Verification = job.Verification?.Label ?? "Not checked",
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
                }).ToList(),
                Error = job.Error,
            });
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (System.Text.Json.JsonException) { }
        catch (NotSupportedException) { }
    }

    public void SaveSettings()
    {
        Settings.MeteredAllowed = new HashSet<string>(Links.AllowedMetered, StringComparer.OrdinalIgnoreCase);
        Settings.SpeedLimitMbps = Limiter.LimitMbps;
        Settings.Save();
    }

    public void Dispose()
    {
        foreach (var j in Jobs) j.Pause();
    }
}
