using System.Globalization;
using System.Reflection;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Web;

namespace Veraxfer.Cli;

/* veraxfer: the VeraXfer engine from a command line or a script.
   Exit codes: 0 done, 1 failed, 2 wrong usage, 3 hash mismatch, 4 paused (Ctrl+C), 5 partly delivered, 6 signer not confirmed,
   7 only a weaker check, 8 paused by a rule, 9 VeraXfer not running, 10 not allowed, 11 VeraXfer busy (every place for a call taken),
   12 the person said no (or did not answer) in VeraXfer.
   Progress goes to stderr; the result goes to stdout, so a script can capture just the result. */
public static class CommandLine
{
    /// <summary>Command names VeraXfer.exe runs in the terminal instead of opening its window.</summary>
    public static bool Handles(string first) =>
        first is "-h" or "--help" or "help" or "/?" or "--version" or "-v" or "version"
        || AppCommands.Has(first)
        || Own.Contains(first)
        /* Any other plain word is a mistyped command: told so, with an exit code. A window that opens instead would tell a script that all went well. */
        || (first.Length is > 1 and < 24 && first.All(c => char.IsAsciiLetter(c) || c == '-') && first[0] != '-');

    private static readonly HashSet<string> Own = new(StringComparer.OrdinalIgnoreCase) { "links", "compare", "get", "sums", "release", "web", "verify-receipt" };

