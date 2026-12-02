using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Veraxfer.Engine.Serve;

/// <summary>One file offered by the lab server: served by its name only, read-only.</summary>
public sealed record SharedFile(string Name, string Path, long Size, string Sha256)
{
    public static SharedFile From(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("The file is gone.", path);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"{info.Name} is a link; choose the real file.");
        using var s = info.OpenRead();
        return new SharedFile(info.Name, info.FullName, info.Length, Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant());
    }
}

/// <summary>One fetch, for the log: who, what, how much, and whether it finished.</summary>
public sealed record ServedFetch(DateTime Time, string Client, string Protocol, string Name, long Bytes, bool Complete, string Sha256, string? Problem = null);

public sealed record ServeOptions
{
    /// <summary>The one address to listen on (an adapter's IP). Never "any".</summary>
    public required IPAddress Address { get; init; }
    public bool Tftp { get; init; } = true;
    public int TftpPort { get; init; } = 69;
    public bool Http { get; init; } = true;
    public int HttpPort { get; init; } = 8080;
    /// <summary>The server stops by itself after this long.</summary>
    public TimeSpan Duration { get; init; } = TimeSpan.FromHours(1);
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(8);
}

/// <summary>
/// A small read-only TFTP and HTTP server for lab work (routers and switches fetching images and configs).
/// Off until started; listens on one chosen address; stops by itself; serves only the files you chose, by
/// exact name, never a path; never accepts uploads. Every fetch is logged with the file's SHA-256.
/// </summary>
public sealed class FileServer : IAsyncDisposable
{
    public const int MaxFiles = 200;
    private const int MaxHttpClients = 16;
    private const int MaxTftpTransfers = 32;

    private readonly Dictionary<string, SharedFile> _files;
    private readonly ServeOptions _options;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _loops = new();
    private UdpClient? _tftp;
    private TcpListener? _http;
    private int _httpClients, _tftpTransfers;

    public event Action<ServedFetch>? Fetched;
    public DateTime StopsAt { get; }
    public bool Running => !_stop.IsCancellationRequested;
    public int TftpPort { get; private set; }
    public int HttpPort { get; private set; }
    public IReadOnlyCollection<SharedFile> Files => _files.Values;

