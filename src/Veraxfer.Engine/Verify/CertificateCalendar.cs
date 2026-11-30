using System.Formats.Asn1;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Veraxfer.Engine.Verify;

/// <summary>One certificate, certificate revocation list (CRL) or site certificate and when it runs out.</summary>
public sealed record CertEntry(string Source, string Name, string Kind, DateTime Expires, string? Issuer, string? Thumbprint, string? FromUrl)
{
    public int DaysLeft(DateTime now) => (int)Math.Floor((Expires - now).TotalDays);
    /// <summary>Stable key for "already reminded" bookkeeping.</summary>
    public string Key => $"{Source}|{Thumbprint ?? Name}|{Expires:yyyyMMdd}";
}

/// <summary>Where the calendar looks: folders you chose and sites whose certificate you want watched.</summary>
public sealed class CertificateWatch
{
    public List<string> Folders { get; set; } = new();
    /// <summary>host or host:port (443 when no port).</summary>
    public List<string> Sites { get; set; } = new();
    /// <summary>Reminders already shown: entry key + days threshold (30, 7, 1).</summary>
    public HashSet<string> Reminded { get; set; } = new();
}

/// <summary>
/// The certificate calendar: reads certificate files (PEM, DER, .p7b) and CRLs (their "next update")
/// from downloaded files and chosen folders, and the certificate of watched sites, so nothing expires
/// unnoticed. Reading only: nothing is installed, trusted or changed.
/// </summary>
public static class CertificateCalendar
{
    public static readonly string[] Extensions = { ".pem", ".crt", ".cer", ".der", ".p7b", ".p7c", ".crl" };
    private const long MaxFileBytes = 5_000_000;
    public static readonly int[] RemindAt = { 30, 7, 1 };

    public static bool LooksLikeCertificate(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Everything a file holds (a PEM file may hold a whole chain). Unreadable files give nothing.</summary>
    public static List<CertEntry> ReadFile(string path, string? fromUrl = null)
    {
        var result = new List<CertEntry>();
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxFileBytes) return result;
            var bytes = File.ReadAllBytes(path);
            var text = Encoding.ASCII.GetString(bytes);
            if (text.Contains("-----BEGIN", StringComparison.Ordinal))
            {
                foreach (var (label, der) in PemBlocks(text))
                {
                    if (label == "CERTIFICATE") AddCert(der);
                    else if (label == "X509 CRL") AddCrl(der);
                    else if (label == "PKCS7") AddP7(der);
                }
            }
            else if (Path.GetExtension(path).Equals(".crl", StringComparison.OrdinalIgnoreCase)) AddCrl(bytes);
            else if (Path.GetExtension(path).ToLowerInvariant() is ".p7b" or ".p7c") AddP7(bytes);
            else AddCert(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result;

        void AddCert(byte[] der)
        {
            try
            {
                using var c = new X509Certificate2(der);
                result.Add(new CertEntry(path, c.GetNameInfo(X509NameType.SimpleName, false), "Certificate", c.NotAfter,
                    c.GetNameInfo(X509NameType.SimpleName, true), c.Thumbprint, fromUrl));
            }
            catch (System.Security.Cryptography.CryptographicException) { }
        }
        void AddP7(byte[] der)
        {
            try
            {
                var collection = new X509Certificate2Collection();
#pragma warning disable SYSLIB0057
                /* Only reads the certificates in the bundle (no keys, nothing trusted). */
                collection.Import(der);
#pragma warning restore SYSLIB0057
                foreach (var c in collection)
                    using (c)
                        result.Add(new CertEntry(path, c.GetNameInfo(X509NameType.SimpleName, false), "Certificate", c.NotAfter,
                            c.GetNameInfo(X509NameType.SimpleName, true), c.Thumbprint, fromUrl));
            }
            catch (System.Security.Cryptography.CryptographicException) { }
        }
        void AddCrl(byte[] der)
        {
            if (ReadCrl(der) is { } crl)
                result.Add(new CertEntry(path, "CRL from " + crl.Issuer, "Revocation list", crl.NextUpdate, crl.Issuer, null, fromUrl));
        }
    }

    private static IEnumerable<(string Label, byte[] Der)> PemBlocks(string text)
    {
        var at = 0;
        while ((at = text.IndexOf("-----BEGIN ", at, StringComparison.Ordinal)) >= 0)
        {
            var labelEnd = text.IndexOf("-----", at + 11, StringComparison.Ordinal);
            if (labelEnd < 0) yield break;
            var label = text[(at + 11)..labelEnd];
            var end = text.IndexOf($"-----END {label}-----", labelEnd, StringComparison.Ordinal);
            if (end < 0) yield break;
            byte[]? der = null;
            try { der = Convert.FromBase64String(text[(labelEnd + 5)..end].Replace("\r", "").Replace("\n", "").Trim()); }
            catch (FormatException) { }
            if (der != null) yield return (label, der);
            at = end + 1;
        }
    }

    /// <summary>A CRL's issuer and next update (RFC 5280 TBSCertList), or null when it has none or isn't a CRL.</summary>
    public static (string Issuer, DateTime NextUpdate)? ReadCrl(byte[] der)
    {
        try
        {
            var outer = new AsnReader(der, AsnEncodingRules.DER).ReadSequence();
            var tbs = outer.ReadSequence();
            if (tbs.PeekTag().HasSameClassAndValue(Asn1Tag.Integer)) tbs.ReadInteger();
            tbs.ReadSequence();
            var issuer = new X500DistinguishedName(tbs.ReadEncodedValue().ToArray());
            ReadTime(tbs);
            if (!tbs.HasData) return null;
            var tag = tbs.PeekTag();
            if (!tag.HasSameClassAndValue(Asn1Tag.UtcTime) && !tag.HasSameClassAndValue(Asn1Tag.GeneralizedTime)) return null;
            var next = ReadTime(tbs);
            var cn = issuer.Format(false).Split(',').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("CN=", StringComparison.Ordinal))?[3..] ?? issuer.Name;
            return (cn, next.LocalDateTime);
        }
        catch (Exception ex) when (ex is AsnContentException or System.Security.Cryptography.CryptographicException or ArgumentException) { return null; }

        static DateTimeOffset ReadTime(AsnReader r) =>
            r.PeekTag().HasSameClassAndValue(Asn1Tag.UtcTime) ? r.ReadUtcTime() : r.ReadGeneralizedTime();
    }

