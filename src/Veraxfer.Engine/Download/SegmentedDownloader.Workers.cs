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

/// <summary>The connections themselves: one byte range each (segmented), or the whole file on one connection.</summary>
public sealed partial class SegmentedDownloader
{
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
            var lease = seg.Lease;
            var startedAt = seg.Next;
            try
            {
                var source = SourceFor(key);
                /* A mirror has its own ETag and date: the main server's If-Range would always fail there. Mirrors are
                   held to the same size instead, and the file's SHA-256 at the end. */
                /* Decided by the lane, not the host: a mirror on the main server's host at another path is still a mirror. */
                var mirror = _sources.ContainsKey(key);
                using var msg = new HttpRequestMessage(HttpMethod.Get, source);
                msg.Headers.Range = new RangeHeaderValue(seg.Next, seg.End - 1);
                if (!mirror) msg.Headers.IfRange = _probe.IfRange;
                RangeProbe.ApplyHeaders(msg, _request, RangeProbe.SameOrigin(_request.Url, source));

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(RequestTimeout);
                using var resp = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                /* 200 to a ranged request (If-Range failed), 412 (validator no longer matches) and
                   416 (the file shrank) all mean the file on the server is not the one being resumed. */
                if (resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.PreconditionFailed or HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    /* A mirror that won't serve the range drops out; the main server's file changing stops the download. */
                    if (mirror) { DropLink(key); return; }
                    throw new SourceChangedException();
                }
                if (resp.StatusCode == HttpStatusCode.Forbidden && link != null && key != _primaryKey)
                {
                    DropLink(key); /* IP-bound URL: drop this link for this job only */
                    return;
                }
                resp.EnsureSuccessStatusCode();
                if (resp.Content.Headers.ContentRange is not { From: { } from } || from != seg.Next)
                    throw new IOException("Server returned a different byte range than requested.");
                /* Every piece must come from the same file: the same total size, and (on the main server) the same ETag.
                   A server that ignores If-Range would otherwise mix pieces of an old and a new file. */
                if (resp.Content.Headers.ContentRange.Length is { } total && _probe.Length is { } expected && total != expected)
                {
                    if (mirror) { DropLink(key); return; }
                    throw new SourceChangedException();
                }
                if (!mirror && _probe.StrongETag is { } etag && resp.Headers.ETag is { IsWeak: false } got && got.Tag != etag)
                    throw new SourceChangedException();
                /* Without an ETag the date is what tells two versions apart. */
                if (!mirror && _probe.StrongETag == null && _probe.SafeLastModified is { } dated && resp.Content.Headers.LastModified is { } now && now != dated)
                    throw new SourceChangedException();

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
                    var waitStart = Stopwatch.GetTimestamp();
                    await _limiter.WaitAsync(want, ct).ConfigureAwait(false);
                    /* A mirror lane ("link|mirrorN") counts against its link's own limit. */
                    var linkLimit = LinkLimiter?.Invoke(key.Split('|')[0]);
                    if (linkLimit != null) await linkLimit.WaitAsync(want, ct).ConfigureAwait(false);
                    trickle.Waited(Stopwatch.GetElapsedTime(waitStart));

                    idle.CancelAfter(TimeSpan.FromSeconds(30)); /* a stalled connection gives its range back */
                    var read = await body.ReadAsync(buffer.AsMemory(0, want), idle.Token).ConfigureAwait(false);
                    /* Only the read itself is timed: a long wait for the speed limit is not a stalled connection. */
                    idle.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (read < want) { _limiter.Refund(want - read); linkLimit?.Refund(want - read); }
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
                    Tell($"{LinkName(link)} timed out {stalls} times in a row without sending data, so it was dropped.", StoryKind.Problem);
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
                    Tell($"{LinkName(link)} failed {errors} times in a row ({ex.Message}), so it was dropped.", StoryKind.Problem);
                    DropLink(key);
                    return;
                }
                /* Give the range back before pausing, so another link can carry on with it. */
                _plan.Release(seg, lease);
                Tell($"{LinkName(link)} hit a network error ({ex.Message}); trying again.", StoryKind.Problem);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(8, 1 << (errors - 1))), ct).ConfigureAwait(false);
            }
            finally
            {
                /* A no-op when the range was already given back above and another worker holds it now. */
                _plan.Release(seg, lease);
            }
        }
    }

    private async Task RunSingleAsync(LinkInfo? link, CancellationToken ct)
    {
        // No strong validator or no ranges: one connection, start over on every attempt.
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
        /* This link's own limit applies here too, like on the segmented path. */
        var singleLimit = LinkLimiter?.Invoke(key);
        while (true)
        {
            var waitStart = Stopwatch.GetTimestamp();
            await _limiter.WaitAsync(buffer.Length, ct).ConfigureAwait(false);
            if (singleLimit != null) await singleLimit.WaitAsync(buffer.Length, ct).ConfigureAwait(false);
            trickle.Waited(Stopwatch.GetElapsedTime(waitStart));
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
            if (read < buffer.Length) { _limiter.Refund(buffer.Length - read); singleLimit?.Refund(buffer.Length - read); }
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
        /* The server said how big the file is: anything shorter (a cut connection, an error page instead of the file)
           is a failed download, never a finished one. */
        if (length > 0 && offset != length)
            throw new IOException($"The server sent {offset:N0} of {length:N0} bytes. Try again.");
        if (length == 0)
        {
            _probe = _probe with { Length = offset };
            /* Without a size or a hash nothing can tell a cut connection from the real end: said, not hidden. */
            if (string.IsNullOrEmpty(_request.ExpectedSha256))
                Tell($"The server never said how big this file is, so the end of its connection was taken as the end of the file ({offset:N0} bytes). Add a SHA-256 to be sure it is complete.", StoryKind.Problem);
        }
        lock (_fileLock) _file.Flush(flushToDisk: true);
    }

}
