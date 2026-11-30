namespace Veraxfer.Engine.Download;

/// <summary>
/// Passes a stream through a shared speed limit. Used where a library does the transfer itself
/// (SSH.NET, FluentFTP): uploads read the local file through it, and downloads from a server write
/// the local file through it, so the limit holds for every protocol. Reads and writes are
/// limited in pieces of at most 64 KB, so a low limit stays smooth.
/// </summary>
public sealed class ThrottledStream : Stream
{
    private const int Piece = 64 * 1024;
    private readonly Stream _inner;
    private readonly RateLimiter? _limiter;
    private readonly CancellationToken _ct;

    public ThrottledStream(Stream inner, RateLimiter? limiter, CancellationToken ct)
    {
        _inner = inner;
        _limiter = limiter;
        _ct = ct;
    }

    /// <summary>The stream itself when there is no limiter, so an unlimited transfer costs nothing.</summary>
    public static Stream Wrap(Stream inner, RateLimiter? limiter, CancellationToken ct) =>
        limiter == null ? inner : new ThrottledStream(inner, limiter, ct);

    private void Wait(int bytes)
    {
        /* The libraries call these synchronously on their own worker thread, so waiting here is fine. */
        if (_limiter != null) _limiter.WaitAsync(bytes, _ct).AsTask().GetAwaiter().GetResult();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var want = Math.Min(count, Piece);
        Wait(want);
        var read = _inner.Read(buffer, offset, want);
        if (read < want) _limiter?.Refund(want - read);
        return read;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var want = Math.Min(count, Piece);
        if (_limiter != null) await _limiter.WaitAsync(want, cancellationToken).ConfigureAwait(false);
        var read = await _inner.ReadAsync(buffer.AsMemory(offset, want), cancellationToken).ConfigureAwait(false);
        if (read < want) _limiter?.Refund(want - read);
        return read;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        while (count > 0)
        {
            var n = Math.Min(count, Piece);
            Wait(n);
            _inner.Write(buffer, offset, n);
            offset += n;
            count -= n;
        }
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        while (count > 0)
        {
            var n = Math.Min(count, Piece);
            if (_limiter != null) await _limiter.WaitAsync(n, cancellationToken).ConfigureAwait(false);
            await _inner.WriteAsync(buffer.AsMemory(offset, n), cancellationToken).ConfigureAwait(false);
            offset += n;
            count -= n;
        }
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => _inner.SetLength(value);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}
