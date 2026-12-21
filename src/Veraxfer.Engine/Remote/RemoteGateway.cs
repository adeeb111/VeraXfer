using Veraxfer.Engine.Delivery;

namespace Veraxfer.Engine.Remote;

/// <summary>A proxy on this PC, with the sign-in that only VeraXfer knows.</summary>
public sealed record ProxyRoute(string Host, int Port, string User, string Password);

/// <summary>
/// The way to your other PCs, for transfers. VeraXfer.exe --remote holds the encrypted lines and the keys to them; the
/// engine reaches a PC, or a router behind one, through it on this PC's loopback address. Started when first needed.
/// </summary>
public sealed class RemoteGateway
{
    private readonly RemoteLink _link;
    private readonly Action _start;

    public RemoteGateway(RemoteLink link, Action start) => (_link, _start) = (link, start);

    /// <summary>Its address and the word that opens it.</summary>
    public async Task<(Uri Address, string Word)> ReadyAsync(CancellationToken ct)
    {
        for (var i = 0; !_link.On; i++)
        {
            if (!_link.Starting)
            {
                /* Tried already and it gave up: say why instead of starting it over and over. */
                if (i > 0) throw new IOException(_link.Why.Length > 0 ? _link.Why : "Remote control didn't start.");
                _start();
            }
            if (i > 300) throw new IOException("Remote control didn't start.");
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        var u = new Uri(_link.Address);
        return (new Uri(u.GetLeftPart(UriPartial.Authority)), u.Fragment.TrimStart('#'));
    }

    /// <summary>For the SSH and FTP libraries: the proxy that comes out at the PC this server is behind. Null: go direct. Waits, so never on the window's thread.</summary>
    public ProxyRoute? RouteFor(DestinationProfile p)
    {
        if (p.ViaPc == null) return null;
        var (at, word) = ReadyAsync(CancellationToken.None).GetAwaiter().GetResult();
        return new ProxyRoute(at.Host, at.Port, p.ViaPc, word);
    }
}
