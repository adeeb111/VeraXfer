using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace Veraxfer.Remote;

/// <summary>A PC on this network with remote control turned on. Only a hint of where it is: its certificate says who it is.</summary>
internal sealed record Found(string Id, string Name, string Address);

/// <summary>Finds PCs by calling out on the local network. A PC answers only while its remote control is on.</summary>
internal static class Nearby
{
    /* Longer than any answer, so nobody can use this PC to send others more than they sent here. */
    private static readonly byte[] Call = "VeraXfer, who is here? 1"u8.ToArray().Concat(new byte[400]).ToArray();

    public static async Task AnswerAsync(UdpClient u, string id, string name, int port, CancellationToken ct)
    {
        var answer = JsonSerializer.SerializeToUtf8Bytes(new { vx = 1, id, name = Host.CleanName(name), port });
        /* Which of this PC's addresses was called: the same rule as for connecting decides who is answered. */
        u.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
        var b = new byte[Call.Length + 1];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var m = await u.Client.ReceiveMessageFromAsync(b, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
                if (m.RemoteEndPoint is not IPEndPoint from || !b.AsSpan(0, m.ReceivedBytes).SequenceEqual(Call)) continue;
                var to = m.PacketInformation.Address is { } a && !a.Equals(IPAddress.Any) ? a : IPAddress.Loopback;
                if (!Reach.MayKnock(from.Address, to)) continue;
                await u.SendAsync(answer, from, ct).ConfigureAwait(false);
                await Task.Delay(20, ct).ConfigureAwait(false);
            }
            /* Windows reports here that an earlier answer found nobody. */
            catch (SocketException) { }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
        }
    }

    /// <summary>This PC's own addresses, the ones that lead somewhere first.</summary>
    public static IReadOnlyList<UnicastIPAddressInformation> Own() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => n.GetIPProperties()).OrderByDescending(p => p.GatewayAddresses.Count)
            .SelectMany(p => p.UnicastAddresses).Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).ToList();

    private static IPEndPoint Everybody(UnicastIPAddressInformation a)
    {
        byte[] ip = a.Address.GetAddressBytes(), mask = a.IPv4Mask.GetAddressBytes();
        return new IPEndPoint(new IPAddress(ip.Select((b, i) => (byte)(b | ~mask[i])).ToArray()), Secure.Port);
    }

    public static Task<IReadOnlyList<Found>> FindAsync(CancellationToken ct)
    {
        var own = Own();
        return FindAsync(own.Select(a => (a.Address, Everybody(a))).ToList(), own.Select(a => a.Address).ToHashSet(), ct);
    }

    internal static async Task<IReadOnlyList<Found>> FindAsync(IReadOnlyList<(IPAddress From, IPEndPoint To)> ways, IReadOnlySet<IPAddress> not, CancellationToken ct)
    {
        var all = await Task.WhenAll(ways.Select(w => AskAsync(w.From, w.To, not, ct))).ConfigureAwait(false);
        return all.SelectMany(x => x).DistinctBy(f => f.Id).Take(100).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task<List<Found>> AskAsync(IPAddress from, IPEndPoint to, IReadOnlySet<IPAddress> not, CancellationToken ct)
    {
        var found = new List<Found>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(700);
        try
        {
            using var u = new UdpClient(new IPEndPoint(from, 0)) { EnableBroadcast = true };
            await u.SendAsync(Call, to, limit.Token).ConfigureAwait(false);
            while (found.Count < 100)
            {
                var m = await u.ReceiveAsync(limit.Token).ConfigureAwait(false);
                if (!not.Contains(m.RemoteEndPoint.Address) && Read(m.Buffer, m.RemoteEndPoint.Address) is { } f) found.Add(f);
            }
        }
        catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !ct.IsCancellationRequested)) { }
        return found;
    }

    /// <summary>Anybody on the network can send an answer, so only its shape is trusted.</summary>
    internal static Found? Read(byte[] answer, IPAddress from)
    {
        try
        {
            using var d = JsonDocument.Parse(answer);
            var o = d.RootElement;
            var id = o.GetProperty("id").GetString();
            var port = o.GetProperty("port").GetInt32();
            if (id is not { Length: 64 } || !id.All(char.IsAsciiHexDigitUpper) || port is < 1 or > 65535) return null;
            return new Found(id, Host.CleanName(o.GetProperty("name").GetString()), port == Secure.Port ? from.ToString() : $"{from}:{port}");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }
}
