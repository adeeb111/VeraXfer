using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Veraxfer.Engine.Verify;
using Xunit;

namespace Veraxfer.Tests;

public class CertificateCalendarTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxcert").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static X509Certificate2 Ca(DateTimeOffset notAfter)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=Lab Root CA", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.KeyCertSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        return req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), notAfter);
    }

    [Fact]
    public void A_pem_chain_and_a_crl_give_their_dates()
    {
        using var ca = Ca(DateTimeOffset.Now.AddDays(20));
        var pem = Path.Combine(_dir, "chain.pem");
        File.WriteAllText(pem, ca.ExportCertificatePem() + "\n" + ca.ExportCertificatePem());
        var certs = CertificateCalendar.ReadFile(pem, "https://pki.example.com/chain.pem");
        Assert.Equal(2, certs.Count);
        Assert.All(certs, c => Assert.Equal("Lab Root CA", c.Name));
        Assert.Equal(19, certs[0].DaysLeft(DateTime.Now));

        var next = DateTimeOffset.UtcNow.AddDays(5);
        var crl = new CertificateRevocationListBuilder().Build(ca, BigInteger.One, next, HashAlgorithmName.SHA256);
        var crlFile = Path.Combine(_dir, "lab.crl");
        File.WriteAllBytes(crlFile, crl);
        var entry = Assert.Single(CertificateCalendar.ReadFile(crlFile));
        Assert.Equal("Revocation list", entry.Kind);
        Assert.Contains("Lab Root CA", entry.Name);
        Assert.Equal(next.LocalDateTime.Date, entry.Expires.Date);
    }

    [Fact]
    public void Junk_files_give_nothing()
    {
        var f = Path.Combine(_dir, "x.crt");
        File.WriteAllText(f, "-----BEGIN CERTIFICATE-----\n!!!\n-----END CERTIFICATE-----");
        Assert.Empty(CertificateCalendar.ReadFile(f));
        File.WriteAllBytes(Path.Combine(_dir, "y.crl"), new byte[] { 1, 2, 3 });
        Assert.Empty(CertificateCalendar.ReadFile(Path.Combine(_dir, "y.crl")));
    }

    [Fact]
    public void Each_reminder_comes_once_and_the_nearest_first()
    {
        var e = new CertEntry("a.pem", "lab", "Certificate", DateTime.Now.AddDays(5.5), null, "AB", null);
        var reminded = new HashSet<string>();
        Assert.Equal(7, CertificateCalendar.DueReminder(e, DateTime.Now, reminded));
        reminded.Add($"{e.Key}|7");
        reminded.Add($"{e.Key}|30");
        Assert.Null(CertificateCalendar.DueReminder(e, DateTime.Now, reminded));
        Assert.Equal(1, CertificateCalendar.DueReminder(e, DateTime.Now.AddDays(5), reminded));
    }

    [Theory]
    [InlineData("portal.example.com", "portal.example.com", 443)]
    [InlineData("10.0.0.5:8443", "10.0.0.5", 8443)]
    [InlineData("https://portal.example.com:9443/x", "portal.example.com", 9443)]
    public void Sites_are_read(string text, string host, int port) => Assert.Equal((host, port), CertificateCalendar.SplitSite(text));
}

public class CloudLinkTests
{
    [Theory]
    [InlineData("https://drive.google.com/file/d/1AbCdEfGhIjKlMnOp/view?usp=sharing", "https://drive.usercontent.google.com/download?id=1AbCdEfGhIjKlMnOp&export=download&confirm=t")]
    [InlineData("https://drive.google.com/open?id=1AbCdEfGhIjKlMnOp", "https://drive.usercontent.google.com/download?id=1AbCdEfGhIjKlMnOp&export=download&confirm=t")]
    [InlineData("https://www.dropbox.com/scl/fi/abc123/fw.bin?rlkey=xyz&dl=0", "https://www.dropbox.com/scl/fi/abc123/fw.bin?rlkey=xyz&dl=1")]
    [InlineData("https://contoso.sharepoint.com/:u:/g/personal/a_contoso_com/EabcDEF?e=Xyz1", "https://contoso.sharepoint.com/:u:/g/personal/a_contoso_com/EabcDEF?e=Xyz1&download=1")]
    public void Share_links_become_file_addresses(string link, string expected) =>
        Assert.Equal(expected, Veraxfer.Engine.Download.CloudLinks.ToDirect(new Uri(link))!.Value.Direct.AbsoluteUri);

    [Fact]
    public void OneDrive_uses_its_shares_address()
    {
        var d = Veraxfer.Engine.Download.CloudLinks.ToDirect(new Uri("https://1drv.ms/u/s!AbCdEf"))!.Value;
        Assert.StartsWith("https://api.onedrive.com/v1.0/shares/u!", d.Direct.AbsoluteUri);
        Assert.EndsWith("/root/content", d.Direct.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://docs.google.com/document/d/1AbCdEfGhIjKlMnOp/edit")]
    [InlineData("http://drive.google.com/file/d/1AbCdEfGhIjKlMnOp/view")]
    [InlineData("https://example.com/file.bin")]
    public void Other_links_are_left_alone(string link) => Assert.Null(Veraxfer.Engine.Download.CloudLinks.ToDirect(new Uri(link)));
}
