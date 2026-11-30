using System.Text;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Download;

/// <summary>
/// Shared links from cloud storage ("anyone with the link") turned into the address of the file
/// itself, so they download like any other link: Google Drive, Dropbox, OneDrive (personal and work)
/// and SharePoint. Azure Blob links with a SAS key are already direct. Private files that need a
/// sign-in aren't covered here.
/// </summary>
public static partial class CloudLinks
{
    [GeneratedRegex(@"^/file/d/([A-Za-z0-9_-]{10,200})")]
    private static partial Regex DriveFile();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{10,200}$")]
    private static partial Regex DriveId();

    /// <summary>The direct address and the service's name, or null when it isn't a share link VeraXfer knows.</summary>
    public static (Uri Direct, string Service)? ToDirect(Uri url)
    {
        if (url.Scheme != Uri.UriSchemeHttps) return null;
        var host = url.Host.ToLowerInvariant();
        var query = Query(url);

        if (host is "drive.google.com" or "docs.google.com")
        {
            var id = DriveFile().Match(url.AbsolutePath) is { Success: true } m ? m.Groups[1].Value
                : query.TryGetValue("id", out var q) && DriveId().IsMatch(q) ? q : null;
            /* A Google Docs/Sheets page isn't a file to download; only shared files are converted. */
            if (id == null || url.AbsolutePath.StartsWith("/document", StringComparison.Ordinal) || url.AbsolutePath.StartsWith("/spreadsheets", StringComparison.Ordinal)) return null;
            /* confirm=t skips Google's "too large to scan" page for big files; VeraXfer's own checks still apply. */
            return (new Uri($"https://drive.usercontent.google.com/download?id={id}&export=download&confirm=t"), "Google Drive");
        }
        if (host is "www.dropbox.com" or "dropbox.com")
        {
            if (!url.AbsolutePath.StartsWith("/s/", StringComparison.Ordinal) && !url.AbsolutePath.StartsWith("/scl/", StringComparison.Ordinal)) return null;
            query["dl"] = "1";
            return (Rebuild(url, query), "Dropbox");
        }
        if (host is "1drv.ms" or "onedrive.live.com")
        {
            /* OneDrive's documented way for a share link: /shares/u!{base64url(link)}/root/content. */
            var token = "u!" + Convert.ToBase64String(Encoding.UTF8.GetBytes(url.AbsoluteUri)).TrimEnd('=').Replace('/', '_').Replace('+', '-');
            return (new Uri($"https://api.onedrive.com/v1.0/shares/{token}/root/content"), "OneDrive");
        }
        if (host.EndsWith(".sharepoint.com", StringComparison.Ordinal) && url.AbsolutePath.Contains("/:", StringComparison.Ordinal))
        {
            query["download"] = "1";
            return (Rebuild(url, query), "OneDrive for work / SharePoint");
        }
        return null;
    }

    private static Dictionary<string, string> Query(Uri url) =>
        url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Take(50)
            .Select(p => p.Split('=', 2)).GroupBy(p => Uri.UnescapeDataString(p[0]), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Length > 1 ? Uri.UnescapeDataString(g.First()[1]) : "", StringComparer.Ordinal);

    private static Uri Rebuild(Uri url, Dictionary<string, string> query) =>
        new UriBuilder(url) { Query = string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}")) }.Uri;
}
