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
public sealed record FlowQuestion(string Note, IReadOnlyList<FlowFile> Files, IReadOnlyList<string> Next)
{
    /// <summary>What to know before saying yes, like a file nothing could be compared with. Null: nothing.</summary>
    public string? Careful { get; init; }
}

/// <summary>A download that is here, and what its SHA-256 was compared with (null: the app doesn't say).</summary>
public sealed record FlowFetched(string Path, VerificationResult? Check = null)
{
    public static implicit operator FlowFetched(string path) => new(path);
}

/// <summary>What the engine needs from the app. Nothing here starts a program.</summary>
public sealed class FlowHost
{
    public required Func<string, DestinationProfile?> Server { get; init; }
    public required Func<DestinationProfile, IDeliveryTarget> Connect { get; init; }
    public required Func<DownloadRequest, Action<double?, string>, CancellationToken, Task<FlowFetched>> Fetch { get; init; }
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
                s.Undone = false;
                s.Round++;
                /* Always a later second than the round before: its folder of old pages must be a new one. */
                var soonest = (s.RoundAt ?? run.Started).AddSeconds(1);
                s.RoundAt = DateTime.Now > soonest ? DateTime.Now : soonest;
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
        /* Rolled back, then gone on with: what was taken back runs again, and the old yes doesn't cover sending it a second time. */
        if (run.Steps.FindIndex(s => s.IsUndone && s.State != StepState.Skipped) is var undone and >= 0)
        {
            BackTo(run, run.Steps[undone].StepId);
            foreach (var s in run.Steps.Take(undone)) s.ApprovedBy = null;
        }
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
        _store.RemoveParts(run);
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

    /// <summary>What an unzip step put on disk before this step, and the zips it came from.</summary>
    private static (HashSet<FlowFile> Files, HashSet<FlowFile> Zips) Unpacked(FlowRun run, FlowStepRun before)
    {
        var (files, zips) = (new HashSet<FlowFile>(), new HashSet<FlowFile>());
        var sofar = new List<FlowFile>();
        foreach (var r in run.Steps.TakeWhile(r => r != before))
        {
            var step = run.Plan.Steps.First(p => p.Id == r.StepId);
            if (step.Kind == FlowKind.Extract && r.State == StepState.Done)
            {
                zips.UnionWith(sofar.Where(f => f.Leaf.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && FlowPlan.Matches(FlowPlan.Fill(step.Get("files"), run.Version, run.Tag), f.Leaf)));
                files.UnionWith(r.Added);
            }
            sofar.AddRange(r.Added);
        }
        return (files, zips);
    }

