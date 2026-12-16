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
internal sealed record Rights(bool Control, bool Paste, bool Copy, string Files, bool Unwatched, string Network)
{
    public static readonly Rights Look = new(false, false, false, "none", false, "none");
    public static readonly Rights Everything = new(true, true, true, "all", true, "any");

    /// <summary>Anything unknown means no.</summary>
    public Rights Strict() => this with { Files = Files is "folder" or "all" ? Files : "none", Network = Network is "devices" or "any" ? Network : "none" };
}

/// <summary>Something this PC doesn't allow, in words for the other side.</summary>
internal sealed class NotAllowedException(string message) : Exception(message);

/// <summary>Which addresses may be reached from this PC for another one, and who may reach this PC.</summary>
internal sealed class Reach(bool ownToo = false)
{
    private readonly object _lock = new();
    /// <summary>FTP servers a PC is signed in to now: their data comes over other ports, which are open only for that long.</summary>
    private readonly List<(string Device, IPAddress Server)> _ftp = new();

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
    /// Nobody from the internet, even if a router is ever set up to let them through. A PC whose own address is a public one
    /// is on a company network that uses such addresses inside; there the difference can't be told, and the firewall decides.
    /// </summary>
    internal static bool MayKnock(IPAddress from, IPAddress to) => IPAddress.IsLoopback(Plain(from)) || IsPrivate(from) || IsLinkLocal(from) || !(IsPrivate(to) || IsLinkLocal(to) || IPAddress.IsLoopback(Plain(to)));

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
        bool data;
        lock (_lock) data = port >= 1024 && _ftp.Contains((d.Id, a));
        if (port is not (21 or 22 or 23 or 990) && !data) throw new NotAllowedException($"That PC only lets this one use SSH, Telnet and FTP, not port {port}. Change it there, under Remote.");
        return a;
    }

    /// <summary>Remembers a sign-in to an FTP server until the result is disposed.</summary>
    public IDisposable? Ftp(Device d, IPAddress server, int port)
    {
        if (port is not (21 or 990)) return null;
        lock (_lock) _ftp.Add((d.Id, server));
        return new Until(() => { lock (_lock) _ftp.Remove((d.Id, server)); });
    }

    private sealed class Until(Action over) : IDisposable
    {
        private Action? _over = over;
        public void Dispose() => Interlocked.Exchange(ref _over, null)?.Invoke();
    }
}
