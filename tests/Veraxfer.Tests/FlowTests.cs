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
    private int _signIns;
    private Func<IDeliveryTarget, IDeliveryTarget> _wrap = t => t;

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
        Connect = p => { Interlocked.Increment(ref _signIns); return _down.Contains(p.Name) ? throw new UnauthorizedAccessException("no sign-in") : _wrap(new FolderTarget(p)); },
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
    public void A_flow_made_from_a_transfer_keeps_the_hash_given_for_it()
    {
        var sha = new string('a', 64);
        TransferRecord R(string source, string state) => new() { Source = "https://example.com/tool.bin", FileName = "tool.bin", Sha256 = sha, HashSource = source, State = state };
        Assert.Equal(sha, FlowTemplates.FromTransfer(R("UserPasted", "Completed"))!.Steps[0].Get("sha256"));
        /* Only one given by hand: the site's own is looked up again each time. A file that didn't match gives nothing to hold on to. */
        Assert.Equal("", FlowTemplates.FromTransfer(R("Sidecar", "Completed"))!.Steps[0].Get("sha256"));
        Assert.Equal("", FlowTemplates.FromTransfer(R("UserPasted", "VerificationFailed"))!.Steps[0].Get("sha256"));
    }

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

    private string Zip(params (string Name, string Text)[] entries)
    {
        var path = Path.Combine(_dir, "pages.zip");
        using var z = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var (name, text) in entries) { using var w = new StreamWriter(z.CreateEntry(name).Open()); w.Write(text); }
        return path;
    }

    [Fact]
    public async Task Unpacked_files_keep_their_folders_and_the_zip_stays_here()
    {
        var zip = Zip(("index.html", "home"), ("docs/index.html", "docs"), ("docs/img/deep/a.txt", "a"));
        var run = await Run(Plan(S(FlowKind.Files, "path", zip), S(FlowKind.Extract), S(FlowKind.Approval), S(FlowKind.Deliver, "servers", "live; test")));
        Good(run);
        foreach (var server in new[] { "live", "test" })
        {
            Assert.Equal(("home", "docs", "a"), (File.ReadAllText(At(server, "index.html")), File.ReadAllText(At(server, "docs/index.html")), File.ReadAllText(At(server, "docs/img/deep/a.txt"))));
            Assert.False(File.Exists(At(server, "pages.zip")));
        }
        Assert.DoesNotContain(_asked.Single().Files, f => f.Name == "pages.zip");
        Assert.Contains("is replaced", _asked.Single().Next.Single());
        Assert.All(await Runner().RollBackAsync(run, _ => { }, default), l => Assert.Equal((true, "3 files removed"), (l.Ok, l.Note)));
        Assert.False(File.Exists(At("live", "docs/index.html")));
        /* The folders this run made go too, the server's own stays. */
        Assert.False(Directory.Exists(At("live", "docs")));
        Assert.True(Directory.Exists(Path.GetDirectoryName(At("live", "index.html"))));
        Assert.Equal("Rolled back", run.Summary);
    }

    [Fact]
    public async Task A_partial_roll_back_says_so_and_keeps_folders_that_are_in_use()
    {
        Directory.CreateDirectory(At("live", "docs"));
        var run = await Run(Plan(S(FlowKind.Files, "path", Zip(("docs/a.txt", "a"), ("new/b.txt", "b"))), S(FlowKind.Extract), S(FlowKind.Deliver, "servers", "live")));
        Good(run);
        File.WriteAllText(At("live", "new/b.txt"), "somebody changed it");
        var line = Assert.Single(await Runner().RollBackAsync(run, _ => { }, default));
        Assert.False(line.Ok);
        Assert.Contains("1 file removed; ", line.Note);
        Assert.Contains("was changed since", line.Note);
        Assert.Equal("Partly rolled back", run.Summary);
        /* "docs" was there before this run; "new" still holds somebody's file. */
        Assert.True(Directory.Exists(At("live", "docs")) && File.Exists(At("live", "new/b.txt")));
    }

    [Fact]
    public async Task The_zip_goes_too_when_it_is_asked_for()
    {
        var run = await Run(Plan(S(FlowKind.Files, "path", Zip(("a.txt", "a"))), S(FlowKind.Extract), S(FlowKind.Approval), S(FlowKind.Deliver, "servers", "live", "files", "*.zip; a.txt")));
        Good(run);
        Assert.True(File.Exists(At("live", "pages.zip")) && File.Exists(At("live", "a.txt")));
        Assert.Contains(_asked.Single().Files, f => f.Name == "pages.zip");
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
        var plan = Plan(S(FlowKind.Files, "path", @"C:\Users\me\out"), S(FlowKind.Download, "url", "https://x.test/a.zip?sig=KEY"), S(FlowKind.Deliver, "servers", "live", "folder", "/srv/mine"));
        var text = FlowStore.Export(plan);
        Assert.DoesNotContain("srv", text);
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

    // ---- found by review, each once wrong ----------------------------------------------------------

    [Fact]
    public void An_imported_flow_never_names_a_folder_on_your_server_nor_moves_pages_away()
    {
        var notes = new List<string>();
        var back = FlowStore.Import("""{"format":"veraxfer-flow-1","name":"x","steps":[{"kind":"Deliver","on":true,"with":{"folder":"/home/me/.ssh"}},{"kind":"Website","on":true,"with":{"to":"/var/www","remove":"yes"}}]}""", notes);
        Assert.Equal("", back.Steps[0].Get("folder") + back.Steps[1].Get("to") + back.Steps[1].Get("remove"));
        Assert.Equal(3, notes.Count);
    }

    [Fact]
    public async Task The_question_says_which_folder_on_the_server()
    {
        await Run(Plan(S(FlowKind.Files, "path", Put("a.txt", "x")), S(FlowKind.Deliver, "servers", "live")));
        Assert.Contains(RemotePath.Printable(_servers["live"].RemoteFolder), _asked.Single().Next.Single());
    }

    [Fact]
    public async Task A_page_edited_and_published_again_arrives_and_a_roll_back_goes_to_the_first()
    {
        var site = Path.Combine(_dir, "site");
        Put("site/index.html", "one");
        Put("site/new.html", "new");
        File.WriteAllText(At("live", "index.html"), "old");
        var plan = Plan(S(FlowKind.Website, "server", "live", "folder", site, "remove", "yes"));
        var run = await Run(plan);
        Good(run);
        Put("site/index.html", "two!");
        File.Delete(Path.Combine(site, "new.html"));
        FlowRunner.BackTo(run, plan.Steps[0].Id);
        await Runner().RunAsync(run, () => { }, default);
        Good(run);
        Assert.Equal("two!", File.ReadAllText(At("live", "index.html")));
        Assert.False(File.Exists(At("live", "new.html")));
        Assert.All(await Runner().RollBackAsync(_store.Run(run.Id)!, _ => { }, default), l => Assert.True(l.Ok, l.Note));
        Assert.Equal("old", File.ReadAllText(At("live", "index.html")));
        Assert.False(File.Exists(At("live", "new.html")));
    }

    [Fact]
    public async Task Half_a_copy_of_an_old_page_is_never_taken_for_it()
    {
        Put("site/index.html", "new");
        File.WriteAllText(At("live", "index.html"), "the whole old page");
        var once = true;
        _wrap = t => Between.Make(t, (what, a) =>
        {
            if (what != "CopyAsync" || !once) return;
            once = false;
            File.WriteAllText((string)a[1]!, "the wh");
            throw new IOException("the line dropped");
        });
        var run = await Run(Plan(S(FlowKind.Website, "server", "live", "folder", Path.Combine(_dir, "site"))));
        Assert.True(run.Failed);
        await Runner().RunAsync(run, () => { }, default);
        Good(run);
        Assert.All(await Runner().RollBackAsync(run, _ => { }, default), l => Assert.True(l.Ok, l.Note));
        Assert.Equal("the whole old page", File.ReadAllText(At("live", "index.html")));
    }

    [Fact]
    public async Task Stopped_while_a_file_is_put_in_place_it_can_still_be_rolled_back()
    {
        File.WriteAllText(At("live", "App.exe"), "old");
        using var stop = new CancellationTokenSource();
        var live = At("live", "App.exe");
        _wrap = t => Between.Make(t, (what, a) =>
        {
            if (what != "PublishAsync" || stop.IsCancellationRequested) return;
            File.Move((string)a[0]!, (string)a[1]!, true);
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });
        var runner = Runner();
        var run = runner.NewRun(Plan(S(FlowKind.Files, "path", Put("App.exe", "new")), S(FlowKind.Deliver, "servers", "live")), "");
        await runner.RunAsync(run, () => { }, stop.Token);
        Assert.Equal("new", File.ReadAllText(live));
        /* From the record on disk, as after a crash. */
        var saved = _store.Run(run.Id)!;
        Assert.True(saved.CanRollBack);
        /* Going on first keeps the real old file, not the new one. */
        await Runner().RunAsync(saved, () => { }, default);
        Good(saved);
        Assert.All(await Runner().RollBackAsync(saved, _ => { }, default), l => Assert.True(l.Ok, l.Note));
        Assert.Equal("old", File.ReadAllText(live));
    }

    [Fact]
    public async Task A_roll_back_without_the_server_s_SHA_256_reads_the_file_before_it_touches_it()
    {
        _wrap = t => Between.Make(t, null, noHash: true);
        _servers["live"].MinimumCheck = RemoteCheckLevel.SizeOnly;
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("a.txt", "mine")), S(FlowKind.Deliver, "servers", "live")));
        Good(run);
        File.WriteAllText(At("live", "a.txt"), "hers");
        Assert.False((await Runner().RollBackAsync(run, _ => { }, default)).Single().Ok);
        Assert.Equal("hers", File.ReadAllText(At("live", "a.txt")));
        File.WriteAllText(At("live", "a.txt"), "mine");
        Assert.True((await Runner().RollBackAsync(run, _ => { }, default)).Single().Ok);
        Assert.False(File.Exists(At("live", "a.txt")));
    }

    [Fact]
    public async Task A_file_that_never_arrived_under_its_old_name_does_not_fail_the_next_build()
    {
        _down.Add("live");
        Put("out/App-1.exe", "1");
        var plan = Plan(S(FlowKind.Files, "path", Path.Combine(_dir, "out")), S(FlowKind.Deliver, "servers", "live"));
        var run = await Run(plan);
        Assert.True(run.Failed);
        _down.Clear();
        File.Delete(Path.Combine(_dir, "out/App-1.exe"));
        Put("out/App-2.exe", "2");
        FlowRunner.BackTo(run, plan.Steps[0].Id);
        await Runner().RunAsync(run, () => { }, default);
        Good(run);
    }

    [Fact]
    public async Task A_draft_goes_on_with_the_new_build_on_its_commit_and_without_old_files()
    {
        _hub.FailUpload = "SHA256SUMS";
        var plan = Release();
        var runner = Runner();
        var run = runner.NewRun(plan, "1.2.0");
        await runner.RunAsync(run, () => { }, default);
        _hub.Assets["Old.exe"] = "old"u8.ToArray();
        (_hub.FailUpload, _hub.Commit, _hub.Exe) = (null, new string('b', 40), "signed again");
        FlowRunner.BackTo(run, plan.Steps[0].Id);
        await runner.RunAsync(run, () => { }, default);
        Good(run);
        Assert.Equal(new string('b', 40), _hub.Target);
        Assert.Equal(new[] { "App.exe", "SHA256SUMS" }, _hub.Assets.Keys.Order());
    }

    [Fact]
    public async Task A_draft_somebody_deleted_is_made_again()
    {
        _hub.FailUpload = "SHA256SUMS";
        var runner = Runner();
        var run = runner.NewRun(Release(), "1.2.0");
        await runner.RunAsync(run, () => { }, default);
        (_hub.Gone, _hub.FailUpload) = (true, null);
        _hub.Assets.Clear();
        await runner.RunAsync(run, () => { }, default);
        Good(run);
        Assert.Equal(2, _hub.Made);
    }

    [Fact]
    public async Task A_release_whose_last_answer_was_lost_can_be_taken_back()
    {
        _hub.LosePublish = true;
        var run = await Run(Release(), "1.2.0");
        Assert.True(run.Failed);
        Assert.False(_hub.Draft);
        var saved = _store.Run(run.Id)!;
        Assert.True(saved.CanRollBack);
        Assert.All(await Runner().RollBackAsync(saved, _ => { }, default), l => Assert.True(l.Ok));
        Assert.True(_hub.Draft);
    }

    [Fact]
    public async Task A_file_GitHub_gives_another_name_is_still_found_and_checked()
    {
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("My App.exe", "x")), S(FlowKind.GitHubPublish, "repo", "me/app", "tag", "v1.2.0"), S(FlowKind.PublicCheck, "wait", "0")));
        Good(run);
        Assert.Equal("My.App.exe", _hub.Assets.Keys.Single());
    }

    [Fact]
    public async Task A_build_of_a_tag_named_like_the_branch_is_not_the_branch_s()
    {
        _hub.Head = new string('d', 40);
        var run = await Run(Release(), "1.2.0");
        Assert.Contains("isn't on that branch", run.Steps[0].Note);
    }

    [Fact]
    public async Task A_look_at_nothing_is_not_kept_and_a_later_look_never_undoes_a_newer_record()
    {
        var run = await Run(Plan(S(FlowKind.Files, "path", Put("a.txt", "x")), S(FlowKind.Deliver, "servers", "live")));
        await Runner().LookAgainAsync(run, false, _ => { }, default);
        Assert.Empty(_store.Run(run.Id)!.Health);
        var older = _store.Run(run.Id)!;
        await Runner().RollBackAsync(run, _ => { }, default);
        _store.AddHealth(older, new HealthCheck { Lines = { new HealthLine("x", true, "") } });
        var now = _store.Run(run.Id)!;
        Assert.False(now.CanRollBack);
        Assert.Single(now.Health);
    }

    [Fact]
    public async Task A_big_website_signs_in_a_few_times_not_once_for_each_page()
    {
        for (var i = 0; i < 60; i++) Put($"site/{i}.{(i % 2 == 0 ? "html" : "css")}", "page " + i);
        Good(await Run(Plan(S(FlowKind.Website, "server", "live", "folder", Path.Combine(_dir, "site")))));
        Assert.Equal(60, Directory.GetFiles(_servers["live"].RemoteFolder).Length);
        Assert.InRange(_signIns, 1, 8);
    }

    [Fact]
    public async Task Two_huge_sizes_in_a_zip_do_not_add_up_to_a_small_one()
    {
        var zip = Path.Combine(_dir, "big.zip");
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Create)) foreach (var n in new[] { "a", "b" }) { using var w = z.CreateEntry(n, CompressionLevel.NoCompression).Open(); w.Write(new byte[8]); }
        /* The 32-bit size in the central directory, and a zip64 field that says 2^62 instead. */
        var b = File.ReadAllBytes(zip);
        var o = new List<byte>();
        var at = 0;
        for (var i = 0; i + 4 <= b.Length; i++)
            if (BitConverter.ToUInt32(b, i) == 0x02014b50)
            {
                if (at == 0) { o.AddRange(b[..i]); at = o.Count; }
                var head = b[i..(i + 46 + BitConverter.ToUInt16(b, i + 28))];
                BitConverter.GetBytes(uint.MaxValue).CopyTo(head, 24);
                BitConverter.GetBytes((ushort)12).CopyTo(head, 30);
                o.AddRange(head); o.AddRange(BitConverter.GetBytes((ushort)1)); o.AddRange(BitConverter.GetBytes((ushort)8)); o.AddRange(BitConverter.GetBytes(1L << 62));
            }
        var end = b[^22..];
        BitConverter.GetBytes(o.Count - at).CopyTo(end, 12);
        o.AddRange(end);
        File.WriteAllBytes(zip, o.ToArray());
        using (var z = ZipFile.OpenRead(zip)) Assert.All(z.Entries, e => Assert.Equal(1L << 62, e.Length));
        Assert.Contains("far more", (await Assert.ThrowsAsync<InvalidDataException>(() => FlowFiles.UnzipAsync(zip, Path.Combine(_dir, "u"), "", default))).Message);
    }

    /// <summary>A server that does something just before a call, or can't give a SHA-256.</summary>
    public class Between : System.Reflection.DispatchProxy
    {
        private IDeliveryTarget _to = null!;
        private Action<string, object?[]>? _before;
        private bool _noHash;
        public static IDeliveryTarget Make(IDeliveryTarget to, Action<string, object?[]>? before, bool noHash = false)
        {
            var p = Create<IDeliveryTarget, Between>();
            var b = (Between)(object)p;
            (b._to, b._before, b._noHash) = (to, before, noHash);
            return p;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a)
        {
            try { _before?.Invoke(m!.Name, a!); }
            catch (Exception ex) { return m!.Name == "PublishAsync" ? Task.FromException<bool>(ex) : Task.FromException(ex); }
            if (_noHash && m!.Name == "RemoteSha256Async") return Task.FromResult<string?>(null);
            if (_noHash && m!.Name == "PreflightAsync") return Bare((Task<DestinationCapabilities>)m.Invoke(_to, a)!);
            return m!.Invoke(_to, a);
        }

        private static async Task<DestinationCapabilities> Bare(Task<DestinationCapabilities> t) => await t with { HashMethod = RemoteHashMethod.None };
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
        public string Commit = new('a', 40);
        public string? Head;
        public readonly Dictionary<string, byte[]> Assets = new();
        public readonly Dictionary<string, int> Uploads = new();
        private readonly Dictionary<string, Func<string>> _pages = new();
        public string Exe = "signed program";
        public string Wrong = "";
        public string? FailUpload, Target;
        public bool Draft, TokenLeaked, PublicIsOld, Gone, LosePublish;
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
                name = name.Replace(' ', '.');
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
            if (p == r + "/git/ref/heads/main") return J(new { @object = new { type = "commit", sha = Head ?? Commit } });
            if (p.StartsWith(r + "/compare/", StringComparison.Ordinal)) return J(new { status = "diverged" });
            if (req.Method == HttpMethod.Delete && p.StartsWith(r + "/releases/assets/", StringComparison.Ordinal)) { Assets.Remove(Assets.Keys.ElementAt(int.Parse(p[(p.LastIndexOf('/') + 1)..], System.Globalization.CultureInfo.InvariantCulture) - 1)); return new(HttpStatusCode.NoContent); }
            if (p.StartsWith(r + "/git/ref/tags/", StringComparison.Ordinal)) return Wrong == "tag" ? J(new { @object = new { type = "commit", sha = new string('c', 40) } }) : J(new { }, HttpStatusCode.NotFound);
            if (p.StartsWith(r + "/releases/tags/", StringComparison.Ordinal)) return Made > 0 && !Draft ? J(Release()) : J(new { }, HttpStatusCode.NotFound);
            if (p == r + "/releases" && req.Method == HttpMethod.Get) return J(Made > 0 && !Gone ? new[] { Release() } : Array.Empty<object>());
            if (p == r + "/releases")
            {
                Made++;
                Gone = false;
                using var body = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                Assert.True(body.RootElement.GetProperty("draft").GetBoolean());
                Target = body.RootElement.TryGetProperty("target_commitish", out var made) ? made.GetString() : null;
                Draft = true;
                return J(Release(), HttpStatusCode.Created);
            }
            if (p == r + "/releases/7")
            {
                if (Gone) return J(new { }, HttpStatusCode.NotFound);
                if (req.Method == HttpMethod.Patch)
                {
                    using var body = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                    Draft = body.RootElement.GetProperty("draft").GetBoolean();
                    if (body.RootElement.TryGetProperty("target_commitish", out var on)) Target = on.GetString();
                    if (!Draft && LosePublish) throw new HttpRequestException("the line dropped");
                }
                return J(Release());
            }
            return J(new { message = "no " + req.Method + " " + p }, HttpStatusCode.NotFound);
        }
    }
}
