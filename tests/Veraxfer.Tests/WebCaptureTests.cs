using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Veraxfer.Engine.Web;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>A small website on this PC, made to be awkward.</summary>
internal sealed class TestSite : IDisposable
{
    public sealed record Answer(string Type, byte[] Body, int Status = 200, string? Location = null, int DelayMs = 0);

    private HttpListener _listener = new();
    public ConcurrentDictionary<string, Func<HttpListenerRequest, Answer>> Pages { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<string> Asked { get; } = new();
    public Uri Root { get; }

    public TestSite()
    {
        for (var port = 20_000 + Environment.ProcessId % 20_000; ; port++)
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://localhost:{port}/");
                _listener.Start();
                Root = new Uri($"http://localhost:{port}/");
                break;
            }
            catch (HttpListenerException) when (port < 65_000) { }
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext c;
                try { c = await _listener.GetContextAsync(); } catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                _ = Task.Run(() => ReplyAsync(c));
            }
        });
    }

    private async Task ReplyAsync(HttpListenerContext c)
    {
        try
        {
            Asked.Enqueue(c.Request.RawUrl!);
            var a = Pages.TryGetValue(c.Request.RawUrl!, out var f) ? f(c.Request) : new Answer("text/html", "<h1>Not found</h1>"u8.ToArray(), 404);
            if (a.DelayMs > 0) await Task.Delay(a.DelayMs);
            c.Response.StatusCode = a.Status;
            if (a.Type.Length > 0) c.Response.ContentType = a.Type;
            if (a.Location != null) c.Response.Headers["Location"] = a.Location;
            c.Response.ContentLength64 = a.Body.Length;
            await c.Response.OutputStream.WriteAsync(a.Body);
            c.Response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    public TestSite Html(string at, string body) => Put(at, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(body));
    public TestSite Put(string at, string type, byte[] body) { Pages[at] = _ => new Answer(type, body); return this; }
    public TestSite Put(string at, string type, string body) => Put(at, type, Encoding.UTF8.GetBytes(body));
    public TestSite Moved(string at, string to) { Pages[at] = _ => new Answer("", Array.Empty<byte>(), 302, to); return this; }
    public void Dispose() => _listener.Close();
}

/// <summary>Something on the local network nobody may reach: counts every connection, whatever it asks for.</summary>
internal sealed class Decoy : IDisposable
{
    private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public int Port { get; }

    public Decoy()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var c = await _listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref _calls);
                }
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException) { }
        });
    }

    public void Dispose() => _listener.Stop();
}

