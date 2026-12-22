using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;

namespace Veraxfer.Engine.Flows;

/// <summary>What the person is asked to say yes to: the files (with their SHA-256) and what happens next.</summary>
public sealed record FlowQuestion(string Note, IReadOnlyList<FlowFile> Files, IReadOnlyList<string> Next);

/// <summary>What the engine needs from the app. Nothing here starts a program.</summary>
public sealed class FlowHost
{
    public required Func<string, DestinationProfile?> Server { get; init; }
    public required Func<DestinationProfile, IDeliveryTarget> Connect { get; init; }
    public required Func<DownloadRequest, Action<double?, string>, CancellationToken, Task<string>> Fetch { get; init; }
    public required Func<FlowRun, FlowQuestion, CancellationToken, Task<bool>> Ask { get; init; }
    /// <summary>The GitHub token, or null. Read only by a step that needs it.</summary>
    public Func<string?> Token { get; init; } = () => null;
    public Func<string, SignatureInfo?>? ReadSignature { get; init; }
    /// <summary>Tests put their own answers here.</summary>
    public Func<HttpMessageHandler>? Web { get; init; }
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>
/// Runs a flow: one step after another, saved after each. A step that fails stops the run; running it again starts at that
/// step, once every file from the steps before has proved to be unchanged. Nothing leaves this PC without a yes that came
/// after the last change to the files: if the flow has no "Ask me" there, the runner asks by itself.
/// </summary>
public sealed partial class FlowRunner
{
    private readonly FlowStore _store;
    private readonly FlowHost _host;

    public FlowRunner(FlowStore store, FlowHost host)
    {
        _store = store;
        _host = host;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+-]{0,80}$")]
    private static partial Regex VersionText();

    public static bool IsVersion(string text) => VersionText().IsMatch(text) && !text.Contains("..", StringComparison.Ordinal);

    public FlowRun NewRun(FlowPlan plan, string version)
    {
        version = version.Trim();
        if (version.Length > 0 && !IsVersion(version)) throw new ArgumentException("A version is letters, digits, dots and dashes, like 1.2.0.");
        if (plan.NeedsVersion && version.Length == 0) throw new ArgumentException("This flow needs a version.");
        var bad = plan.Problems(_host.Server);
        if (bad.Count > 0) throw new ArgumentException(string.Join("\n", bad));
        var copy = plan.Copy();
        /* {version} is without the v, {tag} is as typed, whichever way it was typed. */
        var run = new FlowRun { Plan = copy, Tag = version, Version = Bare(version) };
        run.Steps = copy.Steps.Select(s => new FlowStepRun { StepId = s.Id, State = s.On ? StepState.Waiting : StepState.Skipped, Note = s.On ? "" : "Off" }).ToList();
        _store.SaveRun(run);
        return run;
    }

    private static string Bare(string tag) => tag.Length > 1 && tag[0] is 'v' or 'V' && char.IsDigit(tag[1]) ? tag[1..] : tag;

    /// <summary>Goes back to this step: it and everything after it run again. What was already delivered stays on record, so it can still be rolled back.</summary>
    public static void BackTo(FlowRun run, string stepId)
    {
        lock (run)
        {
            var from = run.Steps.FindIndex(s => s.StepId == stepId);
            if (from < 0) throw new ArgumentException("That step isn't in this run.");
            foreach (var s in run.Steps.Skip(from).Where(s => s.State != StepState.Skipped))
            {
                s.State = StepState.Waiting;
                s.Note = "";
                s.Added.Clear();
                s.ApprovedBy = null;
                s.Site.Clear();
                s.SiteCounted = false;
                s.Started = s.Finished = null;
            }
            run.Finished = null;
            run.RecheckAt.Clear();
        }
    }

    /// <summary>What a running step works with.</summary>
    private sealed record Step(FlowRun Run, FlowStep Plan, FlowStepRun Record, bool Again, Action Changed, CancellationToken Ct)
    {
        public string Get(string key) => FlowPlan.Fill(Plan.Get(key), Run.Version, Run.Tag);
        public void Say(string note, double? part = null)
        {
            /* Progress can arrive a moment after the step ended: it never writes over the result. */
            lock (Record)
            {
                if (Record.State != StepState.Running) return;
                Record.Note = note;
                Record.Part = part;
            }
            Changed();
        }
    }

