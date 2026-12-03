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

/// <summary>
/// A connection that sends a byte now and then never trips an idle timeout. After two minutes,
/// one averaging under 1 KB/s is treated as stalled (an error, retried with a pause).
/// </summary>
internal sealed class TrickleGuard
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private long _bytes;
    private double _waited;

    /// <summary>Time spent waiting for your own speed limit: the server's not to blame for it.</summary>
    public void Waited(TimeSpan time) => _waited += time.TotalSeconds;

    public void Add(long bytes)
    {
        _bytes += bytes;
        var seconds = Stopwatch.GetElapsedTime(_start).TotalSeconds - _waited;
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
