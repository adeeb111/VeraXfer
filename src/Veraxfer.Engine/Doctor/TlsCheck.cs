using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Veraxfer.Engine.Doctor;

/// <summary>
/// Why a secure (https) connection failed, in words. It repeats the handshake on its own
/// connection and reads what Windows objected to. It never relaxes the check: the transfer itself
/// still refuses the connection; this only names the reason.
/// </summary>
public static class TlsCheck
{
    /// <summary>True when the failure came from the TLS handshake (certificate or version), anywhere in the chain.</summary>
    public static bool IsTlsFailure(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is AuthenticationException) return true;
        return false;
    }

    /// <summary>A plain explanation, or null when it cannot tell (no direct route, or the handshake now works).</summary>
    public static async Task<string?> ExplainAsync(Uri url, CancellationToken ct)
    {
        if (url.Scheme != Uri.UriSchemeHttps) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        X509Certificate2? cert = null;
        var errors = SslPolicyErrors.None;
        var status = Array.Empty<X509ChainStatus>();
        var sawCertificate = false;
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(url.IdnHost, url.Port, timeout.Token).ConfigureAwait(false);
            using var ssl = new SslStream(tcp.GetStream(), false, (_, c, chain, e) =>
            {
                /* Records what Windows decided, and keeps its decision: anything but None is refused. */
                sawCertificate = true;
                if (c != null) cert = new X509Certificate2(c);
                errors = e;
                status = chain?.ChainStatus.ToArray() ?? Array.Empty<X509ChainStatus>();
                return e == SslPolicyErrors.None;
            });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = url.IdnHost }, timeout.Token).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        {
            return Explain(url.IdnHost, sawCertificate, cert, errors, status);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            /* No direct route (a proxy-only network) or no answer: nothing more to say. */
            return null;
        }
        finally { cert?.Dispose(); }
    }

    internal static string Explain(string host, bool sawCertificate, X509Certificate2? cert, SslPolicyErrors errors, X509ChainStatus[] status)
    {
        if (!sawCertificate || cert == null)
            return $"{host} and Windows found no secure-connection version or cipher in common. The server may only offer old TLS 1.0/1.1, or something on the network cut the connection.";
        var flags = status.Aggregate(X509ChainStatusFlags.NoError, (all, s) => all | s.Status);
        var now = DateTime.Now;
        if (cert.NotAfter < now)
            return $"{host}'s certificate expired on {cert.NotAfter:yyyy-MM-dd}. The site owner has to renew it.";
        if (cert.NotBefore > now)
            return $"{host}'s certificate is only valid from {cert.NotBefore:yyyy-MM-dd}. Check that this PC's date and time are right.";
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            var name = cert.GetNameInfo(X509NameType.DnsName, false);
            return $"The certificate is for {(string.IsNullOrEmpty(name) ? "another name" : name)}, not {host}. The link may point to the wrong server.";
        }
        if (flags.HasFlag(X509ChainStatusFlags.Revoked))
            return $"{host}'s certificate was revoked by whoever issued it, so it is no longer trusted.";
        if (flags.HasFlag(X509ChainStatusFlags.UntrustedRoot) || flags.HasFlag(X509ChainStatusFlags.PartialChain))
        {
            var issuer = cert.GetNameInfo(X509NameType.SimpleName, true);
            return $"The certificate is signed by \"{issuer}\", which Windows doesn't trust. On a work network this is usually a security proxy " +
                   "that inspects traffic: ask IT to add its certificate to Windows. Otherwise the connection may be intercepted.";
        }
        if (flags.HasFlag(X509ChainStatusFlags.RevocationStatusUnknown) || flags.HasFlag(X509ChainStatusFlags.OfflineRevocation))
            return $"Windows couldn't check whether {host}'s certificate was revoked (the check server was unreachable).";
        return $"{host}'s certificate was refused by Windows ({string.Join(", ", status.Select(s => s.StatusInformation.Trim()).Where(s => s.Length > 0).DefaultIfEmpty(errors.ToString()))}).";
    }
}
