using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Verify;

namespace Veraxfer.Engine.Download;

public sealed record ReleaseAsset(string Name, long Size, Uri Url, string? Sha256, string? HashFrom);
public sealed record Release(string Owner, string Repo, string Tag, string Name, DateTimeOffset? Published, IReadOnlyList<ReleaseAsset> Assets);

/// <summary>
/// Files from a GitHub release, with the SHA-256 GitHub lists for each (the asset "digest"), or
/// from a checksum file published in the same release. Uses GitHub's public API without signing in
/// (60 requests an hour per address), so it never needs or stores a token.
/// </summary>
public static partial class GitHubReleases
{
    private const long MaxApiBytes = 5_000_000;
    private const long MaxSumsBytes = 1_000_000;

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,100}$")]
    private static partial Regex NamePart();

    /// <summary>
    /// owner/repo, and the tag and asset when the address names them. Accepts the repository page,
    /// /releases, /releases/latest, /releases/tag/T and a direct /releases/download/T/file link.
    /// </summary>
    public static bool TryParse(string text, out string owner, out string repo, out string? tag, out string? asset)
    {
        owner = repo = "";
        tag = asset = null;
        var t = text.Trim();
        if (!t.Contains("://", StringComparison.Ordinal))
            t = (t.StartsWith("github.com/", StringComparison.OrdinalIgnoreCase) ? "https://" : "https://github.com/") + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var u) || !u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || u.Scheme != Uri.UriSchemeHttps) return false;
        var parts = u.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (parts.Length < 2 || !NamePart().IsMatch(parts[0]) || !NamePart().IsMatch(parts[1]) || parts[0] is "." or ".." || parts[1] is "." or "..") return false;
        owner = parts[0];
        repo = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1];
        if (parts.Length == 2) return true;
        if (parts[2] != "releases") return false;
        if (parts.Length == 3 || (parts.Length == 4 && parts[3] == "latest")) return true;
        if (parts.Length == 5 && parts[3] == "tag") { tag = parts[4]; return true; }
        if (parts.Length == 6 && parts[3] == "download") { tag = parts[4]; asset = parts[5]; return true; }
        return false;
    }

    /// <summary>A client for the API and checksum files: the proxy setting applies; GitHub's download redirects are followed.</summary>
    public static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5, UseCookies = false };
        NetworkProxy.Apply(handler);
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("VeraXfer");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    /// <summary>The latest release (tag null) or the one with this tag, with a SHA-256 for every asset it can find one for.</summary>
    public static async Task<Release> GetAsync(HttpClient http, string owner, string repo, string? tag, CancellationToken ct)
    {
        var path = tag == null ? "releases/latest" : "releases/tags/" + Uri.EscapeDataString(tag);
        using var resp = await http.GetAsync($"https://api.github.com/repos/{owner}/{repo}/{path}", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidOperationException(tag == null ? $"{owner}/{repo} has no published release (or the repository is private)." : $"{owner}/{repo} has no release {tag}.");
        if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new InvalidOperationException("GitHub's limit for requests without signing in (60 an hour) is used up. Try again later.");
        resp.EnsureSuccessStatusCode();
        /* A renamed or transferred repository answers through a redirect. Its new owner is not the
           publisher you downloaded from, so the answer is refused rather than followed quietly. */
        if (resp.RequestMessage?.RequestUri is { } answered
            && !answered.AbsolutePath.StartsWith($"/repos/{owner}/{repo}/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{owner}/{repo} has moved or been renamed on GitHub. Check its new home yourself before trusting files from it.");
        if (resp.Content.Headers.ContentLength > MaxApiBytes) throw new InvalidDataException("GitHub's answer was unexpectedly large.");
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var release = ParseRelease(owner, repo, json);
        return await AddPublishedSumsAsync(http, release, ct).ConfigureAwait(false);
    }

    /// <summary>Reads the API's release JSON. Only github.com download addresses are accepted.</summary>
    public static Release ParseRelease(string owner, string repo, string json)
    {
        if (json.Length > MaxApiBytes) throw new InvalidDataException("GitHub's answer was unexpectedly large.");
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var root = doc.RootElement;
        string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        /* Only files of this repository's releases: anything pointing elsewhere is left out. */
        var ownPrefix = $"/{owner}/{repo}/releases/download/";
        if (Str(root, "html_url") is { Length: > 0 } page
            && !(Uri.TryCreate(page, UriKind.Absolute, out var pageUri) && pageUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                 && pageUri.AbsolutePath.StartsWith($"/{owner}/{repo}/releases/", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"GitHub's answer is about another repository, not {owner}/{repo}.");
        var assets = new List<ReleaseAsset>();
        if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in list.EnumerateArray().Take(1000))
            {
                var name = Str(a, "name");
                if (!Uri.TryCreate(Str(a, "browser_download_url"), UriKind.Absolute, out var url)
                    || url.Scheme != Uri.UriSchemeHttps || !url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                    || !url.AbsolutePath.StartsWith(ownPrefix, StringComparison.OrdinalIgnoreCase)
                    || name.Length == 0 || name.Any(char.IsControl)) continue;
                var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                var digest = Str(a, "digest");
                var sha = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && Sha256Text.TryParse(digest[7..], out var hex) ? hex : null;
                assets.Add(new ReleaseAsset(name, size, url, sha, sha != null ? "GitHub" : null));
            }
        }
        DateTimeOffset? published = DateTimeOffset.TryParse(Str(root, "published_at"), out var p) ? p : null;
        var tag = Str(root, "tag_name");
        return new Release(owner, repo, tag, Str(root, "name") is { Length: > 0 } title ? title : tag, published, assets);
    }

    /// <summary>A checksum file in the same release (SHA256SUMS, checksums.txt, file.sha256) fills in assets GitHub lists no digest for.</summary>
    private static async Task<Release> AddPublishedSumsAsync(HttpClient http, Release release, CancellationToken ct)
    {
        if (release.Assets.All(a => a.Sha256 != null)) return release;
        var sums = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in release.Assets.Where(IsSumsFile).Take(5))
        {
            if (file.Size > MaxSumsBytes) continue;
            try
            {
                var text = await http.GetStringAsync(file.Url, ct).ConfigureAwait(false);
                if (text.Length > MaxSumsBytes) continue;
                foreach (var e in ChecksumList.Parse(text)) sums.TryAdd(Path.GetFileName(e.Path), e.Sha256);
                /* A single "file.sha256" may hold just the hash, with no name. */
                var bare = text.Trim();
                if (file.Name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) && Sha256Text.TryParse(bare.Split(' ', '\t')[0], out var only))
                    sums.TryAdd(file.Name[..^7], only);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or TaskCanceledException) { }
        }
        if (sums.Count == 0) return release;
        return release with
        {
            Assets = release.Assets.Select(a => a.Sha256 == null && sums.TryGetValue(a.Name, out var h) ? a with { Sha256 = h, HashFrom = "the release's checksum file" } : a).ToList(),
        };
    }

    public static bool IsSumsFile(ReleaseAsset a)
    {
        var n = a.Name.ToLowerInvariant();
        return n.Contains("sha256sum") || n is "checksums.txt" or "sha256.txt" || n.EndsWith(".sha256", StringComparison.Ordinal)
               || (n.Contains("checksum") && n.EndsWith(".txt", StringComparison.Ordinal));
    }
}
