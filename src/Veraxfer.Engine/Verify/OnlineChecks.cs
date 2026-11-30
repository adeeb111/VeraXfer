using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Store;

namespace Veraxfer.Engine.Verify;

public enum CheckVerdict { KnownGood, KnownBad, Possible, NotFound, NotSetUp, Error, OpenInBrowser }

/// <summary>One service's answer about one file. Link: where to read more.</summary>
public sealed record CheckFinding(string File, string Service, CheckVerdict Verdict, string Text, Uri? Link = null);

/// <summary>What is known about a file; only the hash (and, for the CVE check, product and version) is ever sent.</summary>
public sealed record FileFacts(string Name, string Sha256, string? Product, string? Version, string? GitHubOwner, string? GitHubRepo, string? GitHubTag)
{
    public static FileFacts From(TransferRecord r)
    {
        string? product = null, version = null;
        if (r.LocalPath is { } path && File.Exists(path))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                product = Clean(info.ProductName);
                version = Clean(info.ProductVersion) ?? Clean(info.FileVersion);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        var gh = SoftwareCheck.FromGitHub(r, out var owner, out var repo, out var tag, out _);
        return new FileFacts(r.FileName, r.Sha256 ?? "", product, version, gh ? owner : null, gh ? repo : null, gh ? tag : null);
    }

    private static string? Clean(string? s)
    {
        var t = s?.Trim();
        return string.IsNullOrEmpty(t) || t.Length > 100 || t.Any(char.IsControl) ? null : t;
    }
}

/// <summary>A site of your own: its page opens in your browser with the file's details filled in.</summary>
public sealed class CheckSite
{
    public string Name { get; set; } = "";
    /// <summary>https address with {sha256}, {name}, {product} or {version} in it.</summary>
    public string Template { get; set; } = "";

