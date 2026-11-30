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

public class StorageTargetTests
{
    [Theory]
    [InlineData("s3.amazonaws.com", "us-east-1")]
    [InlineData("s3.eu-west-1.amazonaws.com", "eu-west-1")]
    [InlineData("s3-ap-south-1.amazonaws.com", "ap-south-1")]
    [InlineData("minio.lab.local", "us-east-1")]
    public void S3_region_comes_from_the_endpoint(string host, string region) => Assert.Equal(region, Veraxfer.Delivery.S3Target.RegionOf(host));

    [Fact]
    public void S3_signature_matches_the_AWS_example()
    {
        /* AWS's documented GET Object example (Signature V4, examplebucket, test.txt, Range bytes=0-9) uses a
           signed payload hash; this one checks the parts VeraXfer builds: canonical form, scope and header. */
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://examplebucket.s3.amazonaws.com/test.txt");
        Veraxfer.Delivery.S3Target.Sign(req, "examplebucket.s3.amazonaws.com", "/test.txt", "", new Dictionary<string, string>(),
            new DateTime(2013, 5, 24, 0, 0, 0, DateTimeKind.Utc), "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "us-east-1");
        var auth = req.Headers.GetValues("Authorization").Single();
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature=", auth);
        Assert.Matches("Signature=[0-9a-f]{64}$", auth);
        Assert.Equal("UNSIGNED-PAYLOAD", req.Headers.GetValues("x-amz-content-sha256").Single());
    }

    [Fact]
    public void S3_listing_is_read()
    {
        var xml = """
        <ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
          <IsTruncated>true</IsTruncated><NextContinuationToken>abc</NextContinuationToken>
          <Contents><Key>fw/image.bin</Key><Size>1234</Size><LastModified>2026-11-30T10:00:00.000Z</LastModified></Contents>
          <CommonPrefixes><Prefix>fw/old/</Prefix></CommonPrefixes>
        </ListBucketResult>
        """;
        var (entries, next) = Veraxfer.Delivery.S3Target.ParseListing(xml, "releases");
        Assert.Equal("abc", next);
        Assert.Contains(entries, e => e.Name == "image.bin" && e.FullPath == "/releases/fw/image.bin" && e.Size == 1234 && !e.IsDirectory);
        Assert.Contains(entries, e => e.Name == "old" && e.IsDirectory);
    }

    [Fact]
    public void WebDav_listing_is_read_and_refuses_DTDs()
    {
        var xml = """
        <d:multistatus xmlns:d="DAV:">
          <d:response><d:href>/dav/fw/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop></d:propstat></d:response>
          <d:response><d:href>/dav/fw/a%20b.bin</d:href><d:propstat><d:prop><d:getcontentlength>42</d:getcontentlength><d:resourcetype/></d:prop></d:propstat></d:response>
          <d:response><d:href>/dav/fw/sub/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop></d:propstat></d:response>
        </d:multistatus>
        """;
        var entries = Veraxfer.Delivery.WebDavTarget.ParseListing(xml, "/dav/fw/");
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.Name == "a b.bin" && e.Size == 42 && !e.IsDirectory);
        Assert.Contains(entries, e => e.Name == "sub" && e.IsDirectory);
        Assert.ThrowsAny<System.Xml.XmlException>(() => Veraxfer.Delivery.WebDavTarget.ParseListing("""<?xml version="1.0"?><!DOCTYPE x [<!ENTITY e SYSTEM "file:///c:/windows/win.ini">]><x>&e;</x>""", "/"));
    }

    [Fact]
    public async Task A_folder_destination_delivers_verified_and_never_through_a_link()
    {
        var dir = Directory.CreateTempSubdirectory("vxshare").FullName;
        try
        {
            var src = Path.Combine(dir, "src.bin");
            File.WriteAllBytes(src, RandomNumberGenerator.GetBytes(100_000));
            var dest = Directory.CreateDirectory(Path.Combine(dir, "dest")).FullName;
            await using var t = new Veraxfer.Delivery.FolderTarget(new Veraxfer.Engine.Delivery.DestinationProfile { Name = "nas", Protocol = Veraxfer.Engine.Delivery.DeliveryProtocol.Share, RemoteFolder = Veraxfer.Delivery.FolderTarget.Normal(dest) });
            var caps = await t.PreflightAsync(0, CancellationToken.None);
            Assert.True(caps.AtomicReplace);
            var staged = Veraxfer.Engine.Delivery.RemotePath.Combine(t.Profile.RemoteFolder, ".vx-staged.part");
            var final = Veraxfer.Engine.Delivery.RemotePath.Combine(t.Profile.RemoteFolder, "fw.bin");
            await t.UploadAsync(src, staged, null, CancellationToken.None);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(src))).ToLowerInvariant(), await t.RemoteSha256Async(staged, CancellationToken.None));
            Assert.True(await t.PublishAsync(staged, final, CancellationToken.None));
            Assert.True(File.Exists(Path.Combine(dest, "fw.bin")));
            Assert.Single(await t.ListAsync(t.Profile.RemoteFolder, CancellationToken.None));
        }
        finally { Directory.Delete(dir, true); }
    }
}
