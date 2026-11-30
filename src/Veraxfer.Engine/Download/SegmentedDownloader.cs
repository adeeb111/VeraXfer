using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Adeebo.NetCore;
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
    private readonly RateLimiter _limiter;
    private readonly object _fileLock = new();
    private readonly HashSet<string> _droppedLinks = new();
    private readonly ConcurrentDictionary<Socket, string> _sockets = new();

    private LinkHttpClientFactory? _clients;
    private SegmentPlan? _plan;
    private FileStream? _file;
    private ProbeResult? _probe;

    /// <summary>
    /// False when the server cannot send a part of the file (no ranges, or no reliable version
    /// tag): then a pause loses the progress and Resume starts again. Null until the server answered.
    /// </summary>
    public bool? CanResume => _probe?.CanSegment;
    private long _bytesSinceCheckpoint;
    private long _writeTicks;
    private long _totalBytes;
    private readonly Stopwatch _wall = new();

    public SpeedMeter Speed { get; } = new();
    public RampRecorder Ramp { get; } = new();
    public DownloadState State { get; private set; } = DownloadState.Queued;
    public string? FinalPath { get; private set; }
    public string? PartPath { get; private set; }
    public long? Length => _probe?.Length;
    public bool Segmented => _probe?.CanSegment == true;
    public VerificationResult? Verification { get; private set; }
    public string? Error { get; private set; }
    public DateTime Started { get; private set; }
    public DateTime? Finished { get; private set; }
    public PhaseTimings? FirstConnection { get; private set; }
    public TimeSpan? FirstByte { get; private set; }
    public double RetransmitRatio { get; private set; }
    public double? LinkCapacityBytesPerSecond { get; private set; }
    public double AverageBytesPerSecond => _wall.Elapsed.TotalSeconds > 0 ? Interlocked.Read(ref _totalBytes) / _wall.Elapsed.TotalSeconds : 0;
    public Dictionary<string, SpeedMeter> PerLinkSpeed { get; } = new();
    /// <summary>Written by the download, read by the UI on another thread: a concurrent map.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, string> LinkNames { get; } = new();
    private string? _primaryKey;

    /// <summary>
    /// Data is forced to disk and a checkpoint written every this many bytes. Each is a full
    /// disk flush, so not too often (a slow USB drive would become the limit); a crash loses at
    /// most this much, which is fetched again on resume.
    /// </summary>
    private const long CheckpointEvery = 32L * 1024 * 1024;
    public HashSet<string> LinksThatHelped { get; } = new();
    public IReadOnlyCollection<string> DroppedLinks { get { lock (_droppedLinks) return _droppedLinks.ToList(); } }

    public event EventHandler? Changed;

    // ---- the live story: what is happening, in plain words, at the real milestones ----
    private readonly List<(DateTime At, string Text)> _story = new();
    private int _connections;
    private int _checkpoints;
    /// <summary>Milestones so far (probe, split, each connection, links added or dropped, checkpoints, hash).</summary>
    public IReadOnlyList<(DateTime At, string Text)> Story { get { lock (_story) return _story.ToList(); } }
    /// <summary>TCP connections opened for this download.</summary>
    /// <summary>Connections downloading right now (the same number the Doctor's ramp records).</summary>
    public int Connections => Volatile.Read(ref _liveWorkers);
    private int _workersStarted;
    private int _liveWorkers;

    /// <summary>The request's per-link limit, kept within 1-32 whatever was asked.</summary>
    private int MaxConnectionsPerLink => Math.Clamp(_request.MaxConnectionsPerLink, 1, 32);
    private volatile string? _lastLinkError;
    /// <summary>Times the progress was flushed to disk and the checkpoint rewritten.</summary>
    public int Checkpoints => Volatile.Read(ref _checkpoints);
    /// <summary>Workers currently pulling a byte range.</summary>
    public int ActiveWorkers => Segments.Count(s => s.active);

    private void Tell(string text)
    {
        lock (_story) { _story.Add((DateTime.Now, text)); if (_story.Count > 200) _story.RemoveAt(1); }
    }

    private static string Bytes(long b) => b switch
    {
        >= 1_000_000_000 => $"{b / 1e9:0.00} GB",
        >= 1_000_000 => $"{b / 1e6:0.0} MB",
        >= 1_000 => $"{b / 1e3:0} KB",
        _ => $"{b} B",
    };

    private string LinkName(LinkInfo? l) => l?.Name ?? "the default route";

    public SegmentedDownloader(DownloadRequest request, LinkManager links, RateLimiter limiter)
    {
        _request = request;
        _links = links;
        _limiter = limiter;
    }

    public DownloadRequest Request => _request;

    public IReadOnlyList<(int id, long start, long next, long end, string? link, bool active)> Segments =>
        _plan?.Snapshot() ?? Array.Empty<(int, long, long, long, string?, bool)>();

    public long BytesDone => _plan?.Completed ?? 0;

    /// <summary>Fraction of wall time spent writing to disk; feeds the Doctor's disk rule.</summary>
    public double DiskShare => _wall.ElapsedTicks == 0 ? 0 : (double)Interlocked.Read(ref _writeTicks) / _wall.ElapsedTicks;

    public async Task RunAsync(CancellationToken ct)
    {
        Started = DateTime.Now;
        _clients = new LinkHttpClientFactory();
        _clients.ConnectionOpened += OnConnectionOpened;
        using var tickCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var links = ChooseLinks();
            foreach (var l in links) LinkNames[l?.Id ?? "default"] = l?.Name ?? "Default route";
            _primaryKey = links.FirstOrDefault()?.Id ?? "default";
            /* Bytes per second the one link in use can carry at most, for the Doctor's "link full" rule. */
            LinkCapacityBytesPerSecond = links.Count == 1 && links[0] is { SpeedBps: > 0 } only ? only.SpeedBps / 8.0 : null;
            var primary = links.FirstOrDefault();

            SetState(DownloadState.Probing);
            var probeClock = PhaseClock.Start();
            _probe = await RangeProbe.ProbeAsync(_clients.For(primary), _request.Url, _request, ct).ConfigureAwait(false);
            FirstByte = probeClock.Elapsed;
            Tell($"Asked the server about the file: {(_probe.Length is { } pl ? Bytes(pl) : "size not given")}, answered in {FirstByte.Value.TotalMilliseconds:0} ms.");
            Tell(_probe.CanSegment
                ? $"The server accepts byte ranges and gave a {(_probe.StrongETag != null ? "strong ETag" : "safe Last-Modified date")}, so the file can be split into pieces and fetched in parallel."
                : _probe.AcceptsRanges
                    ? "The server accepts ranges but gave no strong ETag or safe date, so pieces could come from two different versions. One connection carries the whole file."
                    : "The server does not accept byte ranges, so one connection carries the whole file.");
            if (!_probe.CanSegment)
                Tell("This server can't continue part-way: a pause means starting over.");

            Directory.CreateDirectory(_request.OutputFolder);
            if (FinalPath == null)
            {
                FinalPath = UniquePath(Path.Combine(_request.OutputFolder, SafeName(_request.FileName ?? _probe.FileName ?? NameFromUrl(_probe.FinalUri))), reserve: true);
                _reservedPath = FinalPath;
            }
            PartPath = FinalPath + ".part";

            /* A .part already on disk (resume) is space already taken: only the rest is needed. */
            if (_probe.Length is { } len)
                _disk = ReserveDiskSpace(_request.OutputFolder, len - (_probe.CanSegment && File.Exists(PartPath) ? new FileInfo(PartPath).Length : 0));

            SetState(DownloadState.Downloading);
            _wall.Start();
            _ = TickAsync(tickCts.Token);

            if (_probe.CanSegment) await RunSegmentedAsync(links, ct).ConfigureAwait(false);
            else await RunSingleAsync(primary, ct).ConfigureAwait(false);
            _wall.Stop();
            tickCts.Cancel();

            await FinishAsync(primary, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            FlushAndCheckpoint();
            Tell(CanResume != false
                ? $"Paused. {Bytes(BytesDone)} is flushed to disk and the checkpoint saved, so Resume continues exactly where it stopped."
                : "Paused. This server can't continue part-way, so Resume starts over.");
            SetState(DownloadState.Paused);
        }
        catch (Exception ex)
        {
            FlushAndCheckpoint();
            Error = ex is HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired }
                    ? "The proxy refused VeraXfer's sign-in (407). Check Settings › Proxy, or ask IT whether downloads need another sign-in."
                : ex is HttpRequestException hre && hre.StatusCode is { } code
                    ? $"Server answered {(int)code} {code}"
                : ex.Message;
            SetState(DownloadState.Failed);
        }
        finally
        {
            tickCts.Cancel();
            _wall.Stop();
            Finished = DateTime.Now;
            lock (_fileLock) { _file?.Dispose(); _file = null; }
            _clients.Dispose();
            _sockets.Clear();
            ReleasePath(_reservedPath);
            _disk.Dispose();
        }
    }

    private string? _reservedPath;
    private DiskReservation _disk = DiskReservation.None;

    private void OnConnectionOpened(LinkInfo link, Socket socket, PhaseTimings timings)
    {
        _sockets[socket] = link.Id;
        FirstConnection ??= timings;
        var n = Interlocked.Increment(ref _connections);
        var parts = new List<string>();
        if (timings.Dns is { } dns) parts.Add($"DNS {dns.TotalMilliseconds:0} ms");
        if (timings.TcpConnect is { } tcp) parts.Add($"TCP handshake {tcp.TotalMilliseconds:0} ms");
        if (timings.Tls is { } tls) parts.Add($"TLS {tls.TotalMilliseconds:0} ms");
        Tell($"Connection {n} opened on {link.Name}{(parts.Count > 0 ? ": " + string.Join(", ", parts) : "")}.");
    }

    /// <summary>Smooths speed twice a second and samples TCP retransmits every 2 s.</summary>
    private async Task TickAsync(CancellationToken ct)
    {
        var n = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                /* One bad sample or one throwing listener must not stop the speed display for
                   the rest of the download. */
                try
                {
                    Speed.Tick();
                    lock (PerLinkSpeed) foreach (var m in PerLinkSpeed.Values) m.Tick();
                    if (++n % 4 == 0) SampleTcp();
                    Changed?.Invoke(this, EventArgs.Empty);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            /* Finished, paused or failed: nothing is moving any more, so speeds read zero. */
            Speed.Reset();
            lock (PerLinkSpeed) foreach (var m in PerLinkSpeed.Values) m.Reset();
        }
    }

    private void SampleTcp()
    {
        ulong retrans = 0, sent = 0, received = 0;
        foreach (var socket in _sockets.Keys)
        {
            TcpInfoSnapshot? info;
            try
            {
                if (!socket.Connected) { _sockets.TryRemove(socket, out _); continue; }
                info = TcpInfo.TryRead(socket);
            }
            catch (ObjectDisposedException) { _sockets.TryRemove(socket, out _); continue; }
            if (info == null) continue;
            retrans += info.BytesRetransmitted;
            sent += info.BytesOut;
            received += info.BytesIn;
        }
        // Downloads mostly receive; retransmits are only visible on our sending side, so
        // the ratio is a weak signal and the Doctor marks loss verdicts as suspected.
        /* With only acknowledgements sent (a download), a handful of retransmits would look like
           heavy loss: the ratio is only taken once at least 1 MB has been sent. */
        RetransmitRatio = sent >= 1_000_000 ? (double)retrans / sent : 0;
    }

    private List<LinkInfo?> ChooseLinks()
    {
        // Local sources (this PC) never go through link binding.
        if (_request.Url.IsLoopback) return new List<LinkInfo?> { null };

        var allowed = _links.AllowedLinks();
        if (_request.PinnedLinks is { Count: > 0 } pins)
        {
            allowed = allowed.Where(l => pins.Contains(l.Id, StringComparer.OrdinalIgnoreCase)).ToList();
            /* A pin is a routing instruction (often "not over the metered link"): when none of the
               pinned links can be used, stop and say why instead of taking whatever route Windows picks. */
            if (allowed.Count == 0)
            {
                var all = _links.Discover();
                var why = pins.Select(id => all.FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase)) is { } l
                    ? $"{l.Name} is not allowed (metered links need your permission first)"
                    : $"no connected link has the id {id}");
                throw new InvalidOperationException("None of the chosen links can be used: " + string.Join("; ", why) + ".");
            }
        }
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
                        && resume.SafeLastModified == probe.SafeLastModified
                        && string.Equals(resume.Url, Store.TransferRecord.Redact(probe.FinalUri), StringComparison.Ordinal);

        LocalFiles.EnsureNotLink(PartPath!);
        _file = new FileStream(PartPath!, canResume ? FileMode.Open : FileMode.Create,
            FileAccess.ReadWrite, FileShare.Read, bufferSize: 1, FileOptions.Asynchronous);
        if (!canResume) _file.SetLength(length);
        /* The whole file is now allocated on disk: nothing left to hold. */
        _disk.Written(long.MaxValue);

        _plan = new SegmentPlan(length, canResume ? resume!.Segments.Select(s => (s[0], s[1], s[2])) : null);
        Tell(canResume
            ? $"Picked up from the checkpoint: {Bytes(_plan.Completed)} was already safe on disk, only the rest is fetched."
            : $"Reserved {Bytes(length)} on disk as a .part file. Each connection takes the largest piece nobody owns yet.");

        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workers = new List<(string Key, Task Task)>();
        var keys = links.Select(l => l?.Id ?? "default").ToList();
        /* Connections that are running right now, per link: finished or failed workers no
           longer count, so the ramp, the Doctor and the Inspector see the real number. */
        int Live(string key) => workers.Count(w => w.Key == key && !w.Task.IsCompleted);
        int LiveTotal() => workers.Count(w => !w.Task.IsCompleted);
        IEnumerable<Task> Tasks() => workers.Select(w => w.Task);

        /* Extra connections come out of one budget shared by every download; the first one of a
           download is always allowed, so nothing ever waits for a connection forever. */
        bool Spawn(LinkInfo? link, bool must = false)
        {
            if (!ConnectionBudget.TryTake(must)) return false;
            Interlocked.Increment(ref _workersStarted);
            workers.Add((link?.Id ?? "default", Task.Run(async () =>
            {
                Interlocked.Increment(ref _liveWorkers);
                try { await WorkerAsync(link, jobCts.Token).ConfigureAwait(false); }
                finally { Interlocked.Decrement(ref _liveWorkers); ConnectionBudget.Release(); }
            }, jobCts.Token)));
            return true;
        }

        // Ramp: start on the first link alone so the Doctor can measure what each step adds,
        // then add links and connections while total speed keeps rising.
        Spawn(links[0], must: true);
        Tell($"Started with one connection on {LinkName(links[0])} to measure what each extra step adds.");
        var pendingLinks = new Queue<LinkInfo?>(links.Skip(1));
        var lastTotal = 0.0;
        var roundsWithoutProgress = 0;
        var progressAtLastRetry = -1L;
        LinkInfo? probation = null;
        var probationWindows = 0;
        var speedBeforeProbation = 0.0;
        try
        {
        while (!_plan.AllDone)
        {
            await Task.WhenAny(Task.WhenAll(Tasks()), Task.Delay(2000, ct)).ConfigureAwait(false);
            if (workers.All(w => w.Task.IsCompleted))
            {
                var faulted = Tasks().FirstOrDefault(w => w.IsFaulted);
                if (faulted?.Exception?.InnerException is SourceChangedException sce) throw sce;
                if (_plan.AllDone) break;
                var alive = links.Where(l => !IsDropped(l)).ToList();
                if (alive.Count == 0)
                    throw faulted?.Exception?.InnerException
                          ?? new IOException("All links failed" + (_lastLinkError is { } why ? ": " + why : "."));
                // Bounded retry: a server that keeps failing (or lying about ranges) cannot keep VeraXfer looping.
                if (_plan.Completed == progressAtLastRetry)
                {
                    if (++roundsWithoutProgress >= MaxRoundsWithoutProgress)
                        throw new IOException("The server kept failing without sending usable data. " +
                                              (faulted?.Exception?.InnerException?.Message ?? ""), faulted?.Exception?.InnerException);
                }
                else roundsWithoutProgress = 0;
                progressAtLastRetry = _plan.Completed;
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(8, 1 << roundsWithoutProgress)), ct).ConfigureAwait(false);
                workers.Clear();
                for (var i = 0; i < alive.Count; i++) Spawn(alive[i], must: i == 0);
                continue;
            }

            var total = Speed.Current;
            Ramp.Record(LiveTotal(), keys.Count(k => Live(k) > 0), total);

            // A link on probation that added no measurable speed is dropped (shared uplink).
            // It is judged after three 2-second windows, not one: the smoothed meter lags and
            // a new link may still be connecting.
            if (probation != null && ++probationWindows >= 3)
            {
                if (total < speedBeforeProbation * 1.05)
                {
                    DropLink(probation.Id);
                    Tell($"{probation.Name} added less than 5% speed (it likely shares the same uplink), so it was dropped.");
                }
                else
                {
                    LinksThatHelped.Add(probation.Id);
                    Tell($"{probation.Name} helped: total went from {speedBeforeProbation * 8 / 1e6:0.0} to {total * 8 / 1e6:0.0} Mbps.");
                }
                probation = null;
            }
            if (probation != null) continue;

            var rising = lastTotal == 0 || total > lastTotal * 1.10;
            lastTotal = total;
            if (!rising) continue;

            if (pendingLinks.Count > 0 && pendingLinks.Peek() is { } next)
            {
                if (!Spawn(next)) continue; /* the shared budget is full: try again later */
                pendingLinks.Dequeue();
                probation = next;
                probationWindows = 0;
                speedBeforeProbation = total;
                Tell($"Speed was still rising, so {LinkName(next)} joined on trial.");
                continue;
            }

            var candidates = links
                .Where(l => !IsDropped(l))
                .Where(l => Live(l?.Id ?? "default") < MaxConnectionsPerLink)
                .OrderBy(l => Live(l?.Id ?? "default"))
                .ToList();
            if (candidates.Count > 0 && Spawn(candidates[0]))
            {
                Tell($"Speed rose more than 10%, so another connection was added on {LinkName(candidates[0])} ({LiveTotal()} in total).");
            }
        }
        }
        catch
        {
            /* Stop and wait for every worker before the file and connections are closed, so none
               is still writing to a closed file. */
            jobCts.Cancel();
            await Task.WhenAll(Tasks().Select(w => w.ContinueWith(_ => { }, TaskScheduler.Default))).ConfigureAwait(false);
            throw;
        }

        await Task.WhenAll(Tasks().Select(w => w.ContinueWith(_ => { }, TaskScheduler.Default))).ConfigureAwait(false);
        var hard = Tasks().FirstOrDefault(w => w.IsFaulted && w.Exception!.InnerException is SourceChangedException);
        if (hard != null) throw hard.Exception!.InnerException!;
        if (!_plan.AllDone) throw new IOException("Download stopped before all segments finished.");
        FlushAndCheckpoint();
    }

    /// <summary>Rounds of retries in a row that brought no new bytes before the download gives up.</summary>
    public const int MaxRoundsWithoutProgress = 5;

    /// <summary>Timeouts in a row without new bytes before a link is given up for this download.</summary>
    public const int MaxStalledTimeouts = 5;

    /// <summary>Per-request idle limit; tests shorten it.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a one-connection download may go without receiving a byte.</summary>
    public TimeSpan SingleIdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>For a file of unknown size, free space is re-checked each time this much more arrives.</summary>
    private const long UnknownSizeCheckEvery = 256L * 1024 * 1024;

    private bool IsDropped(LinkInfo? l)
    {
        lock (_droppedLinks) return _droppedLinks.Contains(l?.Id ?? "default");
    }

    /// <summary>
    /// Called by the ramp when a link added no measurable speed: its workers finish their
    /// current range and take no new ones.
    /// </summary>
    public void DropLink(string linkId)
    {
        lock (_droppedLinks) _droppedLinks.Add(linkId);
    }

    private async Task WorkerAsync(LinkInfo? link, CancellationToken ct)
    {
        var key = link?.Id ?? "default";
        SpeedMeter linkSpeed;
        lock (PerLinkSpeed)
        {
            if (!PerLinkSpeed.TryGetValue(key, out linkSpeed!)) PerLinkSpeed[key] = linkSpeed = new SpeedMeter();
        }

        var client = _clients!.For(link);
        var buffer = new byte[128 * 1024];
        var stalls = 0;   /* timeouts in a row that brought no new bytes */
        var errors = 0;   /* network errors in a row that brought no new bytes */

        while (!ct.IsCancellationRequested && !IsDropped(link))
        {
            var seg = _plan!.Acquire(key);
            if (seg == null) return;
            var startedAt = seg.Next;
            try
            {
                using var msg = new HttpRequestMessage(HttpMethod.Get, _probe!.FinalUri);
                msg.Headers.Range = new RangeHeaderValue(seg.Next, seg.End - 1);
                msg.Headers.IfRange = _probe.IfRange;
                RangeProbe.ApplyHeaders(msg, _request, RangeProbe.SameOrigin(_request.Url, _probe.FinalUri));

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(RequestTimeout);
                using var resp = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                /* 200 to a ranged request (If-Range failed), 412 (validator no longer matches) and
                   416 (the file shrank) all mean the file on the server is not the one being resumed. */
                if (resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.PreconditionFailed or HttpStatusCode.RequestedRangeNotSatisfiable)
                    throw new SourceChangedException();
                if (resp.StatusCode == HttpStatusCode.Forbidden && link != null && key != _primaryKey)
                {
                    DropLink(key); /* IP-bound URL: drop this link for this job only */
                    return;
                }
                resp.EnsureSuccessStatusCode();
                if (resp.Content.Headers.ContentRange is not { From: { } from } || from != seg.Next)
                    throw new IOException("Server returned a different byte range than requested.");

                await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var offset = seg.Next;
                /* One idle timer per request, re-armed on every read (not a new one per 128 KB). */
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var trickle = new TrickleGuard();
                while (true)
                {
                    var allowance = _plan.Allowance(seg);
                    if (allowance <= 0) break; /* another worker took the rest of this range */
                    var want = (int)Math.Min(buffer.Length, allowance);
                    await _limiter.WaitAsync(want, ct).ConfigureAwait(false);

                    idle.CancelAfter(TimeSpan.FromSeconds(30)); /* a stalled connection gives its range back */
                    var read = await body.ReadAsync(buffer.AsMemory(0, want), idle.Token).ConfigureAwait(false);
                    if (read < want) _limiter.Refund(want - read);
                    /* The body ended before the range did: an error (retried with a pause), never a
                       silent re-request in a tight loop. */
                    if (read == 0) throw new IOException("The server ended the connection early.");

                    /* The range may have been shrunk while reading (split for another worker): write
                       only what is still ours; the rest is fetched by the new owner. */
                    var keep = (int)Math.Min(read, _plan.Allowance(seg));
                    if (keep <= 0) break;

                    var t0 = Stopwatch.GetTimestamp();
                    await RandomAccess.WriteAsync(_file!.SafeFileHandle, buffer.AsMemory(0, keep), offset, ct).ConfigureAwait(false);
                    Interlocked.Add(ref _writeTicks, Stopwatch.GetTimestamp() - t0);

                    offset += keep;
                    trickle.Add(keep);
                    _plan.Advance(seg, keep);
                    Interlocked.Add(ref _totalBytes, keep);
                    Speed.Add(keep);
                    linkSpeed.Add(keep);
                    if (Interlocked.Add(ref _bytesSinceCheckpoint, keep) >= CheckpointEvery) FlushAndCheckpoint();
                    if (keep < read) break;
                }
            }
            catch (SourceChangedException) { throw; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                // Per-request or idle timeout: release the range and try again - but a server that accepts and never
                // sends cannot keep this worker retrying forever.
                stalls = seg.Next == startedAt ? stalls + 1 : 0;
                if (stalls >= MaxStalledTimeouts)
                {
                    Tell($"{LinkName(link)} timed out {stalls} times in a row without sending data, so it was dropped.");
                    _lastLinkError = "the server stopped sending data";
                    DropLink(key);
                    return;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                /* A network blip (a reset connection, a dropped response) is retried like a timeout,
                   with a growing pause, before the link is given up: one reset must not end a
                   download that has only one link. Errors that keep coming without progress still drop it. */
                _lastLinkError = ex.Message;
                errors = seg.Next == startedAt ? errors + 1 : 1;
                if (errors >= MaxStalledTimeouts)
                {
                    Tell($"{LinkName(link)} failed {errors} times in a row ({ex.Message}), so it was dropped.");
                    DropLink(key);
                    return;
                }
                /* Give the range back before pausing, so another link can carry on with it. */
                _plan.Release(seg);
                Tell($"{LinkName(link)} hit a network error ({ex.Message}); trying again.");
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(8, 1 << (errors - 1))), ct).ConfigureAwait(false);
            }
            finally
            {
                _plan.Release(seg);
            }
        }
    }

    private async Task RunSingleAsync(LinkInfo? link, CancellationToken ct)
    {
        // No strong validator or no ranges: one connection, start over on every attempt.
        Interlocked.Increment(ref _workersStarted);
        Interlocked.Increment(ref _liveWorkers);
        try { await RunSingleCoreAsync(link, ct).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _liveWorkers); }
    }

    private async Task RunSingleCoreAsync(LinkInfo? link, CancellationToken ct)
    {
        var client = _clients!.For(link);
        using var msg = new HttpRequestMessage(HttpMethod.Get, _probe!.FinalUri);
        RangeProbe.ApplyHeaders(msg, _request, RangeProbe.SameOrigin(_request.Url, _probe.FinalUri));
        HttpResponseMessage resp;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(RequestTimeout);
            try { resp = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"The server did not answer within {RequestTimeout.TotalSeconds:0} seconds.");
            }
        }
        using var _ = resp;
        resp.EnsureSuccessStatusCode();

        /* The server's own size claim, if the probe had none, still gets the disk check. */
        if (_probe.Length == null && resp.Content.Headers.ContentLength is { } declared)
            _disk = ReserveDiskSpace(_request.OutputFolder, declared);

        LocalFiles.EnsureNotLink(PartPath!);
        _file = new FileStream(PartPath!, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1, FileOptions.Asynchronous);
        var length = _probe.Length ?? resp.Content.Headers.ContentLength ?? 0;
        _plan = new SegmentPlan(Math.Max(length, 1));
        var seg = _plan.Acquire(link?.Id ?? "default")!;
        var key = link?.Id ?? "default";
        SpeedMeter linkSpeed;
        lock (PerLinkSpeed) { if (!PerLinkSpeed.TryGetValue(key, out linkSpeed!)) PerLinkSpeed[key] = linkSpeed = new SpeedMeter(); }

        await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[128 * 1024];
        long offset = 0;
        int read;
        var trickle = new TrickleGuard();
        while (true)
        {
            await _limiter.WaitAsync(buffer.Length, ct).ConfigureAwait(false);
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                idle.CancelAfter(SingleIdleTimeout);
                try { read = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"The server stopped sending for {SingleIdleTimeout.TotalSeconds:0} seconds.");
                }
            }
            if (read <= 0) break;
            /* Never write past what the server said the file is: a lying server cannot fill the disk. */
            if (length > 0 && offset + read > length)
                throw new IOException($"The server sent more than the {length:N0} bytes it said the file has.");
            /* Size unknown: keep checking there is room as the file grows. */
            if (length == 0 && (offset + read) / UnknownSizeCheckEvery != offset / UnknownSizeCheckEvery)
                EnsureDiskSpace(_request.OutputFolder, UnknownSizeCheckEvery);
            if (read < buffer.Length) _limiter.Refund(buffer.Length - read);
            /* Timed like the segmented path, so the Doctor's disk rule works here too. */
            var t0 = Stopwatch.GetTimestamp();
            await RandomAccess.WriteAsync(_file.SafeFileHandle, buffer.AsMemory(0, read), offset, ct).ConfigureAwait(false);
            Interlocked.Add(ref _writeTicks, Stopwatch.GetTimestamp() - t0);
            offset += read;
            trickle.Add(read);
            if (offset % (16 * 1024 * 1024) < read) _disk.Written(offset);
            if (length > 0) _plan.Advance(seg, read);
            Interlocked.Add(ref _totalBytes, read);
            Speed.Add(read);
            linkSpeed.Add(read);
        }
        if (length == 0) _probe = _probe with { Length = offset };
        lock (_fileLock) _file.Flush(flushToDisk: true);
    }

    /// <summary>Order is fixed: flush data to disk first, then commit the checkpoint.</summary>
    private void FlushAndCheckpoint()
    {
        lock (_fileLock)
        {
            if (_file == null || _plan == null || _probe?.Length == null || PartPath == null || !_probe.CanSegment) return;
            try
            {
                /* The progress is read BEFORE the flush: workers keep writing meanwhile, and the
                   checkpoint must never claim a byte that the flush did not cover. */
                var segments = _plan.Snapshot().Select(s => new[] { s.start, s.next, s.end }).ToList();
                _file.Flush(flushToDisk: true);
                new Checkpoint
                {
                    Url = Store.TransferRecord.Redact(_probe.FinalUri), /* no password or query token is written */
                    Length = _probe.Length.Value,
                    StrongETag = _probe.StrongETag,
                    SafeLastModified = _probe.SafeLastModified,
                    Segments = segments,
                }.Save(PartPath);
                Interlocked.Exchange(ref _bytesSinceCheckpoint, 0);
                Interlocked.Increment(ref _checkpoints);
            }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task FinishAsync(LinkInfo? primary, CancellationToken ct)
    {
        lock (_fileLock) { _file?.Flush(flushToDisk: true); _file?.Dispose(); _file = null; }

        SetState(DownloadState.Verifying);
        Tell("All pieces are in. Data flushed to disk; now reading the whole file back to compute its SHA-256 fingerprint.");
        var expected = _request.ExpectedSha256;
        var source = _request.ExpectedSha256Source;
        if (expected == null && _request.AutoFindHash)
        {
            try
            {
                expected = await HashVerifier.TryFindSidecarAsync(_clients!.For(primary), _probe!.FinalUri, ct,
                    m => RangeProbe.ApplyHeaders(m, _request, RangeProbe.SameOrigin(_request.Url, m.RequestUri!))).ConfigureAwait(false);
                if (expected != null) source = HashSource.Sidecar;
            }
            catch (Exception) { expected = null; }
        }

        Verification = await HashVerifier.VerifyAsync(PartPath!, expected, ct, source).ConfigureAwait(false);
        Tell(Verification.State switch
        {
            VerificationState.Verified when Verification.FromSameServer => "Matches the server's own hash: the copy arrived intact. Paste the publisher's hash to prove it is theirs.",
            VerificationState.Verified => "Matches the hash you gave: exactly the publisher's file.",
            VerificationState.VerificationFailed => "Hash does NOT match. Kept as .part, never shown as finished.",
            VerificationState.WeakMatch => "Matches the MD5/SHA-1 you gave (a weaker check than SHA-256).",
            _ => "No published hash found. The SHA-256 is recorded, nothing to compare.",
        });
        if (Verification.State == VerificationState.VerificationFailed)
        {
            /* Keep the .part name: a file that does not match never looks finished.
               Drop its checkpoint: those bytes are not trusted, so the next attempt fetches the
               whole file again instead of re-checking the same bad bytes forever. */
            Checkpoint.Delete(PartPath!);
            SetState(DownloadState.VerificationFailed);
            return;
        }

        if (File.Exists(FinalPath!) || LocalFiles.IsLink(FinalPath!)) FinalPath = UniquePath(FinalPath!);
        File.Move(PartPath!, FinalPath!, overwrite: false);
        Checkpoint.Delete(PartPath!);
        MarkOfTheWeb.Apply(FinalPath!, _probe!.FinalUri, _request.Referrer);
        Tell("Renamed from .part to its real name and marked as downloaded from the internet, so Windows checks it before it runs.");
        SetState(DownloadState.Completed);
    }

    private void SetState(DownloadState s)
    {
        State = s;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Space promised to running downloads per drive, not yet taken on disk.</summary>
    private static readonly Dictionary<string, long> Reserved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Checks there is room for this much more, counting space other running downloads hold.</summary>
    internal static void EnsureDiskSpace(string folder, long needed) => ReserveDiskSpace(folder, needed).Dispose();

    /// <summary>
    /// Holds disk space for a download until it is written (or the download ends), so downloads
    /// started together cannot each pass the free-space check and then fill the disk between them.
    /// </summary>
    internal static DiskReservation ReserveDiskSpace(string folder, long needed)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(folder));
        if (string.IsNullOrEmpty(root) || needed <= 0) return DiskReservation.None;
        lock (Reserved)
        {
            long free;
            /* Network shares (\\server\share) have no drive to ask: skip the check there. */
            try { free = new DriveInfo(root).AvailableFreeSpace; }
            catch (ArgumentException) { return DiskReservation.None; }
            var held = Reserved.GetValueOrDefault(root);
            if (free - held < needed)
                throw new IOException($"Not enough disk space: need {needed / 1_000_000:N0} MB, {Math.Max(0, free - held) / 1_000_000:N0} MB free" +
                                      (held > 0 ? $" ({held / 1_000_000:N0} MB held by other running downloads)." : "."));
            Reserved[root] = held + needed;
            return new DiskReservation(root, needed);
        }
    }

    /// <summary>A hold on disk space; shrinks as the file is written, released when disposed.</summary>
    internal sealed class DiskReservation : IDisposable
    {
        public static readonly DiskReservation None = new("", 0);
        private readonly string _root;
        private readonly long _needed;
        private long _held;

        public DiskReservation(string root, long needed) { _root = root; _needed = needed; _held = needed; }

        /// <summary>This many bytes are now really on disk, so the hold drops by that much.</summary>
        public void Written(long bytes)
        {
            if (_root.Length == 0) return;
            lock (Reserved)
            {
                var keep = Math.Max(0, _needed - bytes);
                Reserved[_root] = Math.Max(0, Reserved.GetValueOrDefault(_root) - (_held - keep));
                _held = keep;
            }
        }

        public void Dispose() => Written(_needed);
    }

    private static string NameFromUrl(Uri u)
    {
        var last = Uri.UnescapeDataString(u.Segments.LastOrDefault() ?? "").Trim('/');
        return string.IsNullOrWhiteSpace(last) ? "download" : last;
    }

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>
    /// A name from a server or a URL made safe to create inside the chosen folder: no folders, no "." or "..",
    /// no Windows device names (CON, NUL, COM1...), no alternate data streams (':'), no control characters,
    /// no trailing dots or spaces. Never returns an empty name.
    /// </summary>
    public static string SafeName(string? name)
    {
        name = (name ?? "").Replace('\\', '/').Split('/').Last();
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars()) { '<', '>', ':', '"', '|', '?', '*' };
        name = new string(name.Select(c => c < 32 || c == 127 || invalid.Contains(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '_' : c).ToArray());
        name = name.Trim().TrimEnd('.', ' ');
        if (name.Length > 200)
        {
            /* Never cut between the two halves of a surrogate pair (an emoji, say). */
            var cut = char.IsHighSurrogate(name[159]) ? 159 : 160;
            name = name[..cut] + Path.GetExtension(name)[..Math.Min(40, Path.GetExtension(name).Length)];
        }
        var stem = name.Split('.')[0].TrimEnd(' ');
        if (ReservedNames.Contains(stem)) name = "_" + name;
        return string.IsNullOrEmpty(name) || name.All(c => c == '.') ? "download" : name;
    }

    /// <summary>Path for <paramref name="name"/> inside <paramref name="folder"/>; throws if it would land anywhere else.</summary>
    public static string PathInside(string folder, string name)
    {
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, SafeName(name)));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full.Length <= root.Length)
            throw new UnauthorizedAccessException("The server sent a file name that points outside the chosen folder.");
        if (LocalFiles.IsLink(full)) throw new UnauthorizedAccessException("A link with that name is in the folder; VeraXfer will not write through it.");
        return full;
    }

    /// <summary>Never overwrite a finished file: append (1), (2) ... instead.</summary>
    /// <summary>Final paths held by downloads running in this app, so two never share one .part.</summary>
    private static readonly HashSet<string> PathsInUse = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The path, or "name (1).ext", "name (2).ext"… when it is taken: by a file, a folder, a link
    /// (even a dangling one) or another running download. A leftover .part of the same name is
    /// not "taken": it is resumed or replaced, never a finished file.
    /// </summary>
    public static string UniquePath(string path, bool reserve = false)
    {
        bool Taken(string p) => File.Exists(p) || Directory.Exists(p) || LocalFiles.IsLink(p) || PathsInUse.Contains(p);
        lock (PathsInUse)
        {
            var chosen = path;
            if (Taken(path))
            {
                var dir = Path.GetDirectoryName(path)!;
                var stem = Path.GetFileNameWithoutExtension(path);
                var ext = Path.GetExtension(path);
                for (var i = 1; ; i++)
                {
                    chosen = Path.Combine(dir, $"{stem} ({i}){ext}");
                    if (!Taken(chosen)) break;
                }
            }
            if (reserve) PathsInUse.Add(chosen);
            return chosen;
        }
    }

    private static void ReleasePath(string? path)
    {
        if (path == null) return;
        lock (PathsInUse) PathsInUse.Remove(path);
    }
}