    /// <summary>The address for this file, or null when the template isn't a usable https address.</summary>
    public Uri? For(FileFacts f)
    {
        string E(string? v) => Uri.EscapeDataString(v ?? "");
        var text = Template.Replace("{sha256}", E(f.Sha256), StringComparison.OrdinalIgnoreCase)
            .Replace("{name}", E(f.Name), StringComparison.OrdinalIgnoreCase)
            .Replace("{product}", E(f.Product), StringComparison.OrdinalIgnoreCase)
            .Replace("{version}", E(f.Version), StringComparison.OrdinalIgnoreCase);
        return Uri.TryCreate(text, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps ? u : null;
    }

    public static bool Valid(string template) =>
        Uri.TryCreate(template.Replace("{", "").Replace("}", ""), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;
}

/// <summary>Which checks run (Settings). Keys are not here: they live in the encrypted store.</summary>
public sealed class OnlineCheckSettings
{
    public bool KnownFiles { get; set; } = true;
    public bool Cve { get; set; } = true;
    public bool Osv { get; set; } = true;
    public bool MalwareBazaar { get; set; }
    public bool VirusTotal { get; set; }
    public List<CheckSite> Sites { get; set; } = new();

    public const string MalwareBazaarKey = "check:malwarebazaar";
    public const string VirusTotalKey = "check:virustotal";
}

/// <summary>
/// Looks a downloaded file up in online services, only when asked. It reports and never blocks,
/// moves or deletes anything. Files are never uploaded: services get the SHA-256 (the CVE check gets
/// the product name and version instead). "Not found" is never reported as safe.
/// </summary>
public static class OnlineChecks
{
    public static async Task<List<CheckFinding>> RunAsync(HttpClient http, FileFacts f, OnlineCheckSettings s, Func<string, string?> key, CancellationToken ct)
    {
        var results = new List<CheckFinding>();
        async Task Try(string service, Func<Task<CheckFinding>> check)
        {
            try { results.Add(await check().ConfigureAwait(false)); }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException or InvalidOperationException
                                       || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                results.Add(new CheckFinding(f.Name, service, CheckVerdict.Error, "Couldn't check: " + ex.Message));
            }
        }
        var hasHash = f.Sha256.Length == 64;
        if (s.KnownFiles && hasHash) await Try("CIRCL hashlookup", () => CirclAsync(http, f, ct)).ConfigureAwait(false);
        if (s.Cve) await Try("CVE (NVD)", () => NvdAsync(http, f, ct)).ConfigureAwait(false);
        if (s.Osv && f.GitHubOwner != null) await Try("OSV.dev", () => OsvAsync(http, f, ct)).ConfigureAwait(false);
        if (s.MalwareBazaar && hasHash)
        {
            if (key(OnlineCheckSettings.MalwareBazaarKey) is { Length: > 0 } k) await Try("MalwareBazaar", () => MalwareBazaarAsync(http, f, k, ct)).ConfigureAwait(false);
            else results.Add(new CheckFinding(f.Name, "MalwareBazaar", CheckVerdict.NotSetUp, "Add your free key in Settings › Online checks."));
        }
        if (s.VirusTotal && hasHash)
        {
            if (key(OnlineCheckSettings.VirusTotalKey) is { Length: > 0 } k) await Try("VirusTotal", () => VirusTotalAsync(http, f, k, ct)).ConfigureAwait(false);
            else results.Add(new CheckFinding(f.Name, "VirusTotal", CheckVerdict.NotSetUp, "Add your key in Settings › Online checks."));
        }
        foreach (var site in s.Sites)
            if (site.For(f) is { } link) results.Add(new CheckFinding(f.Name, site.Name, CheckVerdict.OpenInBrowser, "Double-click to open in your browser.", link));
        return results;
    }

    private static async Task<JsonDocument> JsonAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength > 10_000_000) throw new InvalidDataException("The answer was unexpectedly large.");
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (text.Length > 10_000_000) throw new InvalidDataException("The answer was unexpectedly large.");
        return JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 });
    }

    private static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static async Task<CheckFinding> CirclAsync(HttpClient http, FileFacts f, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://hashlookup.circl.lu/lookup/sha256/{f.Sha256}");
        req.Headers.Accept.ParseAdd("application/json");
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return new(f.Name, "CIRCL hashlookup", CheckVerdict.NotFound, "Not in the known-files lists (normal for new or niche files; not a warning).");
        resp.EnsureSuccessStatusCode();
        using var doc = await JsonAsync(resp, ct).ConfigureAwait(false);
        return ParseCircl(f.Name, doc.RootElement);
    }

    public static CheckFinding ParseCircl(string file, JsonElement root)
    {
        var link = new Uri("https://hashlookup.circl.lu/");
        if (root.TryGetProperty("KnownMalicious", out var bad) && bad.ValueKind != JsonValueKind.Null)
            return new(file, "CIRCL hashlookup", CheckVerdict.KnownBad, $"Listed as known malicious ({bad.ToString()[..Math.Min(80, bad.ToString().Length)]}).", link);
        var trust = root.TryGetProperty("hashlookup:trust", out var t) && t.TryGetInt32(out var n) ? n : (int?)null;
        var from = Str(root, "ProductName") ?? Str(root, "source") ?? "a known-files list";
        return new(file, "CIRCL hashlookup", CheckVerdict.KnownGood,
            $"Known file: listed in {from}{(trust is { } tr ? $" (trust {tr}/100)" : "")}.", link);
    }

    private static async Task<CheckFinding> NvdAsync(HttpClient http, FileFacts f, CancellationToken ct)
    {
        if (f.Product == null || f.Version == null)
            return new(f.Name, "CVE (NVD)", CheckVerdict.NotFound, "The file names no product and version, so there is nothing to look up.");
        var query = $"{f.Product} {f.Version}";
        var url = $"https://services.nvd.nist.gov/rest/json/cves/2.0?resultsPerPage=20&keywordSearch={Uri.EscapeDataString(query)}";
        using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new InvalidOperationException("NVD is limiting requests right now; try again in a minute.");
        resp.EnsureSuccessStatusCode();
        using var doc = await JsonAsync(resp, ct).ConfigureAwait(false);
        return ParseNvd(f.Name, query, doc.RootElement);
    }

    public static CheckFinding ParseNvd(string file, string query, JsonElement root)
    {
        var link = new Uri("https://nvd.nist.gov/vuln/search/results?form_type=Basic&results_type=overview&search_type=all&query=" + Uri.EscapeDataString(query));
        var ids = new List<string>();
        if (root.TryGetProperty("vulnerabilities", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var v in list.EnumerateArray().Take(20))
                if (v.TryGetProperty("cve", out var cve) && Str(cve, "id") is { Length: < 40 } id) ids.Add(id);
        var total = root.TryGetProperty("totalResults", out var t) && t.TryGetInt32(out var n) ? n : ids.Count;
        if (total == 0)
            return new(file, "CVE (NVD)", CheckVerdict.NotFound, $"No CVE mentions \"{query}\". Not a guarantee: only reported issues are listed.", link);
        /* A text match, not a version match: "before 23.01" also mentions 23.01. Each one needs reading. */
        return new(file, "CVE (NVD)", CheckVerdict.Possible,
            $"{total} CVE{(total == 1 ? "" : "s")} mention \"{query}\" — possible, not confirmed: {string.Join(", ", ids.Take(6))}{(total > 6 ? ", …" : "")}. Double-click to read them.", link);
    }

    private static async Task<CheckFinding> OsvAsync(HttpClient http, FileFacts f, CancellationToken ct)
    {
        var issues = await SoftwareCheck.KnownIssuesAsync(http, f.GitHubOwner!, f.GitHubRepo!, f.GitHubTag!, ct).ConfigureAwait(false);
        var link = new Uri($"https://osv.dev/list?q={Uri.EscapeDataString(f.GitHubRepo!)}");
        return issues.Count == 0
            ? new(f.Name, "OSV.dev", CheckVerdict.NotFound, $"None listed for {f.GitHubTag}. Not a guarantee.", link)
            : new(f.Name, "OSV.dev", CheckVerdict.KnownBad, $"{issues.Count} known issue{(issues.Count == 1 ? "" : "s")} for {f.GitHubTag}: {string.Join(", ", issues.Take(5).Select(i => i.Id))}.", issues[0].Link);
    }

    private static async Task<CheckFinding> MalwareBazaarAsync(HttpClient http, FileFacts f, string key, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://mb-api.abuse.ch/api/v1/")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["query"] = "get_info", ["hash"] = f.Sha256 }),
        };
        req.Headers.TryAddWithoutValidation("Auth-Key", key);
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new InvalidOperationException("MalwareBazaar refused the key.");
        resp.EnsureSuccessStatusCode();
        using var doc = await JsonAsync(resp, ct).ConfigureAwait(false);
        return ParseMalwareBazaar(f.Name, f.Sha256, doc.RootElement);
    }

    public static CheckFinding ParseMalwareBazaar(string file, string sha, JsonElement root)
    {
        var link = new Uri("https://bazaar.abuse.ch/sample/" + sha + "/");
        return Str(root, "query_status") switch
        {
            "ok" => new(file, "MalwareBazaar", CheckVerdict.KnownBad,
                $"KNOWN MALWARE{(root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array && d.GetArrayLength() > 0 && Str(d[0], "signature") is { } sig ? $": {sig}" : "")}. Don't run it.", link),
            "hash_not_found" => new(file, "MalwareBazaar", CheckVerdict.NotFound, "Not in its malware collection. Not a guarantee."),
            var other => new(file, "MalwareBazaar", CheckVerdict.Error, $"Unexpected answer: {other ?? "none"}."),
        };
    }

    private static async Task<CheckFinding> VirusTotalAsync(HttpClient http, FileFacts f, string key, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://www.virustotal.com/api/v3/files/{f.Sha256}");
        req.Headers.TryAddWithoutValidation("x-apikey", key);
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return new(f.Name, "VirusTotal", CheckVerdict.NotFound, "Never seen by VirusTotal. Not a guarantee (the file was not uploaded).");
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new InvalidOperationException("VirusTotal refused the key.");
        if (resp.StatusCode == HttpStatusCode.TooManyRequests) throw new InvalidOperationException("VirusTotal's limit for your key is reached; try again later.");
        resp.EnsureSuccessStatusCode();
        using var doc = await JsonAsync(resp, ct).ConfigureAwait(false);
        return ParseVirusTotal(f.Name, f.Sha256, doc.RootElement);
    }

    public static CheckFinding ParseVirusTotal(string file, string sha, JsonElement root)
    {
        var link = new Uri("https://www.virustotal.com/gui/file/" + sha);
        int Stat(JsonElement s, string n) => s.TryGetProperty(n, out var v) && v.TryGetInt32(out var i) ? i : 0;
        if (!root.TryGetProperty("data", out var data) || !data.TryGetProperty("attributes", out var attrs)
            || !attrs.TryGetProperty("last_analysis_stats", out var stats))
            return new(file, "VirusTotal", CheckVerdict.Error, "Unexpected answer.", link);
        var bad = Stat(stats, "malicious");
        var odd = Stat(stats, "suspicious");
        var total = bad + odd + Stat(stats, "harmless") + Stat(stats, "undetected");
        return bad > 0
            ? new(file, "VirusTotal", CheckVerdict.KnownBad, $"{bad} of {total} engines flag it as malicious{(odd > 0 ? $", {odd} as suspicious" : "")}.", link)
            : odd > 0
                ? new(file, "VirusTotal", CheckVerdict.Possible, $"{odd} of {total} engines find it suspicious; none call it malicious.", link)
                : new(file, "VirusTotal", CheckVerdict.KnownGood, $"Seen before; none of {total} engines flag it.", link);
    }
}
