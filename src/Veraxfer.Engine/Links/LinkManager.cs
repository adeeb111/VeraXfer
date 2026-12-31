using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Veraxfer.Engine.Links;

public enum LinkKind { Ethernet, WiFi, Cellular, Other }

/// <summary>One usable network link: an up interface with a gateway and a unicast address.</summary>
public sealed record LinkInfo(
    string Id,
    string Name,
    LinkKind Kind,
    int InterfaceIndexV4,
    int InterfaceIndexV6,
    IPAddress? LocalV4,
    IPAddress? LocalV6,
    bool LooksMetered)
{
    /// <summary>The adapter's reported speed in bits per second (for Wi-Fi the radio rate, an upper bound).</summary>
    public long SpeedBps { get; init; }

    /// <summary>A lane that uses Windows' own route instead of being pinned to an interface (a mirror on the default route).</summary>
    public bool Unbound { get; init; }

    public override string ToString() => $"{Name} ({Kind}{(LooksMetered ? ", metered" : "")})";
}

/// <summary>
/// Finds links and applies the consent rule: a metered link is never used
/// until the user allows it for that link. Auto mode chooses only among allowed links.
/// </summary>
public sealed class LinkManager
{
    private readonly HashSet<string> _meteredAllowed = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public event EventHandler? LinksChanged;

    /// <summary>When a cable is plugged in, use only wired links (keeps Wi-Fi and mobile free).</summary>
    public bool PreferWired { get; set; }

    public LinkManager()
    {
        NetworkChange.NetworkAddressChanged += (_, _) => LinksChanged?.Invoke(this, EventArgs.Empty);
        NetworkChange.NetworkAvailabilityChanged += (_, _) => LinksChanged?.Invoke(this, EventArgs.Empty);
    }

    public void AllowMetered(string linkId, bool allowed)
    {
        lock (_gate)
        {
            if (allowed) _meteredAllowed.Add(linkId); else _meteredAllowed.Remove(linkId);
        }
        LinksChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyCollection<string> AllowedMetered
    {
        get { lock (_gate) return _meteredAllowed.ToList(); }
    }

    public bool IsAllowed(LinkInfo link)
    {
        if (!link.LooksMetered) return true;
        lock (_gate) return _meteredAllowed.Contains(link.Id);
    }

    public IReadOnlyList<LinkInfo> Discover()
    {
        var result = new List<LinkInfo>();
        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return result; }
        foreach (var nic in nics)
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); } catch (NetworkInformationException) { continue; }
            if (props.GatewayAddresses.Count == 0) continue; /* no route out, not a link */

            IPAddress? v4 = null, v6 = null;
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork && v4 == null) v4 = ua.Address;
                else if (ua.Address.AddressFamily == AddressFamily.InterNetworkV6 && v6 == null
                         && !ua.Address.IsIPv6LinkLocal) v6 = ua.Address;
            }
            if (v4 == null && v6 == null) continue;

            int idx4 = -1, idx6 = -1;
            try { idx4 = props.GetIPv4Properties()?.Index ?? -1; } catch (NetworkInformationException) { }
            try { idx6 = props.GetIPv6Properties()?.Index ?? -1; } catch (NetworkInformationException) { }

            var kind = nic.NetworkInterfaceType switch
            {
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => LinkKind.Ethernet,
                NetworkInterfaceType.Wireless80211 => LinkKind.WiFi,
                NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => LinkKind.Cellular,
                _ => LinkKind.Other,
            };
            // Phone tethering over USB usually shows as Ethernet with an "NDIS"/"Mobile" style name.
            var name = nic.Name;
            var looksTether = nic.Description.Contains("Remote NDIS", StringComparison.OrdinalIgnoreCase)
                              || nic.Description.Contains("Mobile", StringComparison.OrdinalIgnoreCase);
            if (looksTether) kind = LinkKind.Cellular;

            // TODO(spike): replace the heuristic with Windows ConnectionCost (NetworkCostType) per interface.
            var metered = kind == LinkKind.Cellular;
            long speed;
            try { speed = nic.Speed; } catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { speed = 0; }
            /* Linux says 4294967295 Mb/s where it doesn't know (Wi-Fi, virtual cards). */
            if (speed >= 4_000_000_000_000_000) speed = 0;
            result.Add(new LinkInfo(nic.Id, name, kind, idx4, idx6, v4, v6, metered) { SpeedBps = Math.Max(0, speed) });
        }
        return result;
    }

    public IReadOnlyList<LinkInfo> AllowedLinks() => Discover().Where(IsAllowed).ToList();
}
