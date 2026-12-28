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

    /// <summary>
    /// Both links share one speed limit, so the second adds nothing and is set aside. When the first then dies, the second
    /// still works: the download must go on with it, not say that all links failed.
    /// </summary>
    [Fact]
    public async Task A_link_set_aside_for_adding_no_speed_comes_back_when_the_other_dies()
    {
        var wired = Link("lab-wired", LinkKind.Ethernet);
        var wifi = Link("lab-wifi", LinkKind.WiFi);
        var story = "";
        /* on a busy PC the meter may say the second link helped after all: then the case never came up, and it is tried again */
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var cable = new CableHandler(cutAfterBytes: long.MaxValue / 2);
            var d = new SegmentedDownloader(new DownloadRequest
            {
                Url = new Uri(_prefix + "lab.bin"), OutputFolder = _out, FileName = $"lab{attempt}.bin", AutoFindHash = false,
                ExpectedSha256 = Convert.ToHexString(SHA256.HashData(_file)),
            }, new LinkManager(), new RateLimiter { LimitMbps = 5 })
            {
                LabLinks = new[] { wired, wifi },
                LabHandler = l => l?.Id == wired.Id ? cable : new SocketsHttpHandler(),
            };
            var run = d.RunAsync(CancellationToken.None);
            while (!run.IsCompleted && !d.DroppedLinks.Contains(wifi.Id)) await Task.Delay(20);
            var asideWhileRunning = !run.IsCompleted;
            cable.Pull();
            Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(150))));
            story = string.Join("\n", d.Story.Select(s => s.Text));
            Assert.True(d.State == DownloadState.Completed, d.Error + "\n" + story);
            Assert.Equal(_file, File.ReadAllBytes(Path.Combine(_out, $"lab{attempt}.bin")));
            if (asideWhileRunning && story.Contains("came back")) return;
        }
        Assert.Fail("The second link was never set aside and brought back:\n" + story);
    }

    /// <summary>Passes requests through until a byte budget is used, then fails every read and every new request.</summary>
    private sealed class CableHandler : DelegatingHandler
    {
        private long _left;
        public bool Cut => Interlocked.Read(ref _left) <= 0;
        public void Pull() => Interlocked.Exchange(ref _left, 0);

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

/// <summary>Mirrors: the same file from two servers, a third with a different size that must be left out.</summary>
public class MirrorTests : IDisposable
{
    private readonly byte[] _file = RandomNumberGenerator.GetBytes(10 * 1024 * 1024);
    private readonly List<HttpListener> _servers = new();
    private readonly Dictionary<string, long> _served = new();
    private readonly string _out = Directory.CreateTempSubdirectory("vxmirror").FullName;

    public void Dispose()
    {
        foreach (var s in _servers) s.Close();
        try { Directory.Delete(_out, true); } catch (IOException) { }
    }

    private string Server(string name, int extraBytes = 0)
    {
        var (listener, prefix) = TestHttp.Start(43000 + _servers.Count * 1000, 43999 + _servers.Count * 1000);
        _servers.Add(listener);
        var body = extraBytes == 0 ? _file : _file.Concat(new byte[extraBytes]).ToArray();
        lock (_served) _served[name] = 0;
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    var res = ctx.Response;
                    try
                    {
                        res.Headers["ETag"] = $"\"{name}\"";
                        res.Headers["Accept-Ranges"] = "bytes";
                        long from = 0, to = body.Length - 1;
                        if (ctx.Request.Headers["Range"] is { } range)
                        {
                            var spec = range["bytes=".Length..].Split('-');
                            from = long.Parse(spec[0]);
                            if (spec[1].Length > 0) to = long.Parse(spec[1]);
                            res.StatusCode = 206;
                            res.Headers["Content-Range"] = $"bytes {from}-{to}/{body.Length}";
                        }
                        /* A mirror never sees the main server's cookie. */
                        if (name != "main" && ctx.Request.Headers["Cookie"] != null) { res.StatusCode = 400; res.Close(); return; }
                        res.ContentLength64 = to - from + 1;
                        for (var p = from; p <= to; p += 65536)
                        {
                            var n = (int)Math.Min(65536, to - p + 1);
                            await res.OutputStream.WriteAsync(body.AsMemory((int)p, n));
                            lock (_served) _served[name] += n;
                            await Task.Delay(6);
                        }
                        res.Close();
                    }
                    catch (Exception) { try { res.Abort(); } catch (Exception) { } }
                });
            }
        });
        return prefix + "file.bin";
    }

    private SegmentedDownloader New(string main, IEnumerable<string> mirrors, bool withHash = true) => new(new DownloadRequest
    {
        Url = new Uri(main), OutputFolder = _out, FileName = "file.bin", AutoFindHash = false, CookieHeader = "session=main-only",
        ExpectedSha256 = withHash ? Convert.ToHexString(SHA256.HashData(_file)) : null,
        Mirrors = mirrors.Select(m => new Uri(m)).ToList(),
    }, new LinkManager(), new RateLimiter())
    {
        LabLinks = new[] { new LinkInfo("lab", "Lab link", LinkKind.Ethernet, -1, -1, IPAddress.Loopback, null, false) },
        LabHandler = _ => new SocketsHttpHandler(),
    };

    [Fact]
    public async Task Pieces_come_from_the_mirror_and_a_different_size_mirror_is_left_out()
    {
        var main = Server("main");
        var good = Server("good");
        var bad = Server("bad", extraBytes: 1);
        var d = New(main, new[] { bad, good });
        var run = d.RunAsync(CancellationToken.None);
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(120))));
        Assert.True(d.State == DownloadState.Completed, d.Error);
        Assert.Equal(_file, File.ReadAllBytes(Path.Combine(_out, "file.bin")));
        Assert.Contains(d.Story, s => s.Text.Contains("different size"));
        lock (_served) Assert.True(_served["good"] > 0, "the good mirror sent nothing");
    }

    [Fact]
    public async Task Without_a_hash_mirrors_are_not_used()
    {
        var main = Server("main");
        var good = Server("good");
        var d = New(main, new[] { good }, withHash: false);
        await d.RunAsync(CancellationToken.None);
        Assert.Equal(DownloadState.Completed, d.State);
        Assert.Contains(d.Story, s => s.Text.Contains("can't be trusted"));
        lock (_served) Assert.Equal(0, _served["good"]);
    }
}