    /// <summary>Runs, or goes on. Returns when it is done, stopped at a problem, or stopped by you.</summary>
    public async Task RunAsync(FlowRun run, Action changed, CancellationToken ct)
    {
        void Save() { _store.SaveRun(run); changed(); }
        static void End(FlowStepRun r, StepState state, string note) { lock (r) (r.State, r.Note, r.Part) = (state, note, null); }
        var next = run.Steps.FirstOrDefault(s => s.State is not (StepState.Done or StepState.Skipped));
        var was = (State: next?.State ?? StepState.Waiting, Note: next?.Note ?? "");
        try
        {
            /* Large files take a while to read again: said on the step that waits for it. */
            if (next != null) next.State = StepState.Running;
            await UnchangedAsync(run, name => { if (next != null) next.Note = $"Checking that {name} is unchanged"; changed(); }, ct).ConfigureAwait(false);
            if (next != null) End(next, was.State, was.Note);
        }
        catch (OperationCanceledException)
        {
            if (next != null) End(next, was.State, was.Note);
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            if (next == null) throw;
            next.State = StepState.Failed;
            next.Note = ex.Message;
            Save();
            return;
        }
        foreach (var plan in run.Plan.Steps)
        {
            var record = run.For(plan);
            if (record.State is StepState.Done or StepState.Skipped) continue;
            var again = record.State == StepState.Failed;
            record.State = StepState.Running;
            record.Started = DateTime.Now;
            record.Finished = null;
            record.Note = "";
            lock (run) record.Added.Clear();
            Save();
            var step = new Step(run, plan, record, again, changed, ct);
            try
            {
                if (plan.Block.Outward) await ApprovedAsync(step).ConfigureAwait(false);
                End(record, StepState.Done, await DoAsync(step).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                End(record, StepState.Failed, "Stopped by you");
            }
            catch (Exception ex)
            {
                /* Whatever went wrong is this step's result, shown on the step. */
                End(record, StepState.Failed, ex is OperationCanceledException ? "No answer in time" : DeliveryCoordinator.Describe(ex));
            }
            record.Finished = DateTime.Now;
            if (record.State == StepState.Failed) { run.Finished = DateTime.Now; Save(); return; }
            Save();
        }
        run.Finished = DateTime.Now;
        if (run.Plan.Recheck) run.RecheckAt = new[] { 5.0, 60, 24 * 60 }.Select(m => run.Finished.Value.AddMinutes(m)).ToList();
        Save();
        _store.Tidy(run.Plan.Id);
    }

    /// <summary>Every file the finished steps handed on is still the file they handed on.</summary>
    private static async Task UnchangedAsync(FlowRun run, Action<string> say, CancellationToken ct)
    {
        foreach (var f in run.Files.ToList())
        {
            say(f.Leaf);
            if (!File.Exists(f.Path)) throw new InvalidDataException($"{f.Name} is gone. Run again from the step that gets it.");
            if (new FileInfo(f.Path).Length != f.Size || (await HashVerifier.VerifyAsync(f.Path, null, ct).ConfigureAwait(false)).ActualSha256 != f.Sha256)
                throw new InvalidDataException($"{f.Name} changed since the flow took it. Run again from the step that gets it.");
        }
    }

    private static List<FlowFile> Before(Step s, bool matching = true)
    {
        var all = s.Run.Steps.TakeWhile(r => r != s.Record).SelectMany(r => r.Added);
        return (matching ? all.Where(f => FlowPlan.Matches(s.Get("files"), f.Leaf)) : all).ToList();
    }

    private static List<FlowFile> Some(Step s)
    {
        var files = Before(s);
        if (files.Count == 0) throw new InvalidOperationException(s.Get("files").Length > 0 ? $"No file matches {s.Get("files")}." : "There are no files to work with.");
        return files;
    }

    private static void OneNameEach(IEnumerable<FlowFile> files)
    {
        if (files.GroupBy(f => f.Leaf, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new InvalidOperationException($"Two files are called {twice.Key}, and they would land on one name. Choose which with \"Which files\".");
    }

    private static void Add(Step s, params FlowFile[] files) { lock (s.Run) s.Record.Added.AddRange(files); }

    /// <summary>This step's own folder, emptied. Unfinished downloads stay, so they go on where they stopped.</summary>
    private string Folder(Step s, bool keepParts = false)
    {
        var dir = Path.Combine(_store.FilesOf(s.Run), s.Plan.Id);
        if (!Regex.IsMatch(s.Plan.Id, "^[0-9a-zA-Z]{1,40}$", RegexOptions.None, TimeSpan.FromSeconds(1))) throw new InvalidDataException("The run's record is damaged.");
        Directory.CreateDirectory(dir);
        LocalFiles.EnsureNotLink(dir);
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            if (!keepParts || !(f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || f.Name.EndsWith(".vxstate", StringComparison.OrdinalIgnoreCase))) f.Delete();
        return dir;
    }

    private Task<string> DoAsync(Step s) => s.Plan.Kind switch
    {
        FlowKind.Files => TakeFilesAsync(s),
        FlowKind.GitHubRelease => TakeReleaseAsync(s),
        FlowKind.GitHubBuild => TakeBuildAsync(s),
        FlowKind.Download => TakeDownloadAsync(s),
        FlowKind.Check => CheckAsync(s),
        FlowKind.Extract => ExtractAsync(s),
        FlowKind.Zip => MakeZipAsync(s),
        FlowKind.Checksums => MakeSumsAsync(s),
        FlowKind.Approval => AskAsync(s, s.Get("note")),
        FlowKind.Deliver => DeliverAsync(s),
        FlowKind.Website => PublishSiteAsync(s),
        FlowKind.GitHubPublish => PublishReleaseAsync(s),
        FlowKind.PublicCheck => PublicAsync(s),
        _ => throw new NotSupportedException("This version doesn't know that step."),
    };

    private static string Files(int n) => n == 1 ? "1 file" : $"{n:N0} files";
    private static string Size(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):0.0} GB" : b >= 1 << 20 ? $"{b / (double)(1 << 20):0.0} MB" : $"{Math.Max(1, b / 1024)} KB";

    // ---- get ----------------------------------------------------------------------------------------

    private async Task<string> TakeFilesAsync(Step s)
    {
        var path = s.Get("path");
        if (File.Exists(path))
        {
            s.Say("Reading " + Path.GetFileName(path));
            Add(s, await FlowFiles.TakeAsync(path, Path.GetFileName(path), "This PC", s.Ct).ConfigureAwait(false));
            return "1 file";
        }
        if (!Directory.Exists(path)) throw new FileNotFoundException("That file or folder isn't there.");
        var list = new DirectoryInfo(path).EnumerateFiles().Where(f => !LocalFiles.IsLink(f.FullName) && FlowPlan.Matches(s.Get("files"), f.Name)).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
        if (list.Count == 0) throw new FileNotFoundException("No file in that folder matches.");
        foreach (var f in list)
        {
            s.Say("Reading " + f.Name);
            Add(s, await FlowFiles.TakeAsync(f.FullName, f.Name, "This PC", s.Ct).ConfigureAwait(false));
        }
        return Files(list.Count);
    }

    private static (string Owner, string Repo) Repo(Step s) => Repo(s.Get("repo"));

    private static (string Owner, string Repo) Repo(string text) =>
        GitHubReleases.TryParse(text, out var o, out var r, out _, out _) ? (o, r) : throw new InvalidOperationException("The repository is written owner/name.");

    private async Task<string> TakeReleaseAsync(Step s)
    {
        var (owner, repo) = Repo(s);
        var want = s.Get("tag");
        s.Say("Reading the release");
        using var http = _host.Web == null ? GitHubReleases.CreateClient() : new HttpClient(_host.Web());
        var release = await GitHubReleases.GetAsync(http, owner, repo, want.Length == 0 ? null : want, s.Ct).ConfigureAwait(false);
        if (!IsVersion(release.Tag)) throw new InvalidDataException($"The tag {RemotePath.Printable(release.Tag)} has characters a flow doesn't take.");
        var assets = release.Assets.Where(a => FlowPlan.Matches(s.Get("files"), a.Name)).ToList();
        if (assets.Count == 0) throw new InvalidOperationException($"{release.Tag} has no file that matches.");
        (s.Run.Tag, s.Run.Version, s.Run.Repo, s.Run.Commit) = (release.Tag, Bare(release.Tag), $"{owner}/{repo}", null);
        s.Run.BuildUrl = $"https://github.com/{owner}/{repo}/releases/tag/{Uri.EscapeDataString(release.Tag)}";
        var dir = Folder(s, keepParts: true);
        var i = 0;
        foreach (var a in assets)
        {
            if (LocalNames.Problem(a.Name) is { } bad) throw new InvalidDataException($"{RemotePath.Printable(a.Name)}: {bad}");
            var n = ++i;
            var path = await _host.Fetch(new DownloadRequest
            {
                Url = a.Url, OutputFolder = dir, FileName = a.Name, ExpectedSha256 = a.Sha256, ExpectedSha256Source = HashSource.Release,
                RequireSha256 = a.Sha256 != null, AutoFindHash = false,
            }, (part, note) => s.Say(assets.Count > 1 ? $"{note} ({n} of {assets.Count})" : note, part), s.Ct).ConfigureAwait(false);
            var file = await FlowFiles.TakeAsync(path, a.Name, a.Sha256 != null ? $"{owner}/{repo} {release.Tag}, SHA-256 from {a.HashFrom}" : $"{owner}/{repo} {release.Tag}, no published SHA-256", s.Ct).ConfigureAwait(false);
            if (a.Sha256 != null && file.Sha256 != a.Sha256) throw new InvalidDataException($"{a.Name} doesn't match its published SHA-256.");
            Add(s, file);
        }
        var bare = assets.Count(a => a.Sha256 == null);
        return $"{release.Tag}, {Files(assets.Count)}" + (bare == 0 ? ", all match their SHA-256" : $", {bare} with no published SHA-256 to compare");
    }

    private GitHubApi GitHub() => new(_host.Token(), _host.Web?.Invoke());

    private async Task<string> TakeBuildAsync(Step s)
    {
        var (owner, repo) = Repo(s);
        using var hub = GitHub();
        s.Say("Looking for the newest build");
        var build = await hub.NewestBuildAsync(owner, repo, s.Get("workflow"), s.Get("branch"), s.Ct).ConfigureAwait(false);
        s.Say("Checking its tests");
        var passed = await hub.ChecksPassedAsync(owner, repo, build.Commit, FlowPlan.Split(s.Get("checks")), s.Ct).ConfigureAwait(false);
        var artifacts = (await hub.ArtifactsAsync(owner, repo, build.RunId, s.Ct).ConfigureAwait(false)).Where(a => FlowPlan.Matches(s.Get("artifact"), a.Name)).ToList();
        if (artifacts.Count == 0) throw new InvalidOperationException("That build has no artifact that matches (they expire after a while).");
        (s.Run.Repo, s.Run.Commit, s.Run.BuildUrl) = ($"{owner}/{repo}", build.Commit, build.Url);
        var dir = Folder(s);
        var from = $"{owner}/{repo} build {build.RunId}, commit {build.Commit[..7]}";
        for (var i = 0; i < artifacts.Count; i++)
        {
            var a = artifacts[i];
            var zip = Path.Combine(dir, $"artifact-{i + 1}.zip");
            s.Say("Downloading " + RemotePath.Printable(a.Name), 0);
            await hub.DownloadArtifactAsync(owner, repo, a.Id, zip, new Direct(b => s.Say("Downloading " + RemotePath.Printable(a.Name), a.Size > 0 ? Math.Min(1, b / (double)a.Size) : null)), s.Ct).ConfigureAwait(false);
            var got = (await HashVerifier.VerifyAsync(zip, null, s.Ct).ConfigureAwait(false)).ActualSha256;
            if (a.Sha256 != null && got != a.Sha256) throw new InvalidDataException($"{RemotePath.Printable(a.Name)} doesn't match the SHA-256 GitHub gives for it.");
            Add(s, (await FlowFiles.UnzipAsync(zip, Path.Combine(dir, $"files-{i + 1}"), from, s.Ct).ConfigureAwait(false)).ToArray());
            File.Delete(zip);
        }
        return $"Commit {build.Commit[..7]}, {passed} check{(passed == 1 ? "" : "s")} passed, {Files(s.Record.Added.Count)}";
    }

    private async Task<string> TakeDownloadAsync(Step s)
    {
        if (!Uri.TryCreate(s.Get("url"), UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp)) throw new InvalidOperationException("Not a web address.");
        var sha = Sha256Text.TryParse(s.Get("sha256"), out var hex) ? hex : null;
        var path = await _host.Fetch(new DownloadRequest { Url = url, OutputFolder = Folder(s, keepParts: true), ExpectedSha256 = sha, RequireSha256 = sha != null },
            (part, note) => s.Say(note, part), s.Ct).ConfigureAwait(false);
        var file = await FlowFiles.TakeAsync(path, Path.GetFileName(path), TransferRecord.Redact(url), s.Ct).ConfigureAwait(false);
        if (sha != null && file.Sha256 != sha) throw new InvalidDataException("The download doesn't match the expected SHA-256.");
        Add(s, file);
        return $"{file.Name}, {Size(file.Size)}" + (sha != null ? ", matches its SHA-256" : "");
    }

    // ---- prepare ------------------------------------------------------------------------------------

    private Task<string> CheckAsync(Step s) => Task.Run(() =>
    {
        var files = Some(s);
        var need = FlowPlan.Split(s.Get("need"));
        if (need.FirstOrDefault(p => !files.Any(f => FlowPlan.Wild(p, f.Leaf))) is { } missing) throw new InvalidOperationException($"{missing} is missing.");
        if (files.FirstOrDefault(f => f.Size == 0) is { } empty) throw new InvalidOperationException($"{empty.Name} is empty.");
        var signer = s.Get("signer");
        var signed = 0;
        foreach (var f in files.Where(f => signer.Length > 0 && Path.GetExtension(f.Leaf).ToLowerInvariant() is ".exe" or ".msi" or ".dll" or ".msix" or ".cab"))
        {
            s.Say("Reading the signature of " + f.Leaf);
            var info = _host.ReadSignature?.Invoke(f.Path) ?? throw new InvalidOperationException($"The signature of {f.Leaf} can't be read on this PC.");
            if (info.Status != "Valid") throw new InvalidOperationException($"{f.Leaf}: {(info.Status == "Unsigned" ? "not signed" : "the signature isn't valid")}.");
            if (info.Subject?.Equals(signer, StringComparison.OrdinalIgnoreCase) != true) throw new InvalidOperationException($"{f.Leaf} is signed by {info.Subject}, not {signer}.");
            signed++;
        }
        /* Asked for a signer and found nothing to look at: that isn't a pass. */
        if (signer.Length > 0 && signed == 0) throw new InvalidOperationException("There is no program or installer whose signature could be checked.");
        return Files(files.Count) + (signed > 0 ? $", {signed} signed by {signer}" : "");
    }, s.Ct);

    private async Task<string> ExtractAsync(Step s)
    {
        var zips = Before(s).Where(f => f.Leaf.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();
        if (zips.Count == 0) throw new InvalidOperationException("There is no zip to unpack.");
        var dir = Folder(s);
        for (var i = 0; i < zips.Count; i++)
        {
            s.Say("Unpacking " + zips[i].Leaf);
            Add(s, (await FlowFiles.UnzipAsync(zips[i].Path, zips.Count == 1 ? Path.Combine(dir, "files") : Path.Combine(dir, "files", Path.GetFileNameWithoutExtension(zips[i].Leaf)),
                $"Unpacked from {zips[i].Leaf} ({zips[i].Sha256[..8]})", s.Ct).ConfigureAwait(false)).ToArray());
        }
        return Files(s.Record.Added.Count);
    }

    private static string NewName(Step s)
    {
        var name = s.Get("name");
        if (LocalNames.Problem(name) is { } bad) throw new InvalidOperationException(bad);
        return name;
    }

    private async Task<string> MakeZipAsync(Step s)
    {
        var files = Some(s);
        var name = NewName(s);
        var to = LocalNames.Inside(Folder(s), name);
        s.Say("Packing " + name);
        await FlowFiles.ZipAsync(files, to, s.Ct).ConfigureAwait(false);
        var made = await FlowFiles.TakeAsync(to, name, $"Made here from {Files(files.Count)}", s.Ct).ConfigureAwait(false);
        Add(s, made);
        return $"{name}, {Size(made.Size)}";
    }

    private async Task<string> MakeSumsAsync(Step s)
    {
        var files = Some(s);
        var name = NewName(s);
        OneNameEach(files);
        var text = string.Concat(files.OrderBy(f => f.Leaf, StringComparer.Ordinal).Select(f => $"{f.Sha256}  {f.Leaf}\n"));
        var to = LocalNames.Inside(Folder(s), name);
        await File.WriteAllTextAsync(to, text, new UTF8Encoding(false), s.Ct).ConfigureAwait(false);
        Add(s, await FlowFiles.TakeAsync(to, name, $"Made here for {Files(files.Count)}", s.Ct).ConfigureAwait(false));
        return $"{name} for {Files(files.Count)}";
    }

    // ---- decide -------------------------------------------------------------------------------------

    /// <summary>A yes counts only if no file joined the flow after it. Without one, the runner asks here.</summary>
    private async Task ApprovedAsync(Step s)
    {
        if (s.Record.ApprovedBy != null) return;
        var before = s.Run.Steps.TakeWhile(r => r != s.Record).ToList();
        var yes = before.FindLastIndex(r => r.State == StepState.Done && r.ApprovedBy != null && s.Run.Plan.Steps.First(p => p.Id == r.StepId).Kind == FlowKind.Approval);
        if (yes >= 0 && !before.Skip(yes + 1).Any(r => r.Added.Count > 0))
        {
            if (s.Plan.Kind != FlowKind.Website || s.Record.SiteCounted) return;
        }
        await AskAsync(s, "").ConfigureAwait(false);
    }

    private async Task<string> AskAsync(Step s, string note)
    {
        /* What the yes covers: every publishing step up to the next question. */
        var from = s.Run.Plan.Steps.IndexOf(s.Plan) + (s.Plan.Kind == FlowKind.Approval ? 1 : 0);
        var covers = s.Run.Plan.Steps.Skip(from).Where(p => p.On).TakeWhile(p => p.Kind != FlowKind.Approval || p == s.Plan).ToList();
        var next = new List<string>();
        foreach (var p in covers.Where(p => p.Block.Outward))
        {
            var sub = s with { Plan = p, Record = s.Run.For(p) };
            /* Unpacked only after this question: it can't be compared yet, and the runner asks again when it can. */
            if (p.Kind == FlowKind.Website && p.Get("folder").Length == 0 && covers.TakeWhile(c => c != p).Any(c => c.Kind is FlowKind.Extract or FlowKind.GitHubBuild)) continue;
            next.Add(p.Kind switch
            {
                FlowKind.Deliver => $"Send {(p.Get("files").Length > 0 ? sub.Get("files") : "the files")} to {string.Join(", ", FlowPlan.Split(p.Get("servers")).Select(n => Where(Server(n, sub.Get("folder")))))}",
                FlowKind.Website => await PlanSiteAsync(sub, s).ConfigureAwait(false),
                _ => $"{(p.Yes("draft") ? "Make a draft of" : "Publish")} {sub.Get("tag")} on GitHub, {sub.Get("repo")}",
            });
        }
        s.Say("Waiting for your yes");
        var files = s.Run.Files.ToList();
        if (!await _host.Ask(s.Run, new FlowQuestion(note, files, next), s.Ct).WaitAsync(s.Ct).ConfigureAwait(false))
            throw new InvalidOperationException("You said no. Nothing was sent.");
        s.Record.ApprovedBy = Environment.UserName;
        return "Approved by " + s.Record.ApprovedBy;
    }

    // ---- publish: servers ---------------------------------------------------------------------------

    /// <summary>The server and the folder there: both are part of what you say yes to.</summary>
    private static string Where(DestinationProfile p) => $"{p.Name}, folder {RemotePath.Printable(p.RemoteFolder)}";

    private DestinationProfile Server(string name, string folder)
    {
        var p = _host.Server(name) ?? throw new InvalidOperationException($"There is no server called {name}.");
        if (folder.Length == 0) return p;
        RemotePath.CheckText(folder, "folder");
        return Jobs.JobManager.WithFolder(p, folder);
    }

    /// <summary>The server as that step used it, with the step's own folder.</summary>
    private DestinationProfile ServerOf(FlowRun run, string stepId, string name)
    {
        var step = run.Plan.Steps.First(p => p.Id == stepId);
        return Server(name, FlowPlan.Fill(step.Get(step.Kind == FlowKind.Website ? "to" : "folder"), run.Version, run.Tag));
    }

    private async Task<string> DeliverAsync(Step s)
    {
        var files = Some(s);
        OneNameEach(files);
        /* The checksum list last: until it is there, nobody takes a half-finished set for a whole one. */
        files = files.OrderBy(f => s.Run.Steps.Any(r => r.Added.Contains(f) && s.Run.Plan.Steps.First(p => p.Id == r.StepId).Kind == FlowKind.Checksums)).ToList();
        var servers = FlowPlan.Split(s.Get("servers")).Select(n => Server(n, s.Get("folder"))).ToList();
        if (servers.Count == 0) throw new InvalidOperationException("Choose at least one server.");
        var total = files.Sum(f => f.Size) * servers.Count;
        var sent = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        void Show() => s.Say(servers.Count == 1 ? "Sending to " + servers[0].Name : $"Sending to {servers.Count} servers", total > 0 ? Math.Min(1, sent.Values.Sum() / (double)total) : null);
        Show();
        /* Servers side by side, the files of one server one after another. One that fails never holds up the others. */
        await Task.WhenAll(servers.Select(async server =>
        {
            await using var line = new DeliveryCoordinator(_host.Connect) { KeepOpen = true };
            foreach (var f in files)
            {
                s.Ct.ThrowIfCancellationRequested();
                var key = server.Name + "\n" + f.Name;
                /* Trying again sends only what didn't arrive. */
                bool arrived;
                lock (s.Run) arrived = s.Again && s.Record.Deliveries.Any(d => d.Ok && !d.RolledBack && d.Server == server.Name && d.File == f.Name && d.Sha256 == f.Sha256);
                if (arrived) { sent[key] = f.Size; continue; }
                await SendAsync(s, line, server, f.Path, f.Name, f.Leaf, f.Sha256, keepOld: true, b => { sent[key] = b; Show(); }).ConfigureAwait(false);
                sent[key] = f.Size;
            }
        })).ConfigureAwait(false);
        /* This try's files and servers only: one from an earlier build may never have arrived, and needn't any more. */
        List<FlowDelivery> now;
        lock (s.Run) now = Current(s.Record).Where(d => servers.Any(v => v.Name == d.Server) && files.Any(f => f.Name == d.File)).ToList();
        var bad = now.Where(d => !d.Ok).ToList();
        if (bad.Count > 0) throw new IOException($"{string.Join(", ", bad.Select(d => d.Server).Distinct())}: {bad[0].Note}" + (servers.Count > bad.Select(d => d.Server).Distinct().Count() ? " The others are done." : ""));
        var checkedAll = now.All(d => d.Check == nameof(RemoteCheckLevel.Verified));
        var same = now.Count(d => d.AlreadyThere);
        return $"{Files(files.Count)} to {(servers.Count == 1 ? servers[0].Name : servers.Count + " servers")}, {(checkedAll ? "SHA-256 checked there" : "only the size could be checked")}" + (same > 0 ? $", {same} already there" : "");
    }

    /// <summary>The latest word on each file and server.</summary>
    private static List<FlowDelivery> Current(FlowStepRun r) => r.Deliveries.GroupBy(d => d.Server + "\n" + d.File).Select(g => g.Last()).ToList();

    /// <summary>One file through the delivery every transfer uses: staged, verified there, then put in place.</summary>
    private async Task<FlowDelivery> SendAsync(Step s, DeliveryCoordinator line, DestinationProfile server, string path, string name, string remoteName, string sha, bool keepOld, Action<long> sent)
    {
        FlowDelivery? before;
        lock (s.Run) before = s.Record.Deliveries.LastOrDefault(d => d.Server == server.Name && d.File == name && d.Sha256 == sha && !d.RolledBack);
        var run = new DeliveryRun { Destination = server, RemoteName = remoteName, KeepBackup = keepOld };
        /* The earlier try may have put it in place before it lost the line: the copy it kept is the real old file, so it is held on to. */
        if (before is { Ok: false, MaybePlaced: true }) { run.PublishTried = true; run.BackupPath = before.Previous; }
        FlowDelivery Word(string note) => new()
        {
            Server = server.Name, File = name, Sha256 = sha, RemotePath = run.RemotePath ?? "", Previous = keepOld ? run.BackupPath : before?.Previous, Ok = run.Step == DeliveryStep.Done,
            AlreadyThere = run.Skipped, MaybePlaced = run.PublishTried, Check = run.Check.ToString(), Note = note,
        };
        FlowDelivery? trying = null;
        /* On disk before the file changes over: stopped, crashed or without power in that moment, the way back is still known.
           A website did this for all its files before the first one. */
        run.Publishing = () =>
        {
            if (!keepOld || trying != null) return;
            trying = Word("Being put in place");
            lock (s.Run)
            {
                if (before is { Ok: false }) s.Record.Deliveries.Remove(before);
                s.Record.Deliveries.Add(trying);
            }
            _store.SaveRun(s.Run);
        };
        await line.DeliverAsync(run, path, sha, () => sent(run.BytesSent), s.Ct).ConfigureAwait(false);
        var d = Word(run.Message);
        lock (s.Run)
        {
            if (trying != null) s.Record.Deliveries.Remove(trying);
            /* Already there because this run put it there: the first record, with the old copy, is the one that counts. */
            if (d.AlreadyThere && before is { Ok: true, AlreadyThere: false }) return before;
            if (before is { Ok: false }) s.Record.Deliveries.Remove(before);
            s.Record.Deliveries.Add(d);
        }
        if (keepOld) _store.SaveRun(s.Run); else SaveNowAndThen(s.Run);
        return d;
    }

    private long _savedAt;

    /// <summary>
    /// For a website's many files. Each is already on disk as "maybe there", with its old copy, so a crash loses nothing that
    /// a roll back needs; writing the whole record again for each of thousands would take longer than sending them.
    /// </summary>
    private void SaveNowAndThen(FlowRun run)
    {
        var last = Interlocked.Read(ref _savedAt);
        var now = Environment.TickCount64;
        if (now - last < 2000 || Interlocked.CompareExchange(ref _savedAt, now, last) != last) return;
        _store.SaveRun(run);
    }

    // ---- publish: a website --------------------------------------------------------------------------

    /// <summary>Never sent, whatever the step says: keys, passwords and version control don't belong on a website.</summary>
    private static readonly string[] Private = { ".git", ".svn", ".hg", ".env", ".env.*", "*.pfx", "*.p12", "*.pem", "*.key", "*.ppk", "*.jks", "*.kdbx", "id_rsa*", "id_dsa*", "id_ecdsa*", "id_ed25519*", ".ssh", ".aws", ".npmrc", ".netrc", ".htpasswd", ".git-credentials", ".DS_Store", "Thumbs.db", "desktop.ini" };

    private static bool Held(string relative, List<string> skip) => relative.Split('/').Any(part => Private.Concat(skip).Any(p => FlowPlan.Wild(p, part)));

    private string SiteFolder(Step s)
    {
        if (s.Get("folder") is { Length: > 0 } own) return Directory.Exists(own) ? own : throw new DirectoryNotFoundException("The website's folder isn't there.");
        /* Without one: what the last unzip or build unpacked. */
        var last = s.Run.Plan.Steps.TakeWhile(p => p.Id != s.Plan.Id).LastOrDefault(p => p.On && p.Kind is FlowKind.Extract or FlowKind.GitHubBuild)
            ?? throw new InvalidOperationException("Choose the website's folder, or put an Unzip step before this one.");
        var dir = Path.Combine(_store.FilesOf(s.Run), last.Id, last.Kind == FlowKind.Extract ? "files" : "files-1");
        if (last.Kind == FlowKind.GitHubBuild && s.Run.For(last).Added.Any(f => !f.Path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The build gave more than one artifact. Name the website's one in the GitHub build step.");
        return Directory.Exists(dir) ? dir : throw new DirectoryNotFoundException("The unpacked website isn't there.");
    }

    /// <summary>
    /// Compares the folder with the server and keeps the result as what you say yes to: each file with its SHA-256. A file whose
    /// contents the server can't vouch for is sent again rather than taken for the same.
    /// </summary>
    private async Task<string> PlanSiteAsync(Step s, Step shown)
    {
        var root = SiteFolder(s);
        var server = Server(s.Get("server"), s.Get("to"));
        var skip = FlowPlan.Split(s.Get("skip"));
        await using var target = _host.Connect(server);
        await target.PreflightAsync(0, s.Ct).ConfigureAwait(false);
        var plan = await FolderSync.PlanAsync(root, server.RemoteFolder, target, s.Plan.Yes("remove"), new Direct<string>(t => shown.Say(t)), s.Ct).ConfigureAwait(false);
        if (plan.Truncated) throw new InvalidOperationException($"The website has more than {FolderSync.MaxFiles:N0} files or very deep folders. Publish it in parts.");
        var site = new Dictionary<string, string>(StringComparer.Ordinal);
        int added = 0, changed = 0, same = 0, away = 0, held = 0;
        long bytes = 0;
        foreach (var f in plan.Steps.Where(p => p.Action != SyncAction.CreateFolder))
        {
            s.Ct.ThrowIfCancellationRequested();
            if (Held(f.Relative, skip)) { if (f.LocalPath != null) held++; continue; }
            if (f.Action == SyncAction.Remove) { site[f.Relative] = "remove"; away++; continue; }
            shown.Say("Comparing " + f.Relative);
            var sha = (await HashVerifier.VerifyAsync(f.LocalPath!, null, s.Ct).ConfigureAwait(false)).ActualSha256!;
            if (f.Action == SyncAction.Same && string.Equals(await target.RemoteSha256Async(f.RemotePath!, s.Ct).ConfigureAwait(false), sha, StringComparison.OrdinalIgnoreCase)) { same++; continue; }
            site[f.Relative] = sha;
            bytes += f.Size ?? 0;
            if (f.Action == SyncAction.Upload) added++; else changed++;
        }
        lock (s.Run) s.Record.Site = site;
        s.Record.SiteCounted = true;
        return $"Website to {Where(server)}: {changed} changed, {added} new, {same} the same" + (away > 0 ? $", {away} moved away" : "") + $", {Size(bytes)} to send" + (held > 0 ? $". {held} private or skipped files stay here" : "");
    }

    private async Task<string> PublishSiteAsync(Step s)
    {
        if (!s.Record.SiteCounted) throw new InvalidOperationException("The website wasn't compared. Run again from the question before it.");
        var root = Path.GetFullPath(SiteFolder(s));
        var server = Server(s.Get("server"), s.Get("to"));
        var site = s.Record.Site;
        if (site.Count == 0) return "Nothing changed, nothing sent";
        var send = site.Where(kv => kv.Value != "remove").Select(kv => kv.Key).ToList();
        /* Pages last, so a page never points at a picture or script that isn't there yet. */
        static bool Page(string rel) => Path.GetExtension(rel).ToLowerInvariant() is ".html" or ".htm" or ".xml" or ".json" or "";
        var stamp = s.Run.Started.ToUniversalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var old = RemotePath.Combine(RemotePath.Combine(server.RemoteFolder, FolderSync.RemovedFolder), stamp);
        var made = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;

        await using (var target = _host.Connect(server))
        {
            await target.PreflightAsync(0, s.Ct).ConfigureAwait(false);
            async Task FoldersAsync(string top, string relative)
            {
                var at = top;
                foreach (var part in relative.Split('/')[..^1])
                {
                    at = RemotePath.Combine(at, part);
                    if (made.Add(at)) await target.CreateFolderAsync(at, s.Ct).ConfigureAwait(false);
                }
            }
            async Task<string> KeepAsync(string rel, string live)
            {
                foreach (var dir in new[] { RemotePath.Combine(server.RemoteFolder, FolderSync.RemovedFolder), old })
                    if (made.Add(dir)) await target.CreateFolderAsync(dir, s.Ct).ConfigureAwait(false);
                await FoldersAsync(old, rel).ConfigureAwait(false);
                var kept = FolderSync.RemoteOf(old, rel);
                /* A copy from an earlier try is the real old page; it is never written over with the new one. */
                if (await target.ExistsAsync(kept, s.Ct).ConfigureAwait(false)) return kept;
                /* Under another name until it is whole: half a copy must never pass for the old page. */
                var half = RemotePath.Combine(RemotePath.Folder(kept), ".vx-rollback-" + Guid.NewGuid().ToString("N"));
                try
                {
                    await target.CopyAsync(live, half, s.Ct).ConfigureAwait(false);
                    var (size, copied) = (await target.RemoteSizeAsync(live, s.Ct).ConfigureAwait(false), await target.RemoteSizeAsync(half, s.Ct).ConfigureAwait(false));
                    if (size != null && copied != null && size != copied) throw new IOException($"The copy of {rel} on the server isn't complete. Nothing was changed.");
                    await target.PublishAsync(half, kept, s.Ct).ConfigureAwait(false);
                }
                catch
                {
                    try { await target.DeleteAsync(half, CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception) { /* The line is gone: the piece stays in the folder of old pages, under a name nothing reads. */ }
                    throw;
                }
                return kept;
            }

            /* Old copies first, all of them: from here on the previous website can be put back. */
            foreach (var rel in site.Keys)
            {
                s.Ct.ThrowIfCancellationRequested();
                FlowDelivery? had;
                lock (s.Run) had = s.Record.Deliveries.LastOrDefault(d => d.File == rel && !d.RolledBack && (d.Ok || d.MaybePlaced));
                /* Only the same contents count as sent: a page changed since, or gone, is work again. */
                if (had?.Sha256 == site[rel]) continue;
                var live = FolderSync.RemoteOf(server.RemoteFolder, rel);
                /* What was there before this run stays the way back, also when that was nothing. */
                var kept = had?.Previous;
                if (had != null) { }
                else if (await target.ExistsAsync(live, s.Ct).ConfigureAwait(false)) kept = await KeepAsync(rel, live).ConfigureAwait(false);
                else if (site[rel] == "remove") continue;
                await FoldersAsync(server.RemoteFolder, rel).ConfigureAwait(false);
                lock (s.Run)
                {
                    s.Record.Deliveries.RemoveAll(d => d.File == rel && !d.RolledBack);
                    /* Until it is sent it says "maybe": a line lost halfway can still be rolled back. */
                    s.Record.Deliveries.Add(new FlowDelivery { Server = server.Name, File = rel, Sha256 = site[rel], RemotePath = live, Previous = kept, MaybePlaced = true, Note = "Not sent yet" });
                }
                s.Say($"Keeping the old pages ({++count} of {site.Count})", count / (double)site.Count);
            }
            _store.SaveRun(s.Run);
        }

        count = 0;
        /* A few connections, each used for one file after another: signing in for every page would take hours. */
        var lines = new ConcurrentBag<DeliveryCoordinator>();
        async Task One(string rel)
        {
            FlowDelivery? had;
            lock (s.Run) had = s.Record.Deliveries.Last(d => d.File == rel && !d.RolledBack);
            if (!had.Ok || had.Sha256 != site[rel])
            {
                var path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                LocalFiles.EnsureNotLink(path, root);
                if (!File.Exists(path) || (await HashVerifier.VerifyAsync(path, null, s.Ct).ConfigureAwait(false)).ActualSha256 != site[rel])
                    throw new InvalidDataException($"{rel} changed after your yes. Run again from the question.");
                var folder = RemotePath.Folder(FolderSync.RemoteOf(server.RemoteFolder, rel));
                if (!lines.TryTake(out var line)) line = new DeliveryCoordinator(_host.Connect) { KeepOpen = true };
                FlowDelivery d;
                try { d = await SendAsync(s, line, Jobs.JobManager.WithFolder(server, folder), path, rel, rel[(rel.LastIndexOf('/') + 1)..], site[rel], keepOld: false, _ => { }).ConfigureAwait(false); }
                finally { lines.Add(line); }
                if (!d.Ok) throw new IOException($"{rel}: {d.Note}");
            }
            var n = Interlocked.Increment(ref count);
            s.Say($"Sending ({n} of {send.Count})", n / (double)send.Count);
        }
        try
        {
            await Parallel.ForEachAsync(send.Where(r => !Page(r)), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = s.Ct }, async (rel, _) => await One(rel).ConfigureAwait(false)).ConfigureAwait(false);
            foreach (var rel in send.Where(Page)) await One(rel).ConfigureAwait(false);
        }
        finally { while (lines.TryTake(out var line)) await line.DisposeAsync().ConfigureAwait(false); }

        var gone = site.Where(kv => kv.Value == "remove").Select(kv => kv.Key).ToList();
        if (gone.Count > 0)
        {
            await using var target = _host.Connect(server);
            await target.PreflightAsync(0, s.Ct).ConfigureAwait(false);
            foreach (var rel in gone)
            {
                FlowDelivery? d;
                lock (s.Run) d = s.Record.Deliveries.LastOrDefault(x => x.File == rel && !x.RolledBack);
                /* On record above, with its copy unless this run itself had put it there; only then does the live one go. */
                if (d is not { Ok: false, Sha256: "remove" }) continue;
                if (await target.ExistsAsync(d.RemotePath, s.Ct).ConfigureAwait(false)) await target.DeleteAsync(d.RemotePath, s.Ct).ConfigureAwait(false);
                (d.Ok, d.MovedAway, d.Note) = (true, true, "Moved away");
            }
        }
        return $"{Files(send.Count)} sent" + (gone.Count > 0 ? $", {gone.Count} moved away" : "") + $", old pages kept on {server.Name}";
    }

    // ---- publish: GitHub -----------------------------------------------------------------------------

    private async Task<string> PublishReleaseAsync(Step s)
    {
        var files = Some(s);
        OneNameEach(files);
        var (owner, repo) = Repo(s);
        var tag = s.Get("tag");
        if (!IsVersion(tag)) throw new InvalidOperationException("The tag has characters a flow doesn't take.");
        using var hub = GitHub();
        s.Say("Looking at the repository");
        if (await hub.CanWriteAsync(owner, repo, s.Ct).ConfigureAwait(false) == false) throw new InvalidOperationException($"The token can't write to {owner}/{repo}.");
        /* The release names the commit the files were built from, and an existing tag must already be on it. */
        var commit = string.Equals(s.Run.Repo, $"{owner}/{repo}", StringComparison.OrdinalIgnoreCase) ? s.Run.Commit : null;
        var tagged = await hub.TagCommitAsync(owner, repo, tag, s.Ct).ConfigureAwait(false);
        if (commit != null && tagged != null && !tagged.Equals(commit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{tag} is on commit {tagged[..Math.Min(7, tagged.Length)]}, but these files were built from {commit[..7]}.");

        var release = s.Record.ReleaseId is { } known ? await hub.ReleaseAsync(owner, repo, known, s.Ct).ConfigureAwait(false) : await hub.FindReleaseAsync(owner, repo, tag, s.Ct).ConfigureAwait(false);
        var ours = s.Record.ReleaseId != null;
        if (release == null && ours)
        {
            /* Somebody deleted it on GitHub: start over instead of stopping there every time. */
            ours = false;
            (s.Record.ReleaseId, s.Record.ReleaseUrl, s.Record.MaybePublic) = (null, null, false);
            release = await hub.FindReleaseAsync(owner, repo, tag, s.Ct).ConfigureAwait(false);
        }
        GitHubAsset? There(GitHubDraft on, FlowFile f) => on.Assets.FirstOrDefault(a => a.Name == s.Record.AssetNames.GetValueOrDefault(f.Leaf, f.Leaf));
        if (release is { Draft: true } && !ours) throw new InvalidOperationException($"There is already a draft for {tag} that this flow didn't make. Publish or delete it on GitHub first.");
        if (release == null)
        {
            s.Say("Making a draft release");
            release = await hub.CreateDraftAsync(owner, repo, tag, tagged == null ? commit : null, s.Get("title") is { Length: > 0 } t ? t : tag, s.Get("notes"), s.Plan.Yes("auto"), s.Ct).ConfigureAwait(false);
            (s.Record.ReleaseId, s.Record.ReleaseUrl) = (release.Id, release.Page);
            _store.SaveRun(s.Run);
        }
        if (!release.Draft)
        {
            /* People may already have these files: a published release is compared, never changed. */
            var differs = files.FirstOrDefault(f => There(release, f)?.Sha256 != f.Sha256);
            if (differs != null) throw new InvalidOperationException($"{tag} is already published and its {differs.Leaf} isn't this one. A published release isn't changed; use a new version.");
        }
        else
        {
            if (ours)
            {
                /* Made for an earlier build, perhaps: its tag goes on this one's commit, and that build's files go. */
                if (commit != null && tagged == null) await hub.RetargetAsync(owner, repo, release.Id, commit, s.Ct).ConfigureAwait(false);
                foreach (var a in release.Assets.Where(a => files.All(f => There(release, f)?.Id != a.Id)).ToList())
                    await hub.DeleteAssetAsync(owner, repo, a.Id, s.Ct).ConfigureAwait(false);
            }
            var i = 0;
            var total = files.Sum(f => f.Size);
            long before = 0;
            foreach (var f in files)
            {
                i++;
                var there = There(release, f);
                if (there != null && there.State == "uploaded" && there.Sha256 == f.Sha256) { before += f.Size; continue; }
                /* Left over from a try that broke off, on a draft only this flow made. */
                if (there != null) await hub.DeleteAssetAsync(owner, repo, there.Id, s.Ct).ConfigureAwait(false);
                var (n, start) = (i, before);
                var put = await hub.UploadAssetAsync(owner, repo, release.Id, f.Path, f.Leaf, new Direct(b => s.Say($"Uploading {f.Leaf} ({n} of {files.Count})", total > 0 ? Math.Min(1, (start + b) / (double)total) : null)), s.Ct).ConfigureAwait(false);
                lock (s.Run) s.Record.AssetNames[f.Leaf] = put.Name.Length > 0 ? put.Name : f.Leaf;
                before += f.Size;
            }
            s.Say("Checking what GitHub received");
            release = await hub.ReleaseAsync(owner, repo, release.Id, s.Ct).ConfigureAwait(false) ?? throw new IOException("The draft is gone from GitHub.");
            foreach (var f in files)
            {
                var a = There(release, f) ?? throw new IOException($"{f.Leaf} isn't on the release. It stays a draft.");
                if (a.Sha256 == null ? a.Size != f.Size : a.Sha256 != f.Sha256) throw new InvalidDataException($"GitHub received a different {f.Leaf}. It stays a draft.");
            }
            if (s.Plan.Yes("draft")) return $"{tag} is a draft with {Files(files.Count)}";
            s.Say("Publishing");
            /* Written down first: if the answer gets lost, it may be public, and Roll back has to know. */
            s.Record.MaybePublic = true;
            _store.SaveRun(s.Run);
            release = await hub.SetDraftAsync(owner, repo, release.Id, false, s.Ct).ConfigureAwait(false);
            s.Record.ReleaseUrl = release.Page;
            release = await hub.ReleaseAsync(owner, repo, release.Id, s.Ct).ConfigureAwait(false) ?? throw new IOException("The release is gone from GitHub.");
        }
        lock (s.Run)
        {
            s.Record.PublicUrls.Clear();
            foreach (var f in files)
                if (There(release, f) is { } a && Uri.TryCreate(a.Url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host == "github.com") s.Record.PublicUrls[f.Leaf] = a.Url;
        }
        return $"{tag} published with {Files(files.Count)}";
    }

    // ---- prove --------------------------------------------------------------------------------------

    private async Task<string> PublicAsync(Step s)
    {
        var minutes = int.TryParse(s.Get("wait"), NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? Math.Clamp(m, 0, 60) : 5;
        var until = DateTime.UtcNow.AddMinutes(minutes);
        var delay = _host.RetryDelay;
        var check = new HealthCheck();
        var left = PublicThings(s.Run, s.Plan);
        if (left.Count == 0) throw new InvalidOperationException("There is no public address to check.");
        while (true)
        {
            var again = new List<PublicThing>();
            foreach (var t in left)
            {
                s.Say("Looking at " + t.What);
                var line = await LookAsync(t, s.Ct).ConfigureAwait(false);
                check.Lines.RemoveAll(l => l.What == line.What);
                check.Lines.Add(line);
                if (line.Ok != true) again.Add(t);
            }
            if (again.Count == 0 || DateTime.UtcNow + delay > until) break;
            left = again;
            s.Say($"{again[0].What}: {check.Lines.First(l => l.What == again[0].What).Note}. Trying again");
            await Task.Delay(delay, s.Ct).ConfigureAwait(false);
            delay = TimeSpan.FromSeconds(Math.Min(120, delay.TotalSeconds * 2));
        }
        check.At = DateTime.Now;
        lock (s.Run) s.Run.Health.Add(check);
        if (check.Lines.FirstOrDefault(l => l.Ok != true) is { } bad) throw new InvalidOperationException($"{bad.What}: {bad.Note}");
        return $"{check.Lines.Count} checked from the public side, all good";
    }

    private sealed record PublicThing(string What, string Url, string? Sha256, string? Must);

    private static List<PublicThing> PublicThings(FlowRun run, FlowStep step)
    {
        var list = new List<PublicThing>();
        var before = run.Plan.Steps.TakeWhile(p => p.Id != step.Id).Where(p => p.On).ToList();
        var files = before.SelectMany(p => run.For(p).Added).ToList();
        foreach (var p in before.Where(p => p.Kind == FlowKind.GitHubPublish))
            foreach (var (name, url) in run.For(p).PublicUrls.ToList())
                list.Add(new PublicThing($"GitHub, {name}", url, files.LastOrDefault(f => f.Leaf == name)?.Sha256, null));
        string Fill(string t) => FlowPlan.Fill(t, run.Version, run.Tag);
        foreach (var url in FlowPlan.Lines(Fill(step.Get("files"))))
        {
            var name = Uri.TryCreate(url, UriKind.Absolute, out var u) ? Uri.UnescapeDataString(u.AbsolutePath[(u.AbsolutePath.LastIndexOf('/') + 1)..]) : "";
            list.Add(new PublicThing($"{u?.Host}, {name}", url, files.LastOrDefault(f => f.Leaf.Equals(name, StringComparison.OrdinalIgnoreCase))?.Sha256 ?? "", null));
        }
        foreach (var (url, must) in FlowPlan.Lines(Fill(step.Get("pages"))).Select(FlowPlan.PageRule))
            list.Add(new PublicThing(url.Replace("https://", "", StringComparison.OrdinalIgnoreCase).TrimEnd('/'), url, null, must));
        return list;
    }

    /// <summary>As a visitor: no token, no cookies, asking for a fresh copy.</summary>
    private async Task<HealthLine> LookAsync(PublicThing t, CancellationToken ct)
    {
        if (t.Sha256 == "") return new HealthLine(t.What, null, "the flow has no file with that name to compare with");
        var handler = _host.Web?.Invoke();
        if (handler == null)
        {
            var h = new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 8, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(20) };
            NetworkProxy.Apply(h);
            handler = h;
        }
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
        /* A server that goes silent for a minute is a failed look; a big file that keeps coming may take as long as it needs. */
        quiet.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, t.Url);
            req.Headers.UserAgent.ParseAdd("VeraXfer");
            req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, quiet.Token).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK) return new HealthLine(t.What, false, $"answers {(int)resp.StatusCode}");
            await using var body = await resp.Content.ReadAsStreamAsync(quiet.Token).ConfigureAwait(false);
            using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            using var text = new MemoryStream();
            var buffer = new byte[1 << 16];
            long total = 0;
            int n;
            while ((n = await body.ReadAsync(buffer, quiet.Token).ConfigureAwait(false)) > 0)
            {
                quiet.CancelAfter(TimeSpan.FromSeconds(60));
                total += n;
                if (t.Sha256 != null) sha.AppendData(buffer, 0, n);
                else
                {
                    if (text.Length + n > 5_000_000) return new HealthLine(t.What, null, "the page is too big to read");
                    text.Write(buffer, 0, n);
                }
            }
            if (t.Sha256 != null)
                return Convert.ToHexString(sha.GetHashAndReset()).Equals(t.Sha256, StringComparison.OrdinalIgnoreCase)
                    ? new HealthLine(t.What, true, "downloads, same SHA-256") : new HealthLine(t.What, false, $"a different file ({Size(total)})");
            var page = WebUtility.HtmlDecode(Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length));
            return t.Must == null ? new HealthLine(t.What, true, "opens")
                : page.Contains(t.Must, StringComparison.OrdinalIgnoreCase) ? new HealthLine(t.What, true, $"shows \"{t.Must}\"") : new HealthLine(t.What, false, $"doesn't show \"{t.Must}\"");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new HealthLine(t.What, false, "no answer"); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UriFormatException or InvalidOperationException) { return new HealthLine(t.What, false, DeliveryCoordinator.Describe(ex)); }
    }

    /// <summary>
    /// Looks again at a finished run: the public addresses, and (when you ask, since it may need a password) every file on every server.
    /// </summary>
    public async Task<HealthCheck> LookAgainAsync(FlowRun run, bool servers, Action<string> say, CancellationToken ct)
    {
        var check = new HealthCheck();
        foreach (var step in run.Plan.Steps.Where(p => p.On && p.Kind == FlowKind.PublicCheck))
            foreach (var t in PublicThings(run, step))
            {
                say("Looking at " + t.What);
                check.Lines.Add(await LookAsync(t, ct).ConfigureAwait(false));
            }
        if (servers)
        {
            var latest = run.Steps.SelectMany(r => r.Deliveries.Select(d => (Step: r.StepId, D: d))).Where(x => (x.D.Ok || x.D.MaybePlaced) && !x.D.RolledBack)
                .GroupBy(x => (x.D.Server, x.D.RemotePath)).Select(g => g.Last());
            foreach (var group in latest.GroupBy(x => (x.D.Server, x.Step), x => x.D).Select(g => (Key: g.Key.Server, Step: g.Key.Step, Files: g.ToList())))
            {
                say("Looking at " + group.Key);
                try
                {
                    await using var target = _host.Connect(ServerOf(run, group.Step, group.Key));
                    await target.PreflightAsync(0, ct).ConfigureAwait(false);
                    int good = 0, unsure = 0;
                    string? bad = null;
                    foreach (var d in group.Files)
                    {
                        ct.ThrowIfCancellationRequested();
                        var there = await target.ExistsAsync(d.RemotePath, ct).ConfigureAwait(false);
                        if (d.MovedAway) { if (there) bad ??= $"{d.File} is back"; else good++; continue; }
                        if (!there) { bad ??= $"{d.File} is gone"; continue; }
                        var sha = await target.RemoteSha256Async(d.RemotePath, ct).ConfigureAwait(false);
                        if (sha == null) unsure++;
                        else if (sha.Equals(d.Sha256, StringComparison.OrdinalIgnoreCase)) good++;
                        else bad ??= $"{d.File} is a different file now";
                    }
                    check.Lines.Add(new HealthLine(group.Key, bad != null ? false : unsure > 0 ? null : true,
                        bad ?? (unsure > 0 ? $"{Files(unsure)} there, but this server can't give a SHA-256" : $"{Files(good)}, unchanged")));
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { check.Lines.Add(new HealthLine(group.Key, null, DeliveryCoordinator.Describe(ex))); }
            }
        }
        check.At = DateTime.Now;
        /* Nothing to look at is no result: it isn't kept as one. */
        if (check.Lines.Count > 0) _store.AddHealth(run, check);
        return check;
    }

    // ---- roll back ------------------------------------------------------------------------------------

    /// <summary>
    /// Puts back what this run replaced, newest first. A file somebody changed since is left alone. A GitHub release goes back
    /// to a draft, so its files and notes stay. Returns one line per thing.
    /// </summary>
    public async Task<List<HealthLine>> RollBackAsync(FlowRun run, Action<string> say, CancellationToken ct)
    {
        var lines = new List<HealthLine>();
        foreach (var r in run.Steps.AsEnumerable().Reverse())
        {
            var step = run.Plan.Steps.First(p => p.Id == r.StepId);
            if (step.Kind == FlowKind.GitHubPublish && r.OnGitHub && r.ReleaseId is { } id)
            {
                var where = $"GitHub, {FlowPlan.Fill(step.Get("tag"), run.Version, run.Tag)}";
                say(where);
                try
                {
                    var (owner, repo) = Repo(step.Get("repo"));
                    using var hub = GitHub();
                    await hub.SetDraftAsync(owner, repo, id, true, ct).ConfigureAwait(false);
                    lock (run) { r.PublicUrls.Clear(); r.MaybePublic = false; }
                    lines.Add(new HealthLine(where, true, "a draft again"));
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { lines.Add(new HealthLine(where, false, DeliveryCoordinator.Describe(ex))); }
                _store.SaveRun(run);
            }
            foreach (var group in r.Deliveries.Where(d => (d.Ok || d.MaybePlaced) && !d.AlreadyThere && !d.RolledBack).Reverse().ToList().GroupBy(d => d.Server))
            {
                say(group.Key);
                int back = 0;
                string? problem = null;
                try
                {
                    await using var target = _host.Connect(ServerOf(run, r.StepId, group.Key));
                    await target.PreflightAsync(0, ct).ConfigureAwait(false);
                    foreach (var d in group)
                    {
                        ct.ThrowIfCancellationRequested();
                        var there = await target.ExistsAsync(d.RemotePath, ct).ConfigureAwait(false);
                        if (d.MovedAway) { if (there) { problem ??= $"{d.File} is already there again; left alone"; continue; } }
                        else if (there)
                        {
                            var now = await target.RemoteSha256Async(d.RemotePath, ct).ConfigureAwait(false) ?? await ReadBackAsync(target, d.RemotePath, _store.FolderOf(run), ct).ConfigureAwait(false);
                            /* A try that never got as far as replacing it left the old file: nothing to put back. */
                            if (!now.Equals(d.Sha256, StringComparison.OrdinalIgnoreCase))
                            {
                                if (d.Ok) problem ??= $"{d.File} was changed since; left alone";
                                else d.RolledBack = true;
                                continue;
                            }
                        }
                        else if (d.Ok) { problem ??= $"{d.File} is gone; left alone"; continue; }
                        if (d.Previous != null)
                        {
                            var staged = RemotePath.Combine(RemotePath.Folder(d.RemotePath), ".vx-rollback-" + Guid.NewGuid().ToString("N"));
                            await target.CopyAsync(d.Previous, staged, ct).ConfigureAwait(false);
                            await target.PublishAsync(staged, d.RemotePath, ct).ConfigureAwait(false);
                        }
                        else if (there) await target.DeleteAsync(d.RemotePath, ct).ConfigureAwait(false);
                        d.RolledBack = true;
                        back++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { problem = DeliveryCoordinator.Describe(ex); }
                finally { _store.SaveRun(run); }
                lines.Add(new HealthLine(group.Key, problem == null, problem == null ? $"{Files(back)} put back" : back > 0 ? $"{Files(back)} put back; {problem}" : problem));
            }
        }
        lock (run) run.RecheckAt.Clear();
        _store.SaveRun(run);
        return lines;
    }

    /// <summary>A server that can't work out a SHA-256: the file is fetched and worked out here. Without knowing what is there, nothing is replaced.</summary>
    private static async Task<string> ReadBackAsync(IDeliveryTarget target, string remotePath, string folder, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var here = Path.Combine(folder, "look-" + Guid.NewGuid().ToString("N"));
        try
        {
            await target.DownloadAsync(remotePath, here, null, ct).ConfigureAwait(false);
            return (await HashVerifier.VerifyAsync(here, null, ct).ConfigureAwait(false)).ActualSha256!;
        }
        finally { File.Delete(here); }
    }

    // ---- try it first ---------------------------------------------------------------------------------

    /// <summary>A look before a run: sign-ins, room, addresses. Changes nothing anywhere.</summary>
    public async Task<List<HealthLine>> TryAsync(FlowPlan plan, string version, Action<string> say, CancellationToken ct)
    {
        var lines = plan.Problems(_host.Server).Select(p => new HealthLine("Flow", false, p)).ToList();
        if (lines.Count > 0) return lines;
        string Fill(string t) => FlowPlan.Fill(t, Bare(version), version);
        long size = 0;
        foreach (var s in plan.Steps.Where(s => s.On))
        {
            var what = s.Block.Name;
            say(what);
            try
            {
                switch (s.Kind)
                {
                    case FlowKind.Files:
                        var path = Fill(s.Get("path"));
                        var found = File.Exists(path) ? new[] { new FileInfo(path) } : Directory.Exists(path) ? new DirectoryInfo(path).GetFiles().Where(f => FlowPlan.Matches(s.Get("files"), f.Name)).ToArray() : Array.Empty<FileInfo>();
                        size += found.Sum(f => f.Length);
                        lines.Add(found.Length > 0 ? new HealthLine(what, true, $"{Files(found.Length)}, {Size(found.Sum(f => f.Length))}") : new HealthLine(what, false, "no files there"));
                        break;
                    case FlowKind.GitHubRelease:
                    {
                        var (o, r) = Repo(s.Get("repo"));
                        using var http = _host.Web == null ? GitHubReleases.CreateClient() : new HttpClient(_host.Web());
                        var rel = await GitHubReleases.GetAsync(http, o, r, Fill(s.Get("tag")) is { Length: > 0 } t ? t : null, ct).ConfigureAwait(false);
                        var take = rel.Assets.Where(a => FlowPlan.Matches(s.Get("files"), a.Name)).ToList();
                        size += take.Sum(a => a.Size);
                        lines.Add(new HealthLine(what, take.Count > 0, $"{rel.Tag}, {Files(take.Count)}, {Size(take.Sum(a => a.Size))}"));
                        break;
                    }
                    case FlowKind.GitHubBuild:
                    {
                        var (o, r) = Repo(s.Get("repo"));
                        using var hub = GitHub();
                        await hub.CanWriteAsync(o, r, ct).ConfigureAwait(false);
                        var b = await hub.NewestBuildAsync(o, r, s.Get("workflow"), s.Get("branch"), ct).ConfigureAwait(false);
                        lines.Add(new HealthLine(what, true, $"commit {b.Commit[..7]} passed"));
                        break;
                    }
                    case FlowKind.GitHubPublish:
                    {
                        var (o, r) = Repo(s.Get("repo"));
                        using var hub = GitHub();
                        var can = await hub.CanWriteAsync(o, r, ct).ConfigureAwait(false);
                        var tag = Fill(s.Get("tag"));
                        var there = tag.Contains('{', StringComparison.Ordinal) || !IsVersion(tag) ? null : await hub.FindReleaseAsync(o, r, tag, ct).ConfigureAwait(false);
                        lines.Add(can == false ? new HealthLine(what, false, "the token can't write there")
                            : there != null ? new HealthLine(what, false, $"{tag} already exists") : new HealthLine(what, true, $"{tag} is free"));
                        break;
                    }
                    case FlowKind.Deliver or FlowKind.Website:
                        foreach (var name in FlowPlan.Split(s.Get(s.Kind == FlowKind.Deliver ? "servers" : "server")))
                        {
                            say(name);
                            try
                            {
                                var server = Server(name, Fill(s.Get(s.Kind == FlowKind.Deliver ? "folder" : "to")));
                                await using var target = _host.Connect(server);
                                var caps = await target.PreflightAsync(s.Kind == FlowKind.Deliver ? size : 0, ct).ConfigureAwait(false);
                                var room = caps?.FreeBytes is { } free && s.Kind == FlowKind.Deliver && free < size;
                                lines.Add(new HealthLine(name, !room, room ? "not enough room" : caps?.HashMethod == RemoteHashMethod.None ? "signs in; only the size can be checked there" : "signs in, checks SHA-256"));
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException) { lines.Add(new HealthLine(name, false, DeliveryCoordinator.Describe(ex))); }
                        }
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { lines.Add(new HealthLine(what, false, DeliveryCoordinator.Describe(ex))); }
        }
        if (!plan.Steps.Any(s => s.On && s.Kind == FlowKind.PublicCheck) && plan.Steps.Any(s => s.On && s.Block.Outward))
            lines.Add(new HealthLine("Public check", null, "no step looks at what people get"));
        return lines;
    }

    /// <summary>Progress on the same thread it was reported on (Progress&lt;T&gt; would post it somewhere, late and out of order).</summary>
    private sealed class Direct<T>(Action<T> report) : IProgress<T> { public void Report(T value) => report(value); }
    private sealed class Direct(Action<long> report) : IProgress<long> { public void Report(long value) => report(value); }
}
