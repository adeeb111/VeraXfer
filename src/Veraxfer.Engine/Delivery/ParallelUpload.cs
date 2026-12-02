using System.Security.Cryptography;
using System.Text;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Store;

namespace Veraxfer.Engine.Delivery;

/// <summary>A server type that can take one file in pieces over several connections at once.</summary>
public interface IParallelUpload
{
    /// <summary>Whether this file is worth splitting (small files go in one piece).</summary>
    bool WantsParallel(long size);

    /// <summary>Piece size for a file of this size.</summary>
    long PieceSize(long size);

    /// <summary>The most connections to open to this server for one file.</summary>
    int MaxConnections { get; }

    /// <summary>The shared upload speed limit, or null.</summary>
    RateLimiter? UploadLimiter { get; }

    /// <summary>Prepares the staged file (or multipart upload). With <paramref name="resume"/>, what is there is kept.</summary>
    Task BeginAsync(string remotePath, long size, UploadRecord record, bool resume, CancellationToken ct);

    /// <summary>One more connection that writes pieces. Refused when the server allows no more.</summary>
    Task<IPieceWriter> OpenWriterAsync(CancellationToken ct);

    /// <summary>Makes the pieces one file (S3 completes the multipart upload; SFTP has nothing to do).</summary>
    Task FinishAsync(string remotePath, UploadRecord record, CancellationToken ct);

    /// <summary>Gives up on the staged upload for good (S3 aborts the multipart upload so no parts are billed).</summary>
    Task AbortAsync(string remotePath, UploadRecord record, CancellationToken ct);
}

public interface IPieceWriter : IAsyncDisposable
{
    /// <summary>Writes one piece at its offset. Returns what the server calls it (an S3 part's ETag), or null.</summary>
    Task<string?> WriteAsync(string remotePath, int index, long offset, ReadOnlyMemory<byte> data, string sha256Base64, CancellationToken ct);
}

/// <summary>
/// What is already on the server for one staged upload, kept on this PC so a dropped connection, a pause
/// or a restart sends only the missing pieces. The final SHA-256 check still decides whether the file is good.
/// </summary>
public sealed class UploadRecord
{
    public string Key { get; set; } = "";
    public long Size { get; set; }
    public long PieceSize { get; set; }
    public string? Token { get; set; }
    /// <summary>The whole file's SHA-256, for servers that check the joined pieces (S3).</summary>
    public string FileSha256 { get; set; } = "";
    public SortedDictionary<int, string?> Done { get; set; } = new();
    public SortedDictionary<int, string> PieceSha256 { get; set; } = new();

    public int PieceCount => Size == 0 ? 1 : (int)((Size + PieceSize - 1) / PieceSize);

    private static string Folder => Path.Combine(AppPaths.Root, "uploads");
    private static string PathOf(string key) => Path.Combine(Folder, key + ".json");

