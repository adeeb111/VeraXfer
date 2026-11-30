using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Download;

/// <summary>
/// What to ask Windows Package Manager (winget) for: a Microsoft Store app (from its Store link or
/// product ID) or a package from winget's own catalogue (Publisher.Name). Only well-formed IDs pass,
/// so nothing else ever reaches winget's command line.
/// </summary>
public static partial class StorePackages
{
    [GeneratedRegex(@"^(9[A-Z0-9]{11}|XP[A-Z0-9]{10,12})$", RegexOptions.IgnoreCase)]
    private static partial Regex StoreId();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_+-]*(\.[A-Za-z0-9_+-]+)+$")]
    private static partial Regex WingetId();

    public static bool TryParse(string text, out string id, out bool fromStore)
    {
        id = "";
        fromStore = false;
        var t = text.Trim();
        if (t.Length is 0 or > 300) return false;
        if (StoreId().IsMatch(t)) { id = t.ToUpperInvariant(); fromStore = true; return true; }
        if (Uri.TryCreate(t, UriKind.Absolute, out var u))
        {
            var host = u.Host.ToLowerInvariant();
            var store = u.Scheme == "ms-windows-store"
                        || ((u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) && host is "apps.microsoft.com" or "www.microsoft.com" or "microsoft.com");
            if (!store) return false;
            /* The product ID is a path part (…/detail/9NBLGGH4NNS1) or the productid query value. */
            var candidates = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Concat(u.Query.TrimStart('?').Split('&').Select(p => p.Split('=')).Where(p => p.Length == 2 && p[0].Equals("productid", StringComparison.OrdinalIgnoreCase)).Select(p => p[1]));
            foreach (var c in candidates.Reverse())
                if (StoreId().IsMatch(Uri.UnescapeDataString(c))) { id = Uri.UnescapeDataString(c).ToUpperInvariant(); fromStore = true; return true; }
            return false;
        }
        if (t.Length <= 128 && WingetId().IsMatch(t)) { id = t; return true; }
        return false;
    }

    /// <summary>winget's arguments for a download, as separate values (never one command string).</summary>
    public static IReadOnlyList<string> DownloadArguments(string id, bool fromStore, string folder, bool withLicense)
    {
        var args = new List<string> { "download", "--id", id, "--exact", "--source", fromStore ? "msstore" : "winget",
            "--download-directory", folder, "--accept-package-agreements", "--accept-source-agreements" };
        if (fromStore && !withLicense) args.Add("--skip-license");
        return args;
    }
}
