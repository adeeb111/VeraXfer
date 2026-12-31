using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Links;

namespace Veraxfer.Delivery;

/// <summary>
/// WebDAV over https (Nextcloud, ownCloud, SharePoint's WebDAV, IIS, Apache…): the same staged,
/// verified delivery. https only, so the password never crosses the network readable. Answers from
/// the server are read with DTDs off and size limits on.
/// </summary>
public sealed class WebDavTarget : IDeliveryTarget
{
    private readonly ISecretStore _secrets;
    private HttpClient? _http;
    private const long MaxListingBytes = Capped.Listing;

    public WebDavTarget(DestinationProfile profile, ISecretStore secrets)
    {
        Profile = profile;
        _secrets = secrets;
    }

    public DestinationProfile Profile { get; }
    public bool Encrypted => true;
    public RateLimiter? UploadLimiter { get; init; }
    public RateLimiter? DownloadLimiter { get; init; }
    /// <summary>Hears how far reading a file back is, in bytes. Throwing from it ends the reading.</summary>
    public Action<long>? ReadBack { get; init; }

    private Uri Base => new($"https://{Profile.Host}:{Profile.Port}/");

    /// <summary>A remote path ("/dav/files/me/fw/a.bin") as an address, every segment escaped.</summary>
    internal Uri UriOf(string remotePath, bool folder = false)
    {
        RemotePath.CheckText(remotePath, "path");
        var escaped = string.Join("/", remotePath.Split('/').Select(Uri.EscapeDataString));
        if (folder && !escaped.EndsWith('/')) escaped += "/";
        return new Uri(Base, escaped.StartsWith('/') ? escaped : "/" + escaped);
    }

