using System.Net;
using System.Security.Cryptography;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Links;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>
/// Transfer Lab: a local range server and stand-in links whose connections can be cut on purpose,
/// to prove the download carries on when a link dies partway through.
/// </summary>
public class LabTests : IDisposable
{
    private readonly byte[] _file = RandomNumberGenerator.GetBytes(12 * 1024 * 1024);
    private readonly HttpListener _listener;
    private readonly string _prefix;
    private readonly string _out = Directory.CreateTempSubdirectory("vxlab").FullName;

    public LabTests()
    {
        (_listener, _prefix) = TestHttp.Start(42000, 43000);
        _ = Serve();
    }

    public void Dispose()
    {
        _listener.Close();
        try { Directory.Delete(_out, true); } catch (IOException) { }
    }

    private async Task Serve()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); } catch (Exception) { return; }
            _ = Task.Run(async () =>
            {
                var res = ctx.Response;
                try
                {
                    res.Headers["ETag"] = "\"lab\"";
                    res.Headers["Accept-Ranges"] = "bytes";
                    long from = 0, to = _file.Length - 1;
                    if (ctx.Request.Headers["Range"] is { } range)
                    {
                        var spec = range["bytes=".Length..].Split('-');
                        from = long.Parse(spec[0]);
                        if (spec[1].Length > 0) to = long.Parse(spec[1]);
                        res.StatusCode = 206;
                        res.Headers["Content-Range"] = $"bytes {from}-{to}/{_file.Length}";
                    }
                    res.ContentLength64 = to - from + 1;
                    for (var p = from; p <= to; p += 65536)
                    {
                        await res.OutputStream.WriteAsync(_file.AsMemory((int)p, (int)Math.Min(65536, to - p + 1)));
                        /* Slow enough that the transfer lasts a few seconds and the link can die mid-way. */
                        await Task.Delay(4);
                    }
                    res.Close();
                }
                catch (Exception) { try { res.Abort(); } catch (Exception) { } }
            });
        }
    }

    private static LinkInfo Link(string id, LinkKind kind) => new(id, id, kind, -1, -1, IPAddress.Loopback, null, false);

    [Fact]
    public async Task The_download_carries_on_when_the_first_link_dies_partway()
    {
        var wired = Link("lab-wired", LinkKind.Ethernet);
        var wifi = Link("lab-wifi", LinkKind.WiFi);
        /* The wired link carries the first 2 MB, then every connection on it fails, like a pulled cable. */
        var cable = new CableHandler(cutAfterBytes: 2 * 1024 * 1024);
        var d = new SegmentedDownloader(new DownloadRequest
        {
            Url = new Uri(_prefix + "lab.bin"), OutputFolder = _out, FileName = "lab.bin", AutoFindHash = false,
            ExpectedSha256 = Convert.ToHexString(SHA256.HashData(_file)),
        }, new LinkManager(), new RateLimiter())
        {
            LabLinks = new[] { wired, wifi },
            LabHandler = l => l?.Id == wired.Id ? cable : new SocketsHttpHandler(),
        };

        var run = d.RunAsync(CancellationToken.None);
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(120))));
        Assert.True(d.State == DownloadState.Completed, d.Error);
        Assert.Equal(_file, File.ReadAllBytes(Path.Combine(_out, "lab.bin")));
        Assert.True(cable.Cut, "the lab never cut the wired link");
        /* Wi-Fi carried the rest: well over the 2 MB the wired link managed before it died. */
        Assert.True(d.BytesDone - 2 * 1024 * 1024 > 0 && d.PerLinkSpeed.ContainsKey(wifi.Id), "Wi-Fi never took over");
    }

    /// <summary>Passes requests through until a byte budget is used, then fails every read and every new request.</summary>
    private sealed class CableHandler : DelegatingHandler
    {
        private long _left;
        public bool Cut => Interlocked.Read(ref _left) <= 0;

        public CableHandler(long cutAfterBytes) : base(new SocketsHttpHandler()) => _left = cutAfterBytes;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Cut) throw new HttpRequestException("lab: the cable was pulled", new IOException("network unreachable"));
            var response = await base.SendAsync(request, ct);
            var inner = await response.Content.ReadAsStreamAsync(ct);
            var content = new StreamContent(new CuttingStream(inner, this));
            foreach (var h in response.Content.Headers) content.Headers.TryAddWithoutValidation(h.Key, h.Value);
            response.Content = content;
            return response;
        }

        private sealed class CuttingStream : Stream
        {
            private readonly Stream _inner;
            private readonly CableHandler _cable;
            public CuttingStream(Stream inner, CableHandler cable) { _inner = inner; _cable = cable; }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (_cable.Cut) throw new IOException("lab: the cable was pulled");
                var n = await _inner.ReadAsync(buffer, ct);
                Interlocked.Add(ref _cable._left, -n);
                return n;
            }

            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
        }
    }
}

