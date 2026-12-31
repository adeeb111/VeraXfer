using System.Globalization;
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
/// Amazon S3 and S3-compatible stores (MinIO, Wasabi, Backblaze B2, Cloudflare R2…) over https, signed
/// with AWS Signature Version 4. The folder is "/bucket/prefix"; the user name is the access key ID and
/// the password the secret access key (kept like any server password). Every upload carries its SHA-256,
/// which the store checks on arrival and keeps, so delivered files are verified without reading them back.
/// Single uploads go up to 5 GB.
/// </summary>
public sealed class S3Target : IDeliveryTarget, IParallelUpload
{
    private readonly ISecretStore _secrets;
    private HttpClient? _http;
    private string? _secret;
    public const long MaxSingleUpload = 5L * 1024 * 1024 * 1024;

    public S3Target(DestinationProfile profile, ISecretStore secrets)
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

    /// <summary>The region from an AWS endpoint (s3.eu-west-1.amazonaws.com), else us-east-1 (what compatible stores accept).</summary>
    public static string RegionOf(string host)
    {
        var parts = host.ToLowerInvariant().Split('.');
        var i = Array.FindIndex(parts, p => p is "s3" || p.StartsWith("s3-", StringComparison.Ordinal));
        if (i >= 0 && i + 1 < parts.Length && parts[i + 1] != "amazonaws") return parts[i + 1];
        if (i >= 0 && parts[i].StartsWith("s3-", StringComparison.Ordinal)) return parts[i][3..];
        return "us-east-1";
    }

    private static (string Bucket, string Key) Split(string remotePath)
    {
        RemotePath.CheckText(remotePath, "path");
        var t = remotePath.TrimStart('/');
        var slash = t.IndexOf('/');
        return slash < 0 ? (t, "") : (t[..slash], t[(slash + 1)..]);
    }

