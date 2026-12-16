using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Veraxfer.Engine.Download;

namespace Veraxfer.Engine.Web;

public enum CaptureScope { Page, Site, Paths }
public enum RenderPages { WhenNeeded, Never, Always }

public sealed record CaptureOptions
{
    public required Uri Start { get; init; }
    /// <summary>The .brickweb file to make.</summary>
    public required string Output { get; init; }
    public CaptureScope Scope { get; init; } = CaptureScope.Site;
    /// <summary>With <see cref="CaptureScope.Paths"/>: only pages under these, e.g. /docs/.</summary>
    public IReadOnlyList<string> Paths { get; init; } = Array.Empty<string>();
    /// <summary>Other hosts whose pages belong to the website, e.g. docs.example.com.</summary>
    public IReadOnlyList<string> Hosts { get; init; } = Array.Empty<string>();
    public int MaxPages { get; init; } = 200;
    public int MaxDepth { get; init; } = 10;
    public long MaxBytes { get; init; } = 1_000_000_000;
    public long MaxFileBytes { get; init; } = 200_000_000;
    /// <summary>Kinds of file to leave out.</summary>
    public IReadOnlyCollection<WebKind> Skip { get; init; } = Array.Empty<WebKind>();
    public RenderPages Render { get; init; } = RenderPages.WhenNeeded;
    public bool FollowRobots { get; init; } = true;
    /// <summary>The website itself may be on the local network (a lab or intranet site you named).</summary>
    public bool AllowLocal { get; init; }
    /// <summary>Output exists already: keep what it holds as an earlier version and add this capture.</summary>
    public bool Update { get; init; }
    public string Generator { get; init; } = "VeraXfer";
}

public enum CapturePhase { Pages, Files, Packing, Checking }

public sealed record CaptureProgress(CapturePhase Phase, int Pages, int Files, int Waiting, int Missing, long Bytes, string Current);

public sealed record CaptureResult(string Path, int Pages, int Files, long Bytes, long FileSize, int SharedFiles, long SharedBytes,
    IReadOnlyList<MissingFile> Missing, WebChanges? Changes, int RenderedPages, int PagesNeedingScripts, string? WhyNotFinished = null);

/// <summary>
/// Captures a website you own or may copy into one .brickweb file: pages level by level within the limits, then the files
/// they use, then the addresses in them rewritten to work offline, then packed and checked. What was fetched is kept in a
/// folder beside the output until the file is finished, so a stopped capture goes on where it was.
/// </summary>
public sealed class SiteCapture
{
    private readonly CaptureOptions _o;
    private readonly RateLimiter? _limiter;
    private readonly string _work;
    private readonly HashSet<string> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private string _scheme = "https";

