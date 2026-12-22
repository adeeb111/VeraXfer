using System.Text.Json;
using System.Text.Json.Serialization;
using Veraxfer.Engine.Store;

namespace Veraxfer.Engine.Flows;

public enum StepState { Waiting, Running, Done, Failed, Skipped }

/// <summary>A file the flow holds: its place in the flow, where it is on this PC, and the SHA-256 it had when it came in.</summary>
public sealed class FlowFile
{
    /// <summary>Its name, with / between folders for unpacked files.</summary>
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    /// <summary>Where it came from and what vouched for it, in words.</summary>
    public string From { get; set; } = "";
    [JsonIgnore] public string Leaf => Name[(Name.LastIndexOf('/') + 1)..];
}

/// <summary>One file put somewhere, or tried. What a retry and a roll back work from.</summary>
public sealed class FlowDelivery
{
    public string Server { get; set; } = "";
    public string File { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string RemotePath { get; set; } = "";
    /// <summary>The server's copy of what was there before; null: nothing was there.</summary>
    public string? Previous { get; set; }
    public bool Ok { get; set; }
    /// <summary>The same file was already there: nothing was changed, so a roll back leaves it alone.</summary>
    public bool AlreadyThere { get; set; }
    /// <summary>Moved away from the live folder because it is gone on this PC.</summary>
    public bool MovedAway { get; set; }
    /// <summary>The last moment of putting it in place was reached, but not confirmed.</summary>
    public bool MaybePlaced { get; set; }
    public string Check { get; set; } = "";
    public string Note { get; set; } = "";
    public bool RolledBack { get; set; }
}

public sealed class FlowStepRun
{
    public required string StepId { get; init; }
    public StepState State { get; set; } = StepState.Waiting;
    public string Note { get; set; } = "";
    public DateTime? Started { get; set; }
    public DateTime? Finished { get; set; }
    /// <summary>Files this step added to the flow.</summary>
    public List<FlowFile> Added { get; set; } = new();
    public List<FlowDelivery> Deliveries { get; set; } = new();
    /// <summary>Approval: who said yes, and to which files.</summary>
    public string? ApprovedBy { get; set; }
    /// <summary>Website: what the yes covers, each file with its SHA-256 ("remove": moved away).</summary>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, string> Site { get; set; } = new(StringComparer.Ordinal);
    public bool SiteCounted { get; set; }
    /// <summary>How far, 0 to 1, while it runs (null: can't tell).</summary>
    [JsonIgnore] public double? Part { get; set; }
    /// <summary>GitHub: the release made or continued by this step, so a retry goes on with it.</summary>
    public long? ReleaseId { get; set; }
    public string? ReleaseUrl { get; set; }
    /// <summary>GitHub: publishing was asked for. Kept from just before, so a lost answer can still be rolled back.</summary>
    public bool MaybePublic { get; set; }
    /// <summary>GitHub gives some files another name ("My App.exe" is My.App.exe there): the flow's name, and the one there.</summary>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, string> AssetNames { get; set; } = new(StringComparer.Ordinal);
    [JsonIgnore] public bool OnGitHub => ReleaseId != null && (MaybePublic || PublicUrls.Count > 0);
    /// <summary>GitHub: the files' public addresses, for the check afterwards.</summary>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, string> PublicUrls { get; set; } = new(StringComparer.Ordinal);
}

public sealed record HealthLine(string What, bool? Ok, string Note);

/// <summary>One look at what people get: when, and each thing that was looked at. Ok null: couldn't tell.</summary>
public sealed class HealthCheck
{
    public DateTime At { get; set; } = DateTime.Now;
    public List<HealthLine> Lines { get; set; } = new();
    [JsonIgnore] public bool Good => Lines.Count > 0 && Lines.All(l => l.Ok == true);
}

/// <summary>
/// One run of a flow, saved after every step. It keeps its own copy of the flow, so changing the flow never changes what
/// a stopped run goes on with.
/// </summary>
public sealed class FlowRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required FlowPlan Plan { get; init; }
    public string Version { get; set; } = "";
    public string Tag { get; set; } = "";
    /// <summary>The commit the files were built from, when GitHub says so.</summary>
    public string? Commit { get; set; }
    public string? Repo { get; set; }
    public string? BuildUrl { get; set; }
    public DateTime Started { get; set; } = DateTime.Now;
    public DateTime? Finished { get; set; }
    public List<FlowStepRun> Steps { get; set; } = new();
    public List<HealthCheck> Health { get; set; } = new();
    public List<DateTime> RecheckAt { get; set; } = new();
    public bool FilesRemoved { get; set; }

