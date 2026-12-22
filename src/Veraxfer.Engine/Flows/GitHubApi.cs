using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Links;

namespace Veraxfer.Engine.Flows;

public sealed record GitHubBuild(long RunId, string Commit, string Url, DateTimeOffset When);
public sealed record GitHubArtifact(long Id, string Name, long Size, string? Sha256);
public sealed record GitHubAsset(long Id, string Name, long Size, string? Sha256, string State, string Url);
public sealed record GitHubDraft(long Id, string Tag, bool Draft, string Page, IReadOnlyList<GitHubAsset> Assets);

/// <summary>
/// The few GitHub calls a release needs, with the person's own token. The token goes to api.github.com and
/// uploads.github.com only: redirects are followed by hand, and never with it. It is never written to a run or a log.
/// </summary>
public sealed class GitHubApi : IDisposable
{
    public const string TokenKey = "github:token";
    private const int MaxAnswer = 8_000_000;
    private readonly HttpClient _http;
    private readonly string? _token;

    public GitHubApi(string? token, HttpMessageHandler? handler = null)
    {
        _token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        if (handler == null)
        {
            var h = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(20) };
            NetworkProxy.Apply(h);
            handler = h;
        }
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose() => _http.Dispose();

    private static bool TakesToken(Uri u) => u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort
        && (u.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) || u.Host.Equals("uploads.github.com", StringComparison.OrdinalIgnoreCase));

    private HttpRequestMessage Ask(HttpMethod method, Uri url)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.UserAgent.ParseAdd("VeraXfer");
        if (!TakesToken(url)) return req;
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (_token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return req;
    }

    private static Uri Api(string owner, string repo, string rest) => new($"https://api.github.com/repos/{owner}/{repo}{rest}");
    private static string E(string s) => Uri.EscapeDataString(s);

    private void NeedToken()
    {
        if (_token == null) throw new InvalidOperationException("This needs a GitHub token. Add one under More, GitHub token.");
    }

    /// <summary>One call; null for "not found" when that is an answer. Errors say what to do about them.</summary>
    private async Task<JsonDocument?> CallAsync(HttpMethod method, Uri url, object? body, bool missingIsFine, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var req = Ask(method, url);
            if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (missingIsFine && resp.StatusCode == HttpStatusCode.NotFound) return null;
            /* A renamed or handed-over repository answers with a redirect: its new owner isn't the one you chose. */
            if ((int)resp.StatusCode is >= 300 and < 400) throw new InvalidOperationException("GitHub says this repository has moved. Put its new name in the step.");
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(await WhyAsync(resp, limit.Token).ConfigureAwait(false));
            return JsonDocument.Parse(await TextAsync(resp, limit.Token).ConfigureAwait(false), new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("GitHub didn't answer in time."); }
    }

    private static async Task<string> TextAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await s.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > MaxAnswer) throw new InvalidDataException("GitHub's answer was unexpectedly large.");
            ms.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private async Task<string> WhyAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var said = "";
        try
        {
            using var doc = JsonDocument.Parse(await TextAsync(resp, ct).ConfigureAwait(false));
            said = RemotePath.Printable(Str(doc.RootElement, "message"));
            if (said.Length > 200) said = said[..200];
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { }
        return resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "GitHub refused the token. It may have expired: add a new one.",
            HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests when resp.Headers.TryGetValues("x-ratelimit-remaining", out var left) && left.FirstOrDefault() == "0"
                => _token == null ? "GitHub's limit without a token (60 an hour) is used up. Add one under More, GitHub token." : "GitHub's hourly limit is used up. Try again later.",
            HttpStatusCode.Forbidden => $"The token isn't allowed to do this. {said}".Trim(),
            HttpStatusCode.NotFound => "GitHub can't find it, or the token can't see it.",
            _ => $"GitHub answered {(int)resp.StatusCode}. {said}".Trim(),
        };
    }

    private static string Str(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static long Num(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var i) ? i : 0;
    private static bool Flag(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
    private static JsonElement Obj(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) ? v : default;
    private static IEnumerable<JsonElement> List(JsonElement e, string n) => Obj(e, n) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : Enumerable.Empty<JsonElement>();
    private static string? Digest(JsonElement e) => Str(e, "digest") is var d && d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && Sha256Text.TryParse(d[7..], out var hex) ? hex : null;

    /// <summary>Whether the token may write to the repository; null when GitHub doesn't say.</summary>
    public async Task<bool?> CanWriteAsync(string owner, string repo, CancellationToken ct)
    {
        NeedToken();
        using var doc = await CallAsync(HttpMethod.Get, Api(owner, repo, ""), null, false, ct).ConfigureAwait(false);
        return Obj(doc!.RootElement, "permissions") is { ValueKind: JsonValueKind.Object } p ? Flag(p, "push") : null;
    }

    /// <summary>
    /// The newest build of a branch, and only if it passed. An older one that passed is never taken in its place. Builds
    /// started by a pull request don't count: anybody can open one from a branch of their own called main.
    /// </summary>
    public async Task<GitHubBuild> NewestBuildAsync(string owner, string repo, string workflow, string branch, CancellationToken ct)
    {
        using var doc = await CallAsync(HttpMethod.Get, Api(owner, repo, $"/actions/workflows/{E(workflow)}/runs?branch={E(branch)}&per_page=50"), null, false, ct).ConfigureAwait(false);
        foreach (var r in List(doc!.RootElement, "workflow_runs"))
        {
            if (Str(r, "event") is not ("push" or "workflow_dispatch" or "release" or "schedule")) continue;
            if (!Str(Obj(r, "head_repository"), "full_name").Equals($"{owner}/{repo}", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Str(r, "head_branch").Equals(branch, StringComparison.Ordinal)) continue;
            var commit = Str(r, "head_sha");
            var shortSha = commit.Length >= 7 ? commit[..7] : commit;
            if (Str(r, "status") != "completed") throw new InvalidOperationException($"The newest build of {branch} ({shortSha}) is still running. Try again when it's done.");
            if (Str(r, "conclusion") != "success") throw new InvalidOperationException($"The newest build of {branch} ({shortSha}) didn't pass ({Str(r, "conclusion")}). Nothing is taken from an older one.");
            if (commit.Length != 40 || !commit.All(Uri.IsHexDigit)) throw new InvalidDataException("GitHub's answer has no commit.");
            /* A build of a tag called main says "main" too. */
            if (!await OnBranchAsync(owner, repo, branch, commit, ct).ConfigureAwait(false)) throw new InvalidOperationException($"The newest build of {branch} ({shortSha}) isn't on that branch. It may be a tag with the same name.");
            return new GitHubBuild(Num(r, "id"), commit, $"https://github.com/{owner}/{repo}/actions/runs/{Num(r, "id")}", DateTimeOffset.TryParse(Str(r, "created_at"), out var at) ? at : default);
        }
        throw new InvalidOperationException($"{workflow} has no build of {branch} yet.");
    }

    /// <summary>Whether the branch (never a tag of that name) has this commit.</summary>
    private async Task<bool> OnBranchAsync(string owner, string repo, string branch, string commit, CancellationToken ct)
    {
        using var at = await CallAsync(HttpMethod.Get, Api(owner, repo, "/git/ref/heads/" + string.Join('/', branch.Split('/').Select(E))), null, true, ct).ConfigureAwait(false);
        var head = at == null ? "" : Str(Obj(at.RootElement, "object"), "sha");
        if (head.Equals(commit, StringComparison.OrdinalIgnoreCase)) return true;
        if (head.Length != 40 || !head.All(Uri.IsHexDigit)) return false;
        using var way = await CallAsync(HttpMethod.Get, Api(owner, repo, $"/compare/{head}...{commit}?per_page=1"), null, true, ct).ConfigureAwait(false);
        return way != null && Str(way.RootElement, "status") is "behind" or "identical";
    }

    /// <summary>
    /// The newest run of every workflow on this commit must have passed; when some are named (a workflow or one of its jobs), those must
    /// have run and passed. Read from Actions, not from GitHub's "checks": a fine-grained token isn't allowed to see those.
    /// Returns how many passed; throws with the ones that didn't.
    /// </summary>
    public async Task<int> ChecksPassedAsync(string owner, string repo, string commit, IReadOnlyList<string> needed, CancellationToken ct)
    {
        var state = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        void Note(string name, bool good) => state[name] = good && (!state.TryGetValue(name, out var before) || before);
        var seen = new HashSet<long>();
        using var doc = await CallAsync(HttpMethod.Get, Api(owner, repo, $"/actions/runs?head_sha={commit}&per_page=100"), null, false, ct).ConfigureAwait(false);
        foreach (var r in List(doc!.RootElement, "workflow_runs"))
        {
            if (Str(r, "event").StartsWith("pull_request", StringComparison.Ordinal)
                || !Str(Obj(r, "head_repository"), "full_name").Equals($"{owner}/{repo}", StringComparison.OrdinalIgnoreCase)) continue;
            /* Newest first: a run again after a failure counts, the failure before it doesn't. */
            if (!seen.Add(Num(r, "workflow_id"))) continue;
            var ended = Str(r, "status") == "completed";
            Note(Str(r, "name"), ended && (Str(r, "conclusion") == "success" || (needed.Count == 0 && Str(r, "conclusion") is "neutral" or "skipped")));
            if (needed.Count == 0) continue;
            using var jobs = await CallAsync(HttpMethod.Get, Api(owner, repo, $"/actions/runs/{Num(r, "id")}/jobs?filter=latest&per_page=100"), null, false, ct).ConfigureAwait(false);
            /* A check you named must really have run and passed: skipped isn't passed. */
            foreach (var j in List(jobs!.RootElement, "jobs"))
                if (!Str(j, "name").Equals(Str(r, "name"), StringComparison.OrdinalIgnoreCase)) Note(Str(j, "name"), Str(j, "status") == "completed" && Str(j, "conclusion") == "success");
        }
        var bad = needed.Count > 0
            ? needed.Where(n => !state.TryGetValue(n, out var ok) || !ok).Select(n => state.ContainsKey(n) ? $"{n} didn't pass" : $"{n} didn't run").ToList()
            : state.Where(kv => !kv.Value).Select(kv => $"{RemotePath.Printable(kv.Key)} hasn't passed").ToList();
        if (bad.Count > 0) throw new InvalidOperationException("Checks on this commit: " + string.Join(", ", bad.Take(5)) + ".");
        return needed.Count > 0 ? needed.Count : state.Count;
    }

    public async Task<List<GitHubArtifact>> ArtifactsAsync(string owner, string repo, long run, CancellationToken ct)
    {
        using var doc = await CallAsync(HttpMethod.Get, Api(owner, repo, $"/actions/runs/{run}/artifacts?per_page=100"), null, false, ct).ConfigureAwait(false);
        return List(doc!.RootElement, "artifacts").Where(a => !Flag(a, "expired"))
            .Select(a => new GitHubArtifact(Num(a, "id"), Str(a, "name"), Num(a, "size_in_bytes"), Digest(a))).ToList();
    }

    /// <summary>The artifact's zip into a new file. GitHub sends to a storage address; the token stays behind.</summary>
    public async Task DownloadArtifactAsync(string owner, string repo, long id, string to, IProgress<long>? progress, CancellationToken ct)
    {
        NeedToken();
        var url = Api(owner, repo, $"/actions/artifacts/{id}/zip");
        for (var hop = 0; ; hop++)
        {
            using var req = Ask(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } next)
            {
                if (hop >= 5) throw new IOException("Too many redirects.");
                url = next.IsAbsoluteUri ? next : new Uri(url, next);
                if (url.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("GitHub sent an address that isn't https.");
                continue;
            }
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(await WhyAsync(resp, ct).ConfigureAwait(false));
            LocalFiles.EnsureNotLink(to);
            await using var from = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var file = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            var buffer = new byte[1 << 16];
            long total = 0;
            int n;
            while ((n = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                progress?.Report(total += n);
            }
            if (resp.Content.Headers.ContentLength is { } len && len != total) throw new IOException("The download ended early.");
            return;
        }
    }

    // ---- releases ----------------------------------------------------------------------------------

    private static GitHubDraft Release(JsonElement r) => new(Num(r, "id"), Str(r, "tag_name"), Flag(r, "draft"), Str(r, "html_url"),
        List(r, "assets").Select(Asset).ToList());

    private static GitHubAsset Asset(JsonElement a) => new(Num(a, "id"), Str(a, "name"), Num(a, "size"), Digest(a), Str(a, "state"), Str(a, "browser_download_url"));

    /// <summary>The release with this tag, drafts included (newest 100); null when there is none.</summary>
    public async Task<GitHubDraft?> FindReleaseAsync(string owner, string repo, string tag, CancellationToken ct)
    {
        using (var doc = await CallAsync(HttpMethod.Get, Api(owner, repo, "/releases/tags/" + E(tag)), null, true, ct).ConfigureAwait(false))
            if (doc != null) return Release(doc.RootElement);
        using var all = await CallAsync(HttpMethod.Get, Api(owner, repo, "/releases?per_page=100"), null, false, ct).ConfigureAwait(false);
        return all!.RootElement.ValueKind != JsonValueKind.Array ? null
            : all.RootElement.EnumerateArray().Select(Release).FirstOrDefault(r => r.Draft && r.Tag == tag);
    }

    /// <summary>Null when it isn't there any more.</summary>
    public async Task<GitHubDraft?> ReleaseAsync(string owner, string repo, long id, CancellationToken ct)
    {
        using var doc = await CallAsync(HttpMethod.Get, Api(owner, repo, $"/releases/{id}"), null, true, ct).ConfigureAwait(false);
        return doc == null ? null : Release(doc.RootElement);
    }

    /// <summary>The commit a draft's tag will be made on.</summary>
    public async Task RetargetAsync(string owner, string repo, long id, string commit, CancellationToken ct)
    {
        NeedToken();
        using var doc = await CallAsync(HttpMethod.Patch, Api(owner, repo, $"/releases/{id}"), new { target_commitish = commit, draft = true }, false, ct).ConfigureAwait(false);
    }

    /// <summary>The commit a tag points at (an annotated tag is followed to its commit); null when there is no such tag.</summary>
    public async Task<string?> TagCommitAsync(string owner, string repo, string tag, CancellationToken ct)
    {
        using var doc = await CallAsync(HttpMethod.Get, Api(owner, repo, "/git/ref/tags/" + E(tag)), null, true, ct).ConfigureAwait(false);
        if (doc == null) return null;
        var o = Obj(doc.RootElement, "object");
        for (var depth = 0; depth < 5 && Str(o, "type") == "tag"; depth++)
        {
            using var t = await CallAsync(HttpMethod.Get, Api(owner, repo, "/git/tags/" + E(Str(o, "sha"))), null, false, ct).ConfigureAwait(false);
            o = Obj(t!.RootElement, "object").Clone();
        }
        return Str(o, "sha");
    }

    public async Task<GitHubDraft> CreateDraftAsync(string owner, string repo, string tag, string? commit, string title, string notes, bool autoNotes, CancellationToken ct)
    {
        NeedToken();
        var body = new Dictionary<string, object> { ["tag_name"] = tag, ["name"] = title, ["body"] = notes, ["draft"] = true, ["generate_release_notes"] = autoNotes };
        if (commit != null) body["target_commitish"] = commit;
        using var doc = await CallAsync(HttpMethod.Post, Api(owner, repo, "/releases"), body, false, ct).ConfigureAwait(false);
        return Release(doc!.RootElement);
    }

    public async Task<GitHubDraft> SetDraftAsync(string owner, string repo, long id, bool draft, CancellationToken ct)
    {
        NeedToken();
        using var doc = await CallAsync(HttpMethod.Patch, Api(owner, repo, $"/releases/{id}"), new { draft }, false, ct).ConfigureAwait(false);
        return Release(doc!.RootElement);
    }

    public async Task DeleteAssetAsync(string owner, string repo, long asset, CancellationToken ct)
    {
        NeedToken();
        using var req = Ask(HttpMethod.Delete, Api(owner, repo, $"/releases/assets/{asset}"));
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NotFound) throw new InvalidOperationException(await WhyAsync(resp, ct).ConfigureAwait(false));
    }

    public async Task<GitHubAsset> UploadAssetAsync(string owner, string repo, long release, string path, string name, IProgress<long>? progress, CancellationToken ct)
    {
        NeedToken();
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        using var req = Ask(HttpMethod.Post, new Uri($"https://uploads.github.com/repos/{owner}/{repo}/releases/{release}/assets?name={E(name)}"));
        var content = new StreamContent(new Counted(file, progress), 1 << 16);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = file.Length;
        req.Content = content;
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"{name}: " + await WhyAsync(resp, ct).ConfigureAwait(false));
        using var doc = JsonDocument.Parse(await TextAsync(resp, ct).ConfigureAwait(false));
        return Asset(doc.RootElement);
    }

    /// <summary>Reports how much of the file has been read, for the progress bar.</summary>
    private sealed class Counted(Stream inner, IProgress<long>? progress) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));
        private int Count(int n) { _read += n; progress?.Report(_read); return n; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
