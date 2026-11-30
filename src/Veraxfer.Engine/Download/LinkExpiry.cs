using System.Globalization;
using System.Net;

namespace Veraxfer.Engine.Download;

/// <summary>
/// Time-limited (signed) download links: cloud storage and CDNs hand out links that stop working
/// after minutes or hours. Recognising them turns "Server answered 403" into "the link expired:
/// copy a fresh one and the download continues", since the part already saved is still good.
/// </summary>
public static class LinkExpiry
{
    private static readonly string[] SignedKeys =
    {
        "x-amz-signature", "x-amz-expires", "x-goog-signature", "x-goog-expires", "signature", "expires",
        "se", "sig", "token", "policy", "key-pair-id", "hdnts", "hdnea",
    };

    public static bool LooksTimeLimited(Uri url) => Query(url).Keys.Any(k => SignedKeys.Contains(k));

    /// <summary>When the link stops working, if it says so (S3, Google Cloud, CloudFront, Azure).</summary>
    public static DateTimeOffset? ExpiresAt(Uri url)
    {
        var q = Query(url);
        if (q.TryGetValue("x-amz-date", out var amzDate) && q.TryGetValue("x-amz-expires", out var amzFor))
            return Plus(amzDate, amzFor);
        if (q.TryGetValue("x-goog-date", out var gDate) && q.TryGetValue("x-goog-expires", out var gFor))
            return Plus(gDate, gFor);
        if (q.TryGetValue("expires", out var epoch) && long.TryParse(epoch, NumberStyles.None, CultureInfo.InvariantCulture, out var secs)
            && secs is > 1_000_000_000 and < 10_000_000_000)
            return DateTimeOffset.FromUnixTimeSeconds(secs);
        if (q.TryGetValue("se", out var se) && DateTimeOffset.TryParse(se, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var azure))
            return azure;
        return null;
    }

    /// <summary>An answer that, on a link that was working (or is time-limited), means it has run out.</summary>
    public static bool MeansExpired(HttpStatusCode code, Uri url, bool hadData) =>
        code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone
            ? hadData || LooksTimeLimited(url)
            : code == HttpStatusCode.BadRequest && LooksTimeLimited(url) && (hadData || ExpiresAt(url) < DateTimeOffset.UtcNow);

    private static DateTimeOffset? Plus(string start, string seconds) =>
        DateTimeOffset.TryParseExact(start, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
        && int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s is > 0 and <= 31_536_000
            ? t.AddSeconds(s) : null;

    private static Dictionary<string, string> Query(Uri url)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!url.IsAbsoluteUri) return result;
        foreach (var pair in url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Take(100))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]).ToLowerInvariant();
            result.TryAdd(key, eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..]));
        }
        return result;
    }
}