public sealed class WebCaptureTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vx-web-").FullName;
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGP4z8DAwMDAxMDAwMDAAAANHQEDK+mmyAAAAABJRU5ErkJggg==");
    private string Out => Path.Combine(_dir, "site.brickweb");

    public WebCaptureTests() => Veraxfer.Engine.Links.NetworkProxy.Mode = Veraxfer.Engine.Links.ProxyMode.None;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private CaptureOptions For(TestSite s, string at = "/") => new() { Start = new Uri(s.Root, at), Output = Out, AllowLocal = true, Render = RenderPages.Never };

    private static async Task<string> TextAsync(BrickWebFile f, string path)
    {
        using var ms = new MemoryStream();
        await f.CopyAsync(f.Index.Files[path], ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // ---- the shared format -----------------------------------------------------------------------

    private static string Fixtures => Path.Combine(AppContext.BaseDirectory, "fixtures", "brickweb");

    [Fact]
    public async Task Opens_the_sample_and_finds_a_changed_page()
    {
        using (var f = await BrickWebFile.OpenAsync(Path.Combine(Fixtures, "sample-shop.brickweb")))
        {
            Assert.Equal("Sample shop", f.Manifest.Name);
            Assert.Equal(7, f.Index.Files.Count);
            Assert.Empty(await f.VerifyAsync());
        }
        using var bad = await BrickWebFile.OpenAsync(Path.Combine(Fixtures, "tampered-page.brickweb"));
        Assert.Equal(new[] { "index.html" }, await bad.VerifyAsync());
        /* Half a website is never left behind. */
        await Assert.ThrowsAsync<BrickWebException>(() => bad.ExtractAsync(Path.Combine(_dir, "bad")));
        Assert.Empty(Directory.GetFileSystemEntries(_dir));
    }

    [Fact]
    public async Task Refuses_every_file_PDFBrick_refuses_for_the_same_reason()
    {
        var reasons = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(Path.Combine(Fixtures, "refused", "reasons.json")))!;
        Assert.True(reasons.Count >= 21);
        foreach (var (name, why) in reasons)
        {
            var ex = await Assert.ThrowsAsync<BrickWebException>(() => BrickWebFile.OpenAsync(Path.Combine(Fixtures, "refused", name + ".brickweb")));
            Assert.Equal(name + " " + why, name + " " + ex.Why);
        }
    }

    [Fact]
    public async Task Every_cut_and_changed_byte_is_refused_or_reads_the_same()
    {
        var whole = await File.ReadAllBytesAsync(Path.Combine(Fixtures, "sample-shop.brickweb"));
        var at = Path.Combine(_dir, "x.brickweb");
        for (var i = 0; i < whole.Length; i += 3)
        {
            var changed = (byte[])whole.Clone();
            changed[i] ^= 0x41;
            foreach (var b in new[] { changed, whole[..i] })
            {
                await File.WriteAllBytesAsync(at, b);
                try
                {
                    using var f = await BrickWebFile.OpenAsync(at);
                    await f.VerifyAsync();
                }
                catch (BrickWebException) { }
            }
        }
    }

    [Theory]
    [InlineData("a/../b")]
    [InlineData("nul")]
    [InlineData("x/AUX.txt")]
    [InlineData("a.")]
    [InlineData(".htaccess")]
    [InlineData("a:b")]
    [InlineData("a//b")]
    public void Paths_no_system_can_hold_are_refused(string path) => Assert.False(BrickWeb.PathOk(path));

    // ---- addresses -------------------------------------------------------------------------------

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.31.0.1", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("64:ff9b::a00:1", false)]
    [InlineData("2002:0a00:0001::", false)]
    [InlineData("2606:4700::1111", true)]
    public void Knows_a_local_address(string ip, bool isPublic) => Assert.Equal(isPublic, AddressGuard.IsPublic(IPAddress.Parse(ip)));

    [Fact]
    public async Task A_local_website_is_refused_unless_you_allow_it()
    {
        using var s = new TestSite().Html("/", "<title>In</title><p>inside</p>");
        var ex = await Assert.ThrowsAsync<IOException>(() => new SiteCapture(For(s) with { AllowLocal = false }).RunAsync());
        Assert.Contains("local network", ex.Message);
        Assert.Empty(s.Asked);
    }

    [Fact]
    public async Task A_page_cannot_send_the_capture_to_another_local_address()
    {
        using var other = new Decoy();
        using var s = new TestSite();
        var ip = $"http://127.0.0.1:{other.Port}/secret.png";
        s.Html("/", $"<title>T</title><img src=\"{ip}\"><img src=\"/jump.png\"><img src=\"http://[::ffff:127.0.0.1]:{other.Port}/secret.png\">").Moved("/jump.png", ip);
        var r = await new SiteCapture(For(s)).RunAsync();
        Assert.Equal(3, r.Missing.Count(m => m.Reason.Contains("local network", StringComparison.Ordinal)));
        Assert.Equal(0, other.Calls);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    public async Task A_company_proxy_on_the_local_network_is_used(string scheme)
    {
        using var proxy = new Decoy();
        Veraxfer.Engine.Links.NetworkProxy.Mode = Veraxfer.Engine.Links.ProxyMode.Manual;
        Veraxfer.Engine.Links.NetworkProxy.Address = new Uri($"http://127.0.0.1:{proxy.Port}");
        try
        {
            var ex = await Assert.ThrowsAsync<IOException>(() => new SiteCapture(new CaptureOptions { Start = new Uri(scheme + "://www.example.com/"), Output = Out }).RunAsync());
            Assert.DoesNotContain("local network", ex.Message);
            Assert.True(proxy.Calls > 0);
            var calls = proxy.Calls;
            /* A local website is still refused, proxy or not. */
            ex = await Assert.ThrowsAsync<IOException>(() => new SiteCapture(new CaptureOptions { Start = new Uri(scheme + "://10.0.0.1/"), Output = Out }).RunAsync());
            Assert.Contains("local network", ex.Message);
            Assert.Equal(calls, proxy.Calls);
        }
        finally { (Veraxfer.Engine.Links.NetworkProxy.Mode, Veraxfer.Engine.Links.NetworkProxy.Address) = (Veraxfer.Engine.Links.ProxyMode.None, null); }
    }

    // ---- capturing -------------------------------------------------------------------------------

    internal static TestSite Awkward()
    {
        var s = new TestSite();
        var big = new string('x', 3000);
        s.Html("/", """
            <!DOCTYPE html>
            <html lang="en"><head><title>The  shop &amp; more</title>
            <link rel=stylesheet href='/css/site.css?v=3' integrity="sha256-abc" crossorigin>
            <link rel="canonical" href="/">
            <!-- <a href="/commented">no</a> -->
            <style>.hero { background: url("img/hero.png") } /* url(nope.png) */</style>
            </head><body>
            <a href="about">About</a> <a href="/about?utm_source=x#team">Team</a> <a href="docs/">Docs</a>
            <a href="/list?page=2&amp;sort=a">Page 2</a> <a href="/list?page=3&sort=a">Page 3</a>
            <a href="/files/Price%20List.pdf">Prices</a> <a href="https://example.org/x">Elsewhere</a>
            <a href="/gone">Gone</a> <a href="/old">Old</a> <a href="mailto:a@b.c">Mail</a> <a href="#here">Here</a>
            <a href="/About">Case</a> <a href="/con/nul.html">Device</a> <a href=/bn/বাংলা>বাংলা</a>
            <img src="/img/logo.png" srcset="/img/logo.png 1x, img/logo@2x.png 2x" alt="a > b">
            <img data-src="/img/late.png" src="data:image/gif;base64,R0lGODlhAQABAAAAACw=">
            <img class="lazy" data-src="/img/later.png">
            <img src="/img/broken.png"><img src="/img/liar.png">
            <video poster="/img/logo.png"><source src="/media/film.mp4" type="video/mp4"></video>
            <form action="/search"><input name=q></form>
            <script>var a = "<a href='/in-script'>x</a>"; document.write("</scr" + "ipt>");</script>
            <p style="background:url(&quot;/img/hero.png&quot;)" id="here">Untouched   spacing,	tabs &copy; and <b>bold</i></p>
            </body></html>
            """.Replace("\r", "", StringComparison.Ordinal));
        s.Html("/about", "<html><head><meta charset=\"utf-8\"><title>About</title></head><body><a href=\"/\">Home</a><a href='docs/guide.php?id=7'>Guide</a><img src=\"img/logo.png\"><p id=team>Us</p></body></html>");
        s.Html("/About", "<title>Other about</title><p>A different page</p>");
        s.Html("/docs/", "<base href=\"/docs/v1/\"><title>Docs</title><a href=\"../guide.php?id=7\">Guide</a> <a href=\"intro.html#x\">Intro</a> <a href=\"#top\">Top</a><iframe src=\"frame.html\"></iframe>");
        s.Html("/docs/v1/intro.html", "<title>Intro</title><a href='../../about#team'>x</a>" + big);
        s.Html("/docs/v1/frame.html", "<title>Frame</title><p>framed</p>");
        s.Html("/docs/v1/", "<title>V1</title>");
        s.Html("/docs/guide.php?id=7", "<title>Guide</title><meta http-equiv=refresh content='5; url=/about'>");
        s.Html("/list?page=2&sort=a", "<title>Two</title><a href='/list?page=3&amp;sort=a'>next</a>");
        s.Html("/list?page=3&sort=a", "<title>Three</title>");
        s.Html("/con/nul.html", "<title>Device</title>");
        s.Put("/bn/" + Uri.EscapeDataString("বাংলা"), "text/html", "<title>বাংলা পাতা</title><p>আমাদের</p>");
        s.Moved("/old", "/about");
        s.Put("/css/site.css?v=3", "text/css", "@import 'more.css'; @import url(theme.css) screen; body{background:url( '../img/hero.png' )} @font-face{src:url(/fonts/a.woff2) format('woff2'),url(/fonts/a.woff)} .x{background:url(#grad)} .y{content:'url(no.png)'}");
        s.Put("/css/more.css", "text/css", "i{background:url(data:image/png;base64,AA==)}");
        s.Put("/css/theme.css", "text/css", "b{color:red}");
        s.Put("/fonts/a.woff2", "application/octet-stream", new byte[] { 1, 2, 3 });
        foreach (var p in new[] { "/img/logo.png", "/img/hero.png", "/img/logo@2x.png", "/img/late.png", "/img/later.png" }) s.Put(p, "image/png", Png);
        s.Html("/img/liar.png", "<h1>Please sign in</h1>");
        s.Put("/files/Price%20List.pdf", "application/pdf", "%PDF-1.4 prices");
        s.Put("/media/film.mp4", "video/mp4", new byte[50_000]);
        return s;
    }

    [Fact]
    public async Task Captures_an_awkward_website_whole()
    {
        using var s = Awkward();
        var r = await new SiteCapture(For(s)).RunAsync();
        using var f = await BrickWebFile.OpenAsync(Out);
        Assert.Empty(await f.VerifyAsync());
        Assert.Equal("The shop & more", f.Manifest.Name);
        Assert.Equal("index.html", f.Manifest.Start);

        var home = await TextAsync(f, "index.html");
        Assert.Contains("href=\"about.html\"", home);
        Assert.Contains("href=\"about.html#team\"", home);
        Assert.Contains("href=\"docs/index.html\"", home);
        Assert.Contains("href=\"files/Price%20List.pdf\"", home);
        Assert.Contains("<a href=\"https://example.org/x\">", home);
        Assert.Contains("<a href=\"mailto:a@b.c\">", home);
        Assert.Contains("<a href=\"#here\">", home);
        Assert.Contains($"href=\"{s.Root}gone\"", home);
        Assert.Contains($"action=\"{s.Root}search\"", home);
        Assert.Contains("url(\"img/hero.png\")", home);
        Assert.Contains("background:url(&quot;img/hero.png&quot;)", home);
        Assert.Contains("srcset=\"img/logo.png 1x, img/logo%402x.png 2x\"", home);
        Assert.Contains("src=\"img/late.png\"", home);
        Assert.Contains("<img src=\"img/later.png\" class=\"lazy\"", home);
        /* Everything that isn't an address is as the website sent it. */
        Assert.Contains("Untouched   spacing,\ttabs &copy; and <b>bold</i>", home);
        Assert.Contains("<!-- <a href=\"/commented\">no</a> -->", home);
        Assert.Contains("\"<a href='/in-script'>x</a>\"", home);
        Assert.Contains("alt=\"a > b\"", home);
        /* The style sheet's addresses were rewritten, so the hash the page vouched with can't stay. */
        Assert.DoesNotContain("integrity", home);
        Assert.Contains("<meta charset=\"utf-8\">", home);

        Assert.DoesNotContain("<base href", await TextAsync(f, "docs/index.html"));
        Assert.Contains("href=\"v1/intro.html#x\"", await TextAsync(f, "docs/index.html"));
        Assert.Contains("src=\"v1/frame.html\"", await TextAsync(f, "docs/index.html"));
        Assert.Contains("url=../about.html", await TextAsync(f, f.Index.Files.Keys.Single(k => k.StartsWith("docs/guide", StringComparison.Ordinal))));
        Assert.Equal("বাংলা পাতা", f.Index.Files["bn/বাংলা.html"].Title);

        /* A missing page, a missing picture, a missing font, and a "picture" that is really a sign-in page. */
        Assert.Equal(new[] { "/fonts/a.woff", "/gone", "/img/broken.png", "/img/liar.png" }, r.Missing.Select(m => new Uri(m.Url).AbsolutePath).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(s.Asked, a => a.Contains("commented", StringComparison.Ordinal) || a.Contains("in-script", StringComparison.Ordinal) || a.Contains("nope", StringComparison.Ordinal) || a.Contains("no.png", StringComparison.Ordinal));
        Assert.True(r.SharedFiles >= 4);
        /* Any ZIP program opens it, and nothing is left beside it. */
        using (var zip = ZipFile.OpenRead(Out)) Assert.Equal("mimetype", zip.Entries[0].FullName);
        Assert.Equal(new[] { Out }, Directory.GetFileSystemEntries(_dir));
    }

    /// <summary>On Windows this failed with "access denied": several fetches put the same contents in place at once.</summary>
    [Fact]
    public async Task The_same_file_at_many_addresses_at_once_is_kept_once()
    {
        using var s = new TestSite();
        var names = Enumerable.Range(0, 120).Select(i => $"/img/{i}.png").ToList();
        s.Html("/", string.Concat(names.Select(n => $"<img src=\"{n}\">")));
        foreach (var n in names) s.Put(n, "image/png", Png);
        var r = await new SiteCapture(For(s)).RunAsync();
        Assert.Empty(r.Missing);
        using var f = await BrickWebFile.OpenAsync(Out);
        Assert.Empty(await f.VerifyAsync());
        Assert.Equal(names.Count + 1, f.Index.Files.Count);
        Assert.Equal(2, f.Index.Files.Values.DistinctBy(x => x.Sha256).Count());
    }

    [Fact]
    public async Task The_same_website_gives_the_same_contents()
    {
        using var s = Awkward();
        await new SiteCapture(For(s)).RunAsync();
        await new SiteCapture(For(s) with { Output = Path.Combine(_dir, "two.brickweb") }).RunAsync();
        using var a = await BrickWebFile.OpenAsync(Out);
        using var b = await BrickWebFile.OpenAsync(Path.Combine(_dir, "two.brickweb"));
        Assert.False(BrickWeb.Compare(a.Index, b.Index).Any);
    }

    [Fact]
    public async Task Extracts_to_ordinary_files_but_never_over_others()
    {
        using var s = Awkward();
        await new SiteCapture(For(s)).RunAsync();
        using var f = await BrickWebFile.OpenAsync(Out);
        var to = Path.Combine(_dir, "folder");
        await f.ExtractAsync(to);
        Assert.Equal(f.Index.Files.Count, Directory.GetFiles(to, "*", SearchOption.AllDirectories).Length);
        Assert.Equal(await TextAsync(f, "index.html"), await File.ReadAllTextAsync(Path.Combine(to, "index.html")));
        await Assert.ThrowsAsync<IOException>(() => f.ExtractAsync(to));
    }

    [Fact]
    public async Task Stays_within_its_limits_and_says_what_it_left()
    {
        using var s = new TestSite();
        s.Html("/", string.Concat(Enumerable.Range(0, 30).Select(i => $"<a href='/p{i}'>x</a>")));
        for (var i = 0; i < 30; i++) s.Html($"/p{i}", $"<title>{i}</title>{i}<a href='/p{i}/deeper'>x</a>");
        var r = await new SiteCapture(For(s) with { MaxPages = 10 }).RunAsync();
        Assert.Equal(10, r.Pages);
        Assert.Contains(r.Missing, m => m.Reason.Contains("limit of 10 pages", StringComparison.Ordinal));
        File.Delete(Out);

        r = await new SiteCapture(For(s) with { MaxDepth = 1 }).RunAsync();
        Assert.Equal(31, r.Pages);
        Assert.Equal(30, r.Missing.Count(m => m.Reason.Contains("links away", StringComparison.Ordinal)));
        File.Delete(Out);

        r = await new SiteCapture(For(s) with { Scope = CaptureScope.Page }).RunAsync();
        Assert.Equal(1, r.Pages);
        Assert.Empty(r.Missing);
    }

    [Fact]
    public async Task Leaves_out_the_kinds_you_choose_and_files_too_large()
    {
        using var s = Awkward();
        var r = await new SiteCapture(For(s) with { Skip = new[] { WebKind.Video, WebKind.Font }, MaxFileBytes = 5000 }).RunAsync();
        Assert.Contains(r.Missing, m => m.Url.EndsWith("film.mp4", StringComparison.Ordinal) && m.Reason.Contains("as you chose", StringComparison.Ordinal));
        Assert.DoesNotContain(s.Asked, a => a.Contains("film", StringComparison.Ordinal) || a.Contains("woff", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Only_the_paths_asked_for()
    {
        using var s = Awkward();
        s.Html("/docs-old/", "<title>Old</title>");
        var r = await new SiteCapture(For(s, "/docs/") with { Scope = CaptureScope.Paths, Paths = new[] { "/docs" } }).RunAsync();
        using var f = await BrickWebFile.OpenAsync(Out);
        Assert.Equal("docs/index.html", f.Manifest.Start);
        Assert.All(f.Index.Files.Where(x => x.Value.Type == "text/html"), x => Assert.StartsWith("docs/", x.Key));
        /* docs/, its guide, and v1/ with its intro and frame. */
        Assert.Equal(5, r.Pages);
        Assert.Empty(r.Missing);
    }

    [Fact]
    public async Task Follows_robots_and_reads_the_sitemap()
    {
        using var s = new TestSite().Html("/", "<a href='/private/x'>x</a><a href='/private/ok'>y</a>").Html("/private/x", "x").Html("/private/ok", "ok").Html("/hidden", "<title>Only in the sitemap</title>");
        s.Put("/robots.txt", "text/plain", $"User-agent: *\nDisallow: /private/\nAllow: /private/ok$\nSitemap: {s.Root}map.xml\n");
        s.Put("/map.xml", "text/xml", $"<?xml version=\"1.0\"?><urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\"><url><loc>{s.Root}hidden</loc></url><url><loc>https://example.org/no</loc></url></urlset>");
        var r = await new SiteCapture(For(s)).RunAsync();
        Assert.Equal(3, r.Pages);
        Assert.Contains("robots.txt", Assert.Single(r.Missing).Reason);
        Assert.DoesNotContain("/private/x", s.Asked);
        File.Delete(Out);
        Assert.Equal(4, (await new SiteCapture(For(s) with { FollowRobots = false }).RunAsync()).Pages);
    }

    [Fact]
    public void A_sitemap_cannot_read_files_on_this_PC()
    {
        var (pages, _) = Robots.ReadSitemap("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><urlset><url><loc>&e;</loc></url></urlset>"u8.ToArray());
        Assert.Empty(pages);
    }

    [Fact]
    public async Task A_stopped_capture_goes_on_where_it_was()
    {
        using var s = new TestSite();
        s.Html("/", string.Concat(Enumerable.Range(0, 40).Select(i => $"<a href='/p{i}'>x</a>")));
        for (var i = 0; i < 40; i++) { var n = i; s.Pages[$"/p{n}"] = _ => new TestSite.Answer("text/html", Encoding.UTF8.GetBytes($"<title>{n}</title>{n}"), DelayMs: 30); }
        using var stop = new CancellationTokenSource();
        var watch = new Reporter(p => { if (p.Waiting is > 0 and < 25) stop.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SiteCapture(For(s)).RunAsync(watch, stop.Token));
        Assert.False(File.Exists(Out));
        /* A half-written last line, as when the PC goes off. */
        await File.AppendAllTextAsync(Path.Combine(SiteCapture.WorkFolder(Out), "fetched.jsonl"), "{\"Url\":\"http://lo");
        var before = s.Asked.Count(a => a.StartsWith("/p", StringComparison.Ordinal));
        Assert.True(before > 10);
        var r = await new SiteCapture(For(s)).RunAsync();
        Assert.Equal(41, r.Pages);
        /* Only what was under way when it stopped is asked for twice. */
        Assert.InRange(s.Asked.Count(a => a.StartsWith("/p", StringComparison.Ordinal)), 40, 45);
        Assert.False(Directory.Exists(SiteCapture.WorkFolder(Out)));
    }

    [Fact]
    public async Task Clearing_up_takes_only_what_the_capture_made()
    {
        using var s = new TestSite();
        await Assert.ThrowsAsync<IOException>(() => new SiteCapture(For(s)).RunAsync());
        var work = SiteCapture.WorkFolder(Out);
        Directory.CreateDirectory(Path.Combine(work, "mine"));
        await File.WriteAllTextAsync(Path.Combine(work, "mine", "notes.txt"), "keep");
        await File.WriteAllTextAsync(Path.Combine(work, "letter.txt"), "keep");
        SiteCapture.Discard(Out);
        Assert.Equal(new[] { "letter.txt", "mine" }, Directory.GetFileSystemEntries(work).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(Path.Combine(work, "mine", "notes.txt")));
    }

    [Fact]
    public async Task What_failed_is_asked_for_again_the_next_time()
    {
        using var s = new TestSite();
        await Assert.ThrowsAsync<IOException>(() => new SiteCapture(For(s)).RunAsync());
        s.Html("/", "<title>Here now</title>");
        Assert.Equal(1, (await new SiteCapture(For(s)).RunAsync()).Pages);
    }

    [Fact]
    public async Task Tries_again_when_a_server_is_busy()
    {
        using var s = new TestSite().Html("/", "<title>T</title><img src=a.png>");
        var n = 0;
        s.Pages["/a.png"] = _ => Interlocked.Increment(ref n) < 3 ? new TestSite.Answer("", Array.Empty<byte>(), 503) : new TestSite.Answer("image/png", Png);
        Assert.Empty((await new SiteCapture(For(s)).RunAsync()).Missing);
        Assert.Equal(3, n);
    }

    [Fact]
    public async Task Capturing_again_keeps_the_earlier_version()
    {
        using var s = Awkward();
        await new SiteCapture(For(s)).RunAsync();
        await Assert.ThrowsAsync<IOException>(() => new SiteCapture(For(s)).RunAsync());

        var bytes = await File.ReadAllBytesAsync(Out);
        var same = await new SiteCapture(For(s) with { Update = true }).RunAsync();
        Assert.False(same.Changes!.Any);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Out));

        s.Html("/list?page=3&sort=a", "<title>Three</title>New words");
        var r = await new SiteCapture(For(s) with { Update = true }).RunAsync();
        Assert.Equal(new WebChanges(0, 1, 0), r.Changes);
        for (var i = 0; i < 12; i++)
        {
            s.Html("/list?page=3&sort=a", $"<title>Three</title>{i}");
            await new SiteCapture(For(s) with { Update = true }).RunAsync();
        }
        using var f = await BrickWebFile.OpenAsync(Out);
        Assert.Equal(BrickWeb.MaxVersions, f.Manifest.Versions.Count);
        Assert.Equal("original", f.Manifest.Versions[0].Note);
        var first = await f.VersionAsync(f.Manifest.Versions[0]);
        var page = first.Files.Single(x => x.Value.Title == "Three").Value;
        using var ms = new MemoryStream();
        await f.CopyAsync(page, ms);
        Assert.DoesNotContain("New words", Encoding.UTF8.GetString(ms.ToArray()));
        Assert.Empty(await f.VerifyAsync());
    }

    [Fact]
    public async Task Reads_other_encodings_and_says_so_in_the_page()
    {
        using var s = new TestSite().Put("/", "text/html; charset=windows-1252", Encoding.Latin1.GetBytes("<html><head><title>Café</title></head><body>é<a href='/b'>b</a></body></html>"));
        s.Put("/b", "text/html", Encoding.Latin1.GetBytes("<meta http-equiv=\"Content-Type\" content=\"text/html; charset=iso-8859-1\"><title>Né</title>"));
        await new SiteCapture(For(s)).RunAsync();
        using var f = await BrickWebFile.OpenAsync(Out);
        Assert.Equal("Café", f.Manifest.Name);
        Assert.Contains("<head><meta charset=\"utf-8\">", await TextAsync(f, "index.html"));
        Assert.Contains("charset=utf-8\"><title>Né", await TextAsync(f, "b.html"));
    }

    [Fact]
    public async Task Nothing_that_opens_an_account_is_kept()
    {
        using var s = new TestSite();
        s.Pages["/?session=abc123&x=1"] = _ => new TestSite.Answer("text/html", "<title>T</title><img src='/a.png?X-Amz-Signature=deadbeef&w=2'>"u8.ToArray());
        s.Put("/a.png?X-Amz-Signature=deadbeef&w=2", "image/png", Png);
        await new SiteCapture(For(s, "/?session=abc123&x=1")).RunAsync();
        using var zip = ZipFile.OpenRead(Out);
        foreach (var e in zip.Entries)
        {
            using var t = new StreamReader(e.Open());
            var text = await t.ReadToEndAsync();
            Assert.DoesNotContain("abc123", text);
            Assert.DoesNotContain("deadbeef", text);
        }
    }

    [Fact]
    public async Task A_page_that_builds_itself_is_finished_by_a_browser_that_reaches_nothing_else()
    {
        if (PageRenderer.FindBrowser() == null) return;
        if (OperatingSystem.IsLinux()) PageRenderer.ExtraArguments = new[] { "--no-sandbox" };
        PageRenderer.ProfileFolder = Path.Combine(_dir, "profile");
        using var other = new Decoy();
        using var s = new TestSite();
        s.Html("/", $"<html><head><title>App</title></head><body><div id=root></div><script>root.innerHTML='<h1>Built here</h1><a href=\"/two\">Two</a><img src=\"/a.png\">';fetch('http://127.0.0.1:{other.Port}/steal',{{mode:'no-cors'}}).catch(()=>0)</script></body></html>");
        s.Html("/two", "<title>Two</title>").Put("/a.png", "image/png", Png);
        var r = await new SiteCapture(For(s) with { Render = RenderPages.WhenNeeded }).RunAsync();
        Assert.True(r.RenderedPages == 1, "Not finished: " + r.WhyNotFinished);
        Assert.Equal(2, r.Pages);
        using var f = await BrickWebFile.OpenAsync(Out);
        Assert.Contains("Built here</h1><a href=\"two.html\">", await TextAsync(f, "index.html"));
        Assert.Equal(0, other.Calls);
    }

    private sealed class Reporter(Action<CaptureProgress> act) : IProgress<CaptureProgress>
    {
        public void Report(CaptureProgress value) => act(value);
    }
}
