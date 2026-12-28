namespace Veraxfer.Engine.Web;

/// <summary>Who fetches a file that a page in VeraXfer's browser window offers.</summary>
public enum BrowserFetch { VeraXfer, Browser, Nobody }

/// <summary>What VeraXfer's browser window may open, and who fetches a file it is offered. No website has rules of its own here.</summary>
public static class BrowserAddress
{
    /// <summary>A typed address as a web address, or null. Never a search: what you type goes nowhere but to the site you named.</summary>
    public static Uri? Read(string? typed)
    {
        var text = typed?.Trim() ?? "";
        if (text.Length == 0 || text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return null;
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            /* "localhost:8080" is a name and a port; "javascript:..." and "file:..." are not addresses of a site */
            var host = text.Split('/', '?', '#')[0];
            var colon = host.IndexOf(':');
            if (colon >= 0 && !host.StartsWith('[') && !(colon < host.Length - 1 && host[(colon + 1)..].All(char.IsAsciiDigit))) return null;
            text = "https://" + text;
        }
        return Uri.TryCreate(text, UriKind.Absolute, out var u) && MayOpen(u) && (u.Host.Contains('.') || u.IsLoopback || u.HostNameType == UriHostNameType.IPv6) ? u : null;
    }

    /// <summary>Only websites: no file on this PC, no other program.</summary>
    public static bool MayOpen(Uri u) => (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) && u.Host.Length > 0;

    /// <summary>
    /// VeraXfer fetches what has an address of its own. A file the page made itself (blob:, data:), or the answer to a form
    /// that was sent, exists only in the browser: asking for its address again would give something else.
    /// </summary>
    public static BrowserFetch Who(Uri file, bool answersAForm, bool keepInBrowser) => file.Scheme switch
    {
        "blob" or "data" => BrowserFetch.Browser,
        "http" or "https" => answersAForm || keepInBrowser ? BrowserFetch.Browser : BrowserFetch.VeraXfer,
        _ => BrowserFetch.Nobody,
    };

    /// <summary>What a browser tells the file's server about the page: all of it on the same site, only the site's name to another, nothing from https to http.</summary>
    public static Uri? Referrer(Uri page, Uri file)
    {
        if (!MayOpen(page) || page.Scheme == Uri.UriSchemeHttps && file.Scheme != Uri.UriSchemeHttps) return null;
        var same = Uri.Compare(page, file, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0;
        return new Uri(page.GetComponents(same ? UriComponents.HttpRequestUrl : UriComponents.SchemeAndServer, UriFormat.UriEscaped));
    }

    /// <summary>The Cookie header for one file, from the cookies the browser itself would send there.</summary>
    public static string? CookieHeader(IEnumerable<(string Name, string Value)> cookies)
    {
        var header = string.Join("; ", cookies.Where(c => !(c.Name + c.Value).Any(char.IsControl)).Select(c => c.Name.Length == 0 ? c.Value : c.Name + "=" + c.Value));
        return header.Length == 0 ? null : header;
    }
}