public class DoctorCheckTests
{
    [Fact]
    public void A_far_one_piece_server_is_explained()
    {
        var ramp = new[] { new Veraxfer.Engine.Doctor.RampSample(DateTime.UtcNow, 1, 1, 1e6) };
        var v = Veraxfer.Engine.Doctor.TransferDoctor.Evaluate(ramp, null, 0, 0, canSplit: false, rttMs: 180);
        Assert.Contains("180 ms", v!.Text);
        Assert.Null(Veraxfer.Engine.Doctor.TransferDoctor.Evaluate(ramp, null, 0, 0, canSplit: false, rttMs: 20));
    }

    [Fact]
    public void Certificate_problems_are_named()
    {
        using var rsa = RSA.Create(2048);
        var req = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=old.example.com", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var expired = req.CreateSelfSigned(DateTimeOffset.Now.AddYears(-2), DateTimeOffset.Now.AddYears(-1));
        Assert.Contains("expired", Veraxfer.Engine.Doctor.TlsCheck.Explain("old.example.com", true, expired, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors, Array.Empty<System.Security.Cryptography.X509Certificates.X509ChainStatus>()));
        using var valid = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));
        Assert.Contains("not files.example.com", Veraxfer.Engine.Doctor.TlsCheck.Explain("files.example.com", true, valid, System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch, Array.Empty<System.Security.Cryptography.X509Certificates.X509ChainStatus>()));
        Assert.Contains("no secure-connection version", Veraxfer.Engine.Doctor.TlsCheck.Explain("x.example.com", false, null, System.Net.Security.SslPolicyErrors.None, Array.Empty<System.Security.Cryptography.X509Certificates.X509ChainStatus>()));
    }

    [Fact]
    public void An_old_ssh_server_offer_names_what_is_missing()
    {
        static byte[] List(string s) { var b = System.Text.Encoding.ASCII.GetBytes(s); var len = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, (uint)b.Length); return len.Concat(b).ToArray(); }
        var payload = new byte[] { 20 }.Concat(new byte[16])
            .Concat(List("diffie-hellman-group1-sha1,diffie-hellman-group14-sha1"))
            .Concat(List("ssh-rsa"))
            .Concat(List("aes128-cbc,3des-cbc")).Concat(List("aes128-cbc,3des-cbc"))
            .Concat(List("hmac-sha1")).Concat(List("hmac-sha1"))
            .Concat(List("none")).Concat(List("none")).Concat(List("")).Concat(List("")).Concat(new byte[5]).ToArray();
        var offer = Veraxfer.Delivery.SshOffer.Parse("SSH-2.0-OldBox", payload);
        var text = offer.Explain()!;
        Assert.Contains("key exchange: server offers only diffie-hellman-group1-sha1", text);
        Assert.Contains("host key", text);
        Assert.Contains("cipher", text);

        var modern = Veraxfer.Delivery.SshOffer.Parse("SSH-2.0-OpenSSH_9.6", new byte[] { 20 }.Concat(new byte[16])
            .Concat(List("curve25519-sha256")).Concat(List("ssh-ed25519"))
            .Concat(List("aes256-gcm@openssh.com")).Concat(List("aes256-gcm@openssh.com"))
            .Concat(List("hmac-sha1")).Concat(List("hmac-sha1")).ToArray());
        Assert.Null(modern.Explain());
    }

    [Fact]
    public void Only_a_lost_network_counts_as_network_loss()
    {
        Assert.True(SegmentedDownloader.IsNetworkLoss(new HttpRequestException(HttpRequestError.ConnectionError, "unreachable", new System.Net.Sockets.SocketException(10051))));
        Assert.True(SegmentedDownloader.IsNetworkLoss(new IOException("All links failed: no route.")));
        Assert.False(SegmentedDownloader.IsNetworkLoss(new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden)));
        Assert.False(SegmentedDownloader.IsNetworkLoss(new IOException("There is not enough space on the disk.")));
    }
}