    /// <summary>The staged name and record key for one file going to one place: the same every attempt.</summary>
    public static string KeyFor(string localSha256, string destination, string finalPath)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes($"{localSha256}\n{destination}\n{finalPath}"));
        return Convert.ToHexString(h)[..24].ToLowerInvariant();
    }

    public static UploadRecord LoadOrNew(string key, long size, long pieceSize)
    {
        var r = JsonFile.LoadOr(PathOf(key), () => new UploadRecord());
        if (r.Key != key || r.Size != size || r.PieceSize != pieceSize) r = new UploadRecord { Key = key, Size = size, PieceSize = pieceSize };
        return r;
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        lock (this) JsonFile.Save(PathOf(Key), this);
    }

    public void Delete()
    {
        try { File.Delete(PathOf(Key)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Live state of a parallel upload, for the live view: how full each piece is and which connection carries it.</summary>
public sealed class UploadProgress
{
    public required int Pieces { get; init; }
    public required long PieceSize { get; init; }
    public required long Size { get; init; }
    public float[] Fill { get; init; } = Array.Empty<float>();
    public int[] Owner { get; init; } = Array.Empty<int>();
    public int Connections;
}

/// <summary>
/// Sends one file in pieces. Starts with one connection and adds another every few seconds while that
/// makes it faster, up to the server type's maximum; when the server refuses another, it keeps what it has.
/// A piece that fails goes back in the queue; the upload fails only when every connection has gone.
/// </summary>
public static class ParallelUploader
{
    public static readonly TimeSpan RampEvery = TimeSpan.FromSeconds(3);

    public static async Task RunAsync(IParallelUpload target, string localPath, string remotePath, UploadRecord record,
        UploadProgress live, IProgress<long>? progress, RateLimiter? limiter, CancellationToken ct)
    {
        var todo = new Queue<int>(Enumerable.Range(0, record.PieceCount).Where(i => !record.Done.ContainsKey(i)));
        var sent = record.Done.Keys.Sum(i => Length(record, i));
        foreach (var i in record.Done.Keys) live.Fill[i] = 1;
        progress?.Report(sent);
        if (todo.Count == 0) return;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workers = new List<Task>();
        var errors = new List<Exception>();
        var gate = new object();
        var refused = false;

        async Task Worker(IPieceWriter writer, int id)
        {
            await using var _ = writer;
            var buffer = new byte[record.PieceSize];
            await using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
            while (true)
            {
                int index;
                lock (gate) { if (!todo.TryDequeue(out index)) return; }
                live.Owner[index] = id;
                var offset = (long)index * record.PieceSize;
                var length = (int)Length(record, index);
                try
                {
                    file.Position = offset;
                    await file.ReadExactlyAsync(buffer.AsMemory(0, length), stop.Token).ConfigureAwait(false);
                    if (limiter != null)
                        for (var at = 0; at < length; at += 1 << 16) await limiter.WaitAsync(Math.Min(1 << 16, length - at), stop.Token).ConfigureAwait(false);
                    var sha = Convert.ToBase64String(SHA256.HashData(buffer.AsSpan(0, length)));
                    live.Fill[index] = 0.5f;
                    var token = await writer.WriteAsync(remotePath, index, offset, buffer.AsMemory(0, length), sha, stop.Token).ConfigureAwait(false);
                    live.Fill[index] = 1;
                    lock (record)
                    {
                        record.Done[index] = token;
                        record.PieceSha256[index] = sha;
                    }
                    record.Save();
                    progress?.Report(Interlocked.Add(ref sent, length));
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    /* This connection is finished; its piece goes back for another one. */
                    live.Fill[index] = 0;
                    lock (gate) { todo.Enqueue(index); errors.Add(ex); }
                    Interlocked.Decrement(ref live.Connections);
                    return;
                }
            }
        }

        async Task<bool> AddWorker()
        {
            if (refused || live.Connections >= target.MaxConnections) return false;
            try
            {
                var w = await target.OpenWriterAsync(stop.Token).ConfigureAwait(false);
                var id = Interlocked.Increment(ref live.Connections) - 1;
                lock (gate) workers.Add(Task.Run(() => Worker(w, id)));
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                /* The server allows no more connections (or refused this one): keep going with what works. */
                refused = true;
                lock (gate) errors.Add(ex);
                return false;
            }
        }

        if (!await AddWorker().ConfigureAwait(false)) throw errors.LastOrDefault() ?? new IOException("No connection for the upload.");
        var lastSent = Interlocked.Read(ref sent);
        var lastRate = 0.0;
        while (true)
        {
            Task[] running;
            lock (gate) running = workers.Where(t => !t.IsCompleted).ToArray();
            int left;
            lock (gate) left = todo.Count;
            lock (gate)
                if (errors.Count > 20) throw new IOException($"The upload kept failing ({errors.Count} times).", errors[^1]);
            if (running.Length == 0)
            {
                if (left == 0) break;
                /* Every connection went down with pieces still to send: try once more, else give up. */
                refused = false;
                if (!await AddWorker().ConfigureAwait(false)) throw errors.LastOrDefault() ?? new IOException("The upload connections were lost.");
                continue;
            }
            await Task.WhenAny(Task.WhenAll(running), Task.Delay(RampEvery, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var now = Interlocked.Read(ref sent);
            var rate = (now - lastSent) / RampEvery.TotalSeconds;
            lastSent = now;
            /* Add a connection while each one so far has made it faster by at least a tenth. */
            if (left > live.Connections && (lastRate == 0 || rate > lastRate * 1.10)) await AddWorker().ConfigureAwait(false);
            lastRate = Math.Max(lastRate, rate);
        }
        ct.ThrowIfCancellationRequested();
        if (record.Done.Count < record.PieceCount) throw errors.LastOrDefault() ?? new IOException("Some pieces were not sent.");
    }

    private static long Length(UploadRecord r, int index) => Math.Min(r.PieceSize, r.Size - (long)index * r.PieceSize);
}
