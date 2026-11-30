using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Store;

namespace Veraxfer.Engine.Download;

public enum UpdateKind { Newer, UpToDate, Changed, Unknown, Older }

public sealed record UpdateResult(UpdateKind Kind, string Text, ReleaseAsset? NewFile = null, string? NewTag = null);

public sealed record KnownIssue(string Id, string Summary, Uri Link);

/// <summary>
/// "Is there a newer version?" and "are there known security issues?" for a finished download, only
/// where the answer can be honest: a GitHub release file (its tag against the latest release, and
/// OSV.dev, which includes GitHub's advisory database, for that tag), or a fixed address whose file
/// changed. Everything else is reported as "can't tell". Runs only when asked: it sends the address
/// or the repository and tag, nothing else.
/// </summary>
public static partial class SoftwareCheck
{
    [GeneratedRegex(@"\d+(?:[._-]\d+)*")]
    private static partial Regex Version();

    public static bool FromGitHub(TransferRecord r, out string owner, out string repo, out string tag, out string asset)
    {
        owner = repo = tag = asset = "";
        if (!GitHubReleases.TryParse(r.Source, out owner, out repo, out var t, out var a) || t == null || a == null) return false;
        tag = t;
        asset = a;
        return true;
    }

    public static async Task<UpdateResult> CheckUpdateAsync(HttpClient http, TransferRecord r, CancellationToken ct)
    {
        if (FromGitHub(r, out var owner, out var repo, out var tag, out var asset))
        {
            var latest = await GitHubReleases.GetAsync(http, owner, repo, null, ct).ConfigureAwait(false);
            if (string.Equals(latest.Tag, tag, StringComparison.Ordinal))
                return new(UpdateKind.UpToDate, $"Up to date: {tag} is the latest release of {owner}/{repo}.");
            /* "Latest" must really be newer: an old, vulnerable release marked latest is a known trick. */
            var order = CompareVersions(tag, latest.Tag);
            if (order == null)
            {
                var mine = await GitHubReleases.GetAsync(http, owner, repo, tag, ct).ConfigureAwait(false);
                if (mine.Published is { } a && latest.Published is { } b) order = a.CompareTo(b);
            }
            if (order == 0)
                return new(UpdateKind.UpToDate, $"Up to date: {latest.Tag} is the same version as your {tag}.");
            if (order > 0)
                return new(UpdateKind.Older, $"The release marked latest ({latest.Tag}) is OLDER than yours ({tag}). A project may withdraw a release, " +
                                             "but this is also how an old, vulnerable version is pushed. Nothing is offered.");
            if (order == null)
                return new(UpdateKind.Unknown, $"{owner}/{repo} marks {latest.Tag} as latest, but VeraXfer can't tell whether it is newer than your {tag}. Nothing is offered.");
            var match = MatchingAsset(asset, tag, latest);
            return new(UpdateKind.Newer, match != null
                ? $"Newer release: {latest.Tag} (you have {tag}). Matching file: {match.Name}."
                : $"Newer release: {latest.Tag} (you have {tag}). Pick its file from the release.", match, latest.Tag);
        }
        if (Uri.TryCreate(r.Source, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp))
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new(UpdateKind.Unknown, $"The address answered {(int)resp.StatusCode} {resp.StatusCode}: can't tell (it may need a sign-in or a fresh link).");
            var size = resp.Content.Headers.ContentLength;
            var modified = resp.Content.Headers.LastModified;
            if ((size is { } s && s != r.Size) || (modified is { } m && m.LocalDateTime > r.Finished))
                return new(UpdateKind.Changed, $"The file at this address changed{(size is { } n && n != r.Size ? $" (now {n:N0} bytes, you have {r.Size:N0})" : "")}{(modified is { } when ? $", dated {when.LocalDateTime:yyyy-MM-dd}" : "")}.");
            return size == null && modified == null
                ? new(UpdateKind.Unknown, "The address gives no size or date, so VeraXfer can't tell whether it changed.")
                : new(UpdateKind.UpToDate, "No change at this address since you downloaded it.");
        }
        return new(UpdateKind.Unknown, "VeraXfer can't tell for this file: it didn't come from a GitHub release or a web address.");
    }

    /// <summary>Negative when a is older than b, 0 when the same, positive when newer; null when either has no version number.</summary>
    public static int? CompareVersions(string a, string b)
    {
        static int[]? Parts(string tag)
        {
            var m = Version().Match(tag);
            if (!m.Success) return null;
            var parts = m.Value.Split('.', '_', '-');
            var numbers = new int[parts.Length];
            for (var i = 0; i < parts.Length; i++)
                if (!int.TryParse(parts[i], out numbers[i])) return null;
            return numbers;
        }
        if (Parts(a) is not { } x || Parts(b) is not { } y) return null;
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
            if (c != 0) return c;
        }
        return 0;
    }

    /// <summary>
    /// The file in the new release that matches the one you have: same name, or the same name with the
    /// version changed (tool-1.2-win-x64.zip → tool-1.3-win-x64.zip). Checksum files never count.
    /// </summary>
    public static ReleaseAsset? MatchingAsset(string asset, string oldTag, Release latest)
    {
        var files = latest.Assets.Where(a => !GitHubReleases.IsSumsFile(a)).ToList();
        if (files.FirstOrDefault(a => a.Name == asset) is { } same) return same;
        var shape = Version().Replace(asset, "#");
        var candidates = files.Where(a => Version().Replace(a.Name, "#") == shape).ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>Known security issues for that repository at that tag, from OSV.dev (tried as given and without a leading "v").</summary>
    public static async Task<IReadOnlyList<KnownIssue>> KnownIssuesAsync(HttpClient http, string owner, string repo, string tag, CancellationToken ct)
    {
        var found = new Dictionary<string, KnownIssue>(StringComparer.Ordinal);
        foreach (var version in new[] { tag, tag.TrimStart('v', 'V') }.Distinct())
        {
            var body = new { package = new { name = $"https://github.com/{owner}/{repo}.git", ecosystem = "GIT" }, version };
            using var resp = await http.PostAsJsonAsync("https://api.osv.dev/v1/query", body, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.BadRequest) continue;
            resp.EnsureSuccessStatusCode();
            if (resp.Content.Headers.ContentLength > 10_000_000) throw new InvalidDataException("OSV's answer was unexpectedly large.");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), new JsonDocumentOptions { MaxDepth = 64 });
            if (!doc.RootElement.TryGetProperty("vulns", out var vulns) || vulns.ValueKind != JsonValueKind.Array) continue;
            foreach (var v in vulns.EnumerateArray().Take(200))
            {
                var id = v.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
                if (id.Length == 0 || id.Length > 100 || found.ContainsKey(id)) continue;
                var summary = v.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! :
                    v.TryGetProperty("details", out var d) && d.ValueKind == JsonValueKind.String ? (d.GetString()!.Split('\n')[0]) : "";
                if (summary.Length > 200) summary = summary[..200] + "…";
                found[id] = new KnownIssue(id, summary, new Uri("https://osv.dev/vulnerability/" + Uri.EscapeDataString(id)));
            }
        }
        return found.Values.OrderByDescending(k => k.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>A client for these checks: the proxy setting applies, redirects are followed, no cookies.</summary>
    public static HttpClient CreateClient() => GitHubReleases.CreateClient();
}
