using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;

namespace Veraxfer.Engine.Remote;

/// <summary>
/// One of your own PCs as a server like any other: the same queue, pieces, resume, SHA-256 check, backup and publish.
/// Paths look like /C:/Users/me/Downloads; "/" is the list of its drives.
/// </summary>
public sealed class RemotePcTarget : IDeliveryTarget, IParallelUpload
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly RemoteGateway _gateway;

    public RemotePcTarget(DestinationProfile profile, RemoteGateway gateway) => (Profile, _gateway) = (profile, gateway);

    public DestinationProfile Profile { get; }
    public bool Encrypted => true;
    public RateLimiter? UploadLimiter { get; init; }
    public RateLimiter? DownloadLimiter { get; init; }

    private static string Q(string s) => Uri.EscapeDataString(s);

    private async Task<HttpResponseMessage> AskAsync(HttpMethod method, string what, HttpContent? body, CancellationToken ct)
    {
        var (at, word) = await _gateway.ReadyAsync(ct).ConfigureAwait(false);
        using var m = new HttpRequestMessage(method, new Uri(at, $"/pc/{Profile.Host}/fs/{what}")) { Content = body };
        m.Headers.Add("X-Desk", word);
        HttpResponseMessage a;
        try { a = await Http.SendAsync(m, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false); }
        catch (HttpRequestException ex) { throw new IOException($"The connection to {Profile.Name} was cut.", ex); }
        if (a.IsSuccessStatusCode) return a;
        using (a)
        {
            var why = await WhyAsync(a, ct).ConfigureAwait(false);
            throw a.StatusCode switch
            {
                HttpStatusCode.Unauthorized => new UnauthorizedAccessException($"{Profile.Name} no longer allows this PC. Add it again under Remote."),
                HttpStatusCode.Forbidden => new UnauthorizedAccessException(why),
                HttpStatusCode.NotFound => new FileNotFoundException(why),
                HttpStatusCode.BadRequest => new InvalidOperationException(why),
                _ => new IOException(why),
            };
        }
    }

    private static async Task<string> WhyAsync(HttpResponseMessage a, CancellationToken ct)
    {
        try
        {
            using var d = JsonDocument.Parse(await a.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            return d.RootElement.GetProperty("error").GetString() ?? "";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or HttpRequestException or IOException) { return $"That PC answered {(int)a.StatusCode}."; }
    }

    private async Task<JsonElement> TellAsync(HttpMethod method, string what, CancellationToken ct, HttpContent? body = null)
    {
        using var a = await AskAsync(method, what, body, ct).ConfigureAwait(false);
        try
        {
            using var d = JsonDocument.Parse(await a.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            return d.RootElement.Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException) { throw new IOException($"The connection to {Profile.Name} was cut.", ex); }
    }

    private Task DoAsync(string what, CancellationToken ct) => TellAsync(HttpMethod.Post, what, ct);
    private Task<JsonElement> StatAsync(string path, CancellationToken ct) => TellAsync(HttpMethod.Get, "stat?path=" + Q(path), ct);
    private static bool IsFile(JsonElement s) => s.GetProperty("exists").GetBoolean() && !s.GetProperty("folder").GetBoolean();

    public async Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct)
    {
        var s = await StatAsync(Profile.RemoteFolder, ct).ConfigureAwait(false);
        if (!s.GetProperty("folder").GetBoolean()) throw new InvalidOperationException($"{Profile.RemoteFolder} isn't a folder on {Profile.Name}.");
        return new DestinationCapabilities(Resume: true, RemoteHashMethod.RemotePc, AtomicReplace: true, s.GetProperty("free") is { ValueKind: JsonValueKind.Number } f ? f.GetInt64() : null, "",
            "VeraXfer's own encrypted line");
    }

    public async Task<bool> ExistsAsync(string remotePath, CancellationToken ct) => IsFile(await StatAsync(remotePath, ct).ConfigureAwait(false));
    public async Task<long?> RemoteSizeAsync(string remotePath, CancellationToken ct) => await StatAsync(remotePath, ct).ConfigureAwait(false) is var s && IsFile(s) ? s.GetProperty("size").GetInt64() : null;
    public async Task<DateTime?> RemoteModifiedAsync(string remotePath, CancellationToken ct) => await StatAsync(remotePath, ct).ConfigureAwait(false) is var s && IsFile(s) ? s.GetProperty("modified").GetDateTime() : null;

    /// <summary>Read from that PC's own disk by that PC, so checking a large file sends nothing.</summary>
    public async Task<string?> RemoteSha256Async(string remotePath, CancellationToken ct) =>
        Sha256Text.TryParse((await TellAsync(HttpMethod.Get, "hash?path=" + Q(remotePath), ct).ConfigureAwait(false)).GetProperty("sha256").GetString(), out var hex) ? hex : null;

    public async Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct)
    {
        await using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 17, true);
        var size = file.Length;
        await DoAsync($"new?path={Q(remotePath)}&size={size}", ct).ConfigureAwait(false);
        if (size == 0) { _sent[remotePath] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Array.Empty<byte>())); return; }
        using var body = new Counted(ThrottledStream.Wrap(file, UploadLimiter, ct), size, progress);
        await TellAsync(HttpMethod.Post, $"write?path={Q(remotePath)}&at=0", ct, body).ConfigureAwait(false);
        _sent[remotePath] = body.Sha256;
    }

    /// <summary>A file sent as it is read, saying how far it is.</summary>
    private sealed class Counted(Stream from, long size, IProgress<long>? progress) : HttpContent
    {
        public string Sha256 { get; private set; } = "";
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            var b = new byte[1 << 17];
            long done = 0;
            while (done < size)
            {
                var n = await from.ReadAsync(b.AsMemory(0, (int)Math.Min(b.Length, size - done)), ct).ConfigureAwait(false);
                if (n == 0) throw new IOException("The file got shorter while it was sent.");
                await stream.WriteAsync(b.AsMemory(0, n), ct).ConfigureAwait(false);
                hash.AppendData(b, 0, n);
                progress?.Report(done += n);
            }
            Sha256 = Convert.ToHexString(hash.GetHashAndReset());
        }
        protected override bool TryComputeLength(out long length) { length = size; return true; }
    }

    public Task CopyAsync(string from, string to, CancellationToken ct) => DoAsync($"copy?path={Q(from)}&to={Q(to)}", ct);

    /// <summary>What each unfinished file has to be, worked out on this PC. The other one refuses to put anything else in place.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _sent = new(StringComparer.Ordinal);

    public async Task<bool> PublishAsync(string stagedPath, string finalPath, CancellationToken ct)
    {
        /* Not something sent here: Explorer renames, or moves aside, a file that is there already. */
        await DoAsync(_sent.TryGetValue(stagedPath, out var sha) ? $"publish?path={Q(stagedPath)}&to={Q(finalPath)}&sha256={sha}" : $"move?path={Q(stagedPath)}&to={Q(finalPath)}", ct).ConfigureAwait(false);
        return true;
    }

    public Task DeleteAsync(string remotePath, CancellationToken ct) => DoAsync("delete?path=" + Q(remotePath), ct);
    public Task CreateFolderAsync(string remotePath, CancellationToken ct) => DoAsync("mkdir?path=" + Q(remotePath), ct);
    public Task DeleteEmptyFolderAsync(string remotePath, CancellationToken ct) => DoAsync("rmdir?path=" + Q(remotePath), ct);

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct)
    {
        var all = (await TellAsync(HttpMethod.Get, "list?path=" + Q(folder), ct).ConfigureAwait(false)).GetProperty("items");
        var list = new List<RemoteEntry>();
        foreach (var e in all.EnumerateArray().Take(RemoteLimits.MaxListing))
        {
            var name = e.GetProperty("name").GetString() ?? "";
            /* Another PC's names are untrusted like any server's. */
            string path;
            try { path = RemotePath.Combine(folder, name); } catch (ArgumentException) { continue; }
            list.Add(new RemoteEntry(name, path, e.GetProperty("folder").GetBoolean(), e.GetProperty("size").GetInt64(), e.GetProperty("modified").GetDateTime().ToLocalTime(), IsLink: e.GetProperty("link").GetBoolean()));
        }
        return list;
    }

    public async Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0)
    {
        using var a = await AskAsync(HttpMethod.Get, $"read?path={Q(remotePath)}&at={resumeFrom}", null, ct).ConfigureAwait(false);
        await using var from = await a.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var slow = ThrottledStream.Wrap(from, DownloadLimiter, ct);
        await using var to = new FileStream(localPath, resumeFrom > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 17, true);
        if (resumeFrom > 0) { to.SetLength(resumeFrom); to.Position = resumeFrom; }
        var b = new byte[1 << 17];
        var total = resumeFrom;
        try
        {
            while (await slow.ReadAsync(b, ct).ConfigureAwait(false) is var n and > 0)
            {
                await to.WriteAsync(b.AsMemory(0, n), ct).ConfigureAwait(false);
                progress?.Report(total += n);
            }
        }
        catch (HttpRequestException ex) { throw new IOException($"The connection to {Profile.Name} was cut.", ex); }
        to.Flush(flushToDisk: true);
    }

    // ---- large files in pieces -------------------------------------------------------------------

    public bool WantsParallel(long size) => size >= 32L << 20;
    /// <summary>16 MB, larger for huge files so there are never more than 4,096.</summary>
    public long PieceSize(long size) => Math.Max(16L << 20, (size + 4095) / 4096);
    public int MaxConnections => 4;
    public Task BeginAsync(string remotePath, long size, UploadRecord record, bool resume, CancellationToken ct)
    {
        _sent[remotePath] = record.FileSha256;
        return DoAsync($"new?path={Q(remotePath)}&size={size}{(resume ? "&keep=1" : "")}", ct);
    }

    public Task<IPieceWriter> OpenWriterAsync(CancellationToken ct) => Task.FromResult<IPieceWriter>(new Writer(this));
    public Task FinishAsync(string remotePath, UploadRecord record, CancellationToken ct) => Task.CompletedTask;
    public Task AbortAsync(string remotePath, UploadRecord record, CancellationToken ct) => Task.CompletedTask;

    private sealed class Writer(RemotePcTarget t) : IPieceWriter
    {
        public async Task<string?> WriteAsync(string remotePath, int index, long offset, ReadOnlyMemory<byte> data, string sha256Base64, CancellationToken ct)
        {
            using var body = new ReadOnlyMemoryContent(data);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            await t.TellAsync(HttpMethod.Post, $"write?path={Q(remotePath)}&at={offset}", ct, body).ConfigureAwait(false);
            return null;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