    [JsonIgnore] public bool Done => Steps.Count > 0 && Steps.All(s => s.State is StepState.Done or StepState.Skipped);
    [JsonIgnore] public bool Failed => Steps.Any(s => s.State == StepState.Failed);
    [JsonIgnore] public IEnumerable<FlowFile> Files => Steps.SelectMany(s => s.Added);
    [JsonIgnore] public bool CanRollBack => Steps.Any(s => s.OnGitHub || s.Deliveries.Any(d => (d.Ok || d.MaybePlaced) && !d.AlreadyThere && !d.RolledBack));
    public FlowStepRun For(FlowStep s) => Steps.First(r => r.StepId == s.Id);

    public string Summary => Steps.Any(s => s.Deliveries.Any(d => d.RolledBack)) && !CanRollBack ? "Rolled back" : Done ? "Done" : Failed ? "Stopped, see step" : Steps.Any(s => s.State == StepState.Running) ? "Running" : "Stopped";
}

/// <summary>Flows (flows.json) and their runs (flows\run id\run.json, with the files a run downloaded or made beside it).</summary>
public sealed class FlowStore
{
    public const int RunsKept = 200;
    private readonly object _lock = new();
    private readonly string _file, _runs;
    public List<FlowPlan> Plans { get; }

    public FlowStore(string? root = null)
    {
        root ??= AppPaths.Root;
        _file = Path.Combine(root, "flows.json");
        _runs = Path.Combine(root, "flows");
        Plans = JsonFile.LoadOr(_file, () => new List<FlowPlan>());
    }

    public void Save()
    {
        lock (_lock)
            if (!JsonFile.Exclusive(_file, () => JsonFile.Save(_file, Plans)))
                throw new IOException("The flows couldn't be read when VeraXfer started, so nothing is written over them. Restart VeraXfer.");
    }

    public string FolderOf(FlowRun run) => Path.Combine(_runs, run.Id.ToString("N"));
    public string FilesOf(FlowRun run) => Path.Combine(FolderOf(run), "files");

