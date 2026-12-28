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

/// <summary>The coordinator: starts one connection, adds links and connections while speed rises, retries within bounds.</summary>
public sealed partial class SegmentedDownloader
{
    private async Task RunSegmentedAsync(List<LinkInfo?> links, CancellationToken ct)
    {
        var probe = _probe!;
        var length = probe.Length!.Value;

        var resume = Checkpoint.TryLoad(PartPath!);
        var canResume = resume != null && resume.Length == length
                        && resume.StrongETag == probe.StrongETag
                        && resume.SafeLastModified == probe.SafeLastModified
                        && string.Equals(resume.Url, Store.TransferRecord.Redact(probe.FinalUri), StringComparison.Ordinal)
                        /* ?id=A and ?id=B on the same path are different files: never stitched together. */
                        && (resume.QueryKey == null || resume.QueryKey == Checkpoint.QueryKeyOf(_request.Url));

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
            workers.Add((link?.Id ?? "default", Task.Run(async () =>
            {
                Interlocked.Increment(ref _liveWorkers);
                try { await WorkerAsync(link, jobCts.Token).ConfigureAwait(false); }
                finally { Interlocked.Decrement(ref _liveWorkers); ConnectionBudget.Release(); }
                /* No token here: a task cancelled before it starts would never run its finally, and the shared
                   connection budget would lose a connection for good. The worker itself watches the token. */
            })));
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
        var droppedAtProbation = 0;
        var droppedSeen = 0;
        /* links that work but added no speed: set aside, and brought back if every other link fails */
        var spare = new List<LinkInfo?>();
        try
        {
        while (!_plan.AllDone)
        {
            await Task.WhenAny(Task.WhenAll(Tasks()), Task.Delay(2000, ct)).ConfigureAwait(false);
            if (workers.All(w => w.Task.IsCompleted))
            {
                var faulted = Tasks().FirstOrDefault(w => w.IsFaulted);
                /* Any worker that saw the file change counts, not only the first one that failed. */
                if (Tasks().Where(t => t.IsFaulted).Select(t => t.Exception?.InnerException).OfType<SourceChangedException>().FirstOrDefault() is { } sce) throw sce;
                if (_plan.AllDone) break;
                var alive = links.Where(l => !IsDropped(l)).ToList();
                if (alive.Count == 0 && spare.Count > 0)
                {
                    lock (_droppedLinks) foreach (var l in spare) _droppedLinks.Remove(l?.Id ?? "default");
                    droppedSeen = DroppedLinks.Count;
                    Tell($"{string.Join(", ", spare.Select(LinkName))} came back: the other links failed.", StoryKind.Link);
                    alive = spare.ToList();
                    spare.Clear();
                }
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
                /* A link that failed during the trial makes the before/after comparison meaningless,
                   and the link on trial may now be the one carrying the download: keep it. */
                var othersAlive = links.Any(l => l != probation && !IsDropped(l));
                if (!othersAlive || DroppedLinks.Count > droppedAtProbation)
                {
                    LinksThatHelped.Add(probation.Id);
                    Tell($"{probation.Name} stays: another link failed while it was on trial, so it is carrying the download.", StoryKind.Link);
                }
                else if (total < speedBeforeProbation * 1.05)
                {
                    DropLink(probation.Id);
                    spare.Add(probation);
                    droppedSeen = DroppedLinks.Count;
                    Tell($"{probation.Name} added less than 5% speed (it likely shares the same uplink), so it was dropped.", StoryKind.Link);
                }
                else
                {
                    LinksThatHelped.Add(probation.Id);
                    Tell($"{probation.Name} helped: total went from {speedBeforeProbation * 8 / 1e6:0.0} to {total * 8 / 1e6:0.0} Mbps.", StoryKind.Link);
                }
                probation = null;
            }
            if (probation != null) continue;

            /* A link failed: grow connections again on the links that are left (failover). */
            if (DroppedLinks.Count != droppedSeen)
            {
                droppedSeen = DroppedLinks.Count;
                lastTotal = 0;
                if (links.Any(l => !IsDropped(l))) Tell("A link dropped out, so the remaining links take over its part of the file.", StoryKind.Problem);
            }
            var rising = lastTotal == 0 || total > lastTotal * 1.10;
            lastTotal = total;
            if (!rising) continue;

            if (pendingLinks.Count > 0 && pendingLinks.Peek() is { } next)
            {
                if (!Spawn(next)) continue; /* the shared budget is full: try again later */
                pendingLinks.Dequeue();
                probation = next;
                probationWindows = 0;
                droppedAtProbation = DroppedLinks.Count;
                speedBeforeProbation = total;
                Tell($"Speed was still rising, so {LinkName(next)} joined on trial.", StoryKind.Link);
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

}