    /// <summary>The certificate a site presents (read even when it has already expired), or null when unreachable.</summary>
    public static async Task<CertEntry?> ReadSiteAsync(string site, CancellationToken ct)
    {
        var (host, port) = SplitSite(site);
        if (host == null) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        X509Certificate2? seen = null;
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
            using var ssl = new SslStream(tcp.GetStream(), false, (_, c, _, e) =>
            {
                /* Records the certificate to read its dates; Windows' own decision stands (nothing is sent anyway). */
                if (c != null) seen = new X509Certificate2(c);
                return e == SslPolicyErrors.None;
            });
            try { await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, limit.Token).ConfigureAwait(false); }
            catch (System.Security.Authentication.AuthenticationException) { }
            if (seen == null) return null;
            return new CertEntry($"{host}:{port}", host, "Site certificate", seen.NotAfter, seen.GetNameInfo(X509NameType.SimpleName, true), seen.Thumbprint, null);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested) { return null; }
        finally { seen?.Dispose(); }
    }

    public static (string? Host, int Port) SplitSite(string site)
    {
        var t = site.Trim();
        if (t.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(t, UriKind.Absolute, out var u)) return (u.IdnHost, u.IsDefaultPort ? 443 : u.Port);
        var colon = t.LastIndexOf(':');
        var host = colon > 0 && int.TryParse(t[(colon + 1)..], out _) ? t[..colon] : t;
        var port = colon > 0 && int.TryParse(t[(colon + 1)..], out var p) && p is > 0 and < 65536 ? p : 443;
        return Uri.CheckHostName(host) == UriHostNameType.Unknown ? (null, 0) : (host, port);
    }

    /// <summary>Thresholds (30, 7, 1 days) this entry has reached and not been reminded about yet.</summary>
    public static int? DueReminder(CertEntry e, DateTime now, ISet<string> reminded)
    {
        var left = e.DaysLeft(now);
        foreach (var t in RemindAt.OrderBy(x => x))
            if (left <= t && !reminded.Contains($"{e.Key}|{t}")) return t;
        return null;
    }
}