    /// <summary>What a send step sends, each with its place there: unpacked files keep their folders, and their zip stays here unless it is asked for by name.</summary>
    private static List<(FlowFile File, string To)> ToSend(Step s)
    {
        var (unpacked, zips) = Unpacked(s.Run, s.Record);
        var list = Before(s).Where(f => s.Get("files").Length > 0 || !zips.Contains(f)).Select(f => (File: f, To: unpacked.Contains(f) ? f.Name : f.Leaf)).ToList();
        if (list.GroupBy(x => x.To, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new InvalidOperationException($"Two files are called {twice.Key}, and they would land on one name. Choose which with \"Which files\".");
        return list;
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
    private static string Size(long b) => b >= 999_500_000 ? $"{b / 1e9:0.0} GB" : b >= 999_500 ? $"{b / 1e6:0.0} MB" : b >= 1000 ? $"{b / 1e3:0} KB" : $"{b} B";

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
            var (path, _) = await _host.Fetch(new DownloadRequest
            {
                Url = a.Url, OutputFolder = dir, FileName = a.Name, ExpectedSha256 = a.Sha256, ExpectedSha256Source = HashSource.Release,
                AutoFindHash = false,
            }, (part, note) => s.Say(assets.Count > 1 ? $"{note} ({n} of {assets.Count})" : note, part), s.Ct).ConfigureAwait(false);
            var file = await FlowFiles.TakeAsync(path, a.Name, a.Sha256 != null ? $"{owner}/{repo} {release.Tag}, SHA-256 from {a.HashFrom}" : $"{owner}/{repo} {release.Tag}, no published SHA-256", s.Ct).ConfigureAwait(false);
            if (a.Sha256 != null && file.Sha256 != a.Sha256) throw new InvalidDataException($"{a.Name} doesn't match its published SHA-256.");
            file.Unchecked = a.Sha256 == null;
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
        var (path, check) = await _host.Fetch(new DownloadRequest { Url = url, OutputFolder = Folder(s, keepParts: true), ExpectedSha256 = sha, RequireSha256 = sha != null },
            (part, note) => s.Say(note, part), s.Ct).ConfigureAwait(false);
        /* What vouched for it is part of the record: "nothing to compare" must never look like a match. */
        var found = check is { State: VerificationState.Verified } ? check.Source : HashSource.None;
        if (sha == null && found == HashSource.None && s.Plan.Yes("must"))
            throw new InvalidOperationException("There is no SHA-256 to compare it with. Paste one, or untick \"Stop without a SHA-256\".");
        var said = sha != null ? "matches the SHA-256 you gave" : found switch
        {
            HashSource.None => "no SHA-256 to compare",
            HashSource.Release => "matches GitHub's SHA-256",
            _ => "matches the website's own SHA-256",
        };
        var file = await FlowFiles.TakeAsync(path, Path.GetFileName(path), $"{TransferRecord.Redact(url)}, {said}", s.Ct).ConfigureAwait(false);
        if (sha != null && file.Sha256 != sha) throw new InvalidDataException("The download doesn't match the expected SHA-256.");
        file.Unchecked = sha == null && found == HashSource.None;
        Add(s, file);
        return $"{file.Name}, {Size(file.Size)}, {said}";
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
        /* The list is checked where the files land: it names what is sent, as it is called there. A release page has no folders, so there it is the bare name. */
        var after = s.Run.Plan.Steps.SkipWhile(p => p != s.Plan).Skip(1).Where(p => p.On).ToList();
        var places = after.Where(p => p.Kind == FlowKind.Deliver).SelectMany(p => ToSend(s with { Plan = p, Record = s.Run.For(p) })).DistinctBy(x => x.File).ToDictionary(x => x.File, x => x.To);
        if (places.Count > 0 && !after.Any(p => p.Kind == FlowKind.GitHubPublish)) files = files.Where(places.ContainsKey).ToList();
        if (files.Count == 0) throw new InvalidOperationException("None of these files is sent, so there is nothing to list.");
        string Called(FlowFile f) => places.GetValueOrDefault(f, f.Leaf);
        if (files.GroupBy(Called, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new InvalidOperationException($"Two files are called {twice.Key}, and they would land on one name. Choose which with \"Which files\".");
        var text = string.Concat(files.OrderBy(Called, StringComparer.Ordinal).Select(f => $"{f.Sha256}  {Called(f)}\n"));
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
        var sites = new List<FlowStepRun>();
        try { return await AskAsync(s, note, sites).ConfigureAwait(false); }
        catch
        {
            /* Anything but a yes: a website compared for this question is not one you agreed to, so going on asks again. */
            lock (s.Run)
                foreach (var r in sites)
                {
                    r.Site = new(StringComparer.Ordinal);
                    r.SiteCounted = false;
                }
            throw;
        }
    }

    private async Task<string> AskAsync(Step s, string note, List<FlowStepRun> sites)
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
            /* Two files for one name are said now, not after your yes. */
            if (p.Kind == FlowKind.Deliver) ToSend(sub);
            if (p.Kind == FlowKind.Website) sites.Add(sub.Record);
            next.Add(p.Kind switch
            {
                FlowKind.Deliver => $"Send {(p.Get("files").Length > 0 ? sub.Get("files") : "the files")} to {string.Join(", ", FlowPlan.Split(p.Get("servers")).Select(n => Where(Server(n, sub.Get("folder")))))}. A file already there with the same name is replaced; the old one is kept.",
                FlowKind.Website => await PlanSiteAsync(sub, s).ConfigureAwait(false),
                _ => $"{(p.Yes("draft") ? "Make a draft of" : "Publish")} {sub.Get("tag")} on GitHub, {sub.Get("repo")}",
            });
        }
        s.Say("Waiting for your yes");
        var files = s.Run.Files.ToList();
        /* A zip that was unpacked and isn't sent itself is not part of the question. */
        var outward = covers.Where(p => p.Block.Outward).ToList();
        if (outward.Count > 0 && outward.All(p => p.Kind == FlowKind.Deliver && p.Get("files").Length == 0))
        {
            var zips = Unpacked(s.Run, s.Record).Zips;
            files.RemoveAll(zips.Contains);
        }
        /* The files' own list shows a SHA-256 for each, which is easily taken for a check. */
        var bare = s.Run.Files.Where(f => f.Unchecked).Select(f => f.Leaf).ToList();
        var careful = bare.Count == 0 ? null
            : $"Not checked against a known SHA-256: {string.Join(", ", bare.Take(3))}{(bare.Count > 3 ? $" and {bare.Count - 3} more" : "")}. There was none to compare with.";
        if (!await _host.Ask(s.Run, new FlowQuestion(note, files, next) { Careful = careful }, s.Ct).WaitAsync(s.Ct).ConfigureAwait(false))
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
        var places = ToSend(s).ToDictionary(x => x.File, x => x.To);
        if (places.Count == 0) Some(s);
        var files = places.Keys.ToList();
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
            await MakeFoldersAsync(s, server, places.Values).ConfigureAwait(false);
            foreach (var f in files)
            {
                s.Ct.ThrowIfCancellationRequested();
                var there = RemotePath.Folder(FolderSync.RemoteOf(server.RemoteFolder, places[f]));
                var key = server.Name + "\n" + f.Name;
                /* Trying again sends only what didn't arrive. */
                bool arrived;
                lock (s.Run) arrived = s.Again && s.Record.Deliveries.Any(d => d.Ok && !d.RolledBack && d.Round == s.Record.Round && d.Server == server.Name && d.File == f.Name && d.Sha256 == f.Sha256);
                if (arrived) { sent[key] = f.Size; continue; }
                await SendAsync(s, line, places[f].Contains('/', StringComparison.Ordinal) ? Jobs.JobManager.WithFolder(server, there) : server, f.Path, f.Name, f.Leaf, f.Sha256, keepOld: true, b => { sent[key] = b; Show(); }).ConfigureAwait(false);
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

    /// <summary>The folders the files go in, one level at a time, parents first. Nothing to do, and no sign-in, when they all go in one place.</summary>
    private async Task MakeFoldersAsync(Step s, DestinationProfile server, IEnumerable<string> places)
    {
        var ct = s.Ct;
        var folders = places.SelectMany(to => { var parts = to.Split('/')[..^1]; return parts.Select((_, i) => string.Join('/', parts[..(i + 1)])); })
            .Distinct(StringComparer.Ordinal).OrderBy(d => d.Count(c => c == '/')).ToList();
        if (folders.Count == 0) return;
        try
        {
            await using var target = _host.Connect(server);
            await target.PreflightAsync(0, ct).ConfigureAwait(false);
            foreach (var d in folders)
            {
                var path = FolderSync.RemoteOf(server.RemoteFolder, d);
                var had = (await target.ListAsync(RemotePath.Folder(path), ct).ConfigureAwait(false)).Any(e => e.IsDirectory && e.Name == path[(path.LastIndexOf('/') + 1)..]);
                await target.CreateFolderAsync(path, ct).ConfigureAwait(false);
                if (!had) lock (s.Run) s.Record.MadeFolders.Add(server.Name + "\n" + path);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new IOException($"{server.Name}: {DeliveryCoordinator.Describe(ex)}", ex); }
    }

    /// <summary>The latest word on each file and server, from this round of the step only.</summary>
    private static List<FlowDelivery> Current(FlowStepRun r) => r.Deliveries.Where(d => d.Round == r.Round).GroupBy(d => d.Server + "\n" + d.File).Select(g => g.Last()).ToList();

    /// <summary>One file through the delivery every transfer uses: staged, verified there, then put in place.</summary>
    private async Task<FlowDelivery> SendAsync(Step s, DeliveryCoordinator line, DestinationProfile server, string path, string name, string remoteName, string sha, bool keepOld, Action<long> sent)
    {
        FlowDelivery? before;
        lock (s.Run) before = s.Record.Deliveries.LastOrDefault(d => d.Server == server.Name && d.File == name && d.Sha256 == sha && !d.RolledBack);
        /* The server's folder was changed under Servers since: that one stays on record, and here nothing was sent yet. */
        if (keepOld && before is { RemotePath.Length: > 0 } && before.RemotePath != RemotePath.Combine(server.RemoteFolder, remoteName)) before = null;
        var run = new DeliveryRun { Destination = server, RemoteName = remoteName, KeepBackup = keepOld };
        /* The earlier try may have put it in place before it lost the line: the copy it kept is then the real old file, so it is held on to.
           If something else is there now, it is kept like any old file: it may be the only copy. A website looked at this before its first page. */
        if (before is { Ok: false, MaybePlaced: true } && (!keepOld || await IsThereAsync(s, server, before.RemotePath, sha).ConfigureAwait(false)))
            (run.PublishTried, run.BackupPath) = (true, before.Previous);
        FlowDelivery Word(string note) => new()
        {
            Server = server.Name, File = name, Sha256 = sha, RemotePath = run.RemotePath ?? "", Previous = keepOld ? run.BackupPath : before?.Previous, Ok = run.Step == DeliveryStep.Done,
            AlreadyThere = run.Skipped, MaybePlaced = run.PublishTried, Check = run.Check.ToString(), Note = note,
            Round = s.Record.Round,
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
            if (d.AlreadyThere && before is { Ok: true, AlreadyThere: false })
            {
                before.Round = s.Record.Round;
                return before;
            }
            if (before is { Ok: false }) s.Record.Deliveries.Remove(before);
            s.Record.Deliveries.Add(d);
        }
        if (keepOld) _store.SaveRun(s.Run); else SaveNowAndThen(s.Run);
        return d;
    }

    private async Task<bool> IsThereAsync(Step s, DestinationProfile server, string path, string sha)
    {
        try
        {
            await using var target = _host.Connect(server);
            await target.PreflightAsync(0, s.Ct).ConfigureAwait(false);
            return await target.ExistsAsync(path, s.Ct).ConfigureAwait(false) && sha.Equals(await ShaAsync(target, path, _store.FolderOf(s.Run), s.Ct).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (!s.Ct.IsCancellationRequested) { throw new IOException($"{server.Name}: {DeliveryCoordinator.Describe(ex)}", ex); }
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
        return $"Website to {Where(server)}: {changed} changed, {added} new, {same} the same" + (away > 0 ? $", {away} moved away" : "") + $", {Size(bytes)} to send" + (held > 0 ? $". {held} private or skipped files stay here" : "")
            + (changed + away > 0 ? $". The old pages are kept in {FolderSync.RemovedFolder} inside that folder, under a name nobody can guess." : "");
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
        var round = s.Record.Round;
        var stamp = (s.Record.RoundAt ?? s.Run.Started).ToUniversalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        if (s.Record.KeepKey == null)
        {
            lock (s.Run) s.Record.KeepKey = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
            _store.SaveRun(s.Run);
        }
        var old = RemotePath.Combine(RemotePath.Combine(server.RemoteFolder, FolderSync.RemovedFolder), stamp + "-" + s.Record.KeepKey);
        var made = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;

        await using (var target = _host.Connect(server))
        {
            await target.PreflightAsync(0, s.Ct).ConfigureAwait(false);
            var fresh = new HashSet<string>(StringComparer.Ordinal);
            async Task FoldersAsync(string top, string relative)
            {
                var at = top;
                foreach (var part in relative.Split('/')[..^1])
                {
                    var parent = at;
                    at = RemotePath.Combine(at, part);
                    if (!made.Add(at)) continue;
                    /* Noted when it is new in the website itself, so a roll back can take it away once it is empty. */
                    var note = top == server.RemoteFolder && (fresh.Contains(parent) || !(await target.ListAsync(parent, s.Ct).ConfigureAwait(false)).Any(e => e.IsDirectory && e.Name == part));
                    await target.CreateFolderAsync(at, s.Ct).ConfigureAwait(false);
                    if (!note) continue;
                    fresh.Add(at);
                    lock (s.Run) s.Record.MadeFolders.Add(server.Name + "\n" + at);
                }
            }
            /* Between the last try and this one somebody may have put another page there. Where the server gives no SHA-256, the size decides. */
            async Task<bool> ChangedSinceAsync(FlowDelivery d)
            {
                if (!await target.ExistsAsync(d.RemotePath, s.Ct).ConfigureAwait(false)) return false;
                if (await target.RemoteSha256Async(d.RemotePath, s.Ct).ConfigureAwait(false) is { } now)
                    return !now.Equals(d.Sha256, StringComparison.OrdinalIgnoreCase)
                        && (d.Previous == null || !now.Equals(await target.RemoteSha256Async(d.Previous, s.Ct).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase));
                var size = await target.RemoteSizeAsync(d.RemotePath, s.Ct).ConfigureAwait(false);
                var mine = new FileInfo(Path.Combine(root, d.File.Replace('/', Path.DirectorySeparatorChar)));
                return size != null && !(mine.Exists && mine.Length == size) && (d.Previous == null || await target.RemoteSizeAsync(d.Previous, s.Ct).ConfigureAwait(false) != size);
            }
            async Task<string> KeepAsync(string rel, string live)
            {
                foreach (var dir in new[] { RemotePath.Combine(server.RemoteFolder, FolderSync.RemovedFolder), old })
                {
                    if (!made.Add(dir)) continue;
                    await target.CreateFolderAsync(dir, s.Ct).ConfigureAwait(false);
                    /* Open to this sign-in only, where the server has such rights: the web server can't show what it can't read. */
                    if (dir != old || target is not IRemotePermissions rights) continue;
                    try { await rights.SetModeAsync(dir, 0x1C0, s.Ct).ConfigureAwait(false); }
                    catch (Exception) when (!s.Ct.IsCancellationRequested) { /* No such rights there: the name still keeps it out of sight. */ }
                }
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
                /* Only from this round: run again from the start, every page is looked at, kept and sent anew. */
                lock (s.Run) had = s.Record.Deliveries.LastOrDefault(d => d.File == rel && !d.RolledBack && (d.Ok || d.MaybePlaced) && d.Round == round);
                if (had?.Sha256 == site[rel])
                {
                    if (!had.Ok && await ChangedSinceAsync(had).ConfigureAwait(false))
                        throw new InvalidOperationException($"{rel} was changed on {server.Name} since the last try, so it isn't replaced. Run again from this step: then that version is kept too.");
                    continue;
                }
                var live = FolderSync.RemoteOf(server.RemoteFolder, rel);
                string? kept = null;
                if (await target.ExistsAsync(live, s.Ct).ConfigureAwait(false)) kept = await KeepAsync(rel, live).ConfigureAwait(false);
                else if (site[rel] == "remove") continue;
                await FoldersAsync(server.RemoteFolder, rel).ConfigureAwait(false);
                /* What earlier rounds sent stays on record under it: a roll back goes through them one by one, down to the page from before the run.
                   Until this one is sent it says "maybe": a line lost halfway can still be rolled back. */
                lock (s.Run) s.Record.Deliveries.Add(new FlowDelivery { Server = server.Name, File = rel, Sha256 = site[rel], RemotePath = live, Previous = kept, MaybePlaced = true, Note = "Not sent yet", Round = round });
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
            if (!had.Ok || had.Sha256 != site[rel] || had.Round != round)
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
                /* On record above, with its copy; only then does the live one go. */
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
        if (release != null && ours && release.Tag != tag)
        {
            /* The run took a newer version since. A published release stays as it is, and this run can only take back one. */
            if (!release.Draft) throw new InvalidOperationException($"This run already published {release.Tag}. Start a new run for {tag}.");
            ours = false;
            lock (s.Run)
            {
                (s.Record.ReleaseId, s.Record.ReleaseUrl, s.Record.MaybePublic) = (null, null, false);
                s.Record.PublicUrls.Clear();
                s.Record.AssetNames.Clear();
            }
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
        /* Each has a name of its own: the results go by it, and one thing's good answer must never stand for another's bad one. */
        list = list.Distinct().ToList();
        var shared = list.GroupBy(t => t.What).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        return list.Select(t => shared.Contains(t.What) ? t with { What = t.Url + (t.Must == null ? "" : $", \"{t.Must}\"") } : t).ToList();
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
    /// Puts back what this run replaced, newest first. A file somebody changed since is left alone, and one that can't be put
    /// back never holds up the others. A GitHub release goes back to a draft, so its files and notes stay. Stopped halfway, it
    /// can be asked for again. Returns one line per thing.
    /// </summary>
    public async Task<List<HealthLine>> RollBackAsync(FlowRun run, Action<string> say, CancellationToken ct)
    {
        var lines = new List<HealthLine>();
        void Undone(FlowStepRun r)
        {
            lock (run)
            {
                r.Undone = true;
                run.RecheckAt.Clear();
                run.RolledBackAt = DateTime.Now;
            }
        }
        foreach (var r in run.Steps.AsEnumerable().Reverse())
        {
            var step = run.Plan.Steps.First(p => p.Id == r.StepId);
            var first = lines.Count;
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
                    Undone(r);
                    lines.Add(new HealthLine(where, true, "a draft again"));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { lines.Add(new HealthLine(where, false, DeliveryCoordinator.Describe(ex))); }
                _store.SaveRun(run);
            }
            foreach (var group in r.Deliveries.Where(d => d.CanRollBack).Reverse().ToList().GroupBy(d => d.Server))
            {
                say(group.Key);
                /* Each file once, by how it ended up: put back (true) or removed. A step that ran twice goes back through both. */
                var ended = new Dictionary<string, bool>(StringComparer.Ordinal);
                var stuck = new HashSet<string>(StringComparer.Ordinal);
                var spent = new List<string>();
                string? problem = null;
                try
                {
                    await using var target = _host.Connect(ServerOf(run, r.StepId, group.Key));
                    await target.PreflightAsync(0, ct).ConfigureAwait(false);
                    foreach (var d in group)
                    {
                        ct.ThrowIfCancellationRequested();
                        /* The newer one of this file couldn't be taken back: what is under it can't be either. */
                        if (stuck.Contains(d.RemotePath)) continue;
                        string? staged = null;
                        try
                        {
                            var there = await target.ExistsAsync(d.RemotePath, ct).ConfigureAwait(false);
                            var now = there ? await ShaAsync(target, d.RemotePath, _store.FolderOf(run), ct).ConfigureAwait(false) : null;
                            /* What this run left there: its file, or nothing where it moved one away or broke off while replacing it. */
                            var ours = there ? !d.MovedAway && d.Sha256.Equals(now, StringComparison.OrdinalIgnoreCase) : d.MovedAway || (!d.Ok && d.Previous != null);
                            if (!ours)
                            {
                                /* The old state already: a roll back that was cut off just before it wrote this down. */
                                var back = d.Previous == null ? !there : now != null && await target.ExistsAsync(d.Previous, ct).ConfigureAwait(false)
                                    && now.Equals(await ShaAsync(target, d.Previous, _store.FolderOf(run), ct).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase);
                                if (!back && d.Ok)
                                {
                                    problem ??= d.File + (d.MovedAway ? " is already there again" : there ? " was changed since" : " is gone") + "; left alone";
                                    stuck.Add(d.RemotePath);
                                    continue;
                                }
                                /* A try that never got as far as replacing it left the old file: nothing to put back. */
                                d.RolledBack = true;
                                if (back && d.Previous != null) spent.Add(d.Previous);
                                continue;
                            }
                            if (d.Previous != null)
                            {
                                staged = RemotePath.Combine(RemotePath.Folder(d.RemotePath), ".vx-rollback-" + Guid.NewGuid().ToString("N"));
                                await target.CopyAsync(d.Previous, staged, ct).ConfigureAwait(false);
                                await target.PublishAsync(staged, d.RemotePath, ct).ConfigureAwait(false);
                                staged = null;
                            }
                            else if (there) await target.DeleteAsync(d.RemotePath, ct).ConfigureAwait(false);
                            d.RolledBack = true;
                            ended[d.RemotePath] = d.Previous != null;
                            Undone(r);
                            SaveNowAndThen(run);
                            if (d.Previous != null && await SameAsync(target, d.Previous, d.RemotePath, ct).ConfigureAwait(false)) spent.Add(d.Previous);
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            problem ??= $"{d.File}: {DeliveryCoordinator.Describe(ex)}";
                            stuck.Add(d.RemotePath);
                            /* Only this file, or the line itself? Without a line the others would each wait for no answer. */
                            try { await target.ExistsAsync(d.RemotePath, ct).ConfigureAwait(false); }
                            catch (Exception) when (!ct.IsCancellationRequested) { break; }
                        }
                        finally
                        {
                            if (staged != null)
                            {
                                try { await target.DeleteAsync(staged, CancellationToken.None).ConfigureAwait(false); }
                                catch (Exception) { /* No line any more: a piece under a name nothing reads stays. */ }
                            }
                        }
                    }
                    await TidyCopiesAsync(run, target, spent, ct).ConfigureAwait(false);
                    /* The deepest first. One with anything left in it stays: the server refuses that by itself. */
                    foreach (var made in r.MadeFolders.Where(m => m.StartsWith(group.Key + "\n", StringComparison.Ordinal)).OrderByDescending(m => m.Count(c => c == '/')).ToList())
                    {
                        try { await target.DeleteEmptyFolderAsync(made[(group.Key.Length + 1)..], ct).ConfigureAwait(false); lock (run) r.MadeFolders.Remove(made); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { }
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { problem ??= DeliveryCoordinator.Describe(ex); }
                finally { _store.SaveRun(run); }
                var (put, gone) = (ended.Values.Count(v => v), ended.Values.Count(v => !v));
                var parts = new[] { put > 0 ? $"{Files(put)} put back" : null, gone > 0 ? $"{Files(gone)} removed" : null, problem }.OfType<string>().ToList();
                lines.Add(new HealthLine(group.Key, problem == null, parts.Count > 0 ? string.Join("; ", parts) : "nothing had to be put back"));
            }
            /* The step no longer says "2 files to 2 servers" as if they were still there. */
            if (r.IsUndone && lines.Count > first) lock (r) r.Note = $"{r.Word}: {string.Join("; ", lines.Skip(first).Select(l => $"{l.What}, {l.Note}"))}";
        }
        _store.SaveRun(run);
        return lines;
    }

    private static async Task<bool> SameAsync(IDeliveryTarget target, string a, string b, CancellationToken ct)
    {
        if (await target.RemoteSizeAsync(a, ct).ConfigureAwait(false) != await target.RemoteSizeAsync(b, ct).ConfigureAwait(false)) return false;
        /* A server that gives no SHA-256 proves nothing here: then the copy stays. */
        return await target.RemoteSha256Async(a, ct).ConfigureAwait(false) is { } sha && sha.Equals(await target.RemoteSha256Async(b, ct).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The copies this run kept on the server, once they are back in place and checked there: nothing needs them any more. The
    /// record is saved first, so a copy never goes while a roll back could still ask for it. What can't be deleted stays.
    /// </summary>
    private async Task TidyCopiesAsync(FlowRun run, IDeliveryTarget target, List<string> spent, CancellationToken ct)
    {
        if (spent.Count == 0) return;
        _store.SaveRun(run);
        var needed = run.Steps.SelectMany(s => s.Deliveries).Where(d => !d.RolledBack).Select(d => d.Previous).ToHashSet();
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var copy in spent.Where(c => !needed.Contains(c)).Distinct())
        {
            try { await target.DeleteAsync(copy, ct).ConfigureAwait(false); }
            catch (Exception) when (!ct.IsCancellationRequested) { continue; }
            /* A website's old pages have folders of their own; they go when they are empty. */
            for (var at = RemotePath.Folder(copy); at.Contains("/" + FolderSync.RemovedFolder, StringComparison.Ordinal); at = RemotePath.Folder(at)) folders.Add(at);
        }
        foreach (var folder in folders.OrderByDescending(f => f.Length))
        {
            try { await target.DeleteEmptyFolderAsync(folder, ct).ConfigureAwait(false); }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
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

    /// <summary>What is there, by the server's own word or by fetching it.</summary>
    private static async Task<string> ShaAsync(IDeliveryTarget target, string remotePath, string folder, CancellationToken ct) =>
        await target.RemoteSha256Async(remotePath, ct).ConfigureAwait(false) ?? await ReadBackAsync(target, remotePath, folder, ct).ConfigureAwait(false);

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
