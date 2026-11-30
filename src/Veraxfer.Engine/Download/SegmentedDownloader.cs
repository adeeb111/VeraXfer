using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Veraxfer.Engine.Doctor;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Verify;

namespace Veraxfer.Engine.Download;

public enum DownloadState { Queued, Probing, Downloading, Verifying, Completed, VerificationFailed, Failed, Paused }

public sealed class SourceChangedException : Exception
{
    public SourceChangedException() : base("The file changed on the server during the download.") { }
}

/// <summary>
/// Segmented HTTP/HTTPS download over one or more links.
/// Rules it enforces: strong validators only, exclusive byte-range ownership,
/// data flushed before every checkpoint, final name only after verification.
/// </summary>
public sealed class SegmentedDownloader
{
    private readonly DownloadRequest _request;
    private readonly LinkManager _links;
    private readonly LinkHttpClientFactory _clients;
    private readonly object _fileLock = new();
    private readonly HashSet<string> _droppedLinks = new();

    private SegmentPlan? _plan;
    private FileStream? _file;
    private ProbeResult? _probe;
    private long _bytesSinceCheckpoint;
    private long _writeTicks;
    private readonly Stopwatch _wall = new();

    public SpeedMeter Speed { get; } = new();
    public RampRecorder Ramp { get; } = new();
    public DownloadState State { get; private set; } = DownloadState.Queued;
    public string? FinalPath { get; private set; }
    public string? PartPath { get; private set; }
    public long? Length => _probe?.Length;
    public VerificationResult? Verification { get; private set; }
    public string? Error { get; private set; }
    public Dictionary<string, SpeedMeter> PerLinkSpeed { get; } = new();

    public event EventHandler? Changed;

    public SegmentedDownloader(DownloadRequest request, LinkManager links, LinkHttpClientFactory clients)
    {
        _request = request;
        _links = links;
        _clients = clients;
    }

    public IReadOnlyList<(int id, long start, long next, long end, string? link, bool active)> Segments =>
        _plan?.Snapshot() ?? Array.Empty<(int, long, long, long, string?, bool)>();

    /// <summary>Fraction of wall time spent writing to disk; feeds the Doctor's disk rule.</summary>
    public double DiskShare => _wall.ElapsedTicks == 0 ? 0 : (double)Interlocked.Read(ref _writeTicks) / _wall.ElapsedTicks;

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            var links = ChooseLinks();
            var primary = links.FirstOrDefault();
            SetState(DownloadState.Probing);
            _probe = await RangeProbe.ProbeAsync(_clients.For(primary), _request.Url, _request, ct).ConfigureAwait(false);

            Directory.CreateDirectory(_request.OutputFolder);
            FinalPath = UniquePath(Path.Combine(_request.OutputFolder, SafeName(_request.FileName ?? _probe.FileName ?? NameFromUrl(_probe.FinalUri))));
            PartPath = FinalPath + ".part";

            if (_probe.Length is { } len) EnsureDiskSpace(_request.OutputFolder, len);

            SetState(DownloadState.Downloading);
            _wall.Start();
            using var tickCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _ = TickAsync(tickCts.Token);
            if (_probe.CanSegment) await RunSegmentedAsync(links, ct).ConfigureAwait(false);
            else await RunSingleAsync(primary, ct).ConfigureAwait(false);
            _wall.Stop();
            tickCts.Cancel();

