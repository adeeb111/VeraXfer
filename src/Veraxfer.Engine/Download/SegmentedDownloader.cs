using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Adeebo.NetCore;
using Veraxfer.Engine.Doctor;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Verify;

namespace Veraxfer.Engine.Download;

public enum DownloadState { Queued, Probing, Downloading, Verifying, Completed, VerificationFailed, Failed, Paused }

/// <summary>What a story line is about, for the Time Machine's markers.</summary>
public enum StoryKind { Info, Link, Problem, Pause, Done }

public sealed class SourceChangedException : Exception
{
    public SourceChangedException() : base("The file changed on the server during the download.") { }
}

/// <summary>
/// Segmented HTTP/HTTPS download over one or more links.
/// Rules it enforces: strong validators only, exclusive byte-range ownership,
/// data flushed before every checkpoint, final name only after verification.
/// </summary>
public sealed partial class SegmentedDownloader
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

    /// <summary>The run stopped because the network went away (no answer at all), not because of the server or the file.</summary>
    public bool FailedOnNetwork { get; private set; }

    internal static bool IsNetworkLoss(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is System.Net.Sockets.SocketException) return true;
            if (e is HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError }) return true;
            if (e is IOException && e.Message.StartsWith("All links failed", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>The site asked for a user name and password; the app asks you and retries.</summary>
    public SignInRequiredException? SignInChallenge { get; private set; }

    /// <summary>The run stopped because a time-limited link ran out; a fresh link continues it.</summary>
    public bool LinkExpired { get; private set; }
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

    /// <summary>
    /// Round-trip time per link in milliseconds: the TCP handshake time at first, then the
    /// smoothed RTT Windows measures on the open connections.
    /// </summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, double> LinkLatencyMs { get; } = new();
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
    private readonly List<(DateTime At, string Text, StoryKind Kind)> _story = new();
    private readonly List<Store.SpeedPoint> _speeds = new();
    private int _connections;
    private int _checkpoints;
    /// <summary>Milestones so far (probe, split, each connection, links added or dropped, checkpoints, hash).</summary>
    public IReadOnlyList<(DateTime At, string Text)> Story { get { lock (_story) return _story.Select(s => (s.At, s.Text)).ToList(); } }

    /// <summary>The same milestones with their kind, for the Time Machine.</summary>
    public IReadOnlyList<Store.TimelineEvent> Timeline { get { lock (_story) return _story.Select(s => new Store.TimelineEvent(s.At, s.Kind.ToString(), s.Text)).ToList(); } }

    /// <summary>Speed every 2 seconds while downloading (thinned on long downloads).</summary>
    public IReadOnlyList<Store.SpeedPoint> Speeds { get { lock (_speeds) return _speeds.ToList(); } }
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

    private void Tell(string text, StoryKind kind = StoryKind.Info)
    {
        lock (_story) { _story.Add((DateTime.Now, text, kind)); if (_story.Count > 200) _story.RemoveAt(1); }
    }

    private void RecordSpeed()
    {
        lock (_speeds)
        {
            _speeds.Add(new Store.SpeedPoint(DateTime.Now, Speed.Current, Connections));
            /* Bounded: every other point is thinned once 1,200 are kept (40 minutes at full detail). */
            if (_speeds.Count >= 1200)
                for (var i = _speeds.Count - 2; i > 0; i -= 2) _speeds.RemoveAt(i);
        }
    }

    private static string Bytes(long b) => b switch
    {
        >= 1_000_000_000 => $"{b / 1e9:0.00} GB",
        >= 1_000_000 => $"{b / 1e6:0.0} MB",
        >= 1_000 => $"{b / 1e3:0} KB",
        _ => $"{b} B",
    };

    /// <summary>Where each lane fetches from: a mirror's address, or (not listed) the main source.</summary>
    private readonly ConcurrentDictionary<string, Uri> _sources = new();

    private Uri SourceFor(string key) => _sources.TryGetValue(key, out var u) ? u : _probe!.FinalUri;

    /// <summary>Mirrors that took part, by host, for the verification message.</summary>
    public IReadOnlyList<string> MirrorsUsed => _sources.Values.Select(u => u.Host).Distinct().ToList();

    /// <summary>Most mirrors used for one file.</summary>
    public const int MaxMirrors = 8;

    /// <summary>
    /// Extra sources for the same file. Each becomes a lane the ramp can add and drop like a link.
    /// A mirror is used only when a trusted SHA-256 will check the result (pieces from several
    /// servers are otherwise unprovable), and only if it sends pieces and has exactly the same size.
    /// Cookies and sign-in headers are never sent to a mirror.
    /// </summary>
    private async Task<List<LinkInfo?>> MirrorLanesAsync(LinkInfo? via, CancellationToken ct)
    {
        var lanes = new List<LinkInfo?>();
        var mirrors = (_request.Mirrors ?? Array.Empty<Uri>())
            .Where(m => m.IsAbsoluteUri && (m.Scheme == Uri.UriSchemeHttps || m.Scheme == Uri.UriSchemeHttp) && m != _request.Url)
            .Distinct().Take(MaxMirrors).ToList();
        if (mirrors.Count == 0) return lanes;
        if (_request.ExpectedSha256 is not { Length: 64 })
        {
            Tell($"{mirrors.Count} mirror{(mirrors.Count == 1 ? "" : "s")} not used: without a SHA-256 to check, pieces from different servers can't be trusted.");
            return lanes;
        }
        var anonymous = _request with { CookieHeader = null, Authorization = null };
        for (var i = 0; i < mirrors.Count; i++)
        {
            var m = mirrors[i];
            var lane = via is null
                ? new LinkInfo($"mirror{i + 1}", m.Host, LinkKind.Other, -1, -1, null, null, false) { Unbound = true }
                : via with { Id = $"{via.Id}|mirror{i + 1}", Name = $"{m.Host} via {via.Name}" };
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var probe = await RangeProbe.ProbeAsync(_clients!.For(lane), m, anonymous, timeout.Token).ConfigureAwait(false);
                if (!probe.CanSegment || probe.Length != _probe!.Length)
                {
                    Tell($"Mirror {m.Host} skipped: {(probe.Length != _probe!.Length ? "its file is a different size" : "it doesn't send pieces")}.");
                    continue;
                }
                _sources[lane.Id] = probe.FinalUri;
                LinkNames[lane.Id] = "Mirror " + m.Host;
                lanes.Add(lane);
                Tell($"Mirror {m.Host} has the same file size and sends pieces: it can join if it adds speed.");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or InvalidOperationException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                Tell($"Mirror {m.Host} skipped: {ex.Message}");
            }
        }
        return lanes;
    }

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

    /// <summary>Bytes written per second of time spent writing (a rough disk speed; overlapping writes make it read low).</summary>
    public double? DiskBytesPerSecond
    {
        get
        {
            var seconds = Interlocked.Read(ref _writeTicks) / (double)Stopwatch.Frequency;
            return seconds > 0.5 ? Interlocked.Read(ref _totalBytes) / seconds : null;
        }
    }

    /// <summary>Fraction of wall time spent writing to disk; feeds the Doctor's disk rule.</summary>
    public double DiskShare => _wall.ElapsedTicks == 0 ? 0 : (double)Interlocked.Read(ref _writeTicks) / _wall.ElapsedTicks;

    public async Task RunAsync(CancellationToken ct)
    {
        Started = DateTime.Now;
        _clients = new LinkHttpClientFactory { HandlerOverride = LabHandler, Credentials = _request.SignIn };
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
            if (LinkExpiry.ExpiresAt(_request.Url) is { } expires)
                Tell(expires < DateTimeOffset.UtcNow
                    ? $"This link says it expired at {expires.ToLocalTime():HH:mm}. If the server refuses it, copy a fresh one."
                    : $"This link is time-limited: it stops working at {expires.ToLocalTime():ddd HH:mm}. If it runs out first, copy a fresh one and the download continues.");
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
            else links.AddRange(await MirrorLanesAsync(primary, ct).ConfigureAwait(false));

            Directory.CreateDirectory(_request.OutputFolder);
            if (FinalPath == null)
            {
                FinalPath = UniquePath(Path.Combine(_request.OutputFolder, SafeName(_request.FileName ?? _probe.FileName ?? NameFromUrl(_probe.FinalUri))), reserve: true,
                    ownerUrl: Store.TransferRecord.Redact(_probe.FinalUri));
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
                : "Paused. This server can't continue part-way, so Resume starts over.", StoryKind.Pause);
            SetState(DownloadState.Paused);
        }
        catch (Exception ex)
        {
            FlushAndCheckpoint();
            SignInChallenge = ex as SignInRequiredException;
            LinkExpired = SignInChallenge == null && ex is HttpRequestException { StatusCode: { } status } && LinkExpiry.MeansExpired(status, _request.Url, BytesDone > 0);
            FailedOnNetwork = !LinkExpired && IsNetworkLoss(ex);
            /* A refused secure connection gets its reason in words (expired, wrong name, an inspecting proxy...). */
            var tls = TlsCheck.IsTlsFailure(ex) ? await TlsCheck.ExplainAsync(_probe?.FinalUri ?? _request.Url, CancellationToken.None).ConfigureAwait(false) : null;
            if (tls != null) Tell("Secure connection check: " + tls, StoryKind.Problem);
            Error = tls != null ? "Secure connection refused: " + tls
                : LinkExpired
                    ? $"The download link has run out (server answered {(int)((HttpRequestException)ex).StatusCode!}). Copy a fresh link from the page and choose Continue with copied link: {Bytes(BytesDone)} already saved is kept."
                : ex is HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired }
                    ? "The proxy refused VeraXfer's sign-in (407). Check Settings › Proxy, or ask IT whether downloads need another sign-in."
                : ex is HttpRequestException hre && hre.StatusCode is { } code
                    ? $"Server answered {(int)code} {code}"
                : ex.Message;
            Tell("Stopped: " + Error, StoryKind.Problem);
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
        if (timings.TcpConnect is { } handshake)
            LinkLatencyMs.AddOrUpdate(link.Id, handshake.TotalMilliseconds, (_, was) => Math.Min(was, handshake.TotalMilliseconds));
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
                    if (++n % 4 == 0)
                    {
                        SampleTcp();
                        if (State == DownloadState.Downloading) RecordSpeed();
                    }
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
        var rtt = new Dictionary<string, (double Sum, int N)>();
        foreach (var (socket, linkId) in _sockets.ToArray())
        {
            TcpInfoSnapshot? info;
            try
            {
                if (!socket.Connected) { _sockets.TryRemove(socket, out _); continue; }
                info = TcpInfo.TryRead(socket);
            }
            catch (ObjectDisposedException) { _sockets.TryRemove(socket, out _); continue; }
            if (info == null) continue;
            if (info.RttMicroseconds > 0)
            {
                var (sum, count) = rtt.GetValueOrDefault(linkId);
                rtt[linkId] = (sum + info.RttMicroseconds / 1000.0, count + 1);
            }
            retrans += info.BytesRetransmitted;
            sent += info.BytesOut;
            received += info.BytesIn;
        }
        // Downloads mostly receive; retransmits are only visible on our sending side, so
        // the ratio is a weak signal and the Doctor marks loss verdicts as suspected.
        /* With only acknowledgements sent (a download), a handful of retransmits would look like
           heavy loss: the ratio is only taken once at least 1 MB has been sent. */
        RetransmitRatio = sent >= 1_000_000 ? (double)retrans / sent : 0;
        foreach (var (linkId, (sum, count)) in rtt) LinkLatencyMs[linkId] = sum / count;
    }

    /// <summary>Per-link limiters (Network › a link's limit), shared by every download on that link.</summary>
    public Func<string, RateLimiter?>? LinkLimiter { get; init; }

    /// <summary>Transfer Lab (tests only): links to use instead of the PC's own, and the handler that stands in for each.</summary>
    internal IReadOnlyList<LinkInfo>? LabLinks { get; init; }
    internal Func<LinkInfo?, HttpMessageHandler>? LabHandler { get; init; }

    private List<LinkInfo?> ChooseLinks()
    {
        if (LabLinks != null) return LabLinks.Cast<LinkInfo?>().ToList();
        // Local sources (this PC) never go through link binding.
        if (_request.Url.IsLoopback) return new List<LinkInfo?> { null };

        var allowed = _links.AllowedLinks();
        /* Wired first, mobile last: the ramp starts on the first and adds the others only if they help. */
        allowed = allowed.OrderBy(l => l.Kind switch { LinkKind.Ethernet => 0, LinkKind.WiFi => 1, LinkKind.Other => 2, _ => 3 }).ToList();
        if (_links.PreferWired && _request.PinnedLinks is not { Count: > 0 } && allowed.Any(l => l.Kind == LinkKind.Ethernet))
            allowed = allowed.Where(l => l.Kind == LinkKind.Ethernet).ToList();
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
                    QueryKey = Checkpoint.QueryKeyOf(_request.Url),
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
        /* A GitHub release file: GitHub lists its SHA-256 (or the release has a checksum file). */
        if (expected == null && _request.AutoFindHash && GitHubReleases.TryParse(_request.Url.ToString(), out var owner, out var repo, out var tag, out var asset) && asset != null)
        {
            try
            {
                using var http = GitHubReleases.CreateClient();
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(20));
                var release = await GitHubReleases.GetAsync(http, owner, repo, tag, limit.Token).ConfigureAwait(false);
                if (release.Assets.FirstOrDefault(a => a.Name == asset) is { Sha256: { } listed } found)
                {
                    expected = listed;
                    source = HashSource.Release;
                    Tell($"Found this file's SHA-256 in the GitHub release (from {found.HashFrom}).");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or InvalidDataException or JsonException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                Tell("Couldn't read the GitHub release for its SHA-256: " + ex.Message);
            }
        }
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
        }, Verification.State == VerificationState.VerificationFailed ? StoryKind.Problem : StoryKind.Done);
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
        var marked = MarkOfTheWeb.Apply(FinalPath!, _probe!.FinalUri, _request.Referrer);
        Tell(marked
            ? "Renamed from .part to its real name and marked as downloaded from the internet, so Windows checks it before it runs."
            : OperatingSystem.IsWindows()
                ? "Renamed from .part to its real name. This drive can't hold the \"downloaded from the internet\" mark, so Windows won't warn before it runs."
                : "Renamed from .part to its real name.");
        SetState(DownloadState.Completed);
    }

    private void SetState(DownloadState s)
    {
        State = s;
        Changed?.Invoke(this, EventArgs.Empty);
    }

}