    private HttpClient Http
    {
        get
        {
            if (_http != null) return _http;
            _secret = _secrets.Obtain(Profile.SecretKey, $"Secret access key for {Profile.Username} ({Profile.Name})")
                      ?? throw new UnauthorizedAccessException($"No secret key for {Profile.Name}. VeraXfer asks for it only when someone is there to type it.");
            var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
            NetworkProxy.Apply(handler);
            return _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(60) };
        }
    }

    /// <summary>RFC 3986 encoding as SigV4 wants it (everything but unreserved; '/' kept in paths).</summary>
    internal static string Encode(string s, bool keepSlash)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            var c = (char)b;
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.' or '~' || (keepSlash && c == '/')) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>A signed request (path-style addressing: https://host/bucket/key).</summary>
    internal HttpRequestMessage Request(HttpMethod method, string bucket, string key, IDictionary<string, string>? query = null,
        IDictionary<string, string>? amzHeaders = null, DateTime? now = null)
    {
        _ = Http;
        var host = Profile.Port == 443 ? Profile.Host : $"{Profile.Host}:{Profile.Port}";
        var path = "/" + Encode(bucket, false) + (key.Length > 0 ? "/" + Encode(key, true) : "");
        var q = (query ?? new Dictionary<string, string>()).OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{Encode(kv.Key, false)}={Encode(kv.Value, false)}").ToList();
        var req = new HttpRequestMessage(method, new Uri($"https://{host}{path}{(q.Count > 0 ? "?" + string.Join("&", q) : "")}"));
        Sign(req, host, path, string.Join("&", q), amzHeaders ?? new Dictionary<string, string>(), now ?? DateTime.UtcNow, Profile.Username, _secret!, RegionOf(Profile.Host));
        return req;
    }

    /// <summary>AWS Signature Version 4 with an unsigned payload (allowed over https).</summary>
    public static void Sign(HttpRequestMessage req, string host, string canonicalPath, string canonicalQuery, IDictionary<string, string> amzHeaders,
        DateTime now, string accessKey, string secretKey, string region)
    {
        var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var date = amzDate[..8];
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = host, ["x-amz-content-sha256"] = "UNSIGNED-PAYLOAD", ["x-amz-date"] = amzDate,
        };
        foreach (var (k, v) in amzHeaders) headers[k.ToLowerInvariant()] = v.Trim();
        var signedHeaders = string.Join(";", headers.Keys);
        var canonical = $"{req.Method.Method}\n{canonicalPath}\n{canonicalQuery}\n{string.Concat(headers.Select(h => $"{h.Key}:{h.Value}\n"))}\n{signedHeaders}\nUNSIGNED-PAYLOAD";
        var scope = $"{date}/{region}/s3/aws4_request";
        var toSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes("AWS4" + secretKey), Encoding.UTF8.GetBytes(date));
        key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(region));
        key = HMACSHA256.HashData(key, "s3"u8.ToArray());
        key = HMACSHA256.HashData(key, "aws4_request"u8.ToArray());
        var signature = Hex(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(toSign)));
        foreach (var (k, v) in headers.Where(h => h.Key != "host")) req.Headers.TryAddWithoutValidation(k, v);
        req.Headers.TryAddWithoutValidation("Authorization", $"AWS4-HMAC-SHA256 Credential={accessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
    }

    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    private async Task<HttpResponseMessage> Send(HttpRequestMessage req, CancellationToken ct, bool allow404 = false)
    {
        using (req)
        {
            var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (allow404 && resp.StatusCode == HttpStatusCode.NotFound) return resp;
            if (resp.IsSuccessStatusCode) return resp;
            var body = resp.Content.Headers.ContentLength is < 20_000 ? await Capped.TextAsync(resp.Content, Capped.Small, ct).ConfigureAwait(false) : "";
            var code = body.Contains("<Code>", StringComparison.Ordinal) ? body[(body.IndexOf("<Code>", StringComparison.Ordinal) + 6)..].Split('<')[0] : resp.StatusCode.ToString();
            resp.Dispose();
            if (code is "SignatureDoesNotMatch" or "InvalidAccessKeyId") { _secrets.Reject(Profile.SecretKey); throw new UnauthorizedAccessException($"{Profile.Name} refused the access key or secret ({code})."); }
            if (code == "RequestTimeTooSkewed") throw new InvalidOperationException("This PC's clock is too far off for the store to accept the request. Correct the time and try again.");
            throw new IOException($"{Profile.Name} answered {code}.");
        }
    }

    public async Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct)
    {
        await ListAsync(Profile.RemoteFolder, ct).ConfigureAwait(false);
        var (bucket, prefix) = Split(Profile.RemoteFolder);
        var probe = (prefix.Length > 0 ? prefix.TrimEnd('/') + "/" : "") + $".vx-probe-{Guid.NewGuid():N}";
        var put = Request(HttpMethod.Put, bucket, probe);
        put.Content = new ByteArrayContent("ok"u8.ToArray());
        using (await Send(put, ct).ConfigureAwait(false)) { }
        try { using (await Send(Request(HttpMethod.Delete, bucket, probe), ct, allow404: true).ConfigureAwait(false)) { } }
        catch (IOException) { }
        return new DestinationCapabilities(Resume: false, RemoteHashMethod.StoredChecksum, AtomicReplace: true, null, "",
            $"https · requests signed with AWS Signature V4 · region {RegionOf(Profile.Host)}");
    }

    public async Task<bool> ExistsAsync(string remotePath, CancellationToken ct)
    {
        var (b, k) = Split(remotePath);
        using var resp = await Send(Request(HttpMethod.Head, b, k), ct, allow404: true).ConfigureAwait(false);
        return resp.StatusCode != HttpStatusCode.NotFound;
    }

    /// <summary>The SHA-256 the store checked and kept, or (for objects uploaded without one) the file read back.</summary>
    // ---- multipart: big files in parts over several connections --------------------------

    private readonly Dictionary<string, string> _uploadIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Composite, string FileSha256)> _composite = new(StringComparer.Ordinal);

    /// <summary>From 64 MB, and always over 5 GB (the most one request can carry).</summary>
    public bool WantsParallel(long size) => size >= 64L * 1024 * 1024;

    /// <summary>16 MB parts, larger for huge files: the store takes at most 10,000 parts.</summary>
    public long PieceSize(long size)
    {
        var need = (size + 9_999) / 10_000;
        var mb = 1L << 20;
        return Math.Max(16 * mb, (need + mb - 1) / mb * mb);
    }

    public int MaxConnections => 6;

    public async Task BeginAsync(string remotePath, long size, UploadRecord record, bool resume, CancellationToken ct)
    {
        var (b, k) = Split(remotePath);
        if (resume && record.Token != null)
        {
            /* The store forgets unfinished uploads after a while: check it still has this one. */
            using var check = await Send(Request(HttpMethod.Get, b, k, query: new Dictionary<string, string> { ["uploadId"] = record.Token, ["max-parts"] = "1" }), ct, allow404: true).ConfigureAwait(false);
            if (check.StatusCode != HttpStatusCode.NotFound) { lock (_uploadIds) _uploadIds[remotePath] = record.Token; return; }
        }
        using var resp = await Send(Request(HttpMethod.Post, b, k, query: new Dictionary<string, string> { ["uploads"] = "" },
            amzHeaders: new Dictionary<string, string> { ["x-amz-checksum-algorithm"] = "SHA256" }), ct).ConfigureAwait(false);
        var id = Tag(await Capped.TextAsync(resp.Content, Capped.Small, ct).ConfigureAwait(false), "UploadId") ?? throw new IOException($"{Profile.Name} didn't start the upload.");
        record.Token = id;
        record.Done.Clear();
        record.PieceSha256.Clear();
        lock (_uploadIds) _uploadIds[remotePath] = id;
    }

    /// <summary>Parts share this target's HTTPS connection pool, so "another connection" is another request at the same time.</summary>
    public Task<IPieceWriter> OpenWriterAsync(CancellationToken ct) => Task.FromResult<IPieceWriter>(new PartWriter(this));

    private sealed class PartWriter(S3Target s3) : IPieceWriter
    {
        public async Task<string?> WriteAsync(string remotePath, int index, long offset, ReadOnlyMemory<byte> data, string sha256Base64, CancellationToken ct)
        {
            string id;
            lock (s3._uploadIds) id = s3._uploadIds[remotePath];
            var (b, k) = Split(remotePath);
            var req = s3.Request(HttpMethod.Put, b, k,
                query: new Dictionary<string, string> { ["partNumber"] = (index + 1).ToString(CultureInfo.InvariantCulture), ["uploadId"] = id },
                amzHeaders: new Dictionary<string, string> { ["x-amz-checksum-sha256"] = sha256Base64 });
            req.Content = new ReadOnlyMemoryContent(data);
            req.Content.Headers.ContentLength = data.Length;
            using var resp = await s3.Send(req, ct).ConfigureAwait(false);
            return resp.Headers.ETag?.Tag ?? throw new IOException($"{s3.Profile.Name} didn't confirm part {index + 1}.");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public async Task FinishAsync(string remotePath, UploadRecord record, CancellationToken ct)
    {
        var (b, k) = Split(remotePath);
        var body = new StringBuilder("<CompleteMultipartUpload>");
        foreach (var (i, etag) in record.Done)
            body.Append(CultureInfo.InvariantCulture, $"<Part><PartNumber>{i + 1}</PartNumber><ETag>{System.Security.SecurityElement.Escape(etag)}</ETag><ChecksumSHA256>{record.PieceSha256[i]}</ChecksumSHA256></Part>");
        body.Append("</CompleteMultipartUpload>");
        var req = Request(HttpMethod.Post, b, k, query: new Dictionary<string, string> { ["uploadId"] = record.Token! });
        req.Content = new StringContent(body.ToString(), Encoding.UTF8, "application/xml");
        using var resp = await Send(req, ct).ConfigureAwait(false);
        /* The store can answer 200 and still put an error in the body. */
        var text = await Capped.TextAsync(resp.Content, Capped.Small, ct).ConfigureAwait(false);
        if (text.Contains("<Error>", StringComparison.Ordinal)) throw new IOException($"{Profile.Name} didn't join the parts ({Tag(text, "Code")}).");
        var joined = SHA256.HashData(record.Done.Keys.SelectMany(i => Convert.FromBase64String(record.PieceSha256[i])).ToArray());
        lock (_composite) _composite[remotePath] = ($"{Convert.ToBase64String(joined)}-{record.Done.Count}", record.FileSha256);
    }

    public async Task AbortAsync(string remotePath, UploadRecord record, CancellationToken ct)
    {
        if (record.Token == null) return;
        var (b, k) = Split(remotePath);
        using (await Send(Request(HttpMethod.Delete, b, k, query: new Dictionary<string, string> { ["uploadId"] = record.Token }), ct, allow404: true).ConfigureAwait(false)) { }
    }

    /// <summary>Server-side copy of an object over 5 GB, 1 GB at a time.</summary>
    private async Task CopyInPartsAsync(string from, string to, long size, CancellationToken ct)
    {
        var (fb, fk) = Split(from);
        var (tb, tk) = Split(to);
        string id;
        /* With a SHA-256 checksum, like the upload itself: the published object keeps a checksum the store can report. */
        using (var start = await Send(Request(HttpMethod.Post, tb, tk, query: new Dictionary<string, string> { ["uploads"] = "" },
                   amzHeaders: new Dictionary<string, string> { ["x-amz-checksum-algorithm"] = "SHA256" }), ct).ConfigureAwait(false))
            id = Tag(await Capped.TextAsync(start.Content, Capped.Small, ct).ConfigureAwait(false), "UploadId") ?? throw new IOException($"{Profile.Name} didn't start the copy.");
        try
        {
            const long part = 1L << 30;
            var body = new StringBuilder("<CompleteMultipartUpload>");
            for (long at = 0, n = 1; at < size; at += part, n++)
            {
                var end = Math.Min(size, at + part) - 1;
                var headers = new Dictionary<string, string>
                {
                    ["x-amz-copy-source"] = "/" + Encode(fb, false) + "/" + Encode(fk, true),
                    ["x-amz-copy-source-range"] = $"bytes={at}-{end}",
                };
                using var resp = await Send(Request(HttpMethod.Put, tb, tk,
                    query: new Dictionary<string, string> { ["partNumber"] = n.ToString(CultureInfo.InvariantCulture), ["uploadId"] = id }, amzHeaders: headers), ct).ConfigureAwait(false);
                var answer = await Capped.TextAsync(resp.Content, Capped.Small, ct).ConfigureAwait(false);
                var etag = Tag(answer, "ETag") ?? throw new IOException($"{Profile.Name} didn't confirm copy part {n}.");
                /* A copy that keeps a checksum must list each part's checksum when it is completed. */
                var partSum = Tag(answer, "ChecksumSHA256");
                body.Append(CultureInfo.InvariantCulture, $"<Part><PartNumber>{n}</PartNumber><ETag>{System.Security.SecurityElement.Escape(System.Net.WebUtility.HtmlDecode(etag))}</ETag>")
                    .Append(partSum != null ? $"<ChecksumSHA256>{System.Security.SecurityElement.Escape(partSum)}</ChecksumSHA256>" : "").Append("</Part>");
            }
            body.Append("</CompleteMultipartUpload>");
            var done = Request(HttpMethod.Post, tb, tk, query: new Dictionary<string, string> { ["uploadId"] = id });
            done.Content = new StringContent(body.ToString(), Encoding.UTF8, "application/xml");
            using var finish = await Send(done, ct).ConfigureAwait(false);
            var text = await Capped.TextAsync(finish.Content, Capped.Small, ct).ConfigureAwait(false);
            if (text.Contains("<Error>", StringComparison.Ordinal)) throw new IOException($"{Profile.Name} didn't finish the copy ({Tag(text, "Code")}).");
            id = "";
        }
        finally
        {
            if (id.Length > 0)
                try { using (await Send(Request(HttpMethod.Delete, tb, tk, query: new Dictionary<string, string> { ["uploadId"] = id }), CancellationToken.None, allow404: true).ConfigureAwait(false)) { } }
                catch (Exception) { }
        }
    }

    /// <summary>The text of the first element with this name in a small XML reply (no DTDs are ever read).</summary>
    internal static string? Tag(string xml, string name)
    {
        var open = xml.IndexOf("<" + name + ">", StringComparison.Ordinal);
        if (open < 0) return null;
        open += name.Length + 2;
        var close = xml.IndexOf("</" + name + ">", open, StringComparison.Ordinal);
        return close < 0 ? null : xml[open..close].Trim();
    }

    public async Task<string?> RemoteSha256Async(string remotePath, CancellationToken ct)
    {
        var (b, k) = Split(remotePath);
        using (var head = await Send(Request(HttpMethod.Head, b, k, amzHeaders: new Dictionary<string, string> { ["x-amz-checksum-mode"] = "ENABLED" }), ct, allow404: true).ConfigureAwait(false))
        {
            if (head.StatusCode == HttpStatusCode.NotFound) return null;
            if (head.Headers.TryGetValues("x-amz-checksum-sha256", out var v) && v.FirstOrDefault() is { } b64)
            {
                /* A multipart object's checksum is the SHA-256 of its parts' SHA-256s, plus "-count". When it equals
                   the one worked out from the parts VeraXfer sent (each checked by the store as it arrived), the
                   object is exactly that file. */
                if (b64.Contains('-'))
                {
                    lock (_composite)
                        if (_composite.TryGetValue(remotePath, out var mine)) return b64 == mine.Composite ? mine.FileSha256 : "composite-mismatch:" + b64;
                }
                try { return Hex(Convert.FromBase64String(b64)); }
                catch (FormatException) { }
            }
        }
        using var get = await Send(Request(HttpMethod.Get, b, k), ct).ConfigureAwait(false);
        await using var body = ThrottledStream.Wrap(await get.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), DownloadLimiter, ct);
        return await Capped.Sha256Async(body, ReadBack, ct).ConfigureAwait(false);
    }

    public async Task<long?> RemoteSizeAsync(string remotePath, CancellationToken ct)
    {
        var (b, k) = Split(remotePath);
        using var resp = await Send(Request(HttpMethod.Head, b, k), ct, allow404: true).ConfigureAwait(false);
        return resp.StatusCode == HttpStatusCode.NotFound ? null : resp.Content.Headers.ContentLength;
    }

    public async Task<DateTime?> RemoteModifiedAsync(string remotePath, CancellationToken ct)
    {
        var (b, k) = Split(remotePath);
        using var resp = await Send(Request(HttpMethod.Head, b, k), ct, allow404: true).ConfigureAwait(false);
        return resp.StatusCode == HttpStatusCode.NotFound ? null : resp.Content.Headers.LastModified?.UtcDateTime;
    }

    public async Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct)
    {
        long size;
        using (var asked = File.OpenHandle(localPath)) size = RandomAccess.GetLength(asked);
        if (size > MaxSingleUpload) throw new InvalidOperationException("Files over 5 GB go up in parts; this one was sent the single-request way by mistake.");
        /* The store recomputes this SHA-256 as the bytes arrive and refuses the upload if it differs. */
        byte[] sha;
        await using (var hashing = File.OpenRead(localPath)) sha = await SHA256.HashDataAsync(hashing, ct).ConfigureAwait(false);
        var (b, k) = Split(remotePath);
        var req = Request(HttpMethod.Put, b, k, amzHeaders: new Dictionary<string, string> { ["x-amz-checksum-sha256"] = Convert.ToBase64String(sha) });
        await using var file = File.OpenRead(localPath);
        req.Content = new StreamContent(new ProgressStream(ThrottledStream.Wrap(file, UploadLimiter, ct), progress), 1 << 20);
        req.Content.Headers.ContentLength = size;
        using (await Send(req, ct).ConfigureAwait(false)) { }
    }

    public async Task CopyAsync(string from, string to, CancellationToken ct)
    {
        /* The store copies up to 5 GB in one request; beyond that, part by part on the server. */
        if (await RemoteSizeAsync(from, ct).ConfigureAwait(false) is { } size && size > MaxSingleUpload)
        {
            await CopyInPartsAsync(from, to, size, ct).ConfigureAwait(false);
            return;
        }
        var (fb, fk) = Split(from);
        var (tb, tk) = Split(to);
        var headers = new Dictionary<string, string>
        {
            ["x-amz-copy-source"] = "/" + Encode(fb, false) + "/" + Encode(fk, true),
            ["x-amz-checksum-algorithm"] = "SHA256",
        };
        using var resp = await Send(Request(HttpMethod.Put, tb, tk, amzHeaders: headers), ct).ConfigureAwait(false);
        CheckCopied(await Capped.TextAsync(resp.Content, Capped.Small, ct).ConfigureAwait(false));
    }

    /// <summary>The store answers 200 before it copies and tells only in the body how it went: without its "copied", nothing was.</summary>
    internal void CheckCopied(string answer)
    {
        if (answer.Contains("<Error", StringComparison.Ordinal) || !answer.Contains("CopyObjectResult", StringComparison.Ordinal))
            throw new IOException($"{Profile.Name} didn't make the copy ({Tag(answer, "Code") ?? "no confirmation"}).");
    }

    /// <summary>A server-side copy to the final name (readers see the old object or the new one, never part), then the staged one removed.</summary>
    public async Task<bool> PublishAsync(string stagedPath, string finalPath, CancellationToken ct)
    {
        await CopyAsync(stagedPath, finalPath, ct).ConfigureAwait(false);
        await DeleteAsync(stagedPath, ct).ConfigureAwait(false);
        return true;
    }

    public async Task DeleteAsync(string remotePath, CancellationToken ct)
    {
        var (b, k) = Split(remotePath);
        using (await Send(Request(HttpMethod.Delete, b, k), ct, allow404: true).ConfigureAwait(false)) { }
    }

    /// <summary>S3 has no folders: a "folder" exists once something is under it.</summary>
    public Task CreateFolderAsync(string remotePath, CancellationToken ct) => Task.CompletedTask;

    /// <summary>A "folder" disappears by itself once nothing is under it.</summary>
    public Task DeleteEmptyFolderAsync(string remotePath, CancellationToken ct) => Task.CompletedTask;

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct)
    {
        var (bucket, prefix) = Split(folder);
        if (prefix.Length > 0 && !prefix.EndsWith('/')) prefix += "/";
        var result = new List<RemoteEntry>();
        string? token = null;
        do
        {
            var query = new Dictionary<string, string> { ["list-type"] = "2", ["delimiter"] = "/", ["prefix"] = prefix };
            if (token != null) query["continuation-token"] = token;
            using var resp = await Send(Request(HttpMethod.Get, bucket, "", query), ct).ConfigureAwait(false);
            var (page, next) = ParseListing(await Capped.TextAsync(resp.Content, Capped.Listing, ct).ConfigureAwait(false), bucket);
            result.AddRange(page);
            token = next;
        } while (token != null && result.Count < RemoteLimits.MaxListing);
        return result.Take(RemoteLimits.MaxListing).ToList();
    }

    /// <summary>One ListObjectsV2 page: files and sub-"folders", and the token for the next page.</summary>
    public static (List<RemoteEntry> Entries, string? Next) ParseListing(string xml, string bucket)
    {
        var doc = Capped.Xml(xml);
        string? Text(XmlElement e, string name) => e.ChildNodes.OfType<XmlElement>().FirstOrDefault(c => c.LocalName == name)?.InnerText;
        var entries = new List<RemoteEntry>();
        var root = doc.DocumentElement!;
        foreach (var c in root.ChildNodes.OfType<XmlElement>())
        {
            if (c.LocalName == "Contents" && Text(c, "Key") is { Length: > 0 } key && !key.EndsWith('/'))
            {
                _ = long.TryParse(Text(c, "Size"), out var size);
                _ = DateTime.TryParse(Text(c, "LastModified"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var modified);
                entries.Add(new RemoteEntry(key[(key.LastIndexOf('/') + 1)..], $"/{bucket}/{key}", false, size, modified));
            }
            else if (c.LocalName == "CommonPrefixes" && Text(c, "Prefix") is { Length: > 0 } p)
            {
                var name = p.TrimEnd('/');
                entries.Add(new RemoteEntry(name[(name.LastIndexOf('/') + 1)..], $"/{bucket}/{name}", true, 0, default));
            }
        }
        var truncated = root.ChildNodes.OfType<XmlElement>().FirstOrDefault(e => e.LocalName == "IsTruncated")?.InnerText == "true";
        var next = root.ChildNodes.OfType<XmlElement>().FirstOrDefault(e => e.LocalName == "NextContinuationToken")?.InnerText;
        return (entries.Where(e => e.Name.Length > 0 && !e.Name.Any(char.IsControl)).ToList(), truncated ? next : null);
    }

    public async Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0)
    {
        var (b, k) = Split(remotePath);
        var req = Request(HttpMethod.Get, b, k);
        if (resumeFrom > 0) req.Headers.Range = new RangeHeaderValue(resumeFrom, null);
        using var resp = await Send(req, ct).ConfigureAwait(false);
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