    private readonly ConcurrentDictionary<string, Fetched> _got = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Item> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _alias = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string From, string Reason, string Url)> _missing = new(StringComparer.Ordinal);
    private readonly object _journal = new();
    private long _bytes;
    private int _pages, _files, _waiting, _rendered, _needScripts;
    private IProgress<CaptureProgress>? _progress;
    private CapturePhase _phase;

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault };

    /// <summary>One thing that will be a file of the website.</summary>
    private sealed class Item
    {
        public required Uri Url { get; init; }
        public required Fetched Got { get; init; }
        public string Path { get; set; } = "";
        public string Title { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public long Size { get; set; }
        public bool IsPage => WebTypes.IsHtml(Got.Type);
    }

    private sealed record Wanted(Uri Url, string From, WebKind Kind);

    public SiteCapture(CaptureOptions options, RateLimiter? limiter = null)
    {
        if (options.Start.Scheme is not ("http" or "https") || options.Start.UserInfo.Length > 0)
            throw new ArgumentException("Give an http or https address without a user name in it.");
        if (options.MaxPages < 1 || options.MaxBytes < 1 || options.MaxFileBytes < 1 || options.MaxDepth < 0) throw new ArgumentException("The limits must be above zero.");
        if (options.Scope == CaptureScope.Paths && options.Paths.Count == 0) throw new ArgumentException("Name at least one path to capture.");
        _o = options with { Output = Path.GetFullPath(options.Output) };
        _limiter = limiter;
        _work = _o.Output + ".capture";
    }

    /// <summary>Where an unfinished capture is kept.</summary>
    public static string WorkFolder(string output) => Path.GetFullPath(output) + ".capture";

    /// <summary>Throws away what an unfinished capture fetched.</summary>
    public static void Discard(string output)
    {
        var work = WorkFolder(output);
        LocalFiles.EnsureNotLink(work);
        if (File.Exists(Path.Combine(work, "capture.json"))) Clear(work);
    }

    /// <summary>
    /// Removes the files a capture makes, one by one by their names, then the folder if nothing else is in it. Anything
    /// somebody put there stays, and nothing below it is ever looked at.
    /// </summary>
    private static void Clear(string work)
    {
        foreach (var f in Directory.GetFiles(work))
            if (Path.GetFileName(f) is var n && (n is "capture.json" or "fetched.jsonl" || BrickWeb.Hash().IsMatch(n) || (n.EndsWith(".part", StringComparison.Ordinal) && n[..^5].All(char.IsAsciiDigit)))) File.Delete(f);
        if (!Directory.EnumerateFileSystemEntries(work).Any()) Directory.Delete(work);
    }

    // ---- addresses -------------------------------------------------------------------------------

    private static readonly HashSet<string> Tracking = new(StringComparer.OrdinalIgnoreCase) { "fbclid", "gclid", "dclid", "msclkid", "mc_cid", "mc_eid", "igshid", "yclid" };

    /// <summary>One address, however it is written: no #place, no tracking words, http and https of the website alike.</summary>
    private Uri Plain(Uri u)
    {
        var b = new UriBuilder(u) { Fragment = "" };
        if (_hosts.Contains(u.IdnHost) && u.IsDefaultPort && u.Scheme != _scheme) { b.Scheme = _scheme; b.Port = -1; }
        if (u.Query.Length > 1)
        {
            var kept = u.Query[1..].Split('&').Where(q => q.Length > 0 && !q.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) && !Tracking.Contains(q.Split('=')[0]));
            b.Query = string.Join('&', kept);
        }
        return b.Uri;
    }

    private bool InSite(Uri u) => _hosts.Contains(u.IdnHost) && (u.Port == _o.Start.Port || u.IsDefaultPort);

    private static string Other(string host) => host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : "www." + host;

    private bool InScope(Uri u) => _o.Scope switch
    {
        CaptureScope.Page => false,
        CaptureScope.Paths => InSite(u) && _o.Paths.Any(p => Under(u.AbsolutePath, p)),
        _ => InSite(u),
    };

    /// <summary>/docs and /docs/ both mean everything in that folder, never /docs-old.</summary>
    private static bool Under(string path, string root)
    {
        root = "/" + root.Trim().Trim('/');
        return root == "/" || path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)
               || path.StartsWith(root + ".", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly string[] Secret = { "token", "key", "sig", "signature", "auth", "session", "sid", "password", "passwd", "pwd", "secret", "code", "credential", "jwt", "policy", "ticket" };

    /// <summary>An address fit to be kept in the file: whatever in it could open somebody's account is left out.</summary>
    internal static string Safe(Uri u)
    {
        var q = u.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p =>
        {
            var name = p.Split('=')[0];
            var words = name.ToLowerInvariant().Split('-', '_', '.', '[', ']');
            return words.Any(w => Secret.Contains(w) || w.EndsWith("token", StringComparison.Ordinal) || w.EndsWith("key", StringComparison.Ordinal) || w.EndsWith("sessid", StringComparison.Ordinal)
                                  || w.EndsWith("sessionid", StringComparison.Ordinal)) ? name + "=removed" : p;
        });
        return new UriBuilder(u) { UserName = "", Password = "", Query = string.Join('&', q) }.Uri.AbsoluteUri;
    }

    // ---- the run ---------------------------------------------------------------------------------

    public async Task<CaptureResult> RunAsync(IProgress<CaptureProgress>? progress = null, CancellationToken ct = default)
    {
        _progress = progress;
        LocalFiles.EnsureNotLink(_o.Output);
        LocalFiles.EnsureNotLink(_work);
        if (File.Exists(_o.Output) && !_o.Update) throw new IOException($"{Path.GetFileName(_o.Output)} is there already. Update it, or choose another name.");
        Directory.CreateDirectory(Path.GetDirectoryName(_o.Output)!);

        /* Opened first: a file that can't be read is better found now than after an hour of fetching. */
        var was = _o.Update && File.Exists(_o.Output) ? await BrickWebFile.OpenAsync(_o.Output, ct).ConfigureAwait(false) : null;
        FileStream? held = null;
        try
        {
            held = Prepare();
            _hosts.Add(_o.Start.IdnHost);
            _hosts.Add(Other(_o.Start.IdnHost));
            foreach (var h in _o.Hosts) _hosts.Add(h.Trim().TrimEnd('.'));
            _scheme = _o.Start.Scheme;

            bool MayBeLocal(string host) => _o.AllowLocal && _hosts.Contains(host);
            using var web = new WebFetcher(_work, _limiter, MayBeLocal);
            using var renderer = new PageRenderer(MayBeLocal, web.AnsweredOn);

            var wanted = new Dictionary<string, Wanted>(StringComparer.Ordinal);
            var start = await PagesAsync(web, renderer, wanted, ct).ConfigureAwait(false);
            await FilesAsync(web, wanted, ct).ConfigureAwait(false);
            _phase = CapturePhase.Packing;
            Say("");
            var index = await RewriteAsync(web, ct).ConfigureAwait(false);
            var result = await PackAsync(web, index, start, was, ct).ConfigureAwait(false);
            await held.DisposeAsync().ConfigureAwait(false);
            held = null;
            try { Clear(_work); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return result;
        }
        finally
        {
            was?.Dispose();
            if (held != null) await held.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Makes the work folder, or picks up the one an earlier run of the same capture left. Held while it is used.</summary>
    private FileStream Prepare()
    {
        var about = Path.Combine(_work, "capture.json");
        var same = JsonSerializer.Serialize(new { v = 1, url = _o.Start.AbsoluteUri, local = _o.AllowLocal, render = _o.Render.ToString(), file = _o.MaxFileBytes });
        if (Directory.Exists(_work))
        {
            if (!File.Exists(about) && Directory.EnumerateFileSystemEntries(_work).Any()) throw new IOException($"{_work} is in the way. Remove it and try again.");
            if (File.Exists(about) && File.ReadAllText(about) != same)
            {
                /* Another website or other choices: started over, but never from under a capture that is running. */
                Hold().Dispose();
                Clear(_work);
            }
        }
        Directory.CreateDirectory(_work);
        var held = Hold();
        File.WriteAllText(about, same);
        using (var r = new StreamReader(held, Encoding.UTF8, false, 1 << 16, leaveOpen: true))
            while (r.ReadLine() is { } line)
            {
                /* The last line may be half written when the PC went off; it is simply fetched again. */
                Fetched? f;
                try { f = JsonSerializer.Deserialize<Fetched>(line, Json); } catch (JsonException) { continue; }
                if (f == null || f.Url.Length == 0) continue;
                /* Only what arrived whole is kept: whatever failed is asked for again, as the trouble may be gone. */
                if (f.Error == null && BrickWeb.Hash().IsMatch(f.Sha256) && File.Exists(Path.Combine(_work, f.Sha256)) && new FileInfo(Path.Combine(_work, f.Sha256)).Length == f.Size)
                    _got[f.Url] = f;
                else _got.TryRemove(f.Url, out _);
            }
        held.Seek(0, SeekOrigin.End);
        held.Write("\n"u8);
        _log = held;
        return held;
    }

    private FileStream Hold()
    {
        try { return new FileStream(Path.Combine(_work, "fetched.jsonl"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("This capture is already running.", ex); }
    }

    private FileStream? _log;
    private string? _whyNot;

    private void Note(Fetched f)
    {
        _got[f.Url] = f;
        var line = JsonSerializer.SerializeToUtf8Bytes(f, Json);
        lock (_journal)
        {
            _log!.Write(line);
            _log.Write("\n"u8);
            _log.Flush();
        }
    }

    private void Say(string current) =>
        _progress?.Report(new CaptureProgress(_phase, _pages, _files, Math.Max(0, Volatile.Read(ref _waiting)), _missing.Count, Interlocked.Read(ref _bytes), current));

    private async Task<Fetched> GetAsync(WebFetcher web, Uri url, CancellationToken ct)
    {
        if (!_got.TryGetValue(url.AbsoluteUri, out var f))
        {
            /* (checked before each file: the few under way at that moment may still pass the limit by a little) */
            if (Interlocked.Read(ref _bytes) >= _o.MaxBytes) return new Fetched { Url = url.AbsoluteUri, Error = OverBudget };
            f = await web.GetAsync(url, _o.MaxFileBytes, ct).ConfigureAwait(false);
            Note(f);
        }
        Interlocked.Add(ref _bytes, f.Size);
        return f;
    }

    private const string OverBudget = "Over the size limit for the capture";

    private void Miss(Uri url, string from, string reason) => _missing.TryAdd(url.AbsoluteUri, (from, reason, Safe(url)));

    /// <summary>Everything the limits and choices say about pages, level by level from the first.</summary>
    private async Task<string> PagesAsync(WebFetcher web, PageRenderer renderer, Dictionary<string, Wanted> wanted, CancellationToken ct)
    {
        _phase = CapturePhase.Pages;
        var first = Plain(_o.Start);
        Say(first.AbsoluteUri);
        var opened = await GetAsync(web, first, ct).ConfigureAwait(false);
        if (opened.Error != null)
        {
            throw new IOException($"{_o.Start.IdnHost} couldn't be opened: {opened.Error}.");
        }
        var landed = new Uri(opened.Final);
        if (!WebTypes.IsHtml(opened.Type)) throw new IOException("That address is a file, not a web page. Download it under Transfers instead.");
        /* Where the address really leads is the website: example.com is often www.example.com, or another name altogether. */
        _hosts.Add(landed.IdnHost);
        _hosts.Add(Other(landed.IdnHost));
        _scheme = landed.Scheme;

        var robots = new Robots();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var level = new List<(Uri Url, string From)> { (first, "") };
        seen.Add(first.AbsoluteUri);
        var mapped = new List<(Uri, string)>();
        if (_o.Scope != CaptureScope.Page)
        {
            if (await SideAsync(web, new Uri(landed, "/robots.txt"), ct).ConfigureAwait(false) is { } r) robots = Robots.Parse(Encoding.UTF8.GetString(r));
            mapped = await SitemapAsync(web, robots, landed, ct).ConfigureAwait(false);
            if (_o.Scope == CaptureScope.Paths)
                foreach (var p in _o.Paths.Where(p => !Under(first.AbsolutePath, p))) mapped.Insert(0, (new Uri(landed, "/" + Uri.EscapeDataString(p.Trim().Trim('/')).Replace("%2F", "/", StringComparison.Ordinal) + (p.TrimEnd().EndsWith('/') ? "/" : "")), ""));
        }

        var same = new Dictionary<string, string>(StringComparer.Ordinal);
        string? startKey = null;
        for (var depth = 0; level.Count > 0; depth++)
        {
            var now = new List<(Uri Url, string From)>();
            foreach (var p in level)
            {
                if (_o.FollowRobots && depth > 0 && !robots.Allows(p.Url)) Miss(p.Url, p.From, "The website asks programs not to read it (robots.txt)");
                else if (_pages + now.Count >= _o.MaxPages) Miss(p.Url, p.From, $"Over the limit of {_o.MaxPages} pages");
                else now.Add(p);
            }
            Volatile.Write(ref _waiting, now.Count);
            var answers = new Fetched[now.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, now.Count), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (i, stop) =>
            {
                var f = await GetAsync(web, now[i].Url, stop).ConfigureAwait(false);
                if (f.Error == null && WebTypes.IsHtml(f.Type)) f = await RenderAsync(web, renderer, f, stop).ConfigureAwait(false);
                answers[i] = f;
                Interlocked.Decrement(ref _waiting);
                Say(now[i].Url.AbsoluteUri);
            }).ConfigureAwait(false);

            var next = new List<(Uri, string)>();
            void Queue(Uri u, string from)
            {
                if (seen.Add(u.AbsoluteUri)) next.Add((u, from));
            }
            /* In the order the pages name them, so the same website gives the same capture. */
            for (var i = 0; i < now.Count; i++)
            {
                var (url, from) = now[i];
                var f = answers[i];
                var key = url.AbsoluteUri;
                if (f.Error != null) { Miss(url, from, f.Error); continue; }
                var final = Plain(new Uri(f.Final));
                if (!WebTypes.IsHtml(f.Type)) { TakeFile(url, from, f); continue; }
                if (final.AbsoluteUri != key)
                {
                    if (depth > 0 && !InScope(final)) { Miss(url, from, $"Moved to {final.IdnHost}, outside this capture"); continue; }
                    seen.Add(final.AbsoluteUri);
                    _alias[key] = final.AbsoluteUri;
                    key = final.AbsoluteUri;
                }
                startKey ??= key;
                if (_items.ContainsKey(key)) continue;
                /* The same page under two addresses of one folder (?sort=, ?ref=) is kept once. */
                var twin = f.Sha256 + "\n" + final.GetLeftPart(UriPartial.Path)[..(final.GetLeftPart(UriPartial.Path).LastIndexOf('/') + 1)];
                if (same.TryGetValue(twin, out var other)) { _alias[key] = other; continue; }
                same[twin] = key;

                var page = new WebPage(await TextAsync(web, f, ct).ConfigureAwait(false), new Uri(f.Final));
                _items[key] = new Item { Url = final, Got = f, Title = page.Title };
                _pages++;
                if (f.Rendered) _rendered++;
                else if (NeedsScripts(page)) _needScripts++;
                foreach (var r in page.Refs)
                {
                    var u = Plain(r.Url);
                    if (r.Use == RefUse.Asset) { wanted.TryAdd(u.AbsoluteUri, new Wanted(u, key, r.Kind)); continue; }
                    if (r.Use != RefUse.Page) continue;
                    /* A link to a file (a PDF, a picture) is fetched with the files, wherever it lives. */
                    if (WebTypes.FromName(u.AbsolutePath) is { } t && !WebTypes.IsHtml(t))
                    {
                        if (InSite(u)) wanted.TryAdd(u.AbsoluteUri, new Wanted(u, key, WebTypes.KindOf(t)));
                    }
                    else if (InScope(u))
                    {
                        if (depth < _o.MaxDepth) Queue(u, key);
                        else if (!seen.Contains(u.AbsoluteUri)) Miss(u, key, $"More than {_o.MaxDepth} links away from the first page");
                    }
                }
            }
            if (depth == 0) foreach (var (u, from) in mapped) Queue(Plain(u), from);
            level = next;
            /* A page left out on one road and found on another is not missing. */
            foreach (var k in _items.Keys) _missing.Remove(k);
            Say("");
        }
        return startKey ?? throw new IOException("The first page couldn't be read.");
    }

    private static bool NeedsScripts(WebPage p) => p.HasScripts && p.TextLength < 200;

    private async Task<Fetched> RenderAsync(WebFetcher web, PageRenderer renderer, Fetched f, CancellationToken ct)
    {
        if (f.Rendered || _o.Render == RenderPages.Never) return f;
        var html = await TextAsync(web, f, ct).ConfigureAwait(false);
        if (_o.Render == RenderPages.WhenNeeded && !NeedsScripts(new WebPage(html, new Uri(f.Final)))) return f;
        if (await renderer.RenderAsync(new Uri(f.Final), html, ct).ConfigureAwait(false) is not { } done)
        {
            _whyNot = renderer.Problem;
            return f;
        }
        var (sha, size) = await web.KeepAsync(Encoding.UTF8.GetBytes(done), ct).ConfigureAwait(false);
        f = f with { Sha256 = sha, Size = size, Charset = "utf-8", Rendered = true };
        Note(f);
        return f;
    }

    private static async Task<string> TextAsync(WebFetcher web, Fetched f, CancellationToken ct)
    {
        if (f.Size > 64 << 20) return "";
        return WebText.Read(await File.ReadAllBytesAsync(web.PathOf(f.Sha256), ct).ConfigureAwait(false), f.Charset, f.Type == "text/css");
    }

    /// <summary>robots.txt or a sitemap: read for what it says, not kept in the capture.</summary>
    private static async Task<byte[]?> SideAsync(WebFetcher web, Uri url, CancellationToken ct)
    {
        var f = await web.GetAsync(url, 50 << 20, ct).ConfigureAwait(false);
        if (f.Error != null || WebTypes.IsHtml(f.Type)) return null;
        return await File.ReadAllBytesAsync(web.PathOf(f.Sha256), ct).ConfigureAwait(false);
    }

    private async Task<List<(Uri, string)>> SitemapAsync(WebFetcher web, Robots robots, Uri landed, CancellationToken ct)
    {
        var pages = new List<(Uri, string)>();
        var todo = new Queue<string>(robots.Sitemaps.Count > 0 ? robots.Sitemaps : new List<string> { new Uri(landed, "/sitemap.xml").AbsoluteUri });
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (todo.Count > 0 && seen.Count < 50 && pages.Count < 50_000)
        {
            if (WebPage.Resolve(landed, todo.Dequeue()) is not { } at || !InSite(at) || !seen.Add(at.AbsoluteUri)) continue;
            if (await SideAsync(web, at, ct).ConfigureAwait(false) is not { } b) continue;
            var (found, maps) = Robots.ReadSitemap(b);
            foreach (var m in maps) todo.Enqueue(m);
            foreach (var p in found)
                if (WebPage.Resolve(at, p) is { } u && InScope(u) && (WebTypes.FromName(u.AbsolutePath) is not { } t || WebTypes.IsHtml(t))) pages.Add((u, ""));
        }
        return pages;
    }

    /// <summary>Takes an answer that isn't a page, unless its kind was left out.</summary>
    private void TakeFile(Uri url, string from, Fetched f)
    {
        var kind = WebTypes.KindOf(f.Type);
        if (Left(kind) is { } why) { Miss(url, from, why); return; }
        if (_items.TryAdd(url.AbsoluteUri, new Item { Url = url, Got = f })) _files++;
    }

    private string? Left(WebKind kind) => _o.Skip.Contains(kind) ? $"{Name(kind)} left out, as you chose" : null;

    private static string Name(WebKind k) => k switch
    {
        WebKind.Image => "Images", WebKind.Style => "Styles and scripts", WebKind.Font => "Fonts", WebKind.Document => "Documents", WebKind.Video => "Video", WebKind.Audio => "Audio", _ => "Other files",
    };

    /// <summary>The files the pages use, then the files those use (a style sheet's fonts and pictures), until there are no more.</summary>
    private async Task FilesAsync(WebFetcher web, Dictionary<string, Wanted> wanted, CancellationToken ct)
    {
        _phase = CapturePhase.Files;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var wave = wanted.Values.ToList();
        for (var round = 0; wave.Count > 0 && round < 20; round++)
        {
            var now = new List<Wanted>();
            foreach (var w in wave)
            {
                if (!seen.Add(w.Url.AbsoluteUri) || _items.ContainsKey(w.Url.AbsoluteUri) || _alias.ContainsKey(w.Url.AbsoluteUri)) continue;
                var kind = WebTypes.FromName(w.Url.AbsolutePath) is { } t && !WebTypes.IsHtml(t) ? WebTypes.KindOf(t) : w.Kind;
                if (Left(kind) is { } why) Miss(w.Url, w.From, why);
                else now.Add(w);
            }
            Volatile.Write(ref _waiting, now.Count);
            var answers = new Fetched[now.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, now.Count), new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (i, stop) =>
            {
                answers[i] = await GetAsync(web, now[i].Url, stop).ConfigureAwait(false);
                Interlocked.Decrement(ref _waiting);
                Say(now[i].Url.AbsoluteUri);
            }).ConfigureAwait(false);

            wave = new List<Wanted>();
            for (var i = 0; i < now.Count; i++)
            {
                var (w, f) = (now[i], answers[i]);
                if (f.Error != null) { Miss(w.Url, w.From, f.Error); continue; }
                /* A picture's address that answers with a web page ("not found", "sign in") is not the picture. */
                if (WebTypes.IsHtml(f.Type)) { Miss(w.Url, w.From, "The server sent a web page instead of the file"); continue; }
                TakeFile(w.Url, w.From, f);
                if (f.Type != "text/css" || !_items.TryGetValue(w.Url.AbsoluteUri, out _)) continue;
                var at = new Uri(f.Final);
                foreach (var r in WebPage.CssRefs(await TextAsync(web, f, ct).ConfigureAwait(false), t => WebPage.Resolve(at, t)))
                    wave.Add(new Wanted(Plain(r.Url), w.Url.AbsoluteUri, r.Kind));
            }
        }
    }

    private Item? Find(Uri url)
    {
        var key = Plain(url).AbsoluteUri;
        for (var i = 0; i < 5 && _alias.TryGetValue(key, out var to); i++) key = to;
        return _items.GetValueOrDefault(key);
    }

    /// <summary>Gives everything its path, then writes the addresses in pages and style sheets for where things are now.</summary>
    private async Task<WebIndex> RewriteAsync(WebFetcher web, CancellationToken ct)
    {
        var paths = new SitePaths(h => _hosts.Contains(h));
        /* Pages first, so a page keeps its plain name when a file would want it too. */
        foreach (var item in _items.Values.OrderBy(i => i.IsPage ? 0 : 1).ThenBy(i => i.Url.AbsoluteUri.ToLowerInvariant(), StringComparer.Ordinal)
                     .ThenByDescending(i => i.Url.AbsoluteUri, StringComparer.Ordinal)) item.Path = paths.Assign(item.Url, item.Got.Type);

        string? To(WebRef r, Item from)
        {
            if (r.Use != RefUse.Address && Find(r.Url) is { } to)
            {
                var place = r.Url.Fragment;
                if (to == from) return place.Length > 0 ? place : SitePaths.Relative(from.Path, to.Path);
                return SitePaths.Relative(from.Path, to.Path) + place;
            }
            /* Not in the capture: its full address, written only where it was a relative one. */
            return Uri.TryCreate(r.Text.Trim(), UriKind.Absolute, out var whole) && whole.Scheme is "http" or "https" ? null
                : r.Url.AbsoluteUri.Replace("'", "%27", StringComparison.Ordinal).Replace("(", "%28", StringComparison.Ordinal).Replace(")", "%29", StringComparison.Ordinal);
        }

        foreach (var item in _items.Values.Where(i => !i.IsPage))
        {
            (item.Sha256, item.Size) = (item.Got.Sha256, item.Got.Size);
            if (item.Got.Type != "text/css") continue;
            var css = await TextAsync(web, item.Got, ct).ConfigureAwait(false);
            var at = new Uri(item.Got.Final);
            var now = WebPage.Splice(css, WebPage.CssRefs(css, t => WebPage.Resolve(at, t)), r => To(r, item));
            if (now != css) (item.Sha256, item.Size) = await web.KeepAsync(Encoding.UTF8.GetBytes(now), ct).ConfigureAwait(false);
        }
        foreach (var item in _items.Values.Where(i => i.IsPage))
        {
            ct.ThrowIfCancellationRequested();
            var page = new WebPage(await TextAsync(web, item.Got, ct).ConfigureAwait(false), new Uri(item.Got.Final));
            var now = page.Write(r => To(r, item), r => Find(r.Url) is { } to && to.Sha256 != to.Got.Sha256);
            (item.Sha256, item.Size) = await web.KeepAsync(Encoding.UTF8.GetBytes(now), ct).ConfigureAwait(false);
        }

        var index = new WebIndex();
        foreach (var i in _items.Values)
            index.Files[i.Path] = new WebFile(i.Sha256, i.Size, i.Got.Type, i.Title.Length > 0 ? i.Title : null, Safe(i.Url) is { Length: <= 8000 } u ? u : null, i.Got.At);
        foreach (var (_, m) in _missing.OrderBy(m => m.Key, StringComparer.Ordinal))
            index.Missing.Add(new MissingFile(m.Url.Length <= 8000 ? m.Url : m.Url[..8000], m.From.Length > 0 && _items.TryGetValue(m.From, out var by) ? by.Path : null, m.Reason));
        return index;
    }

    private async Task<CaptureResult> PackAsync(WebFetcher web, WebIndex index, string startKey, BrickWebFile? was, CancellationToken ct)
    {
        var start = _items[startKey];
        WebChanges? changes = null;
        if (was != null)
        {
            changes = BrickWeb.Compare(was.Index, index);
            /* What didn't change keeps its first date, so an unchanged website is an unchanged index. */
            foreach (var (p, f) in index.Files.ToList())
                if (was.Index.Files.TryGetValue(p, out var old) && old.Sha256 == f.Sha256) index.Files[p] = f with { Captured = old.Captured };
        }
        var once = index.Files.Values.DistinctBy(f => f.Sha256).ToList();
        CaptureResult Result(long size) => new(_o.Output, _pages, index.Files.Count - _pages, once.Sum(f => f.Size), size,
            index.Files.Count - once.Count, index.Files.Values.Sum(f => f.Size) - once.Sum(f => f.Size), index.Missing, changes, _rendered, _needScripts, _whyNot);
        if (changes is { Any: false }) return Result(new FileInfo(_o.Output).Length);

        var at = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var name = start.Title.Length > 0 ? start.Title : start.Url.IdnHost;
        var head = new WebManifest
        {
            Name = was?.Manifest.Name ?? (name.Length <= 200 ? name : name[..(char.IsHighSurrogate(name[199]) ? 199 : 200)]), Start = start.Path, Created = at, Modified = at, Generator = _o.Generator,
            Note = was != null ? "captured again" : null,
            Source = new WebSource(Safe(start.Url), at, _o.Scope.ToString().ToLowerInvariant(), "original"),
        };
        var temp = _o.Output + ".part";
        LocalFiles.EnsureNotLink(temp);
        try
        {
            await BrickWeb.WriteAsync(temp, head, index, web.PathOf, was, ct).ConfigureAwait(false);
            _phase = CapturePhase.Checking;
            Say("");
            /* Read back from the disk the way PDFBrick will, every content against its hash, before it counts as made. */
            using (var made = await BrickWebFile.OpenAsync(temp, ct).ConfigureAwait(false))
                if (await made.VerifyAsync(null, ct).ConfigureAwait(false) is { Count: > 0 } bad)
                    throw new IOException($"The file didn't come out right ({bad[0]}). Is the disk all right? Run the capture again.");
            was?.Dispose();
            MarkOfTheWeb.Apply(temp, start.Url, null);
            File.Move(temp, _o.Output, true);
        }
        catch
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return Result(new FileInfo(_o.Output).Length);
    }
}