    public static async Task<int> RunAsync(string[] args)
    {

        const int Ok = 0, Failed = 1, Usage = 2, Mismatch = 3, Paused = 4, Partly = 5, Unconfirmed = 6, WeakOnly = 7, Waiting = 8;

        var version = typeof(JobManager).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
        var commands = new Dictionary<string, (string[] Values, string[] Flags, string Help)>(StringComparer.OrdinalIgnoreCase)
        {
            ["links"] = (new[] { "--allow-metered" }, new[] { "--quiet" },
                "veraxfer links [--allow-metered <id>]...\n  List network links, one per line: id, name, kind, IPv4, IPv6, allowed (tab-separated, with a header)."),
            ["compare"] = (new[] { "--allow-metered", "--link" }, new[] { "--quiet" },
                "veraxfer compare <url> [--link <id>]... [--allow-metered <id>]...\n  Fetch the same URL over each allowed link (or only the --link ones) for 5 s each, one after another."),
            ["get"] = (new[] { "--out", "--sha256", "--link", "--allow-metered", "--limit", "--recipe" }, new[] { "--quiet", "--bits" },
                "veraxfer get <url> [--out <folder>] [--sha256 <hash>] [--recipe <name>] [--link <id>]... [--allow-metered <id>]... [--limit <Mbps>] [--quiet] [--bits]\n" +
                "  Download one file. --limit leaves the rest of the line free (e.g. 1.5 = 1.5 Mbps). --bits shows Mbps instead of MB/s.\n" +
                "  --recipe uses a recipe's folder and SHA-256 rule (delivery to servers happens in the app)."),
            ["sums"] = (new[] { "--out" }, new[] { "--quiet" },
                "veraxfer sums make <folder> [--out <file>]  |  veraxfer sums check <SHA256SUMS>\n" +
                "  Make a SHA256SUMS list for every file in a folder, or check one. check exits 0 only if every file matches."),
            ["release"] = (new[] { "--tag" }, new[] { "--quiet" },
                "veraxfer release <owner/repo or GitHub link> [--tag <tag>]\n" +
                "  List the files of a GitHub release (latest unless --tag) with their SHA-256 when one is found: name, size, sha256, address.\n" +
                "  veraxfer get <address> then checks that SHA-256 by itself."),
            ["web"] = (new[] { "--out", "--scope", "--path", "--host", "--pages", "--depth", "--size", "--skip", "--render", "--limit" },
                new[] { "--quiet", "--update", "--local", "--ignore-robots", "--restart" },
                "veraxfer web get <url> --out <file.brickweb> [--scope site|page] [--path /docs/]... [--host docs.example.com]... [--pages <n>] [--depth <n>]\n" +
                "          [--size <MB>] [--skip images,styles,fonts,documents,video,audio] [--render auto|never|always] [--update] [--restart] [--local] [--ignore-robots] [--limit <Mbps>]\n" +
                "  Capture a website you own or may copy into one file that PDFBrick opens offline. Stopped? The same command goes on where it was; --restart starts over.\n" +
                "  --update adds a new version to an existing file. --local allows a website on your own network. Exit 5: made, but something is missing (listed).\n" +
                "veraxfer web check <file.brickweb>  |  veraxfer web extract <file.brickweb> --out <new folder>\n" +
                "  Check every file inside against its SHA-256, or write the website out as ordinary files."),
            ["verify-receipt"] = (new[] { "--key" }, new[] { "--quiet" },
                "veraxfer verify-receipt <receipt.json> [--key <public key or key ID>]\n" +
                "  Check a signed receipt. Exit 0 only if the signature is good and from --key; 6 if it is good but no --key\n" +
                "  says whose it should be (anyone can sign their own receipt); 1 if it is not good."),
        };

        void PrintHelp()
        {
            Console.WriteLine($"veraxfer {version}");
            Console.WriteLine("On the running VeraXfer (the same tools AI agents use; allowed in VeraXfer's Settings > AI apps and agents; add --start to open it):");
            foreach (var h in AppCommands.Help.Values) Console.WriteLine(h);
            Console.WriteLine("On their own, without VeraXfer running:");
            foreach (var c in commands.Values) Console.WriteLine(c.Help);
            Console.WriteLine("Options can go before or after the URL. Exit codes: 0 done, 1 failed, 2 wrong usage, 3 hash mismatch, 4 stopped (Ctrl+C), 5 partly delivered, 6 signer not confirmed, 7 only a weaker MD5/SHA-1 check, 8 paused by a rule (battery, schedule), 9 VeraXfer isn't running, 10 not allowed in VeraXfer's Settings, 11 VeraXfer is busy with other calls (try again), 12 the person said no in VeraXfer.");
        }

        int Fail(string message)
        {
            Console.Error.WriteLine("veraxfer: " + message + " Try veraxfer --help.");
            return Usage;
        }

        if (args.Length == 0) { PrintHelp(); return Usage; }
        if (args[0] is "-h" or "--help" or "help" or "/?") { PrintHelp(); return Ok; }
        if (args[0] is "--version" or "-v" or "version") { Console.WriteLine(version); return Ok; }
        /* commands on the running VeraXfer (its list, servers, history): the same tools agents use (AppCommands.cs) */
        if (AppCommands.Has(args[0])) return await AppCommands.RunAsync(args);
        if (!commands.TryGetValue(args[0], out var spec)) return Fail($"Unknown command '{args[0]}'.");
        var command = args[0].ToLowerInvariant();

        /* Parse: every option is checked against this command's list, every value must be present
           and must not look like another option, and the rest are positional arguments. */
        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var positional = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) { positional.Add(a); continue; }
            var name = a.ToLowerInvariant();
            if (spec.Flags.Contains(name)) { flags.Add(name); continue; }
            if (!spec.Values.Contains(name)) return Fail($"'{a}' is not an option of {command}.");
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)) return Fail($"{a} needs a value.");
            if (!values.TryGetValue(name, out var list)) values[name] = list = new List<string>();
            list.Add(args[++i]);
        }
        /* Single-value options: the last one given wins (the usual command-line rule). */
        string? Last(string name) => values.TryGetValue(name, out var l) ? l[^1] : null;
        List<string>? All(string name) => values.TryGetValue(name, out var l) ? l : null;

        var quiet = flags.Contains("--quiet");
        var bits = flags.Contains("--bits");
        string Speed(double bytesPerSecond) => bits
            ? (bytesPerSecond * 8 / 1_000_000).ToString("0.00", CultureInfo.InvariantCulture) + " Mbps"
            : (bytesPerSecond / 1_000_000).ToString("0.00", CultureInfo.InvariantCulture) + " MB/s";
        string Size(long b) => b >= 1_000_000_000 ? $"{b / 1e9:0.00} GB" : b >= 1_000_000 ? $"{b / 1e6:0.0} MB" : b >= 1000 ? $"{b / 1e3:0} KB" : $"{b} B";

        if (command == "sums")
        {
            if (positional.Count != 2 || positional[0] is not ("make" or "check")) return Fail("Use: veraxfer sums make <folder>  or  veraxfer sums check <list>.");
            using var cancel = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
            var progress = new Progress<string>(f => { if (!quiet) Console.Error.WriteLine("hashing " + f); });
            try
            {
                if (positional[0] == "make")
                {
                    if (!Directory.Exists(positional[1])) return Fail($"No folder {positional[1]}.");
                    var outFile = Last("--out");
                    var list = await Veraxfer.Engine.Verify.ChecksumList.MakeAsync(positional[1], progress, cancel.Token, outFile);
                    if (outFile == null) Console.Write(list);
                    else Veraxfer.Engine.Store.SafeFile.WriteAllBytesAtomic(outFile, System.Text.Encoding.UTF8.GetBytes(list));
                    return Ok;
                }
                if (!File.Exists(positional[1])) return Fail($"No file {positional[1]}.");
                var problems = new List<string>();
                var results = await Veraxfer.Engine.Verify.ChecksumList.CheckAsync(positional[1], progress, cancel.Token, problems);
                foreach (var r in results) Console.WriteLine($"{r.State,-10} {r.Path}");
                foreach (var p in problems) Console.Error.WriteLine("veraxfer: skipped " + p);
                var bad = results.Count(r => r.State != Veraxfer.Engine.Verify.SumState.Match);
                Console.Error.WriteLine(bad == 0 ? $"All {results.Count} files match." : $"{bad} of {results.Count} files do not match.");
                /* 3 only when a file really doesn't match; files that couldn't be read, or an empty list, are 1. */
                return bad > 0 ? Mismatch : problems.Count == 0 && results.Count > 0 ? Ok : Failed;
            }
            catch (OperationCanceledException) { return Paused; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Console.Error.WriteLine("veraxfer: " + ex.Message);
                return Failed;
            }
        }

        if (command == "web")
        {
            if (positional.Count != 2 || positional[0] is not ("get" or "check" or "extract")) return Fail("Use: veraxfer web get <url> --out <file>, veraxfer web check <file> or veraxfer web extract <file> --out <folder>.");
            using var cancel = new CancellationTokenSource();
            var asked = 0;
            Console.CancelKeyPress += (_, e) => { if (++asked > 1) return; e.Cancel = true; cancel.Cancel(); };
            try
            {
                if (positional[0] != "get")
                {
                    if (!File.Exists(positional[1])) return Fail($"No file {positional[1]}.");
                    using var site = await BrickWebFile.OpenAsync(positional[1], cancel.Token);
                    if (positional[0] == "extract")
                    {
                        if (Last("--out") is not { } to) return Fail("web extract needs --out <folder>.");
                        await site.ExtractAsync(to, cancel.Token);
                        Console.WriteLine($"Folder: {Path.GetFullPath(to)}");
                        return Ok;
                    }
                    var damaged = await site.VerifyAsync(null, cancel.Token);
                    foreach (var p in damaged) Console.WriteLine("DAMAGED  " + p);
                    foreach (var m in site.Index.Missing) Console.WriteLine($"MISSING  {m.Url}  {m.Reason}");
                    Console.WriteLine($"{site.Manifest.Name}: {site.Index.Files.Count} files, {site.Manifest.Versions.Count + 1} version(s), {damaged.Count} damaged, {site.Index.Missing.Count} not captured.");
                    return damaged.Count > 0 ? Mismatch : Ok;
                }

                if (!Uri.TryCreate(positional[1].Contains("://", StringComparison.Ordinal) ? positional[1] : "https://" + positional[1], UriKind.Absolute, out var site0) || site0.Scheme is not ("http" or "https"))
                    return Fail($"'{positional[1]}' is not an http or https address.");
                if (Last("--out") is not { } output) return Fail("web get needs --out <file.brickweb>.");
                if (!output.EndsWith(BrickWeb.Extension, StringComparison.OrdinalIgnoreCase)) output += BrickWeb.Extension;
                int Whole(string option, int otherwise) => Last(option) is not { } t ? otherwise
                    : int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : throw new ArgumentException($"{option} must be a whole number above 0.");
                var kinds = new Dictionary<string, WebKind>(StringComparer.OrdinalIgnoreCase)
                {
                    ["images"] = WebKind.Image, ["styles"] = WebKind.Style, ["fonts"] = WebKind.Font, ["documents"] = WebKind.Document, ["video"] = WebKind.Video, ["audio"] = WebKind.Audio,
                };
                var skip = (All("--skip") ?? new()).SelectMany(s => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    .Select(s => kinds.TryGetValue(s, out var k) ? k : throw new ArgumentException($"--skip doesn't know '{s}'. It knows: {string.Join(", ", kinds.Keys)}.")).ToList();
                var paths = All("--path");
                var options = new CaptureOptions
                {
                    Start = site0, Output = output, Paths = paths ?? new(), Hosts = All("--host") ?? new(), Skip = skip,
                    Scope = (Last("--scope") ?? "site").ToLowerInvariant() switch
                    {
                        "page" when paths == null => CaptureScope.Page,
                        "site" => paths != null ? CaptureScope.Paths : CaptureScope.Site,
                        "page" => throw new ArgumentException("--path goes with a whole website, not with --scope page."),
                        _ => throw new ArgumentException("--scope is site or page."),
                    },
                    MaxPages = Whole("--pages", 200), MaxDepth = Whole("--depth", 10), MaxBytes = Whole("--size", 1000) * 1_000_000L,
                    Render = (Last("--render") ?? "auto").ToLowerInvariant() switch
                    {
                        "auto" => RenderPages.WhenNeeded, "never" => RenderPages.Never, "always" => RenderPages.Always, _ => throw new ArgumentException("--render is auto, never or always."),
                    },
                    Update = flags.Contains("--update"), AllowLocal = flags.Contains("--local"), FollowRobots = !flags.Contains("--ignore-robots"), Generator = "VeraXfer " + version.Split('+')[0],
                };
                var limiter = new RateLimiter();
                if (Last("--limit") is { } most)
                    limiter.LimitMbps = double.TryParse(most, NumberStyles.Float, CultureInfo.InvariantCulture, out var mbps) && mbps > 0 && !double.IsInfinity(mbps) ? mbps
                        : throw new ArgumentException("--limit must be a number above 0 in Mbps, written with a dot (e.g. 1.5).");
                /* The same proxy as the app. */
                var settings = Veraxfer.Engine.Store.Settings.Load();
                NetworkProxy.Address = settings.Proxy == ProxyMode.Manual && NetworkProxy.TryParse(settings.ProxyAddress, out var proxy, out _) ? proxy : null;
                NetworkProxy.Mode = settings.Proxy == ProxyMode.Manual && NetworkProxy.Address == null ? ProxyMode.System : settings.Proxy;
                if (flags.Contains("--restart")) SiteCapture.Discard(output);
                var last = DateTime.MinValue;
                var progress = new Progress<CaptureProgress>(p =>
                {
                    if (quiet || (DateTime.UtcNow - last).TotalMilliseconds < 250) return;
                    last = DateTime.UtcNow;
                    Console.Error.WriteLine($"{p.Phase,-8} {p.Pages} pages  {p.Files} files  {Size(p.Bytes)}  {p.Waiting} waiting  {p.Missing} missing  {p.Current}");
                });
                var r = await new SiteCapture(options, limiter).RunAsync(progress, cancel.Token);
                foreach (var m in r.Missing) Console.WriteLine($"MISSING  {m.Url}  {m.Reason}{(m.From != null ? "  (on " + m.From + ")" : "")}");
                if (r.RenderedPages > 0) Console.WriteLine($"Finished by a browser: {r.RenderedPages} page(s)");
                if (r.PagesNeedingScripts > 0) Console.WriteLine($"May look empty offline: {r.PagesNeedingScripts} page(s) that build themselves with scripts{(r.WhyNotFinished is { Length: > 0 } w ? " (" + w + ")" : "")}");
                if (r.Changes is { } c) Console.WriteLine(c.Any ? $"Changes: {c.Added} new, {c.Changed} changed, {c.Gone} gone" : "Changes: none, so the file was left as it is");
                Console.WriteLine($"Captured: {r.Pages} pages, {r.Files} files, {Size(r.Bytes)} in {Size(r.FileSize)}{(r.SharedFiles > 0 ? $"; {r.SharedFiles} repeats kept once ({Size(r.SharedBytes)} saved)" : "")}");
                Console.WriteLine($"File: {r.Path}");
                return r.Missing.Count > 0 ? Partly : Ok;
            }
            catch (OperationCanceledException)
            {
                if (positional[0] == "get") Console.Error.WriteLine("veraxfer: stopped. Run the same command to go on where it was.");
                return Paused;
            }
            catch (ArgumentException ex) { return Fail(ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Console.Error.WriteLine("veraxfer: " + ex.Message);
                return Failed;
            }
        }

        if (command == "release")
        {
            if (positional.Count != 1 || !GitHubReleases.TryParse(positional[0], out var owner, out var repo, out var tagInLink, out _))
                return Fail("release needs owner/repo or a github.com link.");
            try
            {
                using var http = GitHubReleases.CreateClient();
                var rel = await GitHubReleases.GetAsync(http, owner, repo, Last("--tag") ?? tagInLink, CancellationToken.None);
                if (!quiet) Console.Error.WriteLine($"{owner}/{repo} {rel.Tag}");
                Console.WriteLine("name\tsize\tsha256\turl");
                foreach (var a in rel.Assets) Console.WriteLine($"{a.Name}\t{a.Size}\t{a.Sha256 ?? "-"}\t{a.Url}");
                return Ok;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException or TaskCanceledException)
            {
                Console.Error.WriteLine("veraxfer: " + ex.Message);
                return Failed;
            }
        }

        if (command == "verify-receipt")
        {
            /* Needs no settings or network: only the file and, optionally, the key it should be signed with. */
            if (positional.Count != 1) return Fail("verify-receipt needs one receipt file.");
            string text;
            try
            {
                if (new FileInfo(positional[0]).Length > Veraxfer.Engine.Store.Receipts.MaxBytes) { Console.WriteLine("Not valid: this file is too large to be a receipt."); return Failed; }
                text = File.ReadAllText(positional[0]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return Fail($"Cannot read {positional[0]}: {ex.Message}");
            }
            var key = Last("--key");
            var check = Veraxfer.Engine.Store.Receipts.Verify(text, key);
            /* Without --key the receipt only proves it was not changed after signing, not who signed it. */
            var unconfirmed = check.Valid && string.IsNullOrWhiteSpace(key);
            Console.WriteLine((unconfirmed ? "Signer not confirmed: " : check.Valid ? "Valid: " : "Not valid: ") + check.Message);
            if (!quiet)
            {
                if (check.FileName != null) Console.WriteLine($"File: {check.FileName}");
                if (check.Sha256 != null) Console.WriteLine($"SHA-256: {check.Sha256}");
            }
            return unconfirmed ? Unconfirmed : check.Valid ? Ok : Failed;
        }

        /* The same saved settings as the app: allowed metered links, default folder, speed limit. */
        using var manager = new JobManager { ApplyCategoryRecipes = false };
        var known = manager.Links.Discover();
        foreach (var id in All("--allow-metered") ?? new())
        {
            if (!known.Any(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase))) return Fail($"No connected link has the id {id} (see veraxfer links).");
            manager.Links.AllowMetered(id, true);
        }
        foreach (var id in All("--link") ?? new())
            if (!known.Any(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase))) return Fail($"No connected link has the id {id} (see veraxfer links).");

        Uri? ParseUrl()
        {
            if (positional.Count == 0) { Fail($"{command} needs a URL."); return null; }
            if (positional.Count > 1) { Fail($"Only one URL at a time; got {positional.Count}."); return null; }
            if (!Uri.TryCreate(positional[0], UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            { Fail($"'{positional[0]}' is not an http or https address."); return null; }
            return u;
        }

        if (command == "links")
        {
            if (positional.Count > 0) return Fail("links takes no URL.");
            Console.WriteLine("id\tname\tkind\tipv4\tipv6\tallowed");
            foreach (var l in known)
                Console.WriteLine($"{l.Id}\t{l.Name}\t{l.Kind}\t{l.LocalV4}\t{l.LocalV6}\t{(manager.Links.IsAllowed(l) ? "yes" : "no")}");
            if (known.Count == 0) Console.Error.WriteLine("veraxfer: no network links with a gateway were found.");
            return known.Count > 0 ? Ok : Failed;
        }

        using var stop = new CancellationTokenSource();
        var presses = 0;
        Console.CancelKeyPress += (_, e) =>
        {
            /* First Ctrl+C stops cleanly (a download pauses and can be resumed); a second one quits at once. */
            if (++presses > 1) return;
            e.Cancel = true;
            stop.Cancel();
        };

        if (command == "compare")
        {
            if (ParseUrl() is not { } url) return Usage;
            var pins = All("--link");
            var links = manager.Links.AllowedLinks().Where(l => pins == null || pins.Contains(l.Id, StringComparer.OrdinalIgnoreCase)).ToList();
            if (links.Count == 0) { Console.Error.WriteLine("veraxfer: no allowed link to compare."); return Failed; }
            if (!quiet) Console.Error.WriteLine($"Testing {links.Count} link(s), about {links.Count * 5} s…");
            try
            {
                var results = await LinkComparer.CompareAsync(url, links, TimeSpan.FromSeconds(5), stop.Token);
                foreach (var r in results)
                    Console.WriteLine($"{r.Link.Name,-30} {Speed(r.BytesPerSecond),12}  {(r.FirstByte is { } fb ? $"first byte {fb.TotalMilliseconds,6:0} ms" : "failed")}  {r.Error}");
                return results.Any(r => r.Error == null) ? Ok : Failed;
            }
            catch (OperationCanceledException) { return Paused; }
        }

        /* get */
        if (ParseUrl() is not { } target) return Usage;
        var recipe = Last("--recipe") is { } recipeName ? manager.FindRecipe(recipeName) : null;
        if (Last("--recipe") != null && recipe == null)
            return Fail($"No recipe named {Last("--recipe")}. Recipes: {(manager.Settings.Recipes.Count == 0 ? "none yet" : string.Join(", ", manager.Settings.Recipes.Select(r => r.Name)))}.");
        var folder = Last("--out") ?? (string.IsNullOrWhiteSpace(recipe?.Folder) ? manager.Settings.DefaultFolder : recipe!.Folder!);
        try { Directory.CreateDirectory(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return Fail($"Cannot use the folder {folder}: {ex.Message}"); }

        string? expected = null;
        if (Last("--sha256") is { } sha)
        {
            sha = sha.Trim();
            /* SHA-256 (64 hex), or a weaker MD5 (32) / SHA-1 (40), reported as a weaker match. */
            if (sha.Length is not (64 or 40 or 32) || !sha.All(Uri.IsHexDigit))
                return Fail("--sha256 must be a SHA-256 (64 hexadecimal characters); an MD5 (32) or SHA-1 (40) is accepted as a weaker check (exit 7).");
            expected = sha;
        }
        if (Last("--limit") is { } lim)
        {
            if (!double.TryParse(lim, NumberStyles.Float, CultureInfo.InvariantCulture, out var mbps) || mbps <= 0 || double.IsInfinity(mbps))
                return Fail("--limit must be a number above 0 in Mbps, written with a dot (e.g. 1.5).");
            manager.Limiter.LimitMbps = mbps;
        }

        var request = new DownloadRequest
        {
            Url = target,
            OutputFolder = folder,
            ExpectedSha256 = expected,
            PinnedLinks = All("--link"),
            AutoFindHash = manager.Settings.AutoFindHashes,
        };
        if (recipe != null)
        {
            /* The folder was settled above (--out wins); veraxfer does not deliver, so only the hash rule applies. */
            request = request with { RequireSha256 = recipe.RequireSha256, Recipe = recipe.Name };
            if (recipe.Destinations.Count > 0 && !quiet)
                Console.Error.WriteLine($"veraxfer: the recipe's servers ({string.Join(", ", recipe.Destinations)}) are not delivered to from the command line; use the app.");
        }
        var job = manager.AddDownload(request);
        stop.Token.Register(job.Pause);

        var started = DateTime.Now;
        Task? running = null;
        while (job.State is JobState.Queued or JobState.Running or JobState.Delivering)
        {
            running = job.Running ?? running;
            await Task.Delay(500);
            running = job.Running ?? running;
            if (quiet || job.Downloader is not { } d) continue;
            var done = d.Length is > 0
                ? $"{d.BytesDone * 100.0 / d.Length.Value,5:0.0}%  {Size(d.BytesDone)} of {Size(d.Length.Value)}"
                : $"{Size(d.BytesDone)} (size unknown)";
            var line = $"{d.State,-11} {done}  {Speed(d.Speed.Current)}  {d.Connections} conn";
            var width = Console.IsErrorRedirected ? 0 : Math.Max(40, Console.WindowWidth - 1);
            Console.Error.Write("\r" + (width > 0 && line.Length > width ? line[..width] : line.PadRight(Math.Max(width, line.Length))));
        }
        if (!quiet) Console.Error.WriteLine();
        /* The state changes before History is written: wait for the job to finish completely (30 s at most), so the record and
           its file are never cut off by veraxfer exiting. */
        if (running != null)
        {
            try { await running.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        }

        var elapsed = DateTime.Now - started;
        Console.WriteLine($"State: {job.State}");
        if (job.Error != null) Console.WriteLine($"Error: {job.Error}");
        if (job.Downloader is { } dl)
        {
            if (dl.Verification != null) Console.WriteLine($"Verification: {dl.Verification.Label}  sha256={dl.Verification.ActualSha256}");
            Console.WriteLine($"Received: {Size(dl.BytesDone)} in {elapsed:hh\\:mm\\:ss}, average {Speed(dl.AverageBytesPerSecond)}");
            foreach (var dropped in dl.DroppedLinks) Console.WriteLine($"Dropped link: {dl.LinkNames.GetValueOrDefault(dropped, dropped)}");
        }
        /* "File:" is only ever the finished file; anything else is labelled partial. */
        if (job.State == JobState.Completed) Console.WriteLine($"File: {job.LocalPath}");
        else if (job.LocalPath != null && File.Exists(job.LocalPath)) Console.WriteLine($"Partial: {job.LocalPath}");

        return job.State switch
        {
            JobState.Completed when job.Downloader?.Verification?.State == Veraxfer.Engine.Verify.VerificationState.WeakMatch => WeakOnly,
            JobState.Completed => Ok,
            JobState.VerificationFailed => Mismatch,
            /* Ctrl+C is 4; a rule that paused it (battery, scheduled hours) is 8. */
            JobState.Paused when !stop.IsCancellationRequested => Waiting,
            JobState.Paused => Paused,
            JobState.PartlyDelivered => Partly,
            _ => Failed,
        };
    }
}
