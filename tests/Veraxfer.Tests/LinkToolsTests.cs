using Veraxfer.Engine.Download;
using Xunit;

namespace Veraxfer.Tests;

public class LinkToolsTests
{
    [Fact]
    public void Link_list_needs_the_marker_and_keeps_web_links_once()
    {
        Assert.Null(LinkList.Parse("https://a.example/x.zip"));
        var list = LinkList.Parse("VeraXfer links v1\r\nhttps://a.example/x.zip\nhttps://a.example/x.zip\nfile:///C:/secret.txt\njavascript:alert(1)\nnot a link\nhttp://b.example/y.iso\n");
        Assert.NotNull(list);
        Assert.Equal(new[] { "https://a.example/x.zip", "http://b.example/y.iso" }, list!.Select(u => u.AbsoluteUri));
    }

    [Fact]
    public void Filter_and_files_only()
    {
        var zip = new Uri("https://a.example/dl/Setup%20v2.zip?x=1");
        var page = new Uri("https://a.example/about.html");
        Assert.Equal("Setup v2.zip", LinkList.NameOf(zip));
        Assert.True(LinkList.Matches(zip, "pdf zip"));
        Assert.True(LinkList.Matches(zip, "*.zip"));
        Assert.True(LinkList.Matches(zip, "dl"));
        Assert.False(LinkList.Matches(page, "zip"));
        Assert.True(LinkList.Matches(page, ""));
        Assert.True(LinkList.LooksLikeFile(zip));
        Assert.False(LinkList.LooksLikeFile(page));
        Assert.False(LinkList.LooksLikeFile(new Uri("https://a.example/folder/")));
    }

    [Fact]
    public void Ranges_keep_zeros_and_multiply()
    {
        Assert.Null(UrlPattern.Expand("https://a.example/file.zip"));
        var r = UrlPattern.Expand("https://a.example/report_[008-011].pdf")!;
        Assert.Equal(new[] { "https://a.example/report_008.pdf", "https://a.example/report_009.pdf", "https://a.example/report_010.pdf", "https://a.example/report_011.pdf" }, r);
        var two = UrlPattern.Expand("https://a.example/[a-c]/[1-2].bin")!;
        Assert.Equal(6, two.Count);
        Assert.Equal("https://a.example/a/1.bin", two[0]);
        Assert.Equal("https://a.example/c/2.bin", two[^1]);
        Assert.Equal(new[] { "x9", "x10" }, UrlPattern.Expand("x[9-10]")!);
    }

    [Fact]
    public void Ranges_refuse_too_many_and_mixed()
    {
        Assert.Throws<ArgumentException>(() => UrlPattern.Expand("x[1-20000]"));
        Assert.Throws<ArgumentException>(() => UrlPattern.Expand("x[1-200][1-200]"));
        Assert.Throws<ArgumentException>(() => UrlPattern.Expand("x[a-Z]"));
    }

    [Fact]
    public void Bookmark_only_reads_web_links_and_writes_the_marker()
    {
        var b = LinkList.Bookmark;
        Assert.StartsWith("javascript:", b);
        Assert.Contains(LinkList.Marker, b);
        Assert.Contains("veraxfer://links", b);
        Assert.DoesNotContain("cookie", b);
        Assert.DoesNotContain("fetch(", b);
    }
}

[Collection(AppDataCollection.Name)]
public class NewLinkTests
{
    [Fact]
    public void A_fresh_link_to_another_site_never_carries_the_old_cookies()
    {
        using var m = new Veraxfer.Engine.Jobs.JobManager(new Veraxfer.Engine.Store.Settings());
        var dir = Directory.CreateTempSubdirectory("vxnewlink").FullName;
        try
        {
            var job = m.AddDownload(new DownloadRequest { Url = new Uri("http://127.0.0.1:9/a.bin"), OutputFolder = dir, CookieHeader = "session=old" });
            m.Pause(job);
            for (var i = 0; i < 50 && job.Active; i++) Thread.Sleep(100);
            Assert.True(m.UseNewLink(job, new Uri("http://127.0.0.1:9/a.bin?fresh=1")));
            Assert.Equal("session=old", job.Request!.CookieHeader);
            m.Pause(job);
            for (var i = 0; i < 50 && job.Active; i++) Thread.Sleep(100);
            Assert.True(m.UseNewLink(job, new Uri("http://localhost:9/a.bin")));
            Assert.Null(job.Request!.CookieHeader);
            m.Pause(job);
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }
}
