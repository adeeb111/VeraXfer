using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Veraxfer.Delivery;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Flows;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>Flows end to end: real files, real folder destinations, and a stand-in for GitHub and the web.</summary>
[Collection(AppDataCollection.Name)]
public sealed class FlowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxflow").FullName;
    private readonly FlowStore _store;
    private readonly Dictionary<string, DestinationProfile> _servers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Hub _hub = new();
    private readonly HashSet<string> _down = new();
    private Func<FlowQuestion, bool> _answer = _ => true;
    private readonly List<FlowQuestion> _asked = new();
    private Action<string>? _beforeUpload;

    public FlowTests()
    {
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
        _store = new FlowStore(Path.Combine(_dir, "data"));
        foreach (var n in new[] { "test", "live" })
            _servers[n] = new DestinationProfile { Name = n, Protocol = DeliveryProtocol.Share, RemoteFolder = Directory.CreateDirectory(Path.Combine(_dir, "srv-" + n)).FullName };
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private FlowRunner Runner(string? token = "secret-token") => new(_store, new FlowHost
    {
        Server = n => _servers.GetValueOrDefault(n),
        Connect = p => _down.Contains(p.Name) ? throw new UnauthorizedAccessException("no sign-in") : new FolderTarget(p),
        Fetch = async (r, _, ct) =>
        {
            using var http = new HttpClient(_hub, false);
            var to = Path.Combine(r.OutputFolder, r.FileName ?? Path.GetFileName(r.Url.AbsolutePath));
            await File.WriteAllBytesAsync(to, await http.GetByteArrayAsync(r.Url, ct), ct);
            return to;
        },
        Ask = (_, q, _) => { _asked.Add(q); _beforeUpload?.Invoke("asked"); return Task.FromResult(_answer(q)); },
        Token = () => token, Web = () => new Pass(_hub), RetryDelay = TimeSpan.FromMilliseconds(20),
        ReadSignature = p => new SignatureInfo(File.ReadAllText(p).Contains("signed", StringComparison.Ordinal) ? "Valid" : "Unsigned", "Adeeb", "CA", "00"),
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
    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private async Task<FlowRun> Run(FlowPlan plan, string version = "", string? token = "secret-token")
    {
        var runner = Runner(token);
        var run = runner.NewRun(plan, version);
        await runner.RunAsync(run, () => { }, default);
        return run;
    }

    private static void Good(FlowRun run) => Assert.True(run.Done, string.Join(" | ", run.Steps.Select(s => $"{s.State}: {s.Note}")));

    [Fact]
    public async Task Files_go_to_a_server_and_come_back_with_a_roll_back()
    {
        Put("out/App.exe", "new");
        File.WriteAllText(At("live", "App.exe"), "old");
        var run = await Run(Plan(S(FlowKind.Files, "path", Path.Combine(_dir, "out")), S(FlowKind.Checksums, "name", "SHA256SUMS"), S(FlowKind.Approval), S(FlowKind.Deliver, "servers", "live")));
        Good(run);
        Assert.Equal("new", File.ReadAllText(At("live", "App.exe")));
        Assert.Contains(Sha("new"u8.ToArray()) + "  App.exe", File.ReadAllText(At("live", "SHA256SUMS")));

        /* As after a restart: from the file on disk. */
        var saved = _store.Runs().Single();
        Assert.All(await Runner().RollBackAsync(saved, _ => { }, default), l => Assert.True(l.Ok));
        Assert.Equal("old", File.ReadAllText(At("live", "App.exe")));
        Assert.False(File.Exists(At("live", "SHA256SUMS")));
        Assert.False(saved.CanRollBack);
    }

    [Fact]
    public async Task A_roll_back_leaves_a_file_somebody_changed_alone()
    {
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("App.exe", "new")), S(FlowKind.Approval), S(FlowKind.Deliver, "servers", "live")));
        Good(run);
        File.WriteAllText(At("live", "App.exe"), "theirs");
        Assert.False((await Runner().RollBackAsync(run, _ => { }, default)).Single().Ok);
        Assert.Equal("theirs", File.ReadAllText(At("live", "App.exe")));
    }

    [Fact]
    public async Task Nothing_leaves_without_a_yes_even_when_the_flow_has_no_question()
    {
        _answer = _ => false;
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("a.txt", "x")), S(FlowKind.Deliver, "servers", "live")));
        Assert.True(run.Failed);
        Assert.Single(_asked);
        Assert.False(File.Exists(At("live", "a.txt")));
    }

    [Fact]
    public async Task A_file_made_after_the_yes_needs_a_new_yes()
    {
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("a.txt", "x")), S(FlowKind.Approval), S(FlowKind.Zip, "name", "a.zip"), S(FlowKind.Deliver, "servers", "live")));
        Good(run);
        Assert.Equal(2, _asked.Count);
        Assert.Contains(_asked[1].Files, f => f.Name == "a.zip");
    }

    [Fact]
    public async Task A_file_changed_after_the_yes_is_not_sent()
    {
        var file = Put("a.txt", "good");
        _beforeUpload = _ => File.WriteAllText(file, "evil");
        var run = await Run(Plan(S(FlowKind.Files, "path", file), S(FlowKind.Approval), S(FlowKind.Deliver, "servers", "live")));
        Assert.True(run.Failed);
        Assert.False(File.Exists(At("live", "a.txt")));
        Assert.Empty(Directory.GetFiles(_servers["live"].RemoteFolder));
    }

    [Fact]
    public async Task Trying_again_sends_only_to_the_server_that_failed_and_asks_nothing_twice()
    {
        _down.Add("live");
        var runner = Runner();
        var run = runner.NewRun(Plan(S(FlowKind.Files, "path", Put("a.txt", "x")), S(FlowKind.Approval), S(FlowKind.Deliver, "servers", "test; live")), "");
        await runner.RunAsync(run, () => { }, default);
        Assert.True(run.Failed);
        Assert.Contains("live", run.Steps[2].Note);
        Assert.True(File.Exists(At("test", "a.txt")));

        _down.Clear();
        _down.Add("test");
        await runner.RunAsync(run, () => { }, default);
        Good(run);
        Assert.Single(_asked);
        Assert.True(File.Exists(At("live", "a.txt")));
    }

    [Fact]
    public async Task Going_on_refuses_files_that_changed_meanwhile()
    {
        _down.Add("live");
        var file = Put("a.txt", "x");
        var run = await Run(Plan(S(FlowKind.Files, "path", file), S(FlowKind.Approval), S(FlowKind.Deliver, "servers", "live")));
        _down.Clear();
        File.WriteAllText(file, "y");
        await Runner().RunAsync(run, () => { }, default);
        Assert.Contains("changed since", run.Steps[2].Note);
        Assert.False(File.Exists(At("live", "a.txt")));
        /* From the first step it is a new file, with a new question. */
        FlowRunner.BackTo(run, run.Steps[0].StepId);
        await Runner().RunAsync(run, () => { }, default);
        Good(run);
        Assert.Equal(2, _asked.Count);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("/evil.txt")]
    [InlineData("C:evil.txt")]
    [InlineData("con.txt")]
    [InlineData("..\\evil.txt")]
    public async Task A_zip_can_not_write_outside_its_folder(string name)
    {
        var zip = Path.Combine(_dir, "bad.zip");
        using (var a = ZipFile.Open(zip, ZipArchiveMode.Create)) { a.CreateEntry("fine.txt"); a.CreateEntry(name); }
        var to = Path.Combine(_dir, "unzipped");
        await Assert.ThrowsAsync<InvalidDataException>(() => FlowFiles.UnzipAsync(zip, to, "", default));
        Assert.False(Directory.Exists(to));
        Assert.False(File.Exists(Path.Combine(_dir, "evil.txt")));
    }

    [Fact]
    public async Task A_website_sends_what_changed_keeps_secrets_here_and_rolls_back()
    {
        Put("site/index.html", "<h1>two</h1>");
        Put("site/css/a.css", "same");
        Put("site/css/new.css", "new");
        Put("site/.env", "KEY=1");
        Put("site/.git/config", "x");
        Directory.CreateDirectory(At("live", "css"));
        File.WriteAllText(At("live", "index.html"), "<h1>one</h1>");
        File.WriteAllText(At("live", "css/a.css"), "same");
        File.WriteAllText(At("live", "gone.html"), "gone");
        File.WriteAllText(At("live", ".env"), "LIVE=1");
        _hub.Page("https://site.test/", () => File.ReadAllText(At("live", "index.html")));
        var run = await Run(Plan(S(FlowKind.Approval), S(FlowKind.Website, "server", "live", "folder", Path.Combine(_dir, "site"), "remove", "yes"), S(FlowKind.PublicCheck, "pages", "https://site.test/ | two", "wait", "0")));
        Good(run);
        Assert.Contains("1 changed, 1 new, 1 the same, 1 moved away", _asked.Single().Next.Single());
        Assert.Equal("<h1>two</h1>", File.ReadAllText(At("live", "index.html")));
        Assert.True(File.Exists(At("live", "css/new.css")));
        Assert.False(File.Exists(At("live", "gone.html")));
        Assert.Equal("LIVE=1", File.ReadAllText(At("live", ".env")));
        Assert.False(Directory.Exists(At("live", ".git")));
        Assert.True((await Runner().LookAgainAsync(run, true, _ => { }, default)).Good);

        Assert.All(await Runner().RollBackAsync(run, _ => { }, default), l => Assert.True(l.Ok, l.Note));
        Assert.Equal("<h1>one</h1>", File.ReadAllText(At("live", "index.html")));
        Assert.Equal("gone", File.ReadAllText(At("live", "gone.html")));
        Assert.False(File.Exists(At("live", "css/new.css")));
        Assert.False((await Runner().LookAgainAsync(run, false, _ => { }, default)).Good);
    }

    [Fact]
    public async Task A_website_page_of_the_same_size_but_different_is_sent()
    {
        Put("site/index.html", "aaa");
        File.WriteAllText(At("live", "index.html"), "bbb");
        Good(await Run(Plan(S(FlowKind.Website, "server", "live", "folder", Path.Combine(_dir, "site")))));
        Assert.Equal("aaa", File.ReadAllText(At("live", "index.html")));
        Assert.Single(_asked);
    }

    private static FlowPlan Release() => Plan(
        S(FlowKind.GitHubBuild, "repo", "me/app", "branch", "main", "workflow", "ci.yml", "checks", "build"), S(FlowKind.Check, "need", "App.exe", "signer", "Adeeb"),
        S(FlowKind.Checksums, "name", "SHA256SUMS"), S(FlowKind.Approval), S(FlowKind.GitHubPublish, "repo", "me/app", "tag", "v{version}"), S(FlowKind.PublicCheck, "wait", "0"));

    [Fact]
    public async Task An_app_is_released_from_its_build_and_downloaded_back()
    {
        var run = await Run(Release(), "1.2.0");
        Good(run);
        Assert.False(_hub.Draft);
        Assert.Equal(_hub.Commit, _hub.Target);
        Assert.Equal(new[] { "App.exe", "SHA256SUMS" }, _hub.Assets.Keys.Order());
        Assert.Equal(2, run.Health.Single().Lines.Count);
        Assert.False(_hub.TokenLeaked, "the token went to another host");
        Assert.DoesNotContain("secret-token", File.ReadAllText(Path.Combine(_store.FolderOf(run), "run.json")));

        using var key = Receipts.NewKey();
        var signed = Receipts.SignPayload(FlowReport.Json(run), key);
        Assert.True(Receipts.Verify(signed).Valid);
        Assert.True(Receipts.Verify(FlowReport.Html(run, signed)).Valid);
        Assert.False(Receipts.Verify(signed.Replace(_hub.Commit, new string('b', 40))).Valid);

        Assert.All(await Runner().RollBackAsync(run, _ => { }, default), l => Assert.True(l.Ok));
        Assert.True(_hub.Draft);
    }

    [Fact]
    public async Task A_release_that_breaks_off_goes_on_with_the_same_draft()
    {
        _hub.FailUpload = "SHA256SUMS";
        var runner = Runner();
        var run = runner.NewRun(Release(), "1.2.0");
        await runner.RunAsync(run, () => { }, default);
        Assert.True(run.Failed);
        Assert.True(_hub.Draft);
        _hub.FailUpload = null;
        await runner.RunAsync(run, () => { }, default);
        Good(run);
        Assert.Equal(1, _hub.Made);
        Assert.Equal(1, _hub.Uploads["App.exe"]);
    }

    [Theory]
    [InlineData("failed", "didn't pass")]
    [InlineData("running", "still running")]
    [InlineData("fork", "no build")]
    [InlineData("check", "build didn't pass")]
    [InlineData("tag", "were built from")]
    [InlineData("damaged", "different App.exe")]
    public async Task A_release_stops_when_something_is_wrong(string what, string says)
    {
        _hub.Wrong = what;
        var run = await Run(Release(), "1.2.0");
        Assert.True(run.Failed);
        Assert.Contains(says, run.Steps.First(s => s.State == StepState.Failed).Note);
        Assert.True(_hub.Made == 0 || _hub.Draft, "it was published");
    }

    [Fact]
    public async Task A_download_people_get_that_differs_is_found()
    {
        _hub.PublicIsOld = true;
        var run = await Run(Release(), "1.2.0");
        Assert.True(run.Failed);
        Assert.Contains("a different file", run.Steps[^1].Note);
        _hub.PublicIsOld = false;
        await Runner().RunAsync(run, () => { }, default);
        Good(run);
    }

    [Fact]
    public async Task An_unsigned_program_stops_the_release()
    {
        _hub.Exe = "plain";
        var run = await Run(Release(), "1.2.0");
        Assert.Contains("not signed", run.Steps[1].Note);
        Assert.Equal(0, _hub.Made);
    }

    [Fact]
    public void A_shared_flow_carries_no_servers_folders_or_keys_and_an_imported_one_takes_none()
    {
        var plan = Plan(S(FlowKind.Files, "path", @"C:\Users\me\out"), S(FlowKind.Download, "url", "https://x.test/a.zip?sig=KEY"), S(FlowKind.Deliver, "servers", "live"));
        var text = FlowStore.Export(plan);
        Assert.DoesNotContain("KEY", text);
        Assert.DoesNotContain("Users", text);
        var notes = new List<string>();
        var back = FlowStore.Import(text, notes);
        Assert.Equal("", back.Steps[2].Get("servers"));
        Assert.Single(notes);
        Assert.NotEqual(plan.Steps[0].Id, back.Steps[0].Id);
        Assert.Throws<InvalidDataException>(() => FlowStore.Import(text.Replace("Deliver", "RunProgram"), notes));
        Assert.Throws<InvalidDataException>(() => FlowStore.Import("{}", notes));
    }

    [Fact]
    public async Task Only_the_newest_finished_run_keeps_its_files()
    {
        var plan = Plan(S(FlowKind.Files, "path", Put("a.txt", "x")), S(FlowKind.Zip, "name", "a.zip"));
        var first = await Run(plan);
        await Task.Delay(20);
        var second = await Run(plan);
        Assert.False(Directory.Exists(_store.FilesOf(first)));
        Assert.True(Directory.Exists(_store.FilesOf(second)));
        Assert.True(File.Exists(Path.Combine(_dir, "a.txt")));
        Assert.Equal(2, _store.Runs(plan.Id).Count);
    }

    [Fact]
    public void Every_template_only_misses_what_the_person_has_to_choose()
    {
        foreach (var (name, _, make) in FlowTemplates.All.SkipLast(1))
            Assert.All(make().Problems(_ => null), p => Assert.True(p.Contains("fill in") || p.Contains("add an address") || p.Contains("choose the website"), name + ": " + p));
    }

    private sealed class Pass(HttpMessageHandler inner) : DelegatingHandler(inner) { protected override void Dispose(bool disposing) { } }

    /// <summary>Just enough of GitHub: one repository, one build, one release.</summary>
    private sealed class Hub : HttpMessageHandler
    {
        public readonly string Commit = new('a', 40);
        public readonly Dictionary<string, byte[]> Assets = new();
        public readonly Dictionary<string, int> Uploads = new();
        private readonly Dictionary<string, Func<string>> _pages = new();
        public string Exe = "signed program";
        public string Wrong = "";
        public string? FailUpload, Target;
        public bool Draft, TokenLeaked, PublicIsOld;
        public int Made;
        public void Page(string url, Func<string> text) => _pages[url] = text;

        private static HttpResponseMessage J(object o, HttpStatusCode c = HttpStatusCode.OK) => new(c) { Content = new StringContent(JsonSerializer.Serialize(o)) };

        private object Release() => new
        {
            id = 7, tag_name = "v1.2.0", draft = Draft, html_url = "https://github.com/me/app/releases/tag/v1.2.0",
            assets = Assets.Select((a, i) => new { id = i + 1, name = a.Key, size = a.Value.Length, state = "uploaded", digest = "sha256:" + Sha(a.Value), browser_download_url = $"https://github.com/me/app/releases/download/v1.2.0/{a.Key}" }),
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var u = req.RequestUri!;
            if (req.Headers.Authorization != null && u.Host is not ("api.github.com" or "uploads.github.com")) TokenLeaked = true;
            if (_pages.TryGetValue(u.ToString(), out var page)) return new(HttpStatusCode.OK) { Content = new StringContent(page()) };
            var p = u.AbsolutePath;
            if (u.Host == "github.com") return new(HttpStatusCode.OK) { Content = new ByteArrayContent(PublicIsOld ? "old"u8.ToArray() : Assets[Path.GetFileName(p)]) };
            if (u.Host == "storage.test")
            {
                var ms = new MemoryStream();
                using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true)) { using var w = z.CreateEntry("App.exe").Open(); w.Write(Encoding.UTF8.GetBytes(Exe)); }
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(ms.ToArray()) };
            }
            if (u.Host == "uploads.github.com")
            {
                var name = Uri.UnescapeDataString(u.Query["?name=".Length..]);
                if (name == FailUpload) return new(HttpStatusCode.BadGateway) { Content = new StringContent("{}") };
                Uploads[name] = Uploads.GetValueOrDefault(name) + 1;
                var got = await req.Content!.ReadAsByteArrayAsync(ct);
                Assets[name] = Wrong == "damaged" && name == "App.exe" ? "x"u8.ToArray() : got;
                return J(new { id = 1, name, size = got.Length, state = "uploaded" }, HttpStatusCode.Created);
            }
            const string r = "/repos/me/app";
            if (p == r) return J(new { permissions = new { push = true } });
            if (p.EndsWith("/ci.yml/runs", StringComparison.Ordinal))
                return J(new { workflow_runs = new[] { new { id = 5, @event = Wrong == "fork" ? "pull_request" : "push", head_branch = "main", head_sha = Commit, status = Wrong == "running" ? "in_progress" : "completed",
                    conclusion = Wrong == "failed" ? "failure" : "success", created_at = "2026-12-21T00:00:00Z", head_repository = new { full_name = Wrong == "fork" ? "evil/app" : "me/app" } } } });
            if (p == r + "/actions/runs") return J(new { workflow_runs = new[] { new { id = 5, workflow_id = 1, name = "CI", @event = "push", status = "completed", conclusion = "success", head_repository = new { full_name = "me/app" } },
                new { id = 4, workflow_id = 1, name = "CI", @event = "push", status = "completed", conclusion = "failure", head_repository = new { full_name = "me/app" } } } });
            if (p.EndsWith("/runs/5/jobs", StringComparison.Ordinal)) return J(new { jobs = new[] { new { name = "build", status = "completed", conclusion = Wrong == "check" ? "skipped" : "success" } } });
            if (p.EndsWith("/runs/5/artifacts", StringComparison.Ordinal)) return J(new { artifacts = new[] { new { id = 9, name = "app", size_in_bytes = 10, expired = false } } });
            if (p.EndsWith("/artifacts/9/zip", StringComparison.Ordinal)) { var to = new HttpResponseMessage(HttpStatusCode.Found); to.Headers.Location = new Uri("https://storage.test/x?sig=1"); return to; }
            if (p.StartsWith(r + "/git/ref/tags/", StringComparison.Ordinal)) return Wrong == "tag" ? J(new { @object = new { type = "commit", sha = new string('c', 40) } }) : J(new { }, HttpStatusCode.NotFound);
            if (p.StartsWith(r + "/releases/tags/", StringComparison.Ordinal)) return Made > 0 && !Draft ? J(Release()) : J(new { }, HttpStatusCode.NotFound);
            if (p == r + "/releases" && req.Method == HttpMethod.Get) return J(Made > 0 ? new[] { Release() } : Array.Empty<object>());
            if (p == r + "/releases")
            {
                Made++;
                using var body = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                Assert.True(body.RootElement.GetProperty("draft").GetBoolean());
                Target = body.RootElement.GetProperty("target_commitish").GetString();
                Draft = true;
                return J(Release(), HttpStatusCode.Created);
            }
            if (p == r + "/releases/7")
            {
                if (req.Method == HttpMethod.Patch) { using var body = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct)); Draft = body.RootElement.GetProperty("draft").GetBoolean(); }
                return J(Release());
            }
            return J(new { message = "no " + req.Method + " " + p }, HttpStatusCode.NotFound);
        }
    }
}
