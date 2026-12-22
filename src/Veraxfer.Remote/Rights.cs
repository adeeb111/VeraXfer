using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Veraxfer.Remote;

/// <summary>What one PC may do here, chosen on this PC and changed only here. Seeing the screen comes with being allowed at all.</summary>
/// <param name="Control">Mouse and keyboard.</param>
/// <param name="Paste">Put what is copied there into this PC's clipboard.</param>
/// <param name="Copy">Get what it copies here itself.</param>
/// <param name="Files">"none", "folder" (the downloads folder and nothing outside it) or "all".</param>
/// <param name="Unwatched">Transfers go on when its window with the screen is closed.</param>
/// <param name="Network">"none", "devices" (SSH, Telnet, FTP on private addresses) or "any".</param>
/// <param name="Screens">Every screen of this PC, not just the main one. A PC allowed before this existed doesn't have it.</param>
internal sealed record Rights(bool Control, bool Paste, bool Copy, string Files, bool Unwatched, string Network, bool Screens = false)
{
    public static readonly Rights Look = new(false, false, false, "none", false, "none");
    public static readonly Rights Everything = new(true, true, true, "all", true, "any", true);

    /// <summary>Anything unknown means no.</summary>
    public Rights Strict() => this with { Files = Files is "folder" or "all" ? Files : "none", Network = Network is "devices" or "any" ? Network : "none" };
}

/// <summary>Something this PC doesn't allow, in words for the other side.</summary>
internal sealed class NotAllowedException(string message) : Exception(message);

/// <summary>Which addresses may be reached from this PC for another one, and who may reach this PC.</summary>
internal sealed class Reach(bool ownToo = false)
{
    private readonly object _lock = new();
    /// <summary>Data ports an FTP server announced to a PC: each opens once, for a few seconds.</summary>
    private readonly List<(FtpWatch Owner, string Device, IPAddress Server, int Port, DateTime Until)> _announced = new();
    /// <summary>FTP servers a PC is signed in to over an encrypted line, whose announcements can't be read here.</summary>
    private readonly List<(string Device, IPAddress Server)> _unseen = new();
    internal static readonly TimeSpan DataFor = TimeSpan.FromSeconds(15);

