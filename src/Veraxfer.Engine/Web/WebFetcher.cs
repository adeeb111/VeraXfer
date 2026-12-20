using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Links;

namespace Veraxfer.Engine.Web;

/// <summary>One answer: its contents under their hash in the work folder, or why there are none.</summary>
internal sealed record Fetched
{
    public string Url { get; init; } = "";
    public string Final { get; init; } = "";
    public string? Error { get; init; }
    /// <summary>Asking again in a moment may work (a timeout, a busy server).</summary>
    public bool Again { get; init; }
    public string Type { get; init; } = "";
    public string? Charset { get; init; }
    public string Sha256 { get; init; } = "";
    public long Size { get; init; }
    public string At { get; init; } = "";
    public bool Rendered { get; init; }
}

/// <summary>
/// Fetches pages and files for a capture. Redirects are followed by hand so every step is checked, addresses are checked
/// again when the connection is made, and cookies live in memory only and end with the capture.
/// </summary>
internal sealed class WebFetcher : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _folder;
    private readonly RateLimiter? _limiter;
    private readonly Func<string, bool> _mayBeLocal;
    private int _temp;
    /// <summary>The hashes already in the work folder.</summary>
    private readonly HashSet<string> _placed = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IPAddress> _answered = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The address a website really answered on. A name can have several, and the first may be dead (often the IPv6 one, or the IPv4 one).</summary>
    public IPAddress? AnsweredOn(string host) => _answered.GetValueOrDefault(host);

    /// <param name="mayBeLocal">Hosts allowed to be on the local network (the website itself, when you said so).</param>
    public WebFetcher(string folder, RateLimiter? limiter, Func<string, bool> mayBeLocal)
    {
        _folder = folder;
        _limiter = limiter;
        _mayBeLocal = mayBeLocal;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            MaxConnectionsPerServer = 6,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = ConnectAsync,
        };
        NetworkProxy.Apply(handler);
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; VeraXfer; +https://veraxfer.com)");
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd(string.IsNullOrEmpty(System.Globalization.CultureInfo.CurrentUICulture.Name) ? "en" : System.Globalization.CultureInfo.CurrentUICulture.Name + ", en;q=0.8");
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var host = ctx.DnsEndPoint.Host;
        var asked = ctx.InitialRequestMessage.RequestUri!;
        /* The proxy set for this PC may well be on the local network: it is what a CONNECT goes to (https), or an endpoint
           that isn't the request's own (http). A website can cause neither. */
        var proxy = ctx.InitialRequestMessage.Method == HttpMethod.Connect || !string.Equals(host, asked.IdnHost, StringComparison.OrdinalIgnoreCase) || ctx.DnsEndPoint.Port != asked.Port;
        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        /* The address checked is the address connected to, so a name that answers differently a second time gains nothing. */
        if (!proxy && !_mayBeLocal(asked.IdnHost)) addresses = addresses.Where(AddressGuard.IsPublic).ToArray();
        if (addresses.Length == 0) throw new LocalAddressException();
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
            if (!proxy && socket.RemoteEndPoint is IPEndPoint there) _answered[asked.IdnHost] = there.Address.IsIPv4MappedToIPv6 ? there.Address.MapToIPv4() : there.Address;
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    private sealed class LocalAddressException : IOException
    {
        public LocalAddressException() : base(Local) { }
    }

    private const string Local = "Leads to a local network address";

    public string PathOf(string sha) => Path.Combine(_folder, sha);

    /// <summary>Gets one address, trying again when the trouble may pass. Never throws except when stopped.</summary>
    public async Task<Fetched> GetAsync(Uri url, long most, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (f, wait) = await OnceAsync(url, most, ct).ConfigureAwait(false);
            f = f with { Url = url.AbsoluteUri, At = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) };
            if (!f.Again || attempt == 3) return f;
            await Task.Delay(wait ?? TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
        }
    }

    private async Task<(Fetched, TimeSpan?)> OnceAsync(Uri url, long most, CancellationToken ct)
    {
        var at = url;
        for (var hop = 0; hop <= 10; hop++)
        {
            if (AddressGuard.IsLocalName(at.IdnHost) && !_mayBeLocal(at.IdnHost)) return (new Fetched { Error = Local }, null);
            /* Thirty seconds without a single byte, not for the whole file. */
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quiet.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var ask = new HttpRequestMessage(HttpMethod.Get, at);
                using var answer = await _http.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, quiet.Token).ConfigureAwait(false);
                var code = (int)answer.StatusCode;
                if (code is 301 or 302 or 303 or 307 or 308 && answer.Headers.Location is { } to)
                {
                    if (WebPage.Resolve(at, to.OriginalString) is not { } next) return (new Fetched { Error = "Moved to an address that can't be opened" }, null);
                    at = next;
                    continue;
                }
                if (!answer.IsSuccessStatusCode)
                {
                    var again = code is 408 or 425 or 429 or >= 500 && code != 501;
                    var after = answer.Headers.RetryAfter?.Delta ?? (answer.Headers.RetryAfter?.Date is { } d ? d - DateTimeOffset.UtcNow : null);
                    if (after is { } a && (a <= TimeSpan.Zero || a > TimeSpan.FromSeconds(30))) after = TimeSpan.FromSeconds(30);
                    return (new Fetched { Final = at.AbsoluteUri, Error = $"HTTP {code}", Again = again }, after);
                }
                if (answer.Content.Headers.ContentLength > most) return (new Fetched { Final = at.AbsoluteUri, Error = TooLarge }, null);
                return (await SaveAsync(answer, at, most, quiet, ct).ConfigureAwait(false), null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (new Fetched { Error = "The server stopped answering", Again = true }, null); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException or InvalidDataException or InvalidOperationException or NotSupportedException)
            {
                for (var inner = ex; inner != null; inner = inner.InnerException)
                    if (inner is LocalAddressException) return (new Fetched { Error = Local }, null);
                if (ex is WorkFolderException) throw;
                var dns = ex is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError };
                var tls = ex is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError };
                return (new Fetched { Error = dns ? "No such website" : tls ? "Its certificate can't be trusted" : "Couldn't connect", Again = !dns && !tls }, null);
            }
        }
        return (new Fetched { Error = "Redirects without end" }, null);
    }

    public const string TooLarge = "Larger than the limit for one file";

    /// <summary>Trouble with this PC's disk ends the capture (it can be resumed); it is never blamed on the website.</summary>
    public sealed class WorkFolderException(string message, Exception inner) : IOException(message, inner);

    private async Task<Fetched> SaveAsync(HttpResponseMessage answer, Uri at, long most, CancellationTokenSource quiet, CancellationToken ct)
    {
        var temp = Path.Combine(_folder, $"{Interlocked.Increment(ref _temp)}.part");
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long size = 0;
        try
        {
            await using var body = await answer.Content.ReadAsStreamAsync(quiet.Token).ConfigureAwait(false);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = OnDisk(() => new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true)))
            {
                int n;
                while ((n = await body.ReadAsync(buffer, quiet.Token).ConfigureAwait(false)) > 0)
                {
                    quiet.CancelAfter(Timeout.Infinite);
                    size += n;
                    if (size > most) return new Fetched { Final = at.AbsoluteUri, Error = TooLarge };
                    if (_limiter != null) await _limiter.WaitAsync(n, ct).ConfigureAwait(false);
                    sha.AppendData(buffer, 0, n);
                    try { await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false); }
                    catch (IOException ex) { throw new WorkFolderException(ex.Message, ex); }
                    quiet.CancelAfter(TimeSpan.FromSeconds(30));
                }
            }
            var hash = BrickWeb.Hex(sha.GetHashAndReset());
            OnDisk(() => { Place(temp, hash, size); return 0; });
            return new Fetched
            {
                Final = at.AbsoluteUri, Sha256 = hash, Size = size,
                Type = WebTypes.Settle(answer.Content.Headers.ContentType?.MediaType, at.AbsolutePath),
                Charset = answer.Content.Headers.ContentType?.CharSet,
            };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Gives a finished file its name, the hash of its contents. Two addresses often send the same file at the same moment, and
    /// Windows refuses to replace a file somebody is replacing or reading: so one at a time, and never over a good copy.
    /// </summary>
    private void Place(string temp, string hash, long size)
    {
        var to = PathOf(hash);
        lock (_placed)
        {
            if (_placed.Contains(hash) || Holds(to, hash, size)) File.Delete(temp);
            else File.Move(temp, to, true);
            _placed.Add(hash);
        }
    }

    private static bool Holds(string path, string hash, long size)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != size) return false;
        using var file = File.OpenRead(path);
        return BrickWeb.Hex(SHA256.HashData(file)) == hash;
    }

    private static T OnDisk<T>(Func<T> act)
    {
        try { return act(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new WorkFolderException(ex.Message, ex); }
    }

    /// <summary>Puts contents made here (a rendered page, a rewritten file) into the work folder; gives their hash.</summary>
    public async Task<(string Sha256, long Size)> KeepAsync(byte[] b, CancellationToken ct)
    {
        var hash = BrickWeb.Hex(SHA256.HashData(b));
        var to = PathOf(hash);
        if (!File.Exists(to) || new FileInfo(to).Length != b.Length)
        {
            var temp = Path.Combine(_folder, $"{Interlocked.Increment(ref _temp)}.part");
            await File.WriteAllBytesAsync(temp, b, ct).ConfigureAwait(false);
            Place(temp, hash, b.Length);
        }
        return (hash, b.Length);
    }

    public void Dispose() => _http.Dispose();
}
