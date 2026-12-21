using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Veraxfer.Remote;

/// <summary>A request whose headers were read. Its body, if any, is still on its way.</summary>
internal sealed record Request(string Method, string Path, string Query, Dictionary<string, string> Headers, long Length, Stream Wire, byte[] Early)
{
    public string? this[string name] => Headers.GetValueOrDefault(name);

    public string? Asked(string name) => Query.Split('&').Where(q => q.StartsWith(name + "=", StringComparison.Ordinal)).Select(q => Uri.UnescapeDataString(q[(name.Length + 1)..])).FirstOrDefault();

    /// <summary>A small body, whole; null when it is larger than expected or cut short.</summary>
    public async Task<byte[]?> SmallAsync(CancellationToken ct)
    {
        if (Length > 65536) return null;
        using var ms = new MemoryStream();
        return await CopyAsync(ms, null, ct).ConfigureAwait(false) ? ms.ToArray() : null;
    }

    /// <summary>Copies exactly the body. False when the sender left before the end.</summary>
    public async Task<bool> CopyAsync(Stream to, IncrementalHash? hash, CancellationToken ct)
    {
        var first = (int)Math.Min(Length, Early.Length);
        hash?.AppendData(Early, 0, first);
        await to.WriteAsync(Early.AsMemory(0, first), ct).ConfigureAwait(false);
        var left = Length - first;
        var b = new byte[128 * 1024];
        while (left > 0)
        {
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quiet.CancelAfter(TimeSpan.FromSeconds(60));
            var n = await Wire.ReadAsync(b.AsMemory(0, (int)Math.Min(left, b.Length)), quiet.Token).ConfigureAwait(false);
            if (n == 0) return false;
            hash?.AppendData(b, 0, n);
            await to.WriteAsync(b.AsMemory(0, n), ct).ConfigureAwait(false);
            left -= n;
        }
        return true;
    }
}

/// <summary>
/// As little of HTTP as two programs of ours and one page need. The page is served on this PC's own loopback address only.
/// Between PCs the same requests travel inside the encrypted line.
/// </summary>
internal static class Web
{
    private const int MostHeaders = 16 * 1024;