    private FileServer(IEnumerable<SharedFile> files, ServeOptions options)
    {
        _options = options;
        _files = new Dictionary<string, SharedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            if (!SafeName(f.Name)) throw new ArgumentException($"{f.Name} can't be served: rename it without slashes or control characters.");
            if (!_files.TryAdd(f.Name, f)) throw new ArgumentException($"Two files are called {f.Name}. Rename one.");
        }
        StopsAt = DateTime.Now + options.Duration;
    }

    public static FileServer Start(IEnumerable<SharedFile> files, ServeOptions options)
    {
        var list = files.ToList();
        if (list.Count == 0) throw new ArgumentException("Choose at least one file to serve.");
        if (list.Count > MaxFiles) throw new ArgumentException($"At most {MaxFiles} files.");
        if (IPAddress.Any.Equals(options.Address) || IPAddress.IPv6Any.Equals(options.Address))
            throw new ArgumentException("Choose one network adapter, not all of them.");
        if (options.Duration <= TimeSpan.Zero || options.Duration > ServeOptions.MaxDuration)
            throw new ArgumentException($"Run it for at most {ServeOptions.MaxDuration.TotalHours:0} hours.");
        if (!options.Tftp && !options.Http) throw new ArgumentException("Turn on TFTP, HTTP or both.");

        var server = new FileServer(list, options);
        try
        {
            if (options.Tftp)
            {
                server._tftp = new UdpClient(new IPEndPoint(options.Address, options.TftpPort));
                server.TftpPort = ((IPEndPoint)server._tftp.Client.LocalEndPoint!).Port;
                server._loops.Add(server.TftpLoopAsync());
            }
            if (options.Http)
            {
                server._http = new TcpListener(options.Address, options.HttpPort);
                server._http.Start();
                server.HttpPort = ((IPEndPoint)server._http.LocalEndpoint).Port;
                server._loops.Add(server.HttpLoopAsync());
            }
        }
        catch
        {
            server._stop.Cancel();
            server._tftp?.Dispose();
            server._http?.Stop();
            throw;
        }
        server._stop.CancelAfter(options.Duration);
        server._stop.Token.Register(() => { server._tftp?.Dispose(); server._http?.Stop(); });
        return server;
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _stop.Cancel();
        try { await Task.WhenAll(_loops).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
        _stop.Dispose();
    }

    /// <summary>A single name: no folders, no "..", no control characters.</summary>
    public static bool SafeName(string name) =>
        name.Length is > 0 and <= 255 && name != "." && name != ".."
        && name.IndexOfAny(new[] { '/', '\\', ':' }) < 0 && !name.Any(char.IsControl);

    private SharedFile? Find(string requested)
    {
        var name = requested.TrimStart('/');
        if (!SafeName(name)) return null;
        return _files.TryGetValue(name, out var f) ? f : null;
    }

    private void Log(ServedFetch f)
    {
        /* A logging problem never stops serving. */
        try { Fetched?.Invoke(f); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
    }

    // ---- TFTP (RFC 1350, options RFC 2347-2349), read requests only ---------------------------

    private const ushort RRQ = 1, WRQ = 2, DATA = 3, ACK = 4, ERROR = 5, OACK = 6;

    private async Task TftpLoopAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _tftp!.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            var request = TftpRequest.Parse(r.Buffer);
            if (request == null) continue;
            if (request.Opcode == WRQ)
            {
                await ReplyErrorAsync(_tftp!, r.RemoteEndPoint, 2, "This server is read-only").ConfigureAwait(false);
                Log(new ServedFetch(DateTime.Now, r.RemoteEndPoint.Address.ToString(), "TFTP", request.File, 0, false, "", "Upload refused"));
                continue;
            }
            var file = Find(request.File);
            if (file == null)
            {
                await ReplyErrorAsync(_tftp!, r.RemoteEndPoint, 1, "File not found").ConfigureAwait(false);
                Log(new ServedFetch(DateTime.Now, r.RemoteEndPoint.Address.ToString(), "TFTP", request.File, 0, false, "", "Not shared"));
                continue;
            }
            if (Interlocked.Increment(ref _tftpTransfers) > MaxTftpTransfers)
            {
                Interlocked.Decrement(ref _tftpTransfers);
                await ReplyErrorAsync(_tftp!, r.RemoteEndPoint, 0, "Busy, try again").ConfigureAwait(false);
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await SendTftpAsync(file, request, r.RemoteEndPoint, ct).ConfigureAwait(false); }
                finally { Interlocked.Decrement(ref _tftpTransfers); }
            }, CancellationToken.None);
        }
    }

    private static async Task ReplyErrorAsync(UdpClient socket, IPEndPoint to, ushort code, string message)
    {
        try { await socket.SendAsync(TftpPacket.Error(code, message), to).ConfigureAwait(false); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
    }

    private async Task SendTftpAsync(SharedFile file, TftpRequest request, IPEndPoint client, CancellationToken ct)
    {
        long sent = 0;
        var complete = false;
        string? problem = null;
        /* Each transfer gets its own port on the same address (the TFTP "TID"). */
        using var socket = new UdpClient(new IPEndPoint(_options.Address, 0));
        try
        {
            await using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
            if (stream.Length != file.Size) throw new IOException("The file changed after it was shared.");
            var blockSize = 512;
            var accepted = new List<(string, string)>();
            if (request.Options.TryGetValue("blksize", out var b) && int.TryParse(b, out var size) && size >= 8)
            {
                blockSize = Math.Min(size, 1468);
                accepted.Add(("blksize", blockSize.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
            if (request.Options.ContainsKey("tsize")) accepted.Add(("tsize", file.Size.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (request.Options.TryGetValue("timeout", out var t) && int.TryParse(t, out var seconds) && seconds is >= 1 and <= 255)
                accepted.Add(("timeout", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            var wait = TimeSpan.FromSeconds(accepted.Any(a => a.Item1 == "timeout") ? int.Parse(request.Options["timeout"], System.Globalization.CultureInfo.InvariantCulture) : 2);

            if (accepted.Count > 0)
            {
                /* Option acknowledgement, answered with ACK 0. */
                if (!await ExchangeAsync(socket, client, TftpPacket.OptionAck(accepted), 0, wait, ct).ConfigureAwait(false))
                { problem = "No answer"; return; }
            }

            var buffer = new byte[blockSize];
            ushort block = 1;
            while (true)
            {
                var read = await ReadFullAsync(stream, buffer, ct).ConfigureAwait(false);
                if (!await ExchangeAsync(socket, client, TftpPacket.Data(block, buffer.AsSpan(0, read)), block, wait, ct).ConfigureAwait(false))
                { problem = "No answer"; return; }
                sent += read;
                if (read < blockSize) { complete = true; return; }
                /* Past 65535 blocks the number wraps to 0, as most clients expect. */
                block = unchecked((ushort)(block + 1));
            }
        }
        catch (OperationCanceledException) { problem = "Server stopped"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SocketException)
        {
            problem = ex.Message;
            await ReplyErrorAsync(socket, client, 0, "Read error").ConfigureAwait(false);
        }
        finally
        {
            Log(new ServedFetch(DateTime.Now, client.Address.ToString(), "TFTP", file.Name, sent, complete, file.Sha256, problem));
        }
    }

    /// <summary>Sends a packet and waits for its ACK from the same client, resending up to 5 times.</summary>
    private static async Task<bool> ExchangeAsync(UdpClient socket, IPEndPoint client, byte[] packet, ushort expectAck, TimeSpan wait, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            await socket.SendAsync(packet, client, ct).ConfigureAwait(false);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(wait);
            try
            {
                while (true)
                {
                    var r = await socket.ReceiveAsync(timer.Token).ConfigureAwait(false);
                    /* Packets from anyone else are ignored (RFC 1350: wrong TID). */
                    if (!r.RemoteEndPoint.Equals(client) || r.Buffer.Length < 4) continue;
                    var op = BinaryPrimitives.ReadUInt16BigEndian(r.Buffer);
                    if (op == ERROR) return false;
                    if (op == ACK && BinaryPrimitives.ReadUInt16BigEndian(r.Buffer.AsSpan(2)) == expectAck) return true;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        return false;
    }

    private static async Task<int> ReadFullAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    // ---- HTTP: GET and HEAD of shared names, nothing else -------------------------------------

    private async Task HttpLoopAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _http!.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException) { return; }
            if (Interlocked.Increment(ref _httpClients) > MaxHttpClients)
            {
                Interlocked.Decrement(ref _httpClients);
                client.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await ServeHttpAsync(client, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
                finally { Interlocked.Decrement(ref _httpClients); client.Dispose(); }
            }, CancellationToken.None);
        }
    }

    private async Task ServeHttpAsync(TcpClient client, CancellationToken ct)
    {
        var who = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
        await using var net = client.GetStream();
        using var headerTimer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerTimer.CancelAfter(TimeSpan.FromSeconds(10));
        var head = await HttpRequestHead.ReadAsync(net, headerTimer.Token).ConfigureAwait(false);
        if (head == null) { await HttpReplyAsync(net, 400, "Bad Request", ct).ConfigureAwait(false); return; }
        if (head.Method is not ("GET" or "HEAD"))
        {
            await HttpReplyAsync(net, 405, "Read-only server", ct, "Allow: GET, HEAD\r\n").ConfigureAwait(false);
            Log(new ServedFetch(DateTime.Now, who, "HTTP", head.Path, 0, false, "", $"{head.Method} refused"));
            return;
        }
        if (head.Path == "/")
        {
            var page = new StringBuilder("<!doctype html><meta charset=utf-8><title>VeraXfer</title><ul>");
            foreach (var f in _files.Values.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                page.Append("<li><a href=\"/").Append(Uri.EscapeDataString(f.Name)).Append("\">").Append(WebUtility.HtmlEncode(f.Name))
                    .Append("</a> ").Append(f.Size).Append(" bytes, SHA-256 ").Append(f.Sha256).Append("</li>");
            page.Append("</ul>");
            var body = Encoding.UTF8.GetBytes(page.ToString());
            await WriteAsync(net, $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n", ct).ConfigureAwait(false);
            if (head.Method == "GET") await net.WriteAsync(body, ct).ConfigureAwait(false);
            return;
        }
        var file = Find(Uri.UnescapeDataString(head.Path));
        if (file == null)
        {
            await HttpReplyAsync(net, 404, "Not shared", ct).ConfigureAwait(false);
            Log(new ServedFetch(DateTime.Now, who, "HTTP", head.Path, 0, false, "", "Not shared"));
            return;
        }
        long sent = 0;
        var complete = false;
        string? problem = null;
        try
        {
            await using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
            if (stream.Length != file.Size) throw new IOException("The file changed after it was shared.");
            await WriteAsync(net, "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\n" +
                                  $"Content-Length: {file.Size}\r\nContent-Disposition: attachment; filename=\"{Ascii(file.Name)}\"\r\n" +
                                  $"Digest: sha-256={Convert.ToBase64String(Convert.FromHexString(file.Sha256))}\r\nConnection: close\r\n\r\n", ct).ConfigureAwait(false);
            if (head.Method == "HEAD") { complete = true; return; }
            var buffer = new byte[1 << 16];
            int n;
            while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await net.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                sent += n;
            }
            complete = sent == file.Size;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            problem = ex is OperationCanceledException ? "Server stopped" : ex.Message;
        }
        finally
        {
            if (head.Method == "GET" || problem != null)
                Log(new ServedFetch(DateTime.Now, who, "HTTP", file.Name, sent, complete, file.Sha256, problem));
        }
    }

    private static string Ascii(string name) => new(name.Select(c => c is >= ' ' and < (char)127 and not '"' and not '\\' ? c : '_').ToArray());

    private static Task WriteAsync(Stream s, string text, CancellationToken ct) => s.WriteAsync(Encoding.ASCII.GetBytes(text), ct).AsTask();

    private static async Task HttpReplyAsync(Stream s, int code, string text, CancellationToken ct, string extra = "")
    {
        var body = Encoding.UTF8.GetBytes(text + "\n");
        await WriteAsync(s, $"HTTP/1.1 {code} {text}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\n{extra}Connection: close\r\n\r\n", ct).ConfigureAwait(false);
        await s.WriteAsync(body, ct).ConfigureAwait(false);
    }
}

/// <summary>A TFTP read or write request: file name, mode, options.</summary>
public sealed record TftpRequest(ushort Opcode, string File, string Mode, IReadOnlyDictionary<string, string> Options)
{
    public static TftpRequest? Parse(byte[] packet)
    {
        if (packet.Length < 4 || packet.Length > 1024) return null;
        var op = BinaryPrimitives.ReadUInt16BigEndian(packet);
        if (op is not (1 or 2)) return null;
        var parts = new List<string>();
        var start = 2;
        for (var i = 2; i < packet.Length; i++)
        {
            if (packet[i] != 0) continue;
            parts.Add(Encoding.ASCII.GetString(packet, start, i - start));
            start = i + 1;
        }
        if (parts.Count < 2) return null;
        var mode = parts[1].ToLowerInvariant();
        if (mode is not ("octet" or "netascii")) return null;
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 2; i + 1 < parts.Count; i += 2) options[parts[i].ToLowerInvariant()] = parts[i + 1];
        return new TftpRequest(op, parts[0], mode, options);
    }
}

public static class TftpPacket
{
    public static byte[] Data(ushort block, ReadOnlySpan<byte> data)
    {
        var p = new byte[4 + data.Length];
        BinaryPrimitives.WriteUInt16BigEndian(p, 3);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), block);
        data.CopyTo(p.AsSpan(4));
        return p;
    }

    public static byte[] Error(ushort code, string message)
    {
        var text = Encoding.ASCII.GetBytes(message);
        var p = new byte[5 + text.Length];
        BinaryPrimitives.WriteUInt16BigEndian(p, 5);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), code);
        text.CopyTo(p, 4);
        return p;
    }

    public static byte[] OptionAck(IEnumerable<(string Name, string Value)> options)
    {
        using var m = new MemoryStream();
        m.WriteByte(0);
        m.WriteByte(6);
        foreach (var (name, value) in options)
        {
            var n = Encoding.ASCII.GetBytes(name);
            m.Write(n);
            m.WriteByte(0);
            var v = Encoding.ASCII.GetBytes(value);
            m.Write(v);
            m.WriteByte(0);
        }
        return m.ToArray();
    }
}

/// <summary>The request line of an HTTP request; headers are read and ignored, capped at 8 KB.</summary>
public sealed record HttpRequestHead(string Method, string Path)
{
    public static async Task<HttpRequestHead?> ReadAsync(Stream s, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0) return null;
            total += n;
            var text = Encoding.ASCII.GetString(buffer, 0, total);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) continue;
            var line = text[..text.IndexOf("\r\n", StringComparison.Ordinal)].Split(' ');
            if (line.Length != 3 || !line[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || !line[1].StartsWith('/')) return null;
            var path = line[1];
            var q = path.IndexOf('?');
            if (q >= 0) path = path[..q];
            return new HttpRequestHead(line[0], path);
        }
        return null;
    }
}