public class SourceParserTests
{
    [Theory]
    [InlineData("https://github.com/owner/repo", "owner", "repo", null, null)]
    [InlineData("owner/repo", "owner", "repo", null, null)]
    [InlineData("https://github.com/owner/repo/releases/latest", "owner", "repo", null, null)]
    [InlineData("https://github.com/owner/repo/releases/tag/v1.2", "owner", "repo", "v1.2", null)]
    [InlineData("https://github.com/owner/repo/releases/download/v1.2/tool.zip", "owner", "repo", "v1.2", "tool.zip")]
    public void GitHub_addresses_are_read(string text, string owner, string repo, string? tag, string? asset)
    {
        Assert.True(GitHubReleases.TryParse(text, out var o, out var r, out var t, out var a));
        Assert.Equal((owner, repo, tag, asset), (o, r, t, a));
    }

    [Theory]
    [InlineData("https://gitlab.com/owner/repo")]
    [InlineData("http://github.com/owner/repo")]
    [InlineData("https://github.com/owner/repo/issues/1")]
    [InlineData("https://github.com/../repo")]
    public void Other_addresses_are_not(string text) => Assert.False(GitHubReleases.TryParse(text, out _, out _, out _, out _));

    [Fact]
    public void A_release_lists_digests_and_ignores_foreign_addresses()
    {
        var hash = new string('d', 64);
        var json = $$"""
        {"tag_name":"v2.0","name":"Two","published_at":"2026-11-01T10:00:00Z","assets":[
          {"name":"tool.zip","size":1234,"browser_download_url":"https://github.com/o/r/releases/download/v2.0/tool.zip","digest":"sha256:{{hash}}"},
          {"name":"evil.zip","size":1,"browser_download_url":"https://evil.example.com/evil.zip"},
          {"name":"SHA256SUMS","size":100,"browser_download_url":"https://github.com/o/r/releases/download/v2.0/SHA256SUMS"}]}
        """;
        var rel = GitHubReleases.ParseRelease("o", "r", json);
        Assert.Equal("v2.0", rel.Tag);
        Assert.Equal(new[] { "tool.zip", "SHA256SUMS" }, rel.Assets.Select(a => a.Name).ToArray());
        Assert.Equal(hash, rel.Assets[0].Sha256);
        Assert.True(GitHubReleases.IsSumsFile(rel.Assets[1]));
    }