    private static IPAddress Plain(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    /// <summary>Addresses used inside homes, offices, labs and VPNs, never on the internet.</summary>
    internal static bool IsPrivate(IPAddress a)
    {
        a = Plain(a);
        var b = a.GetAddressBytes();
        return a.AddressFamily == AddressFamily.InterNetwork
            ? b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] is >= 64 and < 128)
            : (b[0] & 0xfe) == 0xfc;
    }

    private static bool IsLinkLocal(IPAddress a) { a = Plain(a); var b = a.GetAddressBytes(); return a.IsIPv6LinkLocal || (b.Length == 4 && b[0] == 169 && b[1] == 254); }

    /// <summary>
    /// Nobody from the internet, even if a router is ever set up to let them through. A PC whose own IPv4 address is a public
    /// one is on a company network that uses such addresses inside; there the difference can't be told, and the firewall
    /// decides. IPv6 has no such excuse: a global address comes in only from the same network as one of this PC's own.
    /// </summary>
    internal static bool MayKnock(IPAddress from, IPAddress to) => MayKnock(from, to, OnLink());

    /// <param name="onLink">The networks this PC is on, as prefixes of its own IPv6 addresses.</param>
    internal static bool MayKnock(IPAddress from, IPAddress to, IEnumerable<(IPAddress Prefix, int Length)> onLink)
    {
        from = Plain(from);
        if (IPAddress.IsLoopback(from) || IsPrivate(from) || IsLinkLocal(from)) return true;
        if (from.AddressFamily == AddressFamily.InterNetworkV6) return onLink.Any(n => Within(from, n.Prefix, n.Length));
        return !(IsPrivate(to) || IsLinkLocal(to) || IPAddress.IsLoopback(Plain(to)));
    }

    /// <summary>This PC's own global IPv6 networks. Anything wider than /48 is no single network, so it counts for nothing.</summary>
    private static List<(IPAddress Prefix, int Length)> OnLink() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(u => u.Address.AddressFamily == AddressFamily.InterNetworkV6 && !u.Address.IsIPv6LinkLocal && u.PrefixLength is >= 48 and <= 128)
            .Select(u => (u.Address, u.PrefixLength)).ToList();

    internal static bool Within(IPAddress a, IPAddress prefix, int length)
    {
        if (a.AddressFamily != prefix.AddressFamily) return false;
        var (x, y) = (a.GetAddressBytes(), prefix.GetAddressBytes());
        if (length < 0 || length > x.Length * 8) return false;
        for (var i = 0; i < length / 8; i++) if (x[i] != y[i]) return false;
        var rest = length % 8;
        return rest == 0 || ((x[length / 8] ^ y[length / 8]) & (0xff << (8 - rest))) == 0;
    }

    private static bool IsOwn(IPAddress a) => IPAddress.IsLoopback(a) || NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(u => u.Address.Equals(a));

    /// <summary>The address to connect to. It is looked up once and connected to as it is, so a name can't lead elsewhere a moment later.</summary>
    public async Task<IPAddress> FindAsync(Device d, string host, int port, CancellationToken ct)
    {
        var level = d.May.Network;
        if (level is not ("devices" or "any")) throw new NotAllowedException("That PC doesn't let this one reach routers and servers behind it. Change it there, under Remote.");
        IPAddress a;
        try { a = Plain(IPAddress.TryParse(host, out var given) ? given : (await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false)).OrderBy(x => x.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).First()); }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException) { throw new TerminalException($"{host} isn't known on that PC."); }
        /* Programs that only listen to their own PC trust whoever reaches them: never a way in from outside. */
        if (!ownToo && IsOwn(a)) throw new NotAllowedException("That address is the PC itself.");
        if (a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any) || a.Equals(IPAddress.Broadcast) || a.IsIPv6Multicast || (a.GetAddressBytes() is { Length: 4 } m && m[0] >= 224) || IsLinkLocal(a)) throw new NotAllowedException("That address can't be reached from there.");
        if (level == "any") return a;
        if (!IsPrivate(a) && !(ownToo && IPAddress.IsLoopback(a))) throw new NotAllowedException("That PC only lets this one reach private addresses. Change it there, under Remote.");
        var data = port >= 1024 && TakeData(d.Id, a, port);
        if (port is not (21 or 22 or 23 or 990) && !data) throw new NotAllowedException($"That PC only lets this one use SSH, Telnet and FTP, not port {port}. Change it there, under Remote.");
        return a;
    }

    private bool TakeData(string device, IPAddress server, int port)
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            _announced.RemoveAll(x => x.Until < now);
            var i = _announced.FindIndex(x => x.Device == device && x.Server.Equals(server) && x.Port == port);
            if (i >= 0) { _announced.RemoveAt(i); return true; }
            return _unseen.Contains((device, server));
        }
    }

    /// <summary>
    /// Watches what an FTP server says on its control line, to open only the data port it announces. Null for anything but
    /// FTP. Over FTPS the announcements are encrypted: then any port from 1024 on that server is open while signed in.
    /// </summary>
    public FtpWatch? Ftp(Device d, IPAddress server, int port) => port switch
    {
        21 => new FtpWatch(this, d.Id, server),
        990 => new FtpWatch(this, d.Id, server) { Encrypted = true },
        _ => null,
    };

    /// <summary>The server's side of one FTP control line. Disposing it closes whatever it opened.</summary>
    internal sealed class FtpWatch : IDisposable
    {
        private readonly Reach _reach;
        private readonly string _device;
        private readonly IPAddress _server;
        private readonly byte[] _line = new byte[512];
        private int _n;
        private bool _encrypted, _over;

        internal FtpWatch(Reach reach, string device, IPAddress server) => (_reach, _device, _server) = (reach, device, server);

        public bool Encrypted
        {
            get => _encrypted;
            init { if (value) Hide(); }
        }

        private void Hide()
        {
            lock (_reach._lock) if (!_encrypted && !_over) { _encrypted = true; _reach._unseen.Add((_device, _server)); }
        }

        /// <summary>Bytes the server sent, in order.</summary>
        public void Heard(ReadOnlySpan<byte> b)
        {
            if (_encrypted) return;
            foreach (var x in b)
            {
                if (x != (byte)'\n') { if (_n < _line.Length) _line[_n++] = x; continue; }
                var line = System.Text.Encoding.ASCII.GetString(_line, 0, _n).TrimEnd('\r');
                _n = 0;
                /* "234": the line is encrypted from here on (AUTH TLS). */
                if (line.StartsWith("234", StringComparison.Ordinal)) { Hide(); return; }
                if (DataPort(line) is { } p)
                    lock (_reach._lock) if (!_over && _reach._announced.Count < 64) _reach._announced.Add((this, _device, _server, p, DateTime.UtcNow + DataFor));
            }
        }

        /// <summary>The port in "227 Entering Passive Mode (h1,h2,h3,h4,p1,p2)" or "229 Entering Extended Passive Mode (|||port|)".</summary>
        internal static int? DataPort(string line)
        {
            var open = line.IndexOf('(', StringComparison.Ordinal);
            var close = open < 0 ? -1 : line.IndexOf(')', open);
            if (line.Length < 5 || line[3] != ' ' || close < 0) return null;
            var inside = line[(open + 1)..close];
            static bool Num(string s, int most, out int n) => int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out n) && n <= most;
            int port;
            if (line.StartsWith("227", StringComparison.Ordinal))
            {
                var parts = inside.Split(',');
                if (parts.Length != 6 || !parts.All(x => Num(x.Trim(), 255, out _))) return null;
                port = int.Parse(parts[4].Trim(), System.Globalization.CultureInfo.InvariantCulture) * 256 + int.Parse(parts[5].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (line.StartsWith("229", StringComparison.Ordinal))
            {
                var parts = inside.Length > 0 ? inside.Split(inside[0]) : Array.Empty<string>();
                if (parts is not ["", "", "", var p, ""] || !Num(p, 65535, out port)) return null;
            }
            else return null;
            return port is >= 1024 and <= 65535 ? port : null;
        }

        public void Dispose()
        {
            lock (_reach._lock)
            {
                if (_over) return;
                _over = true;
                if (_encrypted) _reach._unseen.Remove((_device, _server));
                _reach._announced.RemoveAll(x => x.Owner == this);
            }
        }
    }
}
