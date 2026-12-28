using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.Delivery;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Flows;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>What the last review of flows before 1.0 found, each once wrong: running again, rolling back, and what is said about it.</summary>
[Collection(AppDataCollection.Name)]
public sealed class ReleaseFlowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxflowrel").FullName;
    private readonly FlowStore _store;
    private readonly Dictionary<string, DestinationProfile> _servers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _down = new();
    private readonly List<FlowQuestion> _asked = new();
    private readonly Web _web = new();
    private Func<FlowQuestion, bool> _answer = _ => true;
    private Func<IDeliveryTarget, IDeliveryTarget> _wrap = t => t;

    public ReleaseFlowTests()
    {
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
        _store = new FlowStore(Path.Combine(_dir, "data"));
        foreach (var n in new[] { "test", "live" }) _servers[n] = Server(n, Directory.CreateDirectory(Path.Combine(_dir, "srv-" + n)).FullName);
    }

    public void Dispose()
    {
        QueueStore.PathOverride = null;
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static DestinationProfile Server(string name, string folder) => new() { Name = name, Protocol = DeliveryProtocol.Share, RemoteFolder = folder };

    private FlowRunner Runner() => new(_store, new FlowHost
    {
        Server = n => _servers.GetValueOrDefault(n),
        Connect = p => _down.Contains(p.Name) ? throw new UnauthorizedAccessException("no sign-in") : _wrap(new FolderTarget(p)),
        Fetch = async (r, _, ct) =>
        {
            var to = Path.Combine(r.OutputFolder, Path.GetFileName(r.Url.AbsolutePath));
            await File.WriteAllTextAsync(to, "downloaded", ct);
            return to;
        },
        Ask = (_, q, _) => { _asked.Add(q); return Task.FromResult(_answer(q)); },
        Token = () => "secret-token", Web = () => new Pass(_web), RetryDelay = TimeSpan.FromMilliseconds(20),
    });

    private static FlowStep S(FlowKind kind, params string[] kv)
    {
        var s = new FlowStep { Kind = kind };
        for (var i = 0; i < kv.Length; i += 2) s.With[kv[i]] = kv[i + 1];
        return s;
    }

    private static FlowPlan Plan(params FlowStep[] steps) => new() { Name = "t", Steps = steps.ToList() };
    private string Put(string rel, string text) { var p = Path.Combine(_dir, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); return p; }
    private string At(string server, string rel) => Path.Combine(_servers[server].RemoteFolder, rel);
    private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    private static void Good(FlowRun run) => Assert.True(run.Done, string.Join(" | ", run.Steps.Select(s => $"{s.State}: {s.Note}")));
    private Task Go(FlowRun run) => Runner().RunAsync(run, () => { }, default);
    private Task<List<HealthLine>> Back(FlowRun run, CancellationToken ct = default) => Runner().RollBackAsync(run, _ => { }, ct);

    private async Task<FlowRun> Run(FlowPlan plan, string version = "")
    {
        var run = Runner().NewRun(plan, version);
        await Go(run);
        return run;
    }

    private FlowPlan Site(params string[] more) => Plan(S(FlowKind.Approval), S(FlowKind.Website, new[] { "server", "live", "folder", Path.Combine(_dir, "site") }.Concat(more).ToArray()));

    // ---- running again --------------------------------------------------------------------------------

    [Fact]
    public async Task A_website_you_said_no_to_is_asked_about_again()
    {
        Put("site/index.html", "one");
        var run = await Run(Site());
        Good(run);
        Put("site/index.html", "second");
        FlowRunner.BackTo(run, run.Steps[1].StepId);
        _answer = _ => false;
        await Go(run);
        Assert.True(run.Failed);
        await Go(run);
        Assert.Equal(3, _asked.Count);
        Assert.Equal("one", File.ReadAllText(At("live", "index.html")));
    }

    [Fact]
    public async Task What_an_earlier_go_sent_never_counts_as_sent_by_this_one()
    {
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("a.txt", "x")), S(FlowKind.Approval), S(FlowKind.Deliver, "servers", "live")));
        Good(run);
        File.Delete(At("live", "a.txt"));
        FlowRunner.BackTo(run, run.Steps[2].StepId);
        _down.Add("live");
        await Go(run);
        Assert.True(run.Failed);
        _down.Clear();
        await Go(run);
        Good(run);
        Assert.Equal("x", File.ReadAllText(At("live", "a.txt")));
    }

    [Fact]
    public async Task A_page_changed_on_the_server_is_kept_before_it_is_published_over_again()
    {
        Put("site/index.html", "mine");
        File.WriteAllText(At("live", "index.html"), "old");
        var run = await Run(Site());
        Good(run);
        File.WriteAllText(At("live", "index.html"), "theirs, newer");
        FlowRunner.BackTo(run, run.Steps[1].StepId);
        await Go(run);
        Good(run);
        Assert.Equal("mine", File.ReadAllText(At("live", "index.html")));
        await Back(_store.Run(run.Id)!);
        Assert.Equal("theirs, newer", File.ReadAllText(At("live", "index.html")));
    }

    [Fact]
    public async Task Going_on_never_publishes_over_a_page_somebody_changed_meanwhile()
    {
        Put("site/index.html", "mine");
        File.WriteAllText(At("live", "index.html"), "old");
        _wrap = t => Between.Make(t, (what, _) => { if (what == "UploadAsync") throw new UnauthorizedAccessException("read only now"); });
        var run = await Run(Site());
        Assert.True(run.Failed);
        _wrap = t => t;
        File.WriteAllText(At("live", "index.html"), "theirs, newer");
        await Go(run);
        Assert.Contains("was changed on live", run.Steps[1].Note);
        Assert.Equal("theirs, newer", File.ReadAllText(At("live", "index.html")));
        /* Run again from the step, theirs is kept and can come back. */
        FlowRunner.BackTo(run, run.Steps[1].StepId);
        await Go(run);
        Good(run);
        await Back(run);
        Assert.Equal("theirs, newer", File.ReadAllText(At("live", "index.html")));
    }

    [Fact]
    public async Task A_file_put_there_after_a_try_broke_off_is_kept_too()
    {
        File.WriteAllText(At("live", "App.exe"), "old");
        _wrap = t => Between.Make(t, (what, _) => { if (what == "PublishAsync") throw new UnauthorizedAccessException("in use"); });
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("App.exe", "new")), S(FlowKind.Deliver, "servers", "live")));
        Assert.True(run.Failed);
        _wrap = t => t;
        File.WriteAllText(At("live", "App.exe"), "theirs");
        await Go(run);
        Good(run);
        Assert.All(await Back(run), l => Assert.True(l.Ok, l.Note));
        Assert.Equal("theirs", File.ReadAllText(At("live", "App.exe")));
    }

    [Fact]
    public async Task Going_on_after_a_roll_back_asks_and_sends_again_what_was_taken_back()
    {
        _down.Add("live");
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("a.txt", "x")), S(FlowKind.Approval), S(FlowKind.Deliver, "servers", "test"), S(FlowKind.Deliver, "servers", "live")));
        Assert.True(run.Failed);
        await Back(run);
        Assert.False(File.Exists(At("test", "a.txt")));
        Assert.Equal("Rolled back", run.Summary);
        _down.Clear();
        var asked = _asked.Count;
        await Go(run);
        Good(run);
        Assert.True(_asked.Count > asked, "it was sent again without a question");
        Assert.True(File.Exists(At("test", "a.txt")) && File.Exists(At("live", "a.txt")));
        Assert.Equal("Done", run.Summary);
    }

    [Theory]
    [InlineData("", "already published v1.0", 1)]
    [InlineData("yes", "", 2)]
    public async Task A_release_is_never_taken_for_the_one_of_another_tag(string draft, string says, int made)
    {
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("App.exe", "x")), S(FlowKind.GitHubPublish, "repo", "me/app", "tag", "{tag}", "draft", draft)), "v1.0");
        Good(run);
        (run.Tag, run.Version) = ("v2.0", "2.0");
        FlowRunner.BackTo(run, run.Steps[1].StepId);
        await Go(run);
        Assert.Equal(made, _web.Releases.Count);
        if (says.Length > 0) Assert.Contains(says, run.Steps[1].Note);
        else Good(run);
        Assert.Equal(made == 2, _web.Releases.Any(r => r.Tag == "v2.0"));
    }

    // ---- rolling back ---------------------------------------------------------------------------------

    [Fact]
    public async Task One_file_that_can_not_be_put_back_does_not_hold_up_the_others()
    {
        foreach (var n in new[] { "a.txt", "b.txt" }) { Put("out/" + n, "new"); File.WriteAllText(At("live", n), "old"); }
        var run = await Run(Plan(S(FlowKind.Files, "path", Path.Combine(_dir, "out")), S(FlowKind.Deliver, "servers", "live")));
        Good(run);
        /* The newest goes first. */
        File.Delete(run.Steps[1].Deliveries.Single(d => d.File == "b.txt").Previous!);
        var line = Assert.Single(await Back(run));
        Assert.False(line.Ok);
        Assert.Contains("1 file put back; b.txt", line.Note);
        Assert.Equal(("old", "new"), (File.ReadAllText(At("live", "a.txt")), File.ReadAllText(At("live", "b.txt"))));
        Assert.DoesNotContain(Directory.GetFiles(_servers["live"].RemoteFolder), f => f.Contains(".vx-rollback-", StringComparison.Ordinal));
        Assert.Equal("Partly rolled back", run.Summary);
        /* The step says so too, not still what it sent. */
        Assert.StartsWith("Partly rolled back", run.Steps[1].Note);
    }

    [Fact]
    public async Task A_run_follows_a_server_that_was_renamed()
    {
        var run = await Run(Plan(S(FlowKind.Files, "path", Zip(("docs/a.txt", "a"))), S(FlowKind.Extract), S(FlowKind.Deliver, "servers", "live")));
        Good(run);
        _servers["edge"] = Server("edge", _servers["live"].RemoteFolder);
        var gone = At("live", "docs");
        _servers.Remove("live");
        _store.ServerRenamed("LIVE", "edge", Array.Empty<FlowRun>());
        var saved = _store.Run(run.Id)!;
        Assert.True((await Runner().LookAgainAsync(saved, true, _ => { }, default)).Good);
        Assert.All(await Back(saved), l => Assert.Equal(("edge", true), (l.What, l.Ok)));
        Assert.False(Directory.Exists(gone));
    }

    [Fact]
    public async Task A_roll_back_that_was_stopped_can_be_finished()
    {
        foreach (var n in new[] { "a.txt", "b.txt", "c.txt" }) { Put("out/" + n, "new " + n); File.WriteAllText(At("live", n), "old " + n); }
        var run = await Run(Plan(S(FlowKind.Files, "path", Path.Combine(_dir, "out")), S(FlowKind.Deliver, "servers", "live")));
        Good(run);
        using var stop = new CancellationTokenSource();
        var copies = 0;
        _wrap = t => Between.Make(t, (what, _) =>
        {
            if (what != "CopyAsync" || ++copies != 2) return;
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Back(run, stop.Token));
        _wrap = t => t;
        var saved = _store.Run(run.Id)!;
        Assert.True(saved.CanRollBack);
        Assert.Equal("Partly rolled back", saved.Summary);
        /* And one that was put back a moment before the app was gone, so nothing on record says so. */
        File.WriteAllText(At("live", "a.txt"), "old a.txt");
        Assert.All(await Back(saved), l => Assert.True(l.Ok, l.Note));
        foreach (var n in new[] { "a.txt", "b.txt", "c.txt" }) Assert.Equal("old " + n, File.ReadAllText(At("live", n)));
        Assert.Equal("Rolled back", saved.Summary);
    }

    [Fact]
    public async Task A_roll_back_that_did_nothing_says_that()
    {
        _wrap = t => Between.Make(t, (what, _) => { if (what == "PublishAsync") throw new UnauthorizedAccessException("in use"); });
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("a.txt", "x")), S(FlowKind.Deliver, "servers", "live")));
        Assert.True(run.Failed);
        _wrap = t => t;
        var line = Assert.Single(await Back(run));
        Assert.True(line.Ok);
        Assert.Equal("nothing had to be put back", line.Note);
        Assert.Null(run.RolledBackAt);
    }

    [Fact]
    public async Task A_roll_back_leaves_nothing_of_the_run_behind()
    {
        Put("site/index.html", "new");
        Put("site/css/deep/a.css", "a");
        File.WriteAllText(At("live", "index.html"), "old");
        var site = await Run(Site());
        Good(site);
        Assert.Contains(FolderSync.RemovedFolder + " inside that folder", _asked.Single().Next.Single());
        Assert.All(await Back(site), l => Assert.Equal((true, "1 file put back; 1 file removed"), (l.Ok, l.Note)));

        File.WriteAllText(At("test", "a.txt"), "old");
        var sent = await Run(Plan(S(FlowKind.Files, "path", Put("a.txt", "new")), S(FlowKind.Deliver, "servers", "test")));
        Good(sent);
        Assert.All(await Back(sent), l => Assert.True(l.Ok, l.Note));

        Assert.Equal(new[] { "index.html" }, Directory.GetFileSystemEntries(_servers["live"].RemoteFolder).Select(Path.GetFileName));
        Assert.Equal(new[] { "a.txt" }, Directory.GetFileSystemEntries(_servers["test"].RemoteFolder).Select(Path.GetFileName));
        Assert.Equal(("old", "old"), (File.ReadAllText(At("live", "index.html")), File.ReadAllText(At("test", "a.txt"))));
    }

    [Fact]
    public async Task The_passport_says_it_was_rolled_back()
    {
        _web.Pages["https://site.test/"] = "hello";
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("a.txt", "x")), S(FlowKind.Deliver, "servers", "live"), S(FlowKind.PublicCheck, "pages", "https://site.test/ | hello", "wait", "0")));
        Good(run);
        Assert.Contains("What people get", FlowReport.Html(run, "{}"));
        await Back(run);
        using var doc = JsonDocument.Parse(FlowReport.Json(run));
        Assert.Equal("Rolled back", doc.RootElement.GetProperty("Result").GetString());
        Assert.Equal("Rolled back", doc.RootElement.GetProperty("Steps")[1].GetProperty("Result").GetString());
        Assert.True(doc.RootElement.TryGetProperty("RolledBackAt", out _));
        /* Looked at before the roll back: that isn't what people get any more. */
        Assert.DoesNotContain("What people get", FlowReport.Html(run, "{}"));
    }

    [Fact]
    public async Task A_run_saved_by_an_older_version_still_rolls_back()
    {
        File.WriteAllText(At("live", "a.txt"), "old");
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("a.txt", "new")), S(FlowKind.Deliver, "servers", "live")));
        Good(run);
        var file = Path.Combine(_store.FolderOf(run), "run.json");
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        foreach (var s in json["Steps"]!.AsArray())
        {
            foreach (var key in new[] { "Round", "RoundAt", "Undone" }) s!.AsObject().Remove(key);
            foreach (var d in s!["Deliveries"]!.AsArray()) d!.AsObject().Remove("Round");
            foreach (var f in s["Added"]!.AsArray()) f!.AsObject().Remove("Unchecked");
        }
        File.WriteAllText(file, json.ToJsonString());
        var saved = _store.Run(run.Id)!;
        Assert.Equal("Done", saved.Summary);
        Assert.All(await Back(saved), l => Assert.True(l.Ok, l.Note));
        Assert.Equal("old", File.ReadAllText(At("live", "a.txt")));
    }

    // ---- what is said ---------------------------------------------------------------------------------

    private string Zip(params (string Name, string Text)[] entries)
    {
        var path = Path.Combine(_dir, "pages.zip");
        using var z = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in entries) { using var w = new StreamWriter(z.CreateEntry(name).Open()); w.Write(text); }
        return path;
    }

    [Fact]
    public async Task The_SHA_256_list_names_the_files_as_they_land()
    {
        var run = await Run(Plan(S(FlowKind.Files, "path", Zip(("index.html", "home"), ("docs/index.html", "docs"))), S(FlowKind.Extract), S(FlowKind.Checksums, "name", "SHA256SUMS"), S(FlowKind.Deliver, "servers", "live")));
        Good(run);
        Assert.Equal($"{Sha("docs")}  docs/index.html\n{Sha("home")}  index.html\n", File.ReadAllText(At("live", "SHA256SUMS")));
    }

    [Fact]
    public async Task Two_things_to_look_for_on_one_page_are_both_looked_for()
    {
        _web.Pages["https://site.test/"] = "only two";
        var run = await Run(Plan(S(FlowKind.PublicCheck, "pages", "https://site.test/ | one\nhttps://site.test/ | two", "wait", "0")));
        Assert.True(run.Failed);
        Assert.Contains("doesn't show \"one\"", run.Steps[0].Note);
        Assert.Equal(2, run.Health.Single().Lines.Count);
    }

    [Fact]
    public void A_website_without_a_folder_needs_something_unzipped_before_it()
    {
        var site = S(FlowKind.Website, "server", "live");
        Assert.Contains(Plan(S(FlowKind.Files, "path", "x"), site).Problems(n => _servers[n]), p => p.Contains("choose the website", StringComparison.Ordinal));
        Assert.Empty(Plan(S(FlowKind.Files, "path", "x"), S(FlowKind.Extract), site).Problems(n => _servers[n]));
    }

    [Fact]
    public async Task The_question_says_when_there_was_no_SHA_256_to_compare_with()
    {
        var plan = Plan(S(FlowKind.Download, "url", "https://site.test/tool.bin"), S(FlowKind.Approval), S(FlowKind.Deliver, "servers", "live"));
        Good(await Run(plan));
        Assert.Contains("Not checked against a known SHA-256: tool.bin", _asked.Single().Careful);
        plan.Steps[0].With["sha256"] = Sha("downloaded");
        Good(await Run(plan));
        Assert.Null(_asked[1].Careful);
    }

    [Fact]
    public async Task A_finished_run_keeps_no_half_downloads()
    {
        var runner = Runner();
        var run = runner.NewRun(Plan(S(FlowKind.Download, "url", "https://site.test/tool.bin")), "");
        var dir = Directory.CreateDirectory(Path.Combine(_store.FilesOf(run), run.Steps[0].StepId)).FullName;
        foreach (var n in new[] { "older.bin.part", "older.bin.part.vxstate" }) File.WriteAllText(Path.Combine(dir, n), "half");
        await runner.RunAsync(run, () => { }, default);
        Good(run);
        Assert.Equal(new[] { "tool.bin" }, Directory.GetFiles(dir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task History_says_where_a_flow_delivered_and_whether_it_was_checked_there()
    {
        var history = new HistoryStore();
        var run = await Run(Plan(S(FlowKind.Download, "url", "https://site.test/tool.bin"), S(FlowKind.Checksums, "name", "SHA256SUMS"), S(FlowKind.Deliver, "servers", "live; test")));
        Good(run);
        var file = run.Files.First();
        var id = Guid.NewGuid();
        history.Upsert(new TransferRecord { Id = id, FileName = "tool.bin", LocalPath = file.Path, Sha256 = file.Sha256, State = "Completed", Transport = "HTTPS → This PC" });
        void Write() => FlowHistory.Write(run, _store.FilesOf(run), history, n => _servers.GetValueOrDefault(n));
        Write();
        Write();
        Assert.Equal(2, history.All.Count);
        var download = history.All.Single(r => r.Id == id);
        Assert.Equal(new[] { "live", "test" }, download.Deliveries.Select(d => d.Destination).Order());
        Assert.All(download.Deliveries, d => Assert.Equal(("Delivered", "Verified"), (d.Outcome, d.Verification)));
        Assert.Equal("HTTPS → SHARE", download.Transport);
        /* What it made itself is on the run's own line. */
        var own = history.All.Single(r => r.Id == run.Id);
        Assert.Equal(("SHA256SUMS", "Completed", 2), (own.FileName, own.State, own.Deliveries.Count));
        await Back(run);
        Write();
        Assert.All(history.All.SelectMany(r => r.Deliveries), d => Assert.Equal("Rolled back", d.Outcome));
    }

    [Fact]
    public async Task A_stopped_download_has_let_go_before_the_flow_says_it_stopped()
    {
        QueueStore.PathOverride = Path.Combine(_dir, "queue.json");
        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0)) { l.Start(); port = ((IPEndPoint)l.LocalEndpoint).Port; }
        using var web = new HttpListener();
        web.Prefixes.Add($"http://localhost:{port}/");
        web.Start();
        _ = Task.Run(async () =>
        {
            while (web.IsListening)
            {
                try
                {
                    var c = await web.GetContextAsync();
                    c.Response.ContentLength64 = 5_000_000;
                    if (c.Request.HttpMethod == "HEAD") { c.Response.Close(); continue; }
                    /* Some of it, and then silence. */
                    await c.Response.OutputStream.WriteAsync(new byte[100_000]);
                    await c.Response.OutputStream.FlushAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException) { }
            }
        });
        using var manager = new JobManager(new Settings { DefaultFolder = Path.Combine(_dir, "down") });
        using var stop = new CancellationTokenSource();
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "down")).FullName;
        var fetch = Task.Run(() => FlowFiles.Through(manager)(new DownloadRequest { Url = new Uri($"http://localhost:{port}/big.bin"), OutputFolder = folder, AutoFindHash = false }, (_, _) => { }, stop.Token));
        for (var i = 0; i < 600 && !manager.Jobs.Any(j => j.ProgressBytes > 0); i++) await Task.Delay(50);
        var job = manager.Jobs.Single();
        Assert.Equal(JobState.Running, job.State);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
        Assert.Equal(JobState.Paused, job.State);
        Assert.False(job.Active);
    }

    // ---- stand-ins ------------------------------------------------------------------------------------

    /// <summary>A server that does something just before a call.</summary>
    public class Between : System.Reflection.DispatchProxy
    {
        private IDeliveryTarget _to = null!;
        private Action<string, object?[]> _before = null!;
        public static IDeliveryTarget Make(IDeliveryTarget to, Action<string, object?[]> before)
        {
            var p = Create<IDeliveryTarget, Between>();
            var b = (Between)(object)p;
            (b._to, b._before) = (to, before);
            return p;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a)
        {
            try { _before(m!.Name, a!); }
            catch (Exception ex) { return m!.Name == "PublishAsync" ? Task.FromException<bool>(ex) : Task.FromException(ex); }
            return m!.Invoke(_to, a);
        }
    }

    private sealed class Pass(HttpMessageHandler inner) : DelegatingHandler(inner) { protected override void Dispose(bool disposing) { } }

    /// <summary>Web pages, and just enough of GitHub for one repository with several releases.</summary>
    private sealed class Web : HttpMessageHandler
    {
        public sealed class Release { public int Id; public string Tag = ""; public bool Draft = true; public readonly Dictionary<string, byte[]> Assets = new(); }
        public readonly Dictionary<string, string> Pages = new();
        public readonly List<Release> Releases = new();

        private static HttpResponseMessage J(object o, HttpStatusCode c = HttpStatusCode.OK) => new(c) { Content = new StringContent(JsonSerializer.Serialize(o)) };

        private static object Shown(Release r) => new
        {
            id = r.Id, tag_name = r.Tag, draft = r.Draft, html_url = "https://github.com/me/app/releases/tag/" + r.Tag,
            assets = r.Assets.Select((a, i) => new { id = i + 1, name = a.Key, size = a.Value.Length, state = "uploaded", digest = "sha256:" + Convert.ToHexString(SHA256.HashData(a.Value)).ToLowerInvariant(), browser_download_url = $"https://github.com/me/app/releases/download/{r.Tag}/{a.Key}" }),
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var u = req.RequestUri!;
            if (Pages.TryGetValue(u.ToString(), out var page)) return new(HttpStatusCode.OK) { Content = new StringContent(page) };
            const string r = "/repos/me/app";
            var p = u.AbsolutePath;
            if (u.Host == "uploads.github.com")
            {
                var to = Releases.Single(x => p.Contains($"/releases/{x.Id}/", StringComparison.Ordinal));
                var name = Uri.UnescapeDataString(u.Query["?name=".Length..]);
                to.Assets[name] = await req.Content!.ReadAsByteArrayAsync(ct);
                return J(new { id = 1, name, size = to.Assets[name].Length, state = "uploaded" }, HttpStatusCode.Created);
            }
            if (p == r) return J(new { permissions = new { push = true } });
            if (p == r + "/releases" && req.Method == HttpMethod.Get) return J(Releases.Select(Shown).ToArray());
            if (p == r + "/releases")
            {
                using var body = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                var made = new Release { Id = 7 + Releases.Count, Tag = body.RootElement.GetProperty("tag_name").GetString()! };
                Releases.Add(made);
                return J(Shown(made), HttpStatusCode.Created);
            }
            if (p.StartsWith(r + "/releases/tags/", StringComparison.Ordinal) && Releases.FirstOrDefault(x => !x.Draft && p.EndsWith("/" + x.Tag, StringComparison.Ordinal)) is { } tagged) return J(Shown(tagged));
            if (Releases.FirstOrDefault(x => p == $"{r}/releases/{x.Id}") is { } one)
            {
                if (req.Method == HttpMethod.Patch)
                {
                    using var body = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                    one.Draft = body.RootElement.GetProperty("draft").GetBoolean();
                }
                return J(Shown(one));
            }
            return J(new { message = "no " + req.Method + " " + p }, HttpStatusCode.NotFound);
        }
    }
}
