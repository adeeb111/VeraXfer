using System.Net;
using System.Net.Http.Headers;

namespace Veraxfer.Engine.Download;

/// <summary>What the server told us before any segment is fetched.</summary>
public sealed record ProbeResult(
    Uri FinalUri,
    long? Length,
    bool AcceptsRanges,
    string? StrongETag,
    DateTimeOffset? SafeLastModified,
    string? FileName)
{
    /// <summary>
    /// Parallel segments are only allowed with a strong validator, so file versions can never mix.
    /// A weak ETag (W/"...") or no validator means one connection only.
    /// </summary>
    public bool CanSegment => AcceptsRanges && Length is > 0 && (StrongETag != null || SafeLastModified != null);

    /// <summary>The value sent in If-Range on every segment request.</summary>
    public RangeConditionHeaderValue? IfRange =>
        StrongETag != null ? new RangeConditionHeaderValue(new EntityTagHeaderValue(StrongETag))
        : SafeLastModified is { } lm ? new RangeConditionHeaderValue(lm)
        : null;
}

public static class RangeProbe
{
    private const int MaxRedirects = 8;

    /// <summary>How long the first request may wait for the server's answer.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static async Task<ProbeResult> ProbeAsync(HttpClient client, Uri uri, DownloadRequest request, CancellationToken ct)
    {
        var current = uri;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var msg = new HttpRequestMessage(HttpMethod.Get, current);
            msg.Headers.Range = new RangeHeaderValue(0, 0);
            ApplyHeaders(msg, request, sameOriginAsStart: SameOrigin(uri, current));

            HttpResponseMessage sent;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(Timeout);
                try { sent = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"The server did not answer within {Timeout.TotalSeconds:0} seconds.");
                }
            }
            using var resp = sent;

            if (IsRedirect(resp.StatusCode) && resp.Headers.Location is { } loc)
            {
                var next = loc.IsAbsoluteUri ? loc : new Uri(current, loc);
                /* A secure link is never quietly turned into an unencrypted one, where the file could be swapped on the way. */
                if (current.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp)
                    throw new InvalidOperationException($"The site moved this download from a secure (https) address to an unencrypted one ({next.Host}). It wasn't followed; paste the http address yourself if you trust it.");
                current = next;
                continue;
            }
            /* A sign-in request is answered by the person, not retried: say what the site accepts. */
            if (resp.StatusCode == HttpStatusCode.Unauthorized && resp.Headers.WwwAuthenticate.Count > 0)
                throw WebSignIn.FromResponse(resp, current, hadCredentials: request.SignIn != null && SameOrigin(uri, current));
            /* An empty file has no byte 0 to send: servers that follow the standard answer 416 with a total of 0.
               That is a file of nothing, not an error; it is fetched with a plain request. */
            var empty = resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && resp.Content.Headers.ContentRange is { Length: 0 };
            if (!empty) resp.EnsureSuccessStatusCode();

            long? length = null;
            var accepts = false;
            if (empty) { }
            else if (resp.StatusCode == HttpStatusCode.PartialContent && resp.Content.Headers.ContentRange is { Length: { } total })
            {
                length = total;
                accepts = true;
            }
            else if (resp.StatusCode != HttpStatusCode.PartialContent)
            {
                length = resp.Content.Headers.ContentLength;
            }
            /* A 206 with no total ("bytes 0-0/*"): its Content-Length is the 1-byte probe, not
               the file, so the size stays unknown. */

            string? strong = null;
            if (resp.Headers.ETag is { IsWeak: false } etag) strong = etag.Tag;

            // Last-Modified is only a usable validator when it is clearly older than the response Date.
            DateTimeOffset? safeLm = null;
            if (resp.Content.Headers.LastModified is { } lm)
            {
                var date = resp.Headers.Date ?? DateTimeOffset.UtcNow;
                if (date - lm >= TimeSpan.FromSeconds(60)) safeLm = lm;
            }

            var name = resp.Content.Headers.ContentDisposition?.FileNameStar
                       ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"');

            return new ProbeResult(current, length, accepts, strong, safeLm, name);
        }
        throw new HttpRequestException("Too many redirects");
    }

    internal static void ApplyHeaders(HttpRequestMessage msg, DownloadRequest request, bool sameOriginAsStart)
    {
        if (!string.IsNullOrEmpty(request.UserAgent)) msg.Headers.TryAddWithoutValidation("User-Agent", request.UserAgent);
        /* Like a browser: the full page address only to the same origin; elsewhere just the
           origin (scheme and host), never the path or query. */
        if (request.Referrer is { } referrer)
            msg.Headers.Referrer = SameOrigin(referrer, msg.RequestUri!) ? referrer : new Uri(referrer.GetLeftPart(UriPartial.Authority) + "/");
        // Cookies and Authorization never travel to a different origin after a redirect.
        if (sameOriginAsStart)
        {
            if (!string.IsNullOrEmpty(request.CookieHeader)) msg.Headers.TryAddWithoutValidation("Cookie", request.CookieHeader);
            if (request.Authorization != null) msg.Headers.Authorization = request.Authorization;
        }
    }

    internal static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

    private static bool IsRedirect(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
}
