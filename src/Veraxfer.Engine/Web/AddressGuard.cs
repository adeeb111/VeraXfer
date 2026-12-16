using System.Net;
using System.Net.Sockets;

namespace Veraxfer.Engine.Web;

/// <summary>
/// Keeps a capture on the public internet. A page can name any address it likes, so without this a website could have
/// VeraXfer fetch a router's page or a file from the company network and put it in the file you send on.
/// </summary>
public static class AddressGuard
{
    private static readonly string[] LocalEndings = { ".localhost", ".local", ".internal", ".lan", ".home.arpa" };

    public static bool IsPublic(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        var b = a.GetAddressBytes();
        if (a.AddressFamily == AddressFamily.InterNetwork)
            return !(b[0] is 0 or 10 or 127 or >= 224
                     || (b[0] == 100 && b[1] is >= 64 and < 128)
                     || (b[0] == 169 && b[1] == 254)
                     || (b[0] == 172 && b[1] is >= 16 and < 32)
                     || (b[0] == 192 && (b[1] == 168 || (b[1] == 0 && b[2] is 0 or 2)))
                     || (b[0] == 198 && (b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100)))
                     || (b[0] == 203 && b[1] == 0 && b[2] == 113));
        /* 64:ff9b::/96 reaches the IPv4 address in its last four bytes (NAT64). */
        if (b[0] == 0 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b.AsSpan(4, 8).IndexOfAnyExcept((byte)0) < 0) return IsPublic(new IPAddress(b.AsSpan(12)));
        /* 2002::/16 carries an IPv4 address too (6to4). */
        if (b[0] == 0x20 && b[1] == 0x02) return IsPublic(new IPAddress(b.AsSpan(2, 4)));
        /* Only global unicast (2000::/3), without Teredo and the documentation range. */
        return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x01 && ((b[2] == 0 && b[3] == 0) || (b[2] == 0x0d && b[3] == 0xb8)));
    }

    /// <summary>
    /// A name that can only mean this PC or the local network. Checked before every request, because behind a company
    /// proxy it is the proxy that looks the name up.
    /// </summary>
    public static bool IsLocalName(string host)
    {
        host = host.Trim('[', ']').TrimEnd('.');
        if (IPAddress.TryParse(host, out var ip)) return !IsPublic(ip);
        return !host.Contains('.', StringComparison.Ordinal)
               || LocalEndings.Any(s => host.EndsWith(s, StringComparison.OrdinalIgnoreCase));
    }
}