    private HttpClient Http
    {
        get
        {
            if (_http != null) return _http;
            var password = _secrets.Obtain(Profile.SecretKey, $"Password for {Profile.Username}@{Profile.Host} ({Profile.Name})")
                           ?? throw new UnauthorizedAccessException($"No password for {Profile.Name}. VeraXfer asks for it only when someone is there to type it.");
            var cache = new CredentialCache();
            var credential = new NetworkCredential(Profile.Username, password);
            /* Only for this server, never another one a redirect points to. */
            foreach (var scheme in new[] { "Basic", "Digest", "NTLM", "Negotiate" }) cache.Add(Base, scheme, credential);
            var handler = new SocketsHttpHandler { Credentials = cache, PreAuthenticate = true, AllowAutoRedirect = false, UseCookies = false };
            NetworkProxy.Apply(handler);
            /* No limit on a whole request: a big file may take hours. Send ends one that stands still. */
            return _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    /// <summary>How long a request may stand still: an upload, a copy or a move the server is still busy with, and anything small.</summary>
    private static readonly TimeSpan LongQuiet = TimeSpan.FromMinutes(30), ShortQuiet = TimeSpan.FromMinutes(5);

    /// <param name="quiet">The caller's own time limit, moved on as bytes go; without it one is set here.</param>
    private async Task<HttpResponseMessage> Send(HttpMethod method, Uri uri, CancellationToken ct, Action<HttpRequestMessage>? setup = null, bool allow404 = false, CancellationTokenSource? quiet = null)
    {
        using var req = new HttpRequestMessage(method, uri);
        setup?.Invoke(req);
        using var own = CancellationTokenSource.CreateLinkedTokenSource(ct);
        own.CancelAfter(method.Method is "PUT" or "COPY" or "MOVE" ? LongQuiet : ShortQuiet);
        HttpResponseMessage resp;
        try { resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, (quiet ?? own).Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"{Profile.Name} stopped answering."); }
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            resp.Dispose();
            _secrets.Reject(Profile.SecretKey);
            throw new UnauthorizedAccessException($"{Profile.Name} refused the user name or password. You'll be asked again next time.");
        }
        if (allow404 && resp.StatusCode == HttpStatusCode.NotFound) return resp;
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 207)
        {
            var code = resp.StatusCode;
            resp.Dispose();
            throw new IOException($"{Profile.Name} answered {(int)code} {code} to {method} {uri.AbsolutePath}.");
        }
        return resp;
    }

    public async Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct)
    {
        var entries = await ListAsync(Profile.RemoteFolder, ct).ConfigureAwait(false);
        _ = entries;
        var probe = RemotePath.Combine(Profile.RemoteFolder, $".vx-probe-{Guid.NewGuid():N}");
        using (await Send(HttpMethod.Put, UriOf(probe), ct, r => r.Content = new ByteArrayContent("ok"u8.ToArray())).ConfigureAwait(false)) { }
        try { using (await Send(HttpMethod.Delete, UriOf(probe), ct, allow404: true).ConfigureAwait(false)) { } }
        catch (IOException) { }
        return new DestinationCapabilities(Resume: false, RemoteHashMethod.ReadBackCompare, AtomicReplace: false, await FreeAsync(ct).ConfigureAwait(false), "", "https (TLS 1.2 or newer, Windows' certificate checks)");
    }

    /// <summary>What is left of the quota (RFC 4331); null when the server doesn't say.</summary>
    private Task<long?> FreeAsync(CancellationToken ct) => NumberAsync(Profile.RemoteFolder, "quota-available-bytes", folder: true, ct);

    /// <summary>One number the server keeps about a file or folder; null when it doesn't say.</summary>
    private async Task<long?> NumberAsync(string remotePath, string property, bool folder, CancellationToken ct)
    {
        try
        {
            using var resp = await Send(new HttpMethod("PROPFIND"), UriOf(remotePath, folder: folder), ct, r =>
            {
                r.Headers.TryAddWithoutValidation("Depth", "0");
                r.Content = new StringContent($"""<?xml version="1.0"?><d:propfind xmlns:d="DAV:"><d:prop><d:{property}/></d:prop></d:propfind>""", Encoding.UTF8, "application/xml");
            }).ConfigureAwait(false);
            var doc = Capped.Xml(await Capped.TextAsync(resp.Content, Capped.Small, ct).ConfigureAwait(false));
            /* Negative numbers are some servers' way to say "no limit" or "not known". */
            return long.TryParse(doc.GetElementsByTagName(property, "DAV:").OfType<XmlElement>().FirstOrDefault()?.InnerText, out var n) && n >= 0 ? n : null;
        }
        catch (Exception ex) when (ex is IOException or XmlException) { return null; }
    }

    public async Task<bool> ExistsAsync(string remotePath, CancellationToken ct)
    {
        using var resp = await Send(HttpMethod.Head, UriOf(remotePath), ct, allow404: true).ConfigureAwait(false);
        return resp.StatusCode != HttpStatusCode.NotFound;
    }

    public async Task<string?> RemoteSha256Async(string remotePath, CancellationToken ct)
    {
        using var resp = await Send(HttpMethod.Get, UriOf(remotePath), ct, allow404: true).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        await using var body = ThrottledStream.Wrap(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), DownloadLimiter, ct);
        return await Capped.Sha256Async(body, ReadBack, ct).ConfigureAwait(false);
    }

    public async Task<long?> RemoteSizeAsync(string remotePath, CancellationToken ct)
    {
        using var resp = await Send(HttpMethod.Head, UriOf(remotePath), ct, allow404: true).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        /* Newer Apaches leave the length out of a HEAD for an empty file; the file's own list entry has it. */
        return resp.Content.Headers.ContentLength ?? await NumberAsync(remotePath, "getcontentlength", folder: false, ct).ConfigureAwait(false);
    }

    public async Task<DateTime?> RemoteModifiedAsync(string remotePath, CancellationToken ct)
    {
        using var resp = await Send(HttpMethod.Head, UriOf(remotePath), ct, allow404: true).ConfigureAwait(false);
        return resp.StatusCode == HttpStatusCode.NotFound ? null : resp.Content.Headers.LastModified?.UtcDateTime;
    }

    public async Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct)
    {
        await using var file = File.OpenRead(localPath);
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
        quiet.CancelAfter(LongQuiet);
        var counting = new ProgressStream(ThrottledStream.Wrap(file, UploadLimiter, ct), progress, () =>
        {
            /* The server may have answered early (a refusal) while the last bytes were still being read. */
            try { quiet.CancelAfter(LongQuiet); } catch (ObjectDisposedException) { }
        });
        using (await Send(HttpMethod.Put, UriOf(remotePath), ct, r =>
               {
                   r.Content = new StreamContent(counting, 1 << 20);
                   r.Content.Headers.ContentLength = file.Length;
               }, quiet: quiet).ConfigureAwait(false)) { }
    }

    public async Task CopyAsync(string from, string to, CancellationToken ct)
    {
        using (await Send(new HttpMethod("COPY"), UriOf(from), ct, r =>
               {
                   r.Headers.TryAddWithoutValidation("Destination", UriOf(to).AbsoluteUri);
                   r.Headers.TryAddWithoutValidation("Overwrite", "F");
               }).ConfigureAwait(false)) { }
    }

    /// <summary>
    /// WebDAV's MOVE with Overwrite: T deletes the old file first (RFC 4918), so a failure in between would leave
    /// nothing. Instead the current file is moved aside, the new one moved in, and the old one put back if that fails.
    /// </summary>
    public async Task<bool> PublishAsync(string stagedPath, string finalPath, CancellationToken ct)
    {
        string? aside = null;
        try
        {
            if (await ExistsAsync(finalPath, ct).ConfigureAwait(false))
            {
                aside = finalPath + ".vx-old-" + Guid.NewGuid().ToString("N")[..8];
                /* From here on a pause waits: stopped between the two moves, the server would have no file under this name. */
                await MoveAsync(finalPath, aside, CancellationToken.None).ConfigureAwait(false);
            }
            await MoveAsync(stagedPath, finalPath, aside == null ? ct : CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            if (aside != null)
            {
                try
                {
                    /* Something is there when the first move never happened, or when the second did and only its answer was lost. */
                    if (!await ExistsAsync(finalPath, CancellationToken.None).ConfigureAwait(false)) await MoveAsync(aside, finalPath, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception restore) { throw new IOException($"The new file couldn't take its place. If {finalPath} is missing on {Profile.Name}, the old one is at {aside}: rename it back. ({restore.Message})"); }
            }
            throw;
        }
        if (aside != null)
        {
            try { await DeleteAsync(aside, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
        }
        return false;
    }

    private async Task MoveAsync(string from, string to, CancellationToken ct)
    {
        using (await Send(new HttpMethod("MOVE"), UriOf(from), ct, r =>
               {
                   r.Headers.TryAddWithoutValidation("Destination", UriOf(to).AbsoluteUri);
                   r.Headers.TryAddWithoutValidation("Overwrite", "F");
               }).ConfigureAwait(false)) { }
    }

    public async Task DeleteAsync(string remotePath, CancellationToken ct)
    {
        using (await Send(HttpMethod.Delete, UriOf(remotePath), ct, allow404: true).ConfigureAwait(false)) { }
    }

    /// <summary>WebDAV DELETE removes a folder with everything in it, so the folder is listed first and refused unless empty.</summary>
    public async Task DeleteEmptyFolderAsync(string remotePath, CancellationToken ct)
    {
        if ((await ListAsync(remotePath, ct).ConfigureAwait(false)).Count > 0)
            throw new IOException($"{remotePath} isn't empty.");
        using (await Send(HttpMethod.Delete, UriOf(remotePath, folder: true), ct, allow404: true).ConfigureAwait(false)) { }
    }

    public async Task CreateFolderAsync(string remotePath, CancellationToken ct)
    {
        /* Asked with PROPFIND: a HEAD is refused for a folder where the web server doesn't show lists (403). */
        using (var there = await Send(new HttpMethod("PROPFIND"), UriOf(remotePath, folder: true), ct, r => r.Headers.TryAddWithoutValidation("Depth", "0"), allow404: true).ConfigureAwait(false))
            if (there.StatusCode != HttpStatusCode.NotFound) return;
        using (await Send(new HttpMethod("MKCOL"), UriOf(remotePath, folder: true), ct).ConfigureAwait(false)) { }
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct)
    {
        var uri = UriOf(folder, folder: true);
        using var resp = await Send(new HttpMethod("PROPFIND"), uri, ct, r =>
        {
            r.Headers.TryAddWithoutValidation("Depth", "1");
            r.Content = new StringContent("""<?xml version="1.0"?><d:propfind xmlns:d="DAV:"><d:prop><d:getcontentlength/><d:getlastmodified/><d:resourcetype/></d:prop></d:propfind>""",
                Encoding.UTF8, "application/xml");
        }).ConfigureAwait(false);
        var xml = await Capped.TextAsync(resp.Content, Capped.Listing, ct).ConfigureAwait(false);
        return ParseListing(xml, uri.AbsolutePath);
    }

    /// <summary>A PROPFIND multistatus as entries; the folder itself is left out. DTDs refused.</summary>
    public static List<RemoteEntry> ParseListing(string xml, string folderPath)
    {
        if (xml.Length > MaxListingBytes) throw new InvalidDataException("The folder listing is too large.");
        var doc = Capped.Xml(xml);
        var self = Uri.UnescapeDataString(folderPath).TrimEnd('/');
        var result = new List<RemoteEntry>();
        foreach (XmlElement response in doc.GetElementsByTagName("response", "DAV:"))
        {
            var href = response.GetElementsByTagName("href", "DAV:").OfType<XmlElement>().FirstOrDefault()?.InnerText ?? "";
            /* A full address only when it is http(s): on Linux "/dav/x" would otherwise read as a file:// address. */
            var path = href.StartsWith("http", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(href, UriKind.Absolute, out var abs)
                && (abs.Scheme == Uri.UriSchemeHttps || abs.Scheme == Uri.UriSchemeHttp) ? abs.AbsolutePath : href;
            path = Uri.UnescapeDataString(path).TrimEnd('/');
            if (path.Length == 0 || string.Equals(path, self, StringComparison.Ordinal)) continue;
            var name = path[(path.LastIndexOf('/') + 1)..];
            if (name.Length == 0 || name.Any(char.IsControl)) continue;
            var isDir = response.GetElementsByTagName("collection", "DAV:").Count > 0;
            _ = long.TryParse(response.GetElementsByTagName("getcontentlength", "DAV:").OfType<XmlElement>().FirstOrDefault()?.InnerText, out var size);
            _ = DateTime.TryParse(response.GetElementsByTagName("getlastmodified", "DAV:").OfType<XmlElement>().FirstOrDefault()?.InnerText,
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal, out var modified);
            result.Add(new RemoteEntry(name, path, isDir, size, modified));
            if (result.Count >= RemoteLimits.MaxListing) break;
        }
        return result;
    }

    public async Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0)
    {
        using var resp = await Send(HttpMethod.Get, UriOf(remotePath), ct, r => { if (resumeFrom > 0) r.Headers.Range = new RangeHeaderValue(resumeFrom, null); }).ConfigureAwait(false);
        /* A server that ignores the range sends the whole file: start over instead of appending it. */
        var append = resumeFrom > 0 && resp.StatusCode == HttpStatusCode.PartialContent;
        await using var body = ThrottledStream.Wrap(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), DownloadLimiter, ct);
        await using var target = new FileStream(localPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true);
        await FolderTarget.Copy(body, target, progress, append ? resumeFrom : 0, ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        _http?.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Reports how many bytes were read, for upload progress; <paramref name="moving"/> is told each time some were.</summary>
internal sealed class ProgressStream(Stream inner, IProgress<long>? progress, Action? moving = null) : Stream
{
    private long _total;
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await inner.ReadAsync(buffer, ct).ConfigureAwait(false);
        _total += n;
        moving?.Invoke();
        progress?.Report(_total);
        return n;
    }
    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = inner.Read(buffer, offset, count);
        _total += n;
        moving?.Invoke();
        progress?.Report(_total);
        return n;
    }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => _total; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}
