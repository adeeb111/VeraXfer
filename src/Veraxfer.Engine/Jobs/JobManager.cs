using Veraxfer.Engine.Doctor;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Links;

namespace Veraxfer.Engine.Jobs;

public enum JobKind { Download, Upload, Delivery }

/// <summary>A transfer row: one download (delivery steps attach to it later).</summary>
public sealed class TransferJob
{
    private CancellationTokenSource? _cts;

    public Guid Id { get; } = Guid.NewGuid();
    public JobKind Kind { get; init; } = JobKind.Download;
    public required DownloadRequest Request { get; init; }
    public required SegmentedDownloader Downloader { get; init; }
    public DateTime Added { get; } = DateTime.Now;
    public Task? Running { get; private set; }

    public string DisplayName => Path.GetFileName(Downloader.FinalPath ?? Request.FileName ?? Request.Url.AbsolutePath);

    public Verdict? CurrentVerdict(double? linkCapacityBps = null) =>
        TransferDoctor.Evaluate(Downloader.Ramp.Samples, linkCapacityBps, Downloader.DiskShare, retransmitRatio: 0);

    internal void Start()
    {
        _cts = new CancellationTokenSource();
        Running = Downloader.RunAsync(_cts.Token);
    }

    public void Pause() => _cts?.Cancel();
}

/// <summary>Queue, concurrency and recovery for every transfer. The UI only talks to this.</summary>
public sealed class JobManager : IDisposable
{
    private readonly List<TransferJob> _jobs = new();
    private readonly object _lock = new();

    public LinkManager Links { get; } = new();
    public LinkHttpClientFactory Clients { get; } = new();
    public int MaxConcurrent { get; set; } = 3;

    public event EventHandler<TransferJob>? JobAdded;
    public event EventHandler<TransferJob>? JobChanged;

    public IReadOnlyList<TransferJob> Jobs
    {
        get { lock (_lock) return _jobs.ToList(); }
    }

    public TransferJob Add(DownloadRequest request)
    {
        var job = new TransferJob { Request = request, Downloader = new SegmentedDownloader(request, Links, Clients) };
        job.Downloader.Changed += (_, _) =>
        {
            JobChanged?.Invoke(this, job);
            if (job.Downloader.State is DownloadState.Completed or DownloadState.Failed
                or DownloadState.VerificationFailed or DownloadState.Paused)
                Pump();
        };
        lock (_lock) _jobs.Add(job);
        JobAdded?.Invoke(this, job);
        Pump();
        return job;
    }

    public void Resume(TransferJob job)
    {
        if (job.Downloader.State is DownloadState.Paused or DownloadState.Failed)
        {
            // A fresh downloader picks up the checkpoint next to the .part file.
            lock (_lock)
            {
                var i = _jobs.IndexOf(job);
                if (i < 0) return;
                var fresh = new TransferJob { Request = job.Request, Downloader = new SegmentedDownloader(job.Request, Links, Clients) };
                fresh.Downloader.Changed += (_, _) => JobChanged?.Invoke(this, fresh);
                _jobs[i] = fresh;
                fresh.Start();
            }
        }
    }

    private void Pump()
    {
        lock (_lock)
        {
            var running = _jobs.Count(j => j.Downloader.State is DownloadState.Probing or DownloadState.Downloading or DownloadState.Verifying);
            foreach (var job in _jobs.Where(j => j.Running == null && j.Downloader.State == DownloadState.Queued))
            {
                if (running >= MaxConcurrent) break;
                job.Start();
                running++;
            }
        }
    }

    public void Dispose() => Clients.Dispose();
}
