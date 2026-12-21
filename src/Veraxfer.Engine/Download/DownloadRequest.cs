using System.Net.Http.Headers;

namespace Veraxfer.Engine.Download;

/// <summary>
/// A record so a recipe can make a changed copy (<c>with</c>). ToString is overridden: the default
/// would print the cookies and the sign-in header.
/// </summary>
public sealed record DownloadRequest
{
    public override string ToString() => "DownloadRequest";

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
    public Verify.HashSource ExpectedSha256Source { get; init; } = Verify.HashSource.UserPasted;

    /// <summary>Look for a .sha256 / SHA256SUMS file next to the download when no hash was given.</summary>
    public bool AutoFindHash { get; init; } = true;

    /// <summary>Destinations (by profile name) to deliver to once the file is verified.</summary>
    public IReadOnlyList<string>? DeliverTo { get; init; }

    /// <summary>Pin to these link ids; null = Auto among allowed links.</summary>
    public IReadOnlyList<string>? PinnedLinks { get; init; }

    public int MaxConnectionsPerLink { get; init; } = 8;

    /// <summary>Deliver only if the file matched a SHA-256 (from the publisher, a list or you).</summary>
    public bool RequireSha256 { get; init; }

    /// <summary>Keep a backup of a file being replaced on the server; null = each server's own setting.</summary>
    public bool? KeepBackup { get; init; }

    /// <summary>
    /// An update of a file you have: it must be signed by the same publisher (code signature), or it
    /// is held back. Null = no such check (not an update, or the old file wasn't signed).
    /// </summary>
    public Store.SignatureInfo? ExpectSigner { get; init; }

    /// <summary>A sign-in for the download's own site (see WebSignIn); never sent to another origin.</summary>
    public System.Net.ICredentials? SignIn { get; init; }

    /// <summary>Runs only within the scheduled hours (Settings); outside them it waits, or pauses and continues later.</summary>
    public bool WaitForSchedule { get; init; }

    /// <summary>Other addresses with the same file (a Metalink's mirrors). Used only with a trusted SHA-256.</summary>
    public IReadOnlyList<Uri>? Mirrors { get; init; }

    /// <summary>The recipe this download came from, for History and the receipt.</summary>
    public string? Recipe { get; init; }

    /// <summary>Exactly as asked: no category recipe changes its folder, servers or checks. Agents, veraxfer and the Terminal
    /// set it, so what the person approved (or typed) is what happens.</summary>
    public bool AsAsked { get; init; }
}