    [Fact]
    public void A_metalink_gives_hash_and_mirrors_best_first()
    {
        var hash = new string('e', 64);
        var xml = $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <metalink xmlns="urn:ietf:params:xml:ns:metalink">
          <file name="../../image.iso">
            <size>1000</size>
            <hash type="sha-256">{hash}</hash>
            <url priority="2">https://mirror2.example.com/image.iso</url>
            <url priority="1">https://mirror1.example.com/image.iso</url>
            <url priority="3">ftp://old.example.com/image.iso</url>
          </file>
        </metalink>
        """;
        var file = Assert.Single(Metalink.Parse(xml));
        Assert.Equal("image.iso", file.Name);
        Assert.Equal(hash, file.Sha256);
        Assert.Equal(new[] { "mirror1.example.com", "mirror2.example.com" }, file.Urls.Select(u => u.Host).ToArray());
    }

    [Fact]
    public void A_metalink_with_a_DTD_is_refused()
    {
        var xml = """<?xml version="1.0"?><!DOCTYPE m [<!ENTITY x SYSTEM "file:///c:/windows/win.ini">]><metalink><file name="a"><url>https://e.com/&x;</url></file></metalink>""";
        Assert.Throws<InvalidDataException>(() => Metalink.Parse(xml));
    }
}

public class DiagnosticsTests
{
    [Fact]
    public void A_report_leaves_out_private_details_but_keeps_what_helps()
    {
        var hash = new string('a', 64);
        /* A made-up token shape, built at run time so no secret-looking literal is in the source. */
        var token = new string('Q', 30) + "Zx9" + new string('w', 20);
        var text = Veraxfer.Engine.Store.Diagnostics.Redact(
            $"GET https://cdn.example.com/f.bin?sig={token} from 192.168.1.20 and fe80::1:2:3:4 by adeeb@example.com sha {hash} server 93.184.216.34 at 10:15:22 token {token}");
        Assert.DoesNotContain("sig=", text);
        Assert.DoesNotContain("192.168.1.20", text);
        Assert.DoesNotContain("fe80::", text);
        Assert.DoesNotContain("adeeb@example.com", text);
        Assert.DoesNotContain(token, text);
        Assert.Contains("https://cdn.example.com/f.bin", text);
        Assert.Contains(hash, text);
        Assert.Contains("93.184.216.34", text);
        Assert.Contains("10:15:22", text);
    }
}

public class ScheduleAndCompareTests
{
    [Theory]
    [InlineData(1, 7, 3, true)]
    [InlineData(1, 7, 8, false)]
    [InlineData(22, 6, 23, true)]
    [InlineData(22, 6, 2, true)]
    [InlineData(22, 6, 12, false)]
    public void Scheduled_hours_may_cross_midnight(int from, int to, int at, bool inside)
    {
        var s = new Veraxfer.Engine.Store.Settings { ScheduleFrom = TimeSpan.FromHours(from), ScheduleTo = TimeSpan.FromHours(to) };
        Assert.Equal(inside, s.InScheduledHours(DateTime.Today.AddHours(at)));
        Assert.True(new Veraxfer.Engine.Store.Settings().InScheduledHours(DateTime.Today.AddHours(at)));
    }

    [Fact]
    public void Compare_sorts_files_into_what_to_do()
    {
        var dir = Directory.CreateTempSubdirectory("vxcmp").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "same.txt"), "abc");
            File.WriteAllText(Path.Combine(dir, "changed.txt"), "abcdef");
            File.WriteAllText(Path.Combine(dir, "new.txt"), "x");
            var remote = new[]
            {
                new Veraxfer.Engine.Delivery.RemoteEntry("same.txt", "/f/same.txt", false, 3, DateTime.Now),
                new Veraxfer.Engine.Delivery.RemoteEntry("changed.txt", "/f/changed.txt", false, 2, DateTime.Now),
                new Veraxfer.Engine.Delivery.RemoteEntry("old.txt", "/f/old.txt", false, 9, DateTime.Now),
                new Veraxfer.Engine.Delivery.RemoteEntry("sub", "/f/sub", true, 0, DateTime.Now),
            };
            var rows = Veraxfer.Engine.Delivery.FolderCompare.BySize(new DirectoryInfo(dir).GetFiles(), remote).ToDictionary(r => r.Name, r => r.State);
            Assert.Equal(Veraxfer.Engine.Delivery.CompareState.SameSize, rows["same.txt"]);
            Assert.Equal(Veraxfer.Engine.Delivery.CompareState.Different, rows["changed.txt"]);
            Assert.Equal(Veraxfer.Engine.Delivery.CompareState.OnlyHere, rows["new.txt"]);
            Assert.Equal(Veraxfer.Engine.Delivery.CompareState.OnlyThere, rows["old.txt"]);
            Assert.False(rows.ContainsKey("sub"));
        }
        finally { Directory.Delete(dir, true); }
    }
}