    public void SaveRun(FlowRun run)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(FolderOf(run));
            /* The run's own lock too: transfer threads add to it while it is written. */
            lock (run) JsonFile.Save(Path.Combine(FolderOf(run), "run.json"), run);
            _known[run.Id] = (run.Plan.Id, run.Started);
        }
    }

    /// <summary>Which flow each run belongs to and when it started, once read: a list of one flow's runs then opens only those.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (Guid Plan, DateTime Started)> _known = new();

    /// <summary>Newest first. A run VeraXfer was closed in the middle of comes back as stopped, never as running.</summary>
    public List<FlowRun> Runs(Guid? plan = null, int most = int.MaxValue)
    {
        if (!Directory.Exists(_runs)) return new();
        var ids = new DirectoryInfo(_runs).EnumerateDirectories().Where(d => d.LinkTarget == null)
            .Select(d => Guid.TryParseExact(d.Name, "N", out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToList();
        var read = new Dictionary<Guid, FlowRun>();
        foreach (var id in ids.Where(i => !_known.ContainsKey(i)))
            if (Run(id) is { } run && (plan == null || run.Plan.Id == plan))
            {
                read[id] = run;
                /* Reading for the first time, no more are held at once than are asked for. */
                if (read.Count > most) read.Remove(read.MinBy(r => r.Value.Started).Key);
            }
        return ids.Where(i => _known.TryGetValue(i, out var k) && (plan == null || k.Plan == plan)).OrderByDescending(i => _known.TryGetValue(i, out var k) ? k.Started : default)
            .Take(most).Select(i => read.GetValueOrDefault(i) ?? Run(i)).OfType<FlowRun>().ToList();
    }

    /// <summary>One run as it is on disk now; null when it isn't there or can't be read.</summary>
    public FlowRun? Run(Guid id)
    {
        if (JsonFile.ReadQuiet<FlowRun>(Path.Combine(_runs, id.ToString("N"), "run.json")) is not { } run || run.Id != id) return null;
        foreach (var s in run.Steps.Where(s => s.State == StepState.Running))
        {
            s.State = StepState.Failed;
            s.Note = "VeraXfer was closed during this step";
        }
        _known[id] = (run.Plan.Id, run.Started);
        return run;
    }

    /// <summary>
    /// Adds a later look to the run as it is on disk now, and nothing else: a look can take minutes, and what was sent or
    /// rolled back meanwhile must not be written over with an older copy.
    /// </summary>
    public void AddHealth(FlowRun run, HealthCheck check)
    {
        static void Add(FlowRun r, HealthCheck c)
        {
            lock (r)
            {
                r.Health.Add(c);
                if (r.Health.Count > 50) r.Health.RemoveAt(1);
                r.RecheckAt.RemoveAll(t => t <= c.At);
            }
        }
        lock (_lock)
        {
            Add(run, check);
            if (JsonFile.ReadQuiet<FlowRun>(Path.Combine(FolderOf(run), "run.json")) is not { } now) return;
            Add(now, check);
            SaveRun(now);
        }
    }

    /// <summary>
    /// Disk space: only the newest run of a flow, and runs that can still go on, keep the files they downloaded or made. The
    /// record stays. Files taken from your own folders are never touched: only what is inside the run's own folder.
    /// </summary>
    public void Tidy(Guid plan)
    {
        var runs = Runs(plan);
        foreach (var run in runs.Skip(1).Where(r => r.Done && !r.FilesRemoved))
        {
            RemoveFiles(run);
            run.FilesRemoved = true;
            SaveRun(run);
        }
        foreach (var old in runs.Skip(RunsKept)) Delete(old);
    }

    private void RemoveFiles(FlowRun run) => Empty(new DirectoryInfo(FilesOf(run)), 0);

    public void Delete(FlowRun run)
    {
        _known.TryRemove(run.Id, out _);
        RemoveFiles(run);
        var dir = FolderOf(run);
        foreach (var name in new[] { "run.json", "run.json.bak" })
            if (File.Exists(Path.Combine(dir, name))) File.Delete(Path.Combine(dir, name));
        if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
    }

    /// <summary>File by file, never through a link.</summary>
    private static void Empty(DirectoryInfo dir, int depth)
    {
        if (!dir.Exists || dir.LinkTarget != null || depth > 64) return;
        try
        {
            foreach (var f in dir.EnumerateFiles()) f.Delete();
            foreach (var d in dir.EnumerateDirectories())
                if (d.LinkTarget != null) d.Delete();
                else Empty(d, depth + 1);
            dir.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use: next time */ }
    }

    // ---- .vxflow files ------------------------------------------------------------------------------

    public const string Format = "veraxfer-flow-1";
    public const int MaxBytes = 500_000;

    private sealed class Shared
    {
        public string? Format { get; set; }
        public string? Name { get; set; }
        public bool Recheck { get; set; }
        public List<FlowStep> Steps { get; set; } = new();
    }

    /// <summary>
    /// The flow as a file to share. No passwords, tokens or server details: servers go by name only. Folders of this PC are
    /// left out, and so is anything after "?" in an address (keys live there).
    /// </summary>
    public static string Export(FlowPlan plan)
    {
        var copy = plan.Copy();
        foreach (var s in copy.Steps)
        {
            foreach (var f in s.Block.Fields.Where(f => f.Kind is FieldKind.Folder or FieldKind.PathOrFolder or FieldKind.RemoteFolder)) s.With.Remove(f.Key);
            foreach (var key in new[] { "url", "files", "pages" })
                if (s.Kind is FlowKind.Download or FlowKind.PublicCheck && s.With.TryGetValue(key, out var v))
                    s.With[key] = string.Join("\n", FlowPlan.Lines(v).Select(CutKeys));
        }
        return JsonSerializer.Serialize(new Shared { Format = Format, Name = copy.Name, Recheck = copy.Recheck, Steps = copy.Steps }, JsonFile.Options);
    }

    private static string CutKeys(string line)
    {
        var (url, must) = FlowPlan.PageRule(line);
        var cut = url.IndexOfAny(new[] { '?', '#' });
        return (cut < 0 ? url : url[..cut]) + (must == null ? "" : " | " + must);
    }

    /// <summary>
    /// Reads a shared flow. Only known steps and settings are taken. Its servers and folders, here and there, are cleared even when a name
    /// exists here: a flow from somebody else never decides where your files go.
    /// </summary>
    public static FlowPlan Import(string json, List<string> notes)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxBytes) throw new InvalidDataException("The file is too large to be a flow.");
        Shared? shared;
        try { shared = JsonSerializer.Deserialize<Shared>(json, new JsonSerializerOptions(JsonFile.Options) { PropertyNameCaseInsensitive = true, MaxDepth = 12 }); }
        catch (JsonException ex) { throw new InvalidDataException("Not a flow file, or it has a step this version doesn't know.", ex); }
        if (shared?.Format != Format || shared.Steps == null) throw new InvalidDataException("Not a VeraXfer flow file.");
        if (shared.Steps.Count > FlowPlan.MaxSteps) throw new InvalidDataException($"A flow has at most {FlowPlan.MaxSteps} steps.");
        var name = new string((shared.Name ?? "").Where(c => !char.IsControl(c)).Take(80).ToArray()).Trim();
        var plan = new FlowPlan { Name = name.Length == 0 ? "Imported flow" : name, Recheck = shared.Recheck };
        foreach (var from in shared.Steps)
        {
            if (from == null || !Enum.IsDefined(from.Kind)) throw new InvalidDataException("The file has a step this version doesn't know.");
            var s = new FlowStep { Kind = from.Kind, On = from.On };
            foreach (var f in s.Block.Fields)
            {
                if (from.With == null || !from.With.TryGetValue(f.Key, out var v) || string.IsNullOrWhiteSpace(v)) continue;
                if (f.Kind is FieldKind.Servers or FieldKind.Server) { notes.Add($"{s.Block.Name}: choose your own server (the file says {Printable(v)})."); continue; }
                if (f.Kind is FieldKind.Folder or FieldKind.PathOrFolder) { notes.Add($"{s.Block.Name}: choose your own folder."); continue; }
                if (f.Kind == FieldKind.RemoteFolder) { notes.Add($"{s.Block.Name}: the file names a folder on the server ({Printable(v)}). Left empty: the server's own."); continue; }
                /* Moving pages away on your server is yours to turn on. */
                if (s.Kind == FlowKind.Website && f.Key == "remove") { notes.Add($"{s.Block.Name}: \"{f.Label}\" is off."); continue; }
                if (v.Length > 10_000) throw new InvalidDataException($"{s.Block.Name}: {f.Label} is too long.");
                s.With[f.Key] = v;
            }
            plan.Steps.Add(s);
        }
        return plan;
    }

    private static string Printable(string v) => new(v.Take(80).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
}
