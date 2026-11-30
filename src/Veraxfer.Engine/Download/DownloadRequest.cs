using System.Net.Http.Headers;

namespace Veraxfer.Engine.Download;

public sealed class DownloadRequest
{
    public required Uri Url { get; init; }
    public required string OutputFolder { get; init; }
    public string? FileName { get; init; }

    // Passed from the browser extension; only the cookies this download needs, never stored.
    public string? CookieHeader { get; init; }
    public AuthenticationHeaderValue? Authorization { get; init; }
    public Uri? Referrer { get; init; }
    public string? UserAgent { get; init; }

    /// <summary>Trusted expected hash (sidecar file, pasted by the user, or a manifest).</summary>
    public string? ExpectedSha256 { get; init; }

    /// <summary>Pin to these link ids; null = Auto among allowed links.</summary>
    public IReadOnlyList<string>? PinnedLinks { get; init; }

    public int MaxConnectionsPerLink { get; init; } = 8;
}
