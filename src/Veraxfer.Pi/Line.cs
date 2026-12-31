using System.Diagnostics;
using System.Net.Sockets;

namespace Veraxfer.Pi;

/// <summary>
/// Asks first whether the other side is there at all, and keeps an eye on the line afterwards: a cable pulled out makes no
/// sound, and waiting for it could take a quarter of an hour.
/// </summary>
internal sealed class Line(string who, string host, int port, Meter meter)
{
    internal static TimeSpan Look { get; set; } = TimeSpan.FromSeconds(5);
    internal static TimeSpan Quiet { get; set; } = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Stuck = TimeSpan.FromMinutes(5), Longest = TimeSpan.FromMinutes(45);
    /// <summary>What has to be written down when the work is told to stop.</summary>
    public Action? Stopping { get; set; }
    /// <summary>The server is working something out by itself, and may be silent for as long as it answers a knock.</summary>
    public Func<bool> Thinking { get; set; } = () => false;

    /// <summary>SFTP is spared this: newer SSH servers count a visitor who leaves without signing in, and soon shut the door. Signing in finds out just as well.</summary>
    public bool Knocks { get; init; } = true;

    public async Task ReachAsync(CancellationToken ct)
    {
        if (!Knocks) return;
        try { await KnockAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { throw Fail.Offline(who, ex); }
    }

    private async Task KnockAsync(TimeSpan patience, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(patience);
        using var c = new TcpClient();
        await c.ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the work. Nothing moving and nobody answering means the line is gone. A library that doesn't let go when it is
    /// told to stop is left behind: the program ends all the same. Only while a file gets its name, it is given a minute.
    /// </summary>
    public async Task<T> WatchAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lost = false;
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Tell() { if (told.TrySetResult()) Stopping?.Invoke(); }
        /* First this, then the libraries: closing a dead connection can hold up everybody after it. */
        using var when = ct.Register(Tell);
        async Task Watch()
        {
            var missed = 0;
            while (true)
            {
                await Task.Delay(Look, stop.Token).ConfigureAwait(false);
                var still = Stopwatch.GetElapsedTime(meter.Moved);
                if (still < Quiet) { missed = 0; continue; }
                try { await KnockAsync(Look, stop.Token).ConfigureAwait(false); missed = 0; }
                catch (Exception) when (!stop.IsCancellationRequested) { missed++; }
                /* It answers but nothing moves: also over, except while it is busy working out a SHA-256. */
                if (missed < 2 && !(still > Stuck && !Thinking()) && still < Longest) continue;
                lost = true;
                Tell();
                await stop.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
        var watch = Watch();
        try
        {
            var job = Task.Run(() => work(stop.Token), CancellationToken.None);
            if (await Task.WhenAny(job, told.Task).ConfigureAwait(false) != job
                && await Task.WhenAny(job, Task.Delay(TimeSpan.FromSeconds(!lost && meter.Phase == "naming" ? 60 : 4), CancellationToken.None)).ConfigureAwait(false) != job)
            {
                _ = job.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw new OperationCanceledException();
            }
            return await job.ConfigureAwait(false);
        }
        catch (Exception ex) when (lost && !ct.IsCancellationRequested) { throw meter.Phase == "connecting" ? Fail.Offline(who, ex) : new Fail("connection-lost", $"The connection to {who} was lost. Start the same job again to go on.", ex); }
        finally
        {
            try { await Task.WhenAll(stop.CancelAsync(), watch).WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or AggregateException) { }
        }
    }
}