/// <summary>Never write through a symbolic link, junction or other reparse point VeraXfer did not create.</summary>
public static class LocalFiles
{
    public static bool IsLink(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget != null) return true;
        return info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>Throws when the path is a link, or when any folder between <paramref name="root"/> and it is one.</summary>
    public static void EnsureNotLink(string path, string? root = null)
    {
        if (IsLink(path))
            throw new UnauthorizedAccessException($"Refusing to write through a link: {path}");
        if (root == null) return;
        var stop = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        for (var dir = Path.GetDirectoryName(Path.GetFullPath(path)); dir != null && dir.Length > stop.Length; dir = Path.GetDirectoryName(dir))
        {
            var d = new DirectoryInfo(dir);
            if (d.LinkTarget != null || (d.Exists && d.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new UnauthorizedAccessException($"Refusing to write through a linked folder: {dir}");
        }
    }
}

/// <summary>
/// A connection that sends a byte now and then never trips an idle timeout. After two minutes,
/// one averaging under 1 KB/s is treated as stalled (an error, retried with a pause).
/// </summary>
internal sealed class TrickleGuard
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private long _bytes;

    public void Add(long bytes)
    {
        _bytes += bytes;
        var seconds = Stopwatch.GetElapsedTime(_start).TotalSeconds;
        if (seconds > 120 && _bytes / seconds < 1024)
            throw new IOException($"The server is sending too slowly ({_bytes / seconds:0} bytes/s for {seconds:0} s).");
    }
}

/// <summary>
/// All downloads together use at most this many connections, so ten jobs on three links cannot
/// open hundreds of sockets and buffers. Each download's first connection is always granted.
/// </summary>
internal static class ConnectionBudget
{
    public const int Max = 32;
    private static int _used;

    public static bool TryTake(bool must)
    {
        if (must) { Interlocked.Increment(ref _used); return true; }
        while (true)
        {
            var used = Volatile.Read(ref _used);
            if (used >= Max) return false;
            if (Interlocked.CompareExchange(ref _used, used + 1, used) == used) return true;
        }
    }

    public static void Release() => Interlocked.Decrement(ref _used);
}
