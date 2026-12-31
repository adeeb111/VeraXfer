using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Veraxfer.Engine.Download;

namespace Veraxfer.Pi;

/// <summary>
/// One file over https, one connection. It goes on after a cut only when the server says it is still the same file.
/// A token goes to the address in the job and nowhere else, also not where that one sends us on to.
/// </summary>
internal sealed partial class Fetcher : IDisposable
{
    private readonly HttpClient _http;
    private readonly Meter _meter;
    private readonly Out _o;
    private readonly RateLimiter _limit;
    private readonly string? _token;
    private const long SafeEvery = 64L << 20, RoomEvery = 16L << 20, Spare = 32L << 20;
    internal static TimeSpan Patience { get; set; } = TimeSpan.FromSeconds(45);

    public Fetcher(Meter meter, Out o, double? limitMbps, string? token, HttpMessageHandler? handler = null)
    {
        if (limitMbps is <= 0 or > 100_000) throw new Fail("bad-job", "\"limitMbps\" must be more than 0.");
        (_meter, _o, _token) = (meter, o, token);
        _limit = new RateLimiter { LimitMbps = limitMbps };
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(15) }) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("veraxfer-pi");
    }

    public void Dispose() => _http.Dispose();

    /// <summary>What is on disk so far, and of which file. Boot: after a restart only what was really written to the card counts.</summary>
    private sealed record Part(string Path, string From, string? Tag, long? Total, long Safe, string Boot);

    public sealed record Got(bool Checked, bool WasThere, string Sha256, long Size, string? ExpectedFrom);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9._-]+$")] private static partial Regex RepoName();

    private static string Boot() { try { return File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim(); } catch (IOException) { return ""; } }

    public async Task<Got> FetchAsync(Job job, CancellationToken ct)
    {
        var path = job.FilePath;
        var expected = job.Expected;
        var expectedFrom = expected != null ? "job" : null;
        var folder = Path.GetDirectoryName(path);
        if (folder == null || !Directory.Exists(folder)) throw new Fail("no-folder", "The folder for the file isn't there.");
        if (Directory.Exists(path)) throw new Fail("bad-job", "\"path\" is a folder. Give the name of the file too.");
        if ((job.Url == null) == (job.Github == null)) throw new Fail("bad-job", "Give \"url\" or \"github\", not both.");
        Uri url;
        string who;
        var accept = "*/*";
        if (job.Github is { } g)
        {
            who = "GitHub";
            _meter.Begin("asking", Path.GetFileName(path), -1);
            (url, var digest) = await AssetAsync(g, ct).ConfigureAwait(false);
            accept = "application/octet-stream";
            if (expected == null && digest != null) (expected, expectedFrom) = (digest, "github");
        }
        else
        {
            if (!Uri.TryCreate(job.Url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) throw new Fail("bad-job", "\"url\" must start with https://.");
            if (u.UserInfo.Length > 0) throw new Fail("bad-job", "Leave the user name and password out of \"url\".");
            (url, who) = (u, u.Host);
        }
        using var held = State.Lock(State.Key("fetch", path));
        if (File.Exists(path) && !job.Overwrite)
        {
            if (expected == null) throw new Fail("exists", "There is already a file with that name. It was left alone.");
            var h = await Sender.HashAsync(path, _meter, "checking", Path.GetFileName(path), ct).ConfigureAwait(false);
            if (h == expected) return new Got(true, true, h, new FileInfo(path).Length, expectedFrom);
            throw new Fail("exists", "There is already another file with that name. It was left alone.");
        }
        var part = path + ".vx-part";
        SweepOld();
        var note = State.File_("fetches", State.Key(path));
        var from = State.Key(url.GetLeftPart(UriPartial.Query), expected ?? "");
        try
        {
            var (sha, size) = await BodyAsync(url, accept, who, path, part, note, from, expected != null, ct).ConfigureAwait(false);
            if (expected != null && sha != expected)
            {
                File.Delete(part);
                File.Delete(note);
                throw new Fail("mismatch", "The file isn't the one that was expected (its SHA-256 is different), so it was deleted.");
            }
            File.Move(part, path, true);
            File.Delete(note);
            Posix.SyncFolder(folder);
            return new Got(expected != null, false, sha, size, expectedFrom);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not Fail) { throw Fail.From(ex, who, _connected); }
        finally
        {
            /* Without a mark of the server's it can never be gone on with: it would only take up room. */
            if (State.Read<Part>(note) is { Tag: null } p && p.Safe != p.Total) { File.Delete(part); File.Delete(note); }
        }
    }

    /// <summary>What was never finished and nobody asked for again in two weeks.</summary>
    private static void SweepOld()
    {
        foreach (var f in Directory.EnumerateFiles(Path.GetDirectoryName(State.File_("fetches", "x"))!).ToList())
        {
            if (File.GetLastWriteTimeUtc(f) > DateTime.UtcNow.AddDays(-14)) continue;
            try
            {
                if (State.Read<Part>(f) is { Path: { } p } && (!OperatingSystem.IsLinux() || Posix.Look(p + ".vx-part", false) is { IsFile: true, Mine: true })) File.Delete(p + ".vx-part");
                File.Delete(f);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The unfinished file of an earlier run, or a new one. Only this user can open it, and it is never somebody else's.</summary>
    private static FileStream Unfinished(string part)
    {
        const UnixFileMode Mine = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (OperatingSystem.IsLinux() && Posix.Look(part, false) is { } there)
        {
            if (there is { IsFile: true, Mine: true, Names: 1 })
            {
                var h = Posix.OpenFile(part, followLinks: false, write: true);
                File.SetUnixFileMode(h, Mine);
                return new FileStream(h, FileAccess.ReadWrite, 1, false);
            }
            File.Delete(part);
        }
        var how = new FileStreamOptions { Mode = OperatingSystem.IsLinux() ? FileMode.CreateNew : FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.Read, BufferSize = 1 };
        if (!OperatingSystem.IsWindows()) how.UnixCreateMode = Mine;
        return new FileStream(part, how);
    }

    private bool _connected;

    private async Task<(string Sha256, long Size)> BodyAsync(Uri url, string accept, string who, string path, string part, string note, string from, bool expected, CancellationToken ct)
    {
        var name = Path.GetFileName(path);
        var b = ArrayPool<byte>.Shared.Rent(1 << 20);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using var file = Unfinished(part);
            var had = State.Read<Part>(note);
            var boot = Boot();
            var have = had != null && had.From == from && (had.Tag != null || had.Total == had.Safe) ? Math.Min(file.Length, boot.Length > 0 && had.Boot == boot ? file.Length : had.Safe) : 0;
            if (had?.Total is { } t0 && have > t0) have = 0;
            /* First read what is here, then ask: a server doesn't wait minutes for somebody to take what it sends. */
            if (have > 0)
            {
                _meter.Begin("reading", name, have);
                for (var at = 0L; at < have;)
                {
                    var n = await file.ReadAsync(b.AsMemory(0, (int)Math.Min(1 << 20, have - at)), ct).ConfigureAwait(false);
                    if (n == 0) throw new Fail("failed", "The part of the file that was here can't be read.");
                    sha.AppendData(b, 0, n);
                    _meter.At(at += n);
                }
            }
            var resp = await AskAsync(url, accept, have > 0 ? r => { r.Headers.Range = new RangeHeaderValue(have, null); r.Headers.TryAddWithoutValidation("If-Range", had!.Tag); } : null, ct).ConfigureAwait(false);
            _connected = true;
            if (have > 0 && !(resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && had!.Total == have
                || resp.StatusCode == HttpStatusCode.PartialContent && resp.Content.Headers.ContentRange is { From: { } f } cr && f == have && cr.Length == had!.Total))
            {
                have = 0;
                /* Another file by now, or a server that muddles ranges: once more, for the whole of it. */
                if (resp.StatusCode is HttpStatusCode.PartialContent or HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    resp.Dispose();
                    resp = await AskAsync(url, accept, null, ct).ConfigureAwait(false);
                }
            }
            using (resp)
            {
                if (!resp.IsSuccessStatusCode && have == 0) throw Fail.Status(resp.StatusCode, who);
                if (have == 0 && resp.StatusCode != HttpStatusCode.OK) throw new Fail("server-error", $"{who} didn't send the whole file.");
                var total = have > 0 ? had!.Total : resp.Content.Headers.ContentLength;
                /* A weak tag only says "much the same", which isn't enough to join two halves. */
                var tag = have > 0 ? had!.Tag : resp.Headers.ETag is { IsWeak: false } e ? e.Tag
                    /* The date is good enough when the SHA-256 is compared at the end anyway. */
                    : expected && total != null && resp.Content.Headers.LastModified is { } changed ? changed.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : null;
                if (total is { } need && Free(part) is { } free && free < need - have + Spare) throw new Fail("no-space-here", $"There isn't enough free space on this Pi. {Words.Size(need - have)} more is needed.");
                file.SetLength(have);
                if (have > 0)
                {
                    _o.Line(new { @event = "resumed", name, bytes = have, total });
                }
                else
                {
                    _ = sha.GetHashAndReset();
                    file.Position = 0;
                }
                void Safe(long upTo, bool toCard)
                {
                    if (toCard) file.Flush(true);
                    State.Write(note, new Part(path, from, tag, total, toCard ? upTo : 0, boot));
                }
                Safe(have, have > 0);
                var got = have;
                long safe = have, looked = have;
                _meter.Begin("fetching", name, total ?? -1, have);
                if (total == null || got < total)
                {
                    await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    while (true)
                    {
                        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        quiet.CancelAfter(Patience);
                        int n;
                        try { n = await body.ReadAsync(b.AsMemory(0, 1 << 20), quiet.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(); }
                        catch (IOException ex) when (!ct.IsCancellationRequested) { throw new TimeoutException(null, ex); }
                        if (n == 0) break;
                        await _limit.WaitAsync(n, ct).ConfigureAwait(false);
                        await file.WriteAsync(b.AsMemory(0, n), ct).ConfigureAwait(false);
                        sha.AppendData(b, 0, n);
                        _meter.At(got += n);
                        if (got - looked >= RoomEvery)
                        {
                            looked = got;
                            if (Free(part) is { } room && room < Spare) throw new Fail("no-space-here", "The disk of this Pi is nearly full, so the fetching stopped.");
                        }
                        if (got - safe >= SafeEvery) Safe(safe = got, true);
                    }
                }
                if (total is { } all && got != all) throw new TimeoutException();
                file.Flush(true);
                return (Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), got);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(b); }
    }

    private static long? Free(string path)
    {
        try { return new DriveInfo(path).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Follows where it is sent on to, over https only. The token stays behind.</summary>
    private async Task<HttpResponseMessage> AskAsync(Uri url, string accept, Action<HttpRequestMessage>? more, CancellationToken ct)
    {
        var at = url;
        for (var hop = 0; hop < 10; hop++)
        {
            using var r = new HttpRequestMessage(HttpMethod.Get, at);
            r.Headers.TryAddWithoutValidation("Accept", accept);
            r.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            if (_token != null && at.Scheme == url.Scheme && at.Host == url.Host && at.Port == url.Port) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            more?.Invoke(r);
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quiet.CancelAfter(Patience);
            HttpResponseMessage resp;
            try { resp = await _http.SendAsync(r, HttpCompletionOption.ResponseHeadersRead, quiet.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(); }
            if ((int)resp.StatusCode is not (301 or 302 or 303 or 307 or 308)) return resp;
            var next = resp.Headers.Location;
            resp.Dispose();
            if (next == null) throw new Fail("server-error", $"{at.Host} sent us on, but not where to.");
            at = next.IsAbsoluteUri ? next : new Uri(at, next);
            if (at.Scheme != Uri.UriSchemeHttps) throw new Fail("server-error", $"{url.Host} sent us on to an address without https. Nothing was fetched.");
        }
        throw new Fail("server-error", $"{url.Host} keeps sending us on.");
    }

    /// <summary>The file of a release, also of a private repository, and the SHA-256 GitHub lists for it.</summary>
    private async Task<(Uri Url, string? Sha256)> AssetAsync(GitHubFile g, CancellationToken ct)
    {
        if (!RepoName().IsMatch(g.Repo)) throw new Fail("bad-job", "\"repo\" must be like owner/name.");
        if (g.Asset == null && string.IsNullOrEmpty(g.File)) throw new Fail("bad-job", "\"file\" is missing: the name of the file in the release.");
        var api = $"https://api.github.com/repos/{g.Repo}/releases";
        var ask = new Uri(g.Asset is { } id ? $"{api}/assets/{id}" : string.IsNullOrEmpty(g.Tag) || g.Tag == "latest" ? $"{api}/latest" : $"{api}/tags/{Uri.EscapeDataString(g.Tag)}");
        try
        {
            using var resp = await AskAsync(ask, "application/vnd.github+json", null, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
                throw new Fail("not-found", _token == null ? "GitHub doesn't know that release. If the repository is private, a token is needed." : "GitHub doesn't know that release, or the token may not read that repository.");
            if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests && resp.Headers.TryGetValues("x-ratelimit-remaining", out var left) && left.FirstOrDefault() == "0")
                throw new Fail("server-error", "GitHub allows no more questions for now. Try again in an hour, or use a token.");
            if (!resp.IsSuccessStatusCode) throw Fail.Status(resp.StatusCode, "GitHub");
            using var doc = JsonDocument.Parse(await Veraxfer.Delivery.Capped.TextAsync(resp.Content, 8 << 20, ct).ConfigureAwait(false));
            var asset = g.Asset != null ? doc.RootElement
                : doc.RootElement.GetProperty("assets").EnumerateArray().FirstOrDefault(a => a.GetProperty("name").GetString() == g.File);
            if (asset.ValueKind != JsonValueKind.Object) throw new Fail("not-found", "That release has no file with that name.");
            var digest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String && d.GetString() is { } s && s.StartsWith("sha256:", StringComparison.Ordinal) && s.Length == 71 ? s[7..].ToLowerInvariant() : null;
            return (new Uri($"{api}/assets/{asset.GetProperty("id").GetInt64()}"), digest);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is JsonException or KeyNotFoundException or InvalidOperationException) { throw new Fail("server-error", "GitHub's answer wasn't understood.", ex); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not Fail) { throw Fail.From(ex, "GitHub", false); }
    }
}
