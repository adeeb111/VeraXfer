using Veraxfer.Engine.Web;
using Xunit;

namespace Veraxfer.Tests;

public sealed class BrowserAddressTests
{
    [Theory]
    [InlineData("example.org/files", "https://example.org/files")]
    [InlineData("  http://example.org ", "http://example.org/")]
    [InlineData("localhost:8080/a", "https://localhost:8080/a")]
    [InlineData("192.0.2.7", "https://192.0.2.7/")]
    [InlineData("example.org/?next=a:b", "https://example.org/?next=a:b")]
    public void A_web_address_is_read(string typed, string expected) => Assert.Equal(expected, BrowserAddress.Read(typed)?.ToString());

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("two words")]
    [InlineData("word")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://example.org/x")]
    [InlineData("data:text/html,x")]
    [InlineData("https://")]
    public void Anything_else_is_not(string? typed) => Assert.Null(BrowserAddress.Read(typed));

    [Theory]
    [InlineData("https://example.org/a.zip", false, false, BrowserFetch.VeraXfer)]
    [InlineData("https://example.org/a.zip", true, false, BrowserFetch.Browser)]
    [InlineData("https://example.org/a.zip", false, true, BrowserFetch.Browser)]
    [InlineData("blob:https://example.org/3f2a", false, false, BrowserFetch.Browser)]
    [InlineData("data:text/plain,hello", false, false, BrowserFetch.Browser)]
    [InlineData("file:///C:/secret.txt", false, true, BrowserFetch.Nobody)]
    public void Who_fetches_goes_by_where_the_file_is(string file, bool form, bool keep, BrowserFetch who) =>
        Assert.Equal(who, BrowserAddress.Who(new Uri(file), form, keep));

    [Theory]
    [InlineData("https://a.org/list?key=1#x", "https://a.org/f.zip", "https://a.org/list?key=1")]
    [InlineData("https://a.org/list?key=1", "https://cdn.b.org/f.zip", "https://a.org/")]
    [InlineData("https://a.org/list", "http://a.org/f.zip", null)]
    [InlineData("about:blank", "https://a.org/f.zip", null)]
    public void Another_site_learns_only_the_name_of_the_page_s_site(string page, string file, string? told) =>
        Assert.Equal(told, BrowserAddress.Referrer(new Uri(page), new Uri(file))?.ToString());

    [Fact]
    public void Cookies_become_one_header_and_a_line_break_never_gets_in()
    {
        Assert.Equal("a=1; b=x=y", BrowserAddress.CookieHeader(new[] { ("a", "1"), ("b", "x=y"), ("bad", "1\r\nHost: evil") }));
        Assert.Null(BrowserAddress.CookieHeader(Array.Empty<(string, string)>()));
    }
}
