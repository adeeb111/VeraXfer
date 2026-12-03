namespace Veraxfer.Engine.Download;

/// <summary>
/// A byte range owned by exactly one worker. The worker writes from Next up to End (exclusive).
/// The coordinator may only shrink End, under the plan lock, and never below Next.
/// </summary>
public sealed class Segment
{
    public int Id { get; init; }
    public long Start { get; init; }
    public long Next { get; internal set; }
    public long End { get; internal set; }
    public string? LinkId { get; internal set; }
    public bool Active { get; internal set; }
    /// <summary>Changes each time the segment is handed out: only the worker holding the current lease can give it back.</summary>
    public int Lease { get; internal set; }
    public bool Done => Next >= End;
    public long Remaining => Math.Max(0, End - Next);
}

/// <summary>
/// Splits a file into segments and hands out work. Dynamic splitting: when a worker is free,
/// the largest remaining range is cut in half and the new half becomes a new segment.
/// All mutations happen under one lock, so two workers can never own the same bytes.
/// </summary>
public sealed class SegmentPlan
{
    private readonly object _lock = new();
    private readonly List<Segment> _segments = new();
    private int _nextId;

    /// <summary>Smallest piece worth splitting off; below this a split costs more than it saves.</summary>
    public long MinSplit { get; init; } = 512 * 1024;

    public long Length { get; }

    public SegmentPlan(long length, IEnumerable<(long start, long next, long end)>? resume = null)
    {
        Length = length;
        if (resume != null)
        {
            foreach (var (s, n, e) in resume)
                _segments.Add(new Segment { Id = _nextId++, Start = s, Next = n, End = e });
        }
        if (_segments.Count == 0)
            _segments.Add(new Segment { Id = _nextId++, Start = 0, Next = 0, End = length });
    }

    public long Completed
    {
        get { lock (_lock) return _segments.Sum(s => s.Next - s.Start); }
    }

    public bool AllDone
    {
        get { lock (_lock) return _segments.All(s => s.Done); }
    }

    /// <summary>Give a free worker something to do, or null when nothing is left to split.</summary>
    public Segment? Acquire(string linkId)
    {
        lock (_lock)
        {
            var s = AcquireLocked(linkId);
            if (s != null) s.Lease++;
            return s;
        }
    }

    private Segment? AcquireLocked(string linkId)
    {
        {
            // 1. An idle unfinished segment (e.g. from resume, or one whose link dropped).
            var idle = _segments.FirstOrDefault(s => !s.Active && !s.Done);
            if (idle != null)
            {
                idle.Active = true;
                idle.LinkId = linkId;
                return idle;
            }

            // 2. Split the largest active segment.
            Compact();
            var largest = _segments.Where(s => s.Active && !s.Done).OrderByDescending(s => s.Remaining).FirstOrDefault();
            if (largest == null || largest.Remaining < MinSplit * 2) return null;

            var mid = largest.Next + largest.Remaining / 2;
            var fresh = new Segment { Id = _nextId++, Start = mid, Next = mid, End = largest.End, Active = true, LinkId = linkId };
            largest.End = mid; /* shrink only; the owner stops at its new End */
            _segments.Add(fresh);
            return fresh;
        }
    }

    /// <summary>
    /// Finished neighbours are merged into one, so a very long download never builds up
    /// thousands of segments (every progress read and checkpoint walks the whole list).
    /// </summary>
    private void Compact()
    {
        if (_segments.Count < 256) return;
        _segments.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (var i = _segments.Count - 1; i > 0; i--)
        {
            var a = _segments[i - 1];
            var b = _segments[i];
            if (a.Done && !a.Active && b.Done && !b.Active && a.End == b.Start)
            {
                _segments[i - 1] = new Segment { Id = a.Id, Start = a.Start, Next = b.End, End = b.End };
                _segments.RemoveAt(i);
            }
        }
    }

    /// <summary>The owner reports bytes written. Returns how many bytes it may still write.</summary>
    public long Advance(Segment s, long written)
    {
        lock (_lock)
        {
            s.Next = Math.Min(s.Next + written, s.End);
            return s.End - s.Next;
        }
    }

    /// <summary>How many bytes the owner may write right now (End can shrink at any time).</summary>
    public long Allowance(Segment s)
    {
        lock (_lock) return s.End - s.Next;
    }

    /// <summary>
    /// Gives a segment back, only for the worker that holds this lease. A worker that already gave it back (and whose
    /// segment another worker has since taken) changes nothing: two workers never end up owning one range.
    /// </summary>
    public void Release(Segment s, int lease)
    {
        lock (_lock) if (s.Lease == lease) s.Active = false;
    }

    /// <summary>Snapshot for the checkpoint file and the segment map.</summary>
    public IReadOnlyList<(int id, long start, long next, long end, string? link, bool active)> Snapshot()
    {
        lock (_lock) return _segments.Select(s => (s.Id, s.Start, s.Next, s.End, s.LinkId, s.Active)).ToList();
    }
}