            await FinishAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            FlushAndCheckpoint();
            SetState(DownloadState.Paused);
        }
        catch (Exception ex)
        {
            FlushAndCheckpoint();
            Error = ex.Message;
            SetState(DownloadState.Failed);
        }
        finally
        {
            lock (_fileLock) { _file?.Dispose(); _file = null; }
        }
    }

    /// <summary>Smooths speed twice a second for the UI, the CLI and the ramp.</summary>
    private async Task TickAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                Speed.Tick();
                lock (PerLinkSpeed) foreach (var m in PerLinkSpeed.Values) m.Tick();
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException) { }
    }

    private List<LinkInfo?> ChooseLinks()
    {
        var allowed = _links.AllowedLinks();
        if (_request.PinnedLinks is { Count: > 0 } pins)
            allowed = allowed.Where(l => pins.Contains(l.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        // No discoverable link (or not Windows): fall back to the OS default route.
        return allowed.Count == 0 ? new List<LinkInfo?> { null } : allowed.Cast<LinkInfo?>().ToList();
    }

    private async Task RunSegmentedAsync(List<LinkInfo?> links, CancellationToken ct)
    {
        var probe = _probe!;
        var length = probe.Length!.Value;

        var resume = Checkpoint.TryLoad(PartPath!);
        var canResume = resume != null && resume.Length == length
                        && resume.StrongETag == probe.StrongETag
                        && resume.SafeLastModified == probe.SafeLastModified;

        _file = new FileStream(PartPath!, canResume ? FileMode.Open : FileMode.Create,
            FileAccess.ReadWrite, FileShare.Read, bufferSize: 1, FileOptions.Asynchronous);
        if (!canResume) _file.SetLength(length);

        _plan = new SegmentPlan(length, canResume ? resume!.Segments.Select(s => (s[0], s[1], s[2])) : null);

        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workers = new List<Task>();
        var perLink = links.ToDictionary(l => l?.Id ?? "default", _ => 0);

        void Spawn(LinkInfo? link)
        {
            var key = link?.Id ?? "default";
            perLink[key]++;
            workers.Add(Task.Run(() => WorkerAsync(link, jobCts.Token), jobCts.Token));
        }

        // Ramp: one connection per link, then add connections while total speed keeps rising.
        foreach (var l in links) Spawn(l);
        var lastTotal = 0.0;
        while (!_plan.AllDone)
        {
            var finished = await Task.WhenAny(Task.WhenAll(workers), Task.Delay(2000, ct)).ConfigureAwait(false);
            if (workers.All(w => w.IsCompleted))
            {
                // Rethrow a hard failure (e.g. the source changed); otherwise restart idle work.
                var faulted = workers.FirstOrDefault(w => w.IsFaulted);
                if (faulted != null && faulted.Exception!.InnerException is SourceChangedException sce) throw sce;
                if (_plan.AllDone) break;
                var alive = links.Where(l => !_droppedLinks.Contains(l?.Id ?? "default")).ToList();
                if (alive.Count == 0) throw faulted?.Exception?.InnerException ?? new IOException("All links failed.");
                workers.Clear();
                foreach (var l in alive) Spawn(l);
                continue;
            }

            var total = Speed.Current;
            var connections = perLink.Values.Sum();
            Ramp.Record(connections, perLink.Count(kv => kv.Value > 0), total);

            var rising = lastTotal == 0 || total > lastTotal * 1.10;
            lastTotal = total;
            if (!rising) continue;

            var candidates = links
                .Where(l => !_droppedLinks.Contains(l?.Id ?? "default"))
                .Where(l => perLink[l?.Id ?? "default"] < _request.MaxConnectionsPerLink)
                .OrderBy(l => perLink[l?.Id ?? "default"])
                .ToList();
            if (candidates.Count > 0) Spawn(candidates[0]);
        }

        await Task.WhenAll(workers.Select(w => w.ContinueWith(_ => { }, TaskScheduler.Default))).ConfigureAwait(false);
        var hard = workers.FirstOrDefault(w => w.IsFaulted && w.Exception!.InnerException is SourceChangedException);
        if (hard != null) throw hard.Exception!.InnerException!;
        if (!_plan.AllDone) throw new IOException("Download stopped before all segments finished.");
        FlushAndCheckpoint();
    }

    private async Task WorkerAsync(LinkInfo? link, CancellationToken ct)
    {
        var key = link?.Id ?? "default";
        SpeedMeter linkSpeed;
        lock (PerLinkSpeed)
        {
            if (!PerLinkSpeed.TryGetValue(key, out linkSpeed!)) PerLinkSpeed[key] = linkSpeed = new SpeedMeter();
        }

        var client = _clients.For(link);
        var buffer = new byte[128 * 1024];

        while (!ct.IsCancellationRequested)
        {
            var seg = _plan!.Acquire(key);
            if (seg == null) return;
            try
            {
                using var msg = new HttpRequestMessage(HttpMethod.Get, _probe!.FinalUri);
                msg.Headers.Range = new RangeHeaderValue(seg.Next, seg.End - 1);
                msg.Headers.IfRange = _probe.IfRange;
                RangeProbe.ApplyHeaders(msg, _request, RangeProbe.SameOrigin(_request.Url, _probe.FinalUri));

                using var resp = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.OK) throw new SourceChangedException(); // If-Range failed: whole new file
                if (resp.StatusCode == HttpStatusCode.Forbidden && link != null && key != ChooseFirstKey())
                {
                    lock (_droppedLinks) _droppedLinks.Add(key); // IP-bound URL: drop this link for this job only
                    return;
                }
                resp.EnsureSuccessStatusCode();
                if (resp.Content.Headers.ContentRange is not { From: { } from } || from != seg.Next)
                    throw new IOException("Server returned a different byte range than requested.");

                await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var offset = seg.Next;
                while (true)
                {
                    var allowance = _plan.Allowance(seg);
                    if (allowance <= 0) break; // another worker took the rest of this range
                    var read = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, allowance)), ct).ConfigureAwait(false);
                    if (read == 0) break;

                    var t0 = Stopwatch.GetTimestamp();
                    await RandomAccess.WriteAsync(_file!.SafeFileHandle, buffer.AsMemory(0, read), offset, ct).ConfigureAwait(false);
                    Interlocked.Add(ref _writeTicks, Stopwatch.GetTimestamp() - t0);

                    offset += read;
                    _plan.Advance(seg, read);
                    Speed.Add(read);
                    linkSpeed.Add(read);
                    if (Interlocked.Add(ref _bytesSinceCheckpoint, read) >= 4 * 1024 * 1024) FlushAndCheckpoint();
                }
            }
            catch (SourceChangedException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (HttpRequestException) when (link != null)
            {
                // Link trouble: give the range back so another link can pick it up.
                lock (_droppedLinks) _droppedLinks.Add(key);
                return;
            }
            finally
            {
                _plan.Release(seg);
            }
        }
    }

    private string ChooseFirstKey() => _links.AllowedLinks().FirstOrDefault()?.Id ?? "default";

    private async Task RunSingleAsync(LinkInfo? link, CancellationToken ct)
    {
        // No strong validator or no ranges: one connection, start over on every attempt.
        var client = _clients.For(link);
        using var msg = new HttpRequestMessage(HttpMethod.Get, _probe!.FinalUri);
        RangeProbe.ApplyHeaders(msg, _request, RangeProbe.SameOrigin(_request.Url, _probe.FinalUri));
        using var resp = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        _file = new FileStream(PartPath!, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1, FileOptions.Asynchronous);
        var length = _probe.Length ?? 0;
        _plan = new SegmentPlan(Math.Max(length, 1));
        var seg = _plan.Acquire(link?.Id ?? "default")!;

        await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[128 * 1024];
        long offset = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await RandomAccess.WriteAsync(_file.SafeFileHandle, buffer.AsMemory(0, read), offset, ct).ConfigureAwait(false);
            offset += read;
            if (length > 0) _plan.Advance(seg, read);
            Speed.Add(read);
        }
        lock (_fileLock) _file.Flush(flushToDisk: true);
    }

    /// <summary>Order is fixed: flush data to disk first, then commit the checkpoint.</summary>
    private void FlushAndCheckpoint()
    {
        lock (_fileLock)
        {
            if (_file == null || _plan == null || _probe?.Length == null || PartPath == null) return;
            _file.Flush(flushToDisk: true);
            new Checkpoint
            {
                Url = _probe.FinalUri.GetLeftPart(UriPartial.Path), // tokens in the query are never written
                Length = _probe.Length.Value,
                StrongETag = _probe.StrongETag,
                SafeLastModified = _probe.SafeLastModified,
                Segments = _plan.Snapshot().Select(s => new[] { s.start, s.next, s.end }).ToList(),
            }.Save(PartPath);
            Interlocked.Exchange(ref _bytesSinceCheckpoint, 0);
        }
    }

    private async Task FinishAsync(CancellationToken ct)
    {
        lock (_fileLock) { _file?.Flush(flushToDisk: true); _file?.Dispose(); _file = null; }

        SetState(DownloadState.Verifying);
        Verification = await HashVerifier.VerifyAsync(PartPath!, _request.ExpectedSha256, ct).ConfigureAwait(false);
        if (Verification.State == VerificationState.VerificationFailed)
        {
            // Keep the .part name: a file that does not match never looks finished.
            SetState(DownloadState.VerificationFailed);
            return;
        }

        File.Move(PartPath!, FinalPath!, overwrite: false);
        Checkpoint.Delete(PartPath!);
        MarkOfTheWeb.Apply(FinalPath!, _probe!.FinalUri, _request.Referrer);
        SetState(DownloadState.Completed);
    }

    private void SetState(DownloadState s)
    {
        State = s;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static void EnsureDiskSpace(string folder, long needed)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(folder));
        if (string.IsNullOrEmpty(root)) return;
        var free = new DriveInfo(root).AvailableFreeSpace;
        if (free < needed) throw new IOException($"Not enough disk space: need {needed:N0} bytes, {free:N0} free.");
    }

    private static string NameFromUrl(Uri u)
    {
        var last = Uri.UnescapeDataString(u.Segments.LastOrDefault() ?? "").Trim('/');
        return string.IsNullOrWhiteSpace(last) ? "download" : last;
    }

    private static string SafeName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        return string.IsNullOrEmpty(name) ? "download" : name;
    }

    /// <summary>Never overwrite: append (1), (2) ... instead.</summary>
    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path; // a leftover .part is resumed or replaced, never a finished file
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }
}
