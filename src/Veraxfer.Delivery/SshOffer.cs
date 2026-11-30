using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace Veraxfer.Delivery;

/// <summary>
/// What an SSH server offers, read from its first (unencrypted) KEXINIT message, so a failed
/// negotiation can say exactly which part had nothing in common. Reading it sends no credentials
/// and stops before any key exchange.
/// </summary>
public sealed record SshOffer(string Banner, IReadOnlyList<string> KeyExchange, IReadOnlyList<string> HostKeys,
    IReadOnlyList<string> Ciphers, IReadOnlyList<string> Macs)
{
    private const int MaxPacket = 35_000;

    /// <summary>Connects, reads the server's offer and hangs up. Null when it cannot be read in time.</summary>
    public static SshOffer? TryRead(string host, int port, TimeSpan timeout)
    {
        try
        {
            using var tcp = new TcpClient { ReceiveTimeout = (int)timeout.TotalMilliseconds, SendTimeout = (int)timeout.TotalMilliseconds };
            if (!tcp.ConnectAsync(host, port).Wait(timeout)) return null;
            using var stream = tcp.GetStream();
            stream.Write("SSH-2.0-VeraXfer_check\r\n"u8);
            /* The server may send other lines before its version line (RFC 4253 4.2). */
            string? banner = null;
            for (var i = 0; i < 20 && banner == null; i++)
            {
                var line = ReadLine(stream);
                if (line == null) return null;
                if (line.StartsWith("SSH-", StringComparison.Ordinal)) banner = line;
            }
            if (banner == null) return null;
            return Parse(banner, ReadPacket(stream));
        }
        catch (Exception ex) when (ex is IOException or SocketException or AggregateException or InvalidDataException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>The KEXINIT payload (message 20, a 16-byte cookie, then name-lists).</summary>
    public static SshOffer Parse(string banner, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 17 || payload[0] != 20) throw new InvalidDataException("Not a KEXINIT message.");
        var at = 17;
        var lists = new List<IReadOnlyList<string>>();
        for (var i = 0; i < 6; i++)
        {
            if (at + 4 > payload.Length) throw new InvalidDataException("Short KEXINIT.");
            var len = (int)BinaryPrimitives.ReadUInt32BigEndian(payload[at..]);
            at += 4;
            if (len < 0 || at + len > payload.Length) throw new InvalidDataException("Bad name-list.");
            lists.Add(Encoding.ASCII.GetString(payload.Slice(at, len)).Split(',', StringSplitOptions.RemoveEmptyEntries));
            at += len;
        }
        /* kex, host key, cipher client→server, cipher server→client, MAC client→server, MAC server→client */
        return new SshOffer(banner, lists[0], lists[1], lists[2], lists[4]);
    }

    /// <summary>Which parts have nothing in common with VeraXfer's strong set, in words; null if every part has a match.</summary>
    public string? Explain()
    {
        var gaps = new List<string>();
        void Check(string what, IReadOnlyList<string> offered, HashSet<string> ours)
        {
            if (!offered.Any(ours.Contains)) gaps.Add($"{what}: server offers only {string.Join(", ", offered.Take(4))}{(offered.Count > 4 ? ", …" : "")}");
        }
        Check("key exchange", KeyExchange, SshAlgorithms.KeyExchange);
        Check("host key", HostKeys, SshAlgorithms.HostKeys);
        Check("cipher", Ciphers, SshAlgorithms.Ciphers);
        /* AEAD ciphers (GCM, ChaCha20) carry their own MAC: the MAC list does not matter then. */
        if (!Ciphers.Any(c => c.Contains("gcm", StringComparison.Ordinal) || c.StartsWith("chacha20", StringComparison.Ordinal)))
            Check("MAC", Macs, SshAlgorithms.Macs);
        return gaps.Count == 0 ? null : string.Join("; ", gaps);
    }

    private static string? ReadLine(Stream s)
    {
        var bytes = new List<byte>();
        while (bytes.Count < 256)
        {
            var b = s.ReadByte();
            if (b < 0) return null;
            if (b == '\n') return Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd('\r');
            bytes.Add((byte)b);
        }
        return null;
    }

    private static byte[] ReadPacket(Stream s)
    {
        var head = new byte[5];
        s.ReadExactly(head);
        var length = (int)BinaryPrimitives.ReadUInt32BigEndian(head);
        if (length < 2 || length > MaxPacket) throw new InvalidDataException("Bad packet length.");
        var rest = new byte[length - 1];
        s.ReadExactly(rest);
        var padding = head[4];
        if (padding >= rest.Length) throw new InvalidDataException("Bad padding.");
        return rest[..^padding];
    }
}