    /// <summary>One request, or null when it isn't one. Anything unusual is refused rather than guessed at.</summary>
    public static async Task<Request?> ReadAsync(Stream s, CancellationToken ct)
    {
        var b = new byte[MostHeaders];
        var n = 0;
        int end;
        while ((end = b.AsSpan(0, n).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (n == b.Length) return null;
            var got = await s.ReadAsync(b.AsMemory(n), ct).ConfigureAwait(false);
            if (got == 0) return null;
            n += got;
        }
        var lines = Encoding.Latin1.GetString(b, 0, end).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || first[2] is not ("HTTP/1.1" or "HTTP/1.0") || !(first[1].StartsWith('/') || (first[0] == "CONNECT" && first[1].Contains(':', StringComparison.Ordinal)))) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines.Skip(1))
        {
            var colon = l.IndexOf(':', StringComparison.Ordinal);
            /* A header given twice, or folded, is how two programs are made to read one request differently. */
            if (colon <= 0 || l[0] is ' ' or '\t' || l[colon - 1] is ' ' or '\t' || !headers.TryAdd(l[..colon], l[(colon + 1)..].Trim())) return null;
        }
        if (headers.ContainsKey("Transfer-Encoding")) return null;
        var length = 0L;
        if (headers.TryGetValue("Content-Length", out var said) && (!long.TryParse(said, System.Globalization.NumberStyles.None, null, out length) || length < 0)) return null;
        var parts = first[1].Split('?', 2);
        return new Request(first[0], parts[0], parts.Length > 1 ? parts[1] : "", headers, length, s, b[(end + 4)..n]);
    }

    public const string OwnPage = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' blob: data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    public static Task HeadAsync(Stream s, int code, string type, long? length, CancellationToken ct, string? more = null, string policy = OwnPage) =>
        s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {(HttpStatusCode)code}\r\nContent-Type: {type}\r\n{(length is { } l ? $"Content-Length: {l}\r\n" : "")}Connection: close\r\nCache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nReferrer-Policy: no-referrer\r\nCross-Origin-Resource-Policy: same-origin\r\nCross-Origin-Opener-Policy: same-origin\r\n" +
            $"Content-Security-Policy: {policy}\r\n{(more != null ? more + "\r\n" : "")}\r\n"), ct).AsTask();

    public static async Task ReplyAsync(Stream s, int code, string type, byte[] body, CancellationToken ct, string? more = null, string policy = OwnPage)
    {
        await HeadAsync(s, code, type, body.Length, ct, more, policy).ConfigureAwait(false);
        await s.WriteAsync(body, ct).ConfigureAwait(false);
    }

    /// <summary>Answers a browser asking for a WebSocket. The SHA-1 here is the protocol's fixed handshake, not security.</summary>
    public static async Task<bool> UpgradeAsync(Stream s, Request r, string? protocol, CancellationToken ct)
    {
        if (r["Upgrade"]?.Equals("websocket", StringComparison.OrdinalIgnoreCase) != true || r["Sec-WebSocket-Version"] != "13" || r["Sec-WebSocket-Key"] is not { Length: 24 } key) return false;
#pragma warning disable CA5350 /* RFC 6455 names SHA-1 for this reply; it protects nothing. */
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
#pragma warning restore CA5350
        await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n{(protocol != null ? $"Sec-WebSocket-Protocol: {protocol}\r\n" : "")}\r\n"), ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>For other PCs, on the one network you chose (null: on all of them). Nothing is answered before the line is encrypted.</summary>
    public static TcpListener ListenToOthers(IPAddress? on, int port)
    {
        var l = new TcpListener(on ?? IPAddress.IPv6Any, port) { ExclusiveAddressUse = true };
        if (on == null) l.Server.DualMode = true;
        l.Start(16);
        return l;
    }

    /// <summary>The start of an answer: its number, and whatever already came after it.</summary>
    public static async Task<(int Code, byte[] Early)> HeadOfAnswerAsync(Stream s, CancellationToken ct)
    {
        var b = new byte[MostHeaders];
        var n = 0;
        while (true)
        {
            var got = await s.ReadAsync(b.AsMemory(n), ct).ConfigureAwait(false);
            if (got == 0) throw new IOException("No answer.");
            n += got;
            if (b.AsSpan(0, n).IndexOf("\r\n\r\n"u8) is var end and >= 0)
                return (end > 12 && int.TryParse(Encoding.ASCII.GetString(b, 9, 3), System.Globalization.NumberStyles.None, null, out var code) ? code : 0, b[(end + 4)..n]);
            if (n == b.Length) throw new IOException("Not an answer.");
        }
    }

    public static TcpListener Listen()
    {
        var l = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        l.Start(16);
        return l;
    }

    /// <summary>Takes visitors until stopped, each on its own, at most 48 at a time.</summary>
    public static async Task ServeAsync(TcpListener listener, Func<NetworkStream, CancellationToken, Task> serve, CancellationToken ct)
    {
        using var room = new SemaphoreSlim(48);
        while (!ct.IsCancellationRequested)
        {
            var c = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            if (!room.Wait(0, CancellationToken.None)) { c.Dispose(); continue; }
            _ = Task.Run(async () =>
            {
                try { using (c) { c.NoDelay = true; await serve(c.GetStream(), ct).ConfigureAwait(false); await Wire.LeaveAsync(c.Client).ConfigureAwait(false); } }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or System.Net.WebSockets.WebSocketException or ObjectDisposedException
                                               or System.Text.Json.JsonException or UnauthorizedAccessException or HttpRequestException or System.Security.Authentication.AuthenticationException
                                               or System.ComponentModel.Win32Exception or FormatException or ArgumentException) { }
                finally { try { room.Release(); } catch (ObjectDisposedException) { } }
            }, CancellationToken.None);
        }
    }

    private static readonly Dictionary<string, string> Types = new(StringComparer.Ordinal) { [".html"] = "text/html; charset=utf-8", [".js"] = "text/javascript; charset=utf-8", [".css"] = "text/css; charset=utf-8" };

    /// <summary>One of the page's own files, built into the program.</summary>
    public static async Task<bool> FileAsync(Stream s, string name, CancellationToken ct, string policy = OwnPage)
    {
        await using var f = typeof(Web).Assembly.GetManifestResourceStream("web." + name);
        if (f == null) return false;
        using var ms = new MemoryStream();
        await f.CopyToAsync(ms, ct).ConfigureAwait(false);
        await ReplyAsync(s, 200, Types[Path.GetExtension(name)], ms.ToArray(), ct, null, policy).ConfigureAwait(false);
        return true;
    }
}
