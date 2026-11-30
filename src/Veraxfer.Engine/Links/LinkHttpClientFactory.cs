using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Adeebo.NetCore;

namespace Veraxfer.Engine.Links;

/// <summary>
/// One HttpClient per link. Every connection it opens is bound to the link's local
/// address and forced out that interface with IP_UNICAST_IF / IPV6_UNICAST_IF
/// (no admin rights needed). Segments use HTTP/1.1 so each one gets its own TCP
/// connection; HTTP/2 would multiplex them onto one.
/// </summary>
public sealed class LinkHttpClientFactory : IDisposable
{
    private const int IpUnicastIf = 31;   /* IP_UNICAST_IF (IPPROTO_IP) */
    private const int Ipv6UnicastIf = 31; /* IPV6_UNICAST_IF (IPPROTO_IPV6) */

    private readonly ConcurrentDictionary<string, HttpClient> _clients = new();

    /// <summary>Raised for each new connection so the Doctor can read TCP stats and the remote IP.</summary>
    public event Action<LinkInfo, Socket, PhaseTimings>? ConnectionOpened;

    public HttpClient For(LinkInfo? link) =>
        _clients.GetOrAdd(link?.Id ?? "default", _ => Create(link));

    private HttpClient Create(LinkInfo? link)
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 32,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.None, /* byte ranges must stay raw */
            AllowAutoRedirect = false, /* redirects are followed by hand so auth headers never leak across origins */
            UseCookies = false,
        };
        if (link != null)
            handler.ConnectCallback = (ctx, ct) => ConnectBoundAsync(link, ctx, ct);

        return new HttpClient(handler)
        {
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = Timeout.InfiniteTimeSpan, /* per-request timeouts are set by callers */
        };
    }

    private async ValueTask<Stream> ConnectBoundAsync(LinkInfo link, SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var timings = new PhaseTimings();
        var dnsClock = PhaseClock.Start();
        var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct).ConfigureAwait(false);
        timings.Dns = dnsClock.Elapsed;

        Exception? last = null;
        foreach (var address in addresses)
        {
            var isV4 = address.AddressFamily == AddressFamily.InterNetwork;
            var local = isV4 ? link.LocalV4 : link.LocalV6;
            if (local == null) continue; /* this link has no address in that family */

            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                socket.Bind(new IPEndPoint(local, 0));
                ForceInterface(socket, isV4, isV4 ? link.InterfaceIndexV4 : link.InterfaceIndexV6);

                var tcpClock = PhaseClock.Start();
                await socket.ConnectAsync(new IPEndPoint(address, ctx.DnsEndPoint.Port), ct).ConfigureAwait(false);
                timings.TcpConnect = tcpClock.Elapsed;
                timings.RemoteAddress = address.ToString();

                ConnectionOpened?.Invoke(link, socket, timings);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                socket.Dispose();
                last = ex;
                if (ex is OperationCanceledException) throw;
            }
        }
        /* Always a reason: either the last connection error, or that this link has no address
           in the family the server uses (an IPv6-only server over an IPv4-only link, say). */
        throw last != null
            ? new HttpRequestException($"Could not connect over {link.Name}: {last.Message}", last)
            : new HttpRequestException($"Could not connect over {link.Name}: it has no address of the kind the server uses (IPv4/IPv6).");
    }

    /// <summary>Raised when a connection could not be forced onto its link's interface (index, reason).</summary>
    public static event Action<int, string>? InterfaceNotForced;

    private static void ForceInterface(Socket socket, bool isV4, int index)
    {
        if (index < 0 || !OperatingSystem.IsWindows()) return;
        try
        {
            if (isV4)
            {
                // IPv4 expects the interface index in network byte order.
                var value = BinaryPrimitives.ReverseEndianness(index);
                socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IpUnicastIf, value);
            }
            else
            {
                socket.SetSocketOption(SocketOptionLevel.IPv6, (SocketOptionName)Ipv6UnicastIf, index);
            }
        }
        catch (SocketException ex)
        {
            /* Binding to the local address still applies, but Windows may route elsewhere: say so. */
            InterfaceNotForced?.Invoke(index, ex.Message);
        }
    }

    public void Dispose()
    {
        foreach (var c in _clients.Values) c.Dispose();
        _clients.Clear();
    }
}
