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
        /* Never from a .bak alone: that one belongs to an upload that is over. */
        var r = File.Exists(PathOf(key)) ? JsonFile.LoadOr(PathOf(key), () => new UploadRecord()) : new UploadRecord();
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
        foreach (var f in new[] { PathOf(Key), PathOf(Key) + ".bak" })
            try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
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
                /* Each worker watches the shared stop token itself. */
                lock (gate) workers.Add(Task.Run(() => Worker(w, id), CancellationToken.None));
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

        try
        {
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
        finally
        {
            /* Never return with connections still writing: the caller may delete the staged file or its record next. */
            stop.Cancel();
            Task[] all;
            lock (gate) all = workers.ToArray();
            try { await Task.WhenAll(all).ConfigureAwait(false); }
            catch (Exception) { }
        }
    }

    private static long Length(UploadRecord r, int index) => Math.Min(r.PieceSize, r.Size - (long)index * r.PieceSize);
}

/// <summary>
/// A server that can copy its current file to the staged name and hash it in blocks on its side, so only
/// the blocks that changed need sending (SFTP with a shell: cp, truncate, dd and sha256sum).
/// </summary>
public interface IBlockReuse
{
    /// <summary>
    /// Copies <paramref name="from"/> to <paramref name="to"/>, cuts it to <paramref name="size"/>, and returns the
    /// SHA-256 (hex) of each block. Null when the server can't, in which case everything is sent.
    /// </summary>
    Task<IReadOnlyList<string>?> SeedFromAsync(string from, string to, long size, long blockSize, int blocks, CancellationToken ct);
}

/// <summary>
/// Changed blocks only: fixed 4 MB blocks, compared by SHA-256 on both sides. Blocks that match are marked
/// done in the upload record and not sent. The whole file's SHA-256 is checked afterwards as always, so a
/// wrong match can never publish a bad file.
/// </summary>
public static class ChangedBlocks
{
    public const long BlockSize = 4 * 1024 * 1024;

    /// <summary>The SHA-256 (hex, lower case) of each block of the local file.</summary>
    public static async Task<List<string>> LocalHashesAsync(string path, long blockSize, CancellationToken ct)
    {
        var hashes = new List<string>();
        var buffer = new byte[blockSize];
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
        while (true)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await file.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
            }
            if (read == 0 && hashes.Count > 0) break;
            hashes.Add(Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, read))).ToLowerInvariant());
            if (read < buffer.Length) break;
        }
        return hashes;
    }

    /// <summary>
    /// Marks the blocks that are the same on both sides as done. Returns how many. A block counts only when the
    /// server gave a hash for it; the piece hash kept is the local one, in the record's base64 form.
    /// </summary>
    public static int MarkSame(UploadRecord record, IReadOnlyList<string> local, IReadOnlyList<string> remote)
    {
        var same = 0;
        for (var i = 0; i < Math.Min(record.PieceCount, Math.Min(local.Count, remote.Count)); i++)
        {
            if (!string.Equals(local[i], remote[i], StringComparison.OrdinalIgnoreCase)) continue;
            record.Done[i] = null;
            record.PieceSha256[i] = Convert.ToBase64String(Convert.FromHexString(local[i]));
            same++;
        }
        return same;
    }

    /// <summary>The server's answer: one hex SHA-256 per line (sha256sum's "hash  -"), exactly the expected count.</summary>
    public static List<string>? ParseHashes(string? output, int expected)
    {
        if (output == null) return null;
        var hashes = new List<string>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var first = line.Split(' ', 2)[0];
            if (first.Length != 64 || !first.All(Uri.IsHexDigit)) return null;
            hashes.Add(first.ToLowerInvariant());
        }
        return hashes.Count == expected ? hashes : null;
    }
}

/// <summary>
/// Staged uploads left behind (".vx-&lt;key&gt;.part" on a server, a record on this PC) by an upload that was never
/// finished. They are kept on purpose so a retry sends only what's missing; these find the old ones to clear.
/// </summary>
public static class StagedUploads
{
    public static string? KeyOf(string name)
    {
        if (!name.StartsWith(".vx-", StringComparison.Ordinal) || !name.EndsWith(".part", StringComparison.Ordinal)) return null;
        var key = name[4..^5];
        return key.Length is 24 or 32 && key.All(Uri.IsHexDigit) ? key : null;
    }

    /// <summary>Staged files in a listing not touched for longer than <paramref name="olderThan"/>.</summary>
    public static List<RemoteEntry> Abandoned(IEnumerable<RemoteEntry> listing, DateTime now, TimeSpan olderThan) =>
        listing.Where(e => !e.IsDirectory && !e.IsLink && KeyOf(e.Name) != null && e.Modified != default && now - e.Modified > olderThan).ToList();

    /// <summary>Forgets this PC's record for a staged file that was removed.</summary>
    public static void Forget(string name)
    {
        if (KeyOf(name) is { Length: 24 } key) new UploadRecord { Key = key }.Delete();
    }

    /// <summary>Removes this PC's records of uploads not touched for <paramref name="olderThan"/>. Returns how many.</summary>
    public static int CleanLocalRecords(TimeSpan olderThan)
    {
        var folder = Path.Combine(AppPaths.Root, "uploads");
        if (!Directory.Exists(folder)) return 0;
        var removed = 0;
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles().Where(f => f.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || f.Name.EndsWith(".json.bak", StringComparison.OrdinalIgnoreCase)))
        {
            if (DateTime.UtcNow - f.LastWriteTimeUtc <= olderThan) continue;
            /* A record and its .bak are one upload. */
            try { f.Delete(); if (f.Extension != ".bak") removed++; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }
}
