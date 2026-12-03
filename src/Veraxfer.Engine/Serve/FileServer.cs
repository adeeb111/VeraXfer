using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Veraxfer.Engine.Serve;

/// <summary>One file offered by the lab server: served by its name only, read-only.</summary>
public sealed record SharedFile(string Name, string Path, long Size, string Sha256, DateTime ModifiedUtc = default)
{
    public static SharedFile From(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("The file is gone.", path);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"{info.Name} is a link; choose the real file.");
        using var s = info.OpenRead();
        return new SharedFile(info.Name, info.FullName, info.Length, Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant(), info.LastWriteTimeUtc);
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
    /// <summary>Only these devices (addresses or ranges like 192.168.50.0/24) may fetch; empty: any device on the serving adapter's own subnet.</summary>
    public IReadOnlyList<IPNetwork> AllowedClients { get; init; } = Array.Empty<IPNetwork>();

    /// <summary>"192.168.50.21, 192.168.50.0/28" into ranges; a bad entry is reported, never skipped.</summary>
    public static List<IPNetwork> ParseClients(string text)
    {
        var list = new List<IPNetwork>();
        foreach (var part in text.Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            list.Add(ParseOne(part) ?? throw new ArgumentException($"\"{part}\" isn't an address or a range like 192.168.50.0/24."));
        return list;
    }

    /// <summary>
    /// One address or range. "192.168.50.1/24" means its network (192.168.50.0/24); a zone ("%5") is dropped; an
    /// IPv4 address written as IPv6 (::ffff:10.0.0.1) is read as IPv4, the way fetching devices are compared.
    /// </summary>
    private static IPNetwork? ParseOne(string part)
    {
        var slash = part.IndexOf('/');
        var addressText = slash >= 0 ? part[..slash] : part;
        var zone = addressText.IndexOf('%');
        if (zone >= 0) addressText = addressText[..zone];
        if (!IPAddress.TryParse(addressText, out var address)) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var max = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var prefix = max;
        if (slash >= 0 && (!int.TryParse(part[(slash + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out prefix) || prefix > max)) return null;
        /* ScopeId exists only for IPv6 (reading it on an IPv4 address throws). */
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0) address = new IPAddress(address.GetAddressBytes());
        var bytes = address.GetAddressBytes();
        for (var bit = prefix; bit < bytes.Length * 8; bit++) bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        return new IPNetwork(new IPAddress(bytes), prefix);
    }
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
    /* Each file stays open from Start to Stop, shared for reading only: nobody can change, replace or delete it while it
       is served, and every fetch reads exactly the bytes whose SHA-256 the log shows. */
    private readonly Dictionary<string, Microsoft.Win32.SafeHandles.SafeFileHandle> _handles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _perClient = new();
    private readonly Dictionary<string, DateTime> _lastRefusal = new();
    private const int MaxPerClient = 4;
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
            foreach (var f in list)
            {
                var info = new FileInfo(f.Path);
                if (!info.Exists) throw new ArgumentException($"{f.Name} is gone. Remove it from the list.");
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new ArgumentException($"{f.Name} is now a link. Add the real file again.");
                var handle = File.OpenHandle(f.Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
                server._handles[f.Name] = handle;
                /* Checked on the open file: anything changed since it was added (and hashed) is refused, not served under the old hash. */
                if (RandomAccess.GetLength(handle) != f.Size || (f.ModifiedUtc != default && File.GetLastWriteTimeUtc(f.Path) != f.ModifiedUtc))
                    throw new ArgumentException($"{f.Name} changed after it was added. Remove it and add it again.");
            }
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
            foreach (var h in server._handles.Values) h.Dispose();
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
        /* Transfers still finishing read from the handles; give them a moment to see the stop before closing them. */
        for (var i = 0; i < 50 && (Volatile.Read(ref _httpClients) > 0 || Volatile.Read(ref _tftpTransfers) > 0); i++) await Task.Delay(100).ConfigureAwait(false);
        foreach (var h in _handles.Values) h.Dispose();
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

    /// <summary>
    /// Refusals are logged at most once per client and reason every 10 seconds: a flood of bad or forged packets can't
    /// keep the app busy drawing log lines.
    /// </summary>
    private void Refused(ServedFetch f)
    {
        var key = f.Client + "|" + f.Problem;
        lock (_lastRefusal)
        {
            var now = DateTime.UtcNow;
            if (_lastRefusal.TryGetValue(key, out var last) && now - last < TimeSpan.FromSeconds(10)) return;
            if (_lastRefusal.Count > 4096) _lastRefusal.Clear();
            _lastRefusal[key] = now;
        }
        Log(f);
    }

    /// <summary>One more transfer for this client, unless it already has <see cref="MaxPerClient"/>.</summary>
    private bool TakeSlot(IPAddress client)
    {
        var key = client.ToString();
        lock (_perClient)
        {
            var n = _perClient.GetValueOrDefault(key);
            if (n >= MaxPerClient) return false;
            _perClient[key] = n + 1;
            return true;
        }
    }

    private void GiveSlot(IPAddress client)
    {
        var key = client.ToString();
        lock (_perClient)
        {
            if (_perClient.TryGetValue(key, out var n) && n > 1) _perClient[key] = n - 1;
            else _perClient.Remove(key);
        }
    }

    private void Log(ServedFetch f)
    {
        /* A logging problem never stops serving. */
        try { Fetched?.Invoke(f); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
    }

    // ---- TFTP (RFC 1350, options RFC 2347-2349), read requests only ---------------------------

    private const ushort RRQ = 1, WRQ = 2, DATA = 3, ACK = 4, ERROR = 5, OACK = 6;

    /// <summary>True when this device may fetch: on the allow list, or (with no list) on the serving adapter's own network.</summary>
    private bool Allowed(IPAddress client)
    {
        var a = client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client;
        var list = _options.AllowedClients.Count > 0 ? _options.AllowedClients : _ownNetwork ??= OwnNetwork(_options.Address);
        return list.Any(n => n.Contains(a));
    }

    private IReadOnlyList<IPNetwork>? _ownNetwork;

    /// <summary>
    /// "Any device on this network" really means this adapter's subnet (192.168.50.0/24, say), never every address a
    /// router can bring here. Loopback serves only this PC; an address no adapter has yet allows just itself.
    /// </summary>
    public static IReadOnlyList<IPNetwork> OwnNetwork(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return new[] { new IPNetwork(address.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Parse("127.0.0.0") : IPAddress.IPv6Loopback, address.AddressFamily == AddressFamily.InterNetwork ? 8 : 128) };
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    if (u.Address.Equals(address))
                    {
                        var bytes = address.GetAddressBytes();
                        for (var bit = u.PrefixLength; bit < bytes.Length * 8; bit++) bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
                        return new[] { new IPNetwork(new IPAddress(bytes), u.PrefixLength) };
                    }
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { }
        return new[] { new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128) };
    }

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
            /* UDP's sender address can be forged, so for TFTP the list decides where data may go, not who asked:
               a forged request makes the file go to the allowed device, never to whoever forged it. With at most
               two unanswered tries and a few transfers per address, a forged request can't turn into a flood. */
            if (!Allowed(r.RemoteEndPoint.Address))
            {
                await ReplyErrorAsync(_tftp!, r.RemoteEndPoint, 2, "Not allowed").ConfigureAwait(false);
                Refused(new ServedFetch(DateTime.Now, r.RemoteEndPoint.Address.ToString(), "TFTP", request.File, 0, false, "", "Not on the allowed list"));
                continue;
            }
            if (request.Opcode == WRQ)
            {
                await ReplyErrorAsync(_tftp!, r.RemoteEndPoint, 2, "This server is read-only").ConfigureAwait(false);
                Refused(new ServedFetch(DateTime.Now, r.RemoteEndPoint.Address.ToString(), "TFTP", request.File, 0, false, "", "Upload refused"));
                continue;
            }
            var file = Find(request.File);
            if (file == null)
            {
                await ReplyErrorAsync(_tftp!, r.RemoteEndPoint, 1, "File not found").ConfigureAwait(false);
                Refused(new ServedFetch(DateTime.Now, r.RemoteEndPoint.Address.ToString(), "TFTP", request.File, 0, false, "", "Not shared"));
                continue;
            }
            /* A few transfers per address: forged requests can't take every slot or turn the server into a traffic amplifier. */
            if (!TakeSlot(r.RemoteEndPoint.Address)) continue;
            if (Interlocked.Increment(ref _tftpTransfers) > MaxTftpTransfers)
            {
                Interlocked.Decrement(ref _tftpTransfers);
                GiveSlot(r.RemoteEndPoint.Address);
                await ReplyErrorAsync(_tftp!, r.RemoteEndPoint, 0, "Busy, try again").ConfigureAwait(false);
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await SendTftpAsync(file, request, r.RemoteEndPoint, ct).ConfigureAwait(false); }
                finally
                {
                    Interlocked.Decrement(ref _tftpTransfers);
                    GiveSlot(r.RemoteEndPoint.Address);
                }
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
            var handle = _handles[file.Name];
            long offset = 0;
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

            /* Until the client has answered once, a request may be forged: only 2 tries, so a fake source gets little traffic. */
            if (accepted.Count > 0)
            {
                /* Option acknowledgement, answered with ACK 0. */
                /* The asked-for timeout counts only once the client has answered: a forged request can't hold a slot for minutes. */
                if (!await ExchangeAsync(socket, client, TftpPacket.OptionAck(accepted), 0, Min(wait, FirstAnswerWait), ct, tries: 2).ConfigureAwait(false))
                { problem = "No answer"; return; }
            }

            var buffer = new byte[blockSize];
            ushort block = 1;
            var answered = accepted.Count > 0;
            while (true)
            {
                var read = await ReadFullAsync(handle, offset, buffer, ct).ConfigureAwait(false);
                if (!await ExchangeAsync(socket, client, TftpPacket.Data(block, buffer.AsSpan(0, read)), block, answered ? wait : Min(wait, FirstAnswerWait), ct, tries: answered ? 6 : 2).ConfigureAwait(false))
                { problem = "No answer"; return; }
                answered = true;
                offset += read;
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

    private static readonly TimeSpan FirstAnswerWait = TimeSpan.FromSeconds(3);
    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>Sends a packet and waits for its ACK from the same client, resending up to 5 times.</summary>
    private static async Task<bool> ExchangeAsync(UdpClient socket, IPEndPoint client, byte[] packet, ushort expectAck, TimeSpan wait, CancellationToken ct, int tries = 6)
    {
        for (var attempt = 0; attempt < tries; attempt++)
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

    private static async Task<int> ReadFullAsync(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long offset, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await RandomAccess.ReadAsync(handle, buffer.AsMemory(total), offset + total, ct).ConfigureAwait(false);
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
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException) { return; }
            catch (SocketException) when (!ct.IsCancellationRequested)
            {
                /* One failed accept (a reset before it was taken, a short buffer shortage) doesn't end serving. */
                await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
                continue;
            }
            catch (SocketException) { return; }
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
        var address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
        var who = address?.ToString() ?? "?";
        if (address == null || !Allowed(address))
        {
            /* Closed without reading anything: a device that isn't allowed learns nothing about what is served. */
            Refused(new ServedFetch(DateTime.Now, who, "HTTP", "", 0, false, "", "Not on the allowed list"));
            return;
        }
        if (!TakeSlot(address)) return;
        try { await ServeAllowedAsync(client, address, who, ct).ConfigureAwait(false); }
        finally { GiveSlot(address); }
    }

    private async Task ServeAllowedAsync(TcpClient client, IPAddress address, string who, CancellationToken ct)
    {
        await using var net = client.GetStream();
        using var headerTimer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerTimer.CancelAfter(TimeSpan.FromSeconds(10));
        var head = await HttpRequestHead.ReadAsync(net, headerTimer.Token).ConfigureAwait(false);
        if (head == null) { await HttpReplyAsync(net, 400, "Bad Request", ct).ConfigureAwait(false); return; }
        if (head.Method is not ("GET" or "HEAD"))
        {
            await HttpReplyAsync(net, 405, "Read-only server", ct, "Allow: GET, HEAD\r\n").ConfigureAwait(false);
            Refused(new ServedFetch(DateTime.Now, who, "HTTP", head.Path, 0, false, "", $"{head.Method} refused"));
            await CloseGentlyAsync(client, net).ConfigureAwait(false);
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
            Refused(new ServedFetch(DateTime.Now, who, "HTTP", head.Path, 0, false, "", "Not shared"));
            return;
        }
        long sent = 0;
        var complete = false;
        string? problem = null;
        try
        {
            var handle = _handles[file.Name];
            await WriteAsync(net, "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\n" +
                                  $"Content-Length: {file.Size}\r\nContent-Disposition: attachment; filename=\"{Ascii(file.Name)}\"\r\n" +
                                  $"Digest: sha-256={Convert.ToBase64String(Convert.FromHexString(file.Sha256))}\r\nConnection: close\r\n\r\n", ct).ConfigureAwait(false);
            if (head.Method == "HEAD") { complete = true; return; }
            var buffer = new byte[1 << 16];
            int n;
            while ((n = await RandomAccess.ReadAsync(handle, buffer, sent, ct).ConfigureAwait(false)) > 0)
            {
                /* A client that stops reading for 60 seconds gives its slot back. */
                using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
                write.CancelAfter(TimeSpan.FromSeconds(60));
                await net.WriteAsync(buffer.AsMemory(0, n), write.Token).ConfigureAwait(false);
                sent += n;
            }
            complete = sent == file.Size;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            problem = ex is OperationCanceledException ? (ct.IsCancellationRequested ? "Server stopped" : "The device stopped reading") : ex.Message;
        }
        finally
        {
            if (head.Method == "GET" || problem != null)
                Log(new ServedFetch(DateTime.Now, who, "HTTP", file.Name, sent, complete, file.Sha256, problem));
        }
    }

    /// <summary>
    /// After a refusal: says "done sending", then reads and drops what the client still sends (an upload's body,
    /// up to 64 KB or one second), so the connection closes cleanly and the client reads the answer instead of a reset.
    /// </summary>
    private static async Task CloseGentlyAsync(TcpClient client, NetworkStream net)
    {
        try
        {
            client.Client.Shutdown(SocketShutdown.Send);
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var buffer = new byte[8192];
            for (var total = 0; total < 64 * 1024;)
            {
                var n = await net.ReadAsync(buffer, drain.Token).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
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
