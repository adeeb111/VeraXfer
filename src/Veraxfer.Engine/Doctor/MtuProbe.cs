using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Veraxfer.Engine.Doctor;

public sealed record MtuResult(int? Mtu, string Text);

/// <summary>
/// The largest packet that reaches a server without being split: pings with "don't fragment" set,
/// halving the gap each time. A path smaller than 1500 (a VPN, a tunnel, some satellite and mobile
/// links) can make big transfers stall when the "packet too big" messages are blocked on the way.
/// No admin rights needed.
/// </summary>
public static class MtuProbe
{
    private const int Header = 28; /* IPv4 20 + ICMP 8 */

    public static async Task<MtuResult> FindAsync(string host, CancellationToken ct)
    {
        IPAddress? target;
        try { target = (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false)).FirstOrDefault(); }
        catch (SocketException) { return new(null, $"Couldn't look up {host}."); }
        if (target == null) return new(null, $"{host} has no IPv4 address to test.");

        using var ping = new Ping();
        async Task<bool> Fits(int payload)
        {
            /* Two tries: one lost reply must not shrink the answer. */
            for (var i = 0; i < 2; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var reply = await ping.SendPingAsync(target, TimeSpan.FromSeconds(2), new byte[payload], new PingOptions(64, dontFragment: true), ct).ConfigureAwait(false);
                    if (reply.Status == IPStatus.Success) return true;
                    if (reply.Status == IPStatus.PacketTooBig) return false;
                }
                catch (PingException) { return false; }
            }
            return false;
        }

        if (!await Fits(64).ConfigureAwait(false))
            return new(null, $"{host} doesn't answer ping, so the packet size can't be tested from here.");
        if (await Fits(1500 - Header).ConfigureAwait(false))
            return new(1500, "Full-size packets (1500) get through. Packet size is not the problem.");
        int low = 64, high = 1500 - Header;
        while (high - low > 1)
        {
            var mid = (low + high) / 2;
            if (await Fits(mid).ConfigureAwait(false)) low = mid; else high = mid;
        }
        var mtu = low + Header;
        return new(mtu, $"The path to {host} only carries packets up to {mtu} bytes (normal is 1500). If big transfers stall, " +
                        $"lower this PC's MTU to {mtu} or ask the network owner (VPN, tunnel or satellite link).");
    }
}
