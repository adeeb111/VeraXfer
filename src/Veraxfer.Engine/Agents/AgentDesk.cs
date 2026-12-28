using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Terminal;

namespace Veraxfer.Engine.Agents;

/// <summary>How far other programs (AI apps, agents, Ask) may go: chosen in Settings, off until you choose.</summary>
public enum AgentLevel { Off, Look, Act }

/// <summary>What you allowed other programs to do. Stored in settings; nothing here is a secret.</summary>
public sealed class AgentAccess
{
    public AgentLevel Level { get; set; } = AgentLevel.Off;
    /// <summary>Each download or transfer an agent starts waits for your yes in VeraXfer's window.</summary>
    public bool AskFirst { get; set; } = true;
}

/// <summary>One thing an agent asks VeraXfer to do, as it is shown to you before it happens.</summary>
public sealed record AgentAction(string Tool, string What);

/// <summary>A tool as an agent sees it.</summary>
public sealed record AgentTool(string Name, string Description, AgentLevel Needs, JsonObject Input);

/// <summary>What a call gave back: text for the agent, and whether it worked.</summary>
public sealed record AgentResult(bool Ok, string Text)
{
    public static AgentResult Fail(string why) => new(false, why);
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    public static AgentResult Json(JsonNode node) => new(true, node.ToJsonString(Indented));
}

/// <summary>Refused before anything happened, in words for the agent.</summary>
public sealed class AgentRefusedException(string message) : Exception(message);

/// <summary>
/// The actions other programs may use: the MCP helper for AI apps and agents, and Ask. Every call is checked here, whoever
/// makes it: the level you chose, then the action's own rules (downloads only into the download folder, files sent only
/// from folders you allowed and only to servers you added). Files move only through <see cref="JobManager"/>, so an agent's
/// transfers are rows in your Transfers list like your own, with the same checks.
/// </summary>
public sealed class AgentDesk
{
    private readonly JobManager _manager;
    private readonly Func<Func<object?>, Task<object?>> _onAppThread;
    private readonly Func<AgentAction, CancellationToken, Task<bool>> _approve;
    private readonly AgentAccess? _fixed;
    /// <summary>Null: every tool. Otherwise only these, and every change asks (Ask).</summary>
    private readonly IReadOnlySet<string>? _only;

    /// <param name="manager">The engine.</param>
    /// <param name="onAppThread">Runs a step where the window runs its own (the engine is used from one thread).</param>
    /// <param name="approve">Asks you; false when you say no or don't answer.</param>
    /// <param name="access">Fixed access (VeraXfer's own Terminal); null: Settings, for AI apps.</param>
    public AgentDesk(JobManager manager, Func<Func<object?>, Task<object?>> onAppThread, Func<AgentAction, CancellationToken, Task<bool>> approve, AgentAccess? access = null)
        => (_manager, _onAppThread, _approve, _fixed) = (manager, onAppThread, approve, access);

    private AgentDesk(JobManager manager, Func<Func<object?>, Task<object?>> onAppThread, Func<AgentAction, CancellationToken, Task<bool>> approve, AgentAccess access, IReadOnlySet<string> only)
        : this(manager, onAppThread, approve, access) => _only = only;

    /// <summary>What Ask's page may call: a start, pause and resume. Nothing else, whatever the page asks.</summary>
    public static readonly IReadOnlySet<string> AskCalls = new HashSet<string>(StringComparer.Ordinal) { "download", "send", "fetch", "pause", "resume" };

    /// <summary>
    /// The desk for Ask: you are the one asking, so it may act whatever Settings say, but only with <see cref="AskCalls"/>, and
    /// each of them, a pause too, waits for your yes on Ask's own strip: the page can't change anything by itself.
    /// </summary>
    public static AgentDesk ForAsk(JobManager manager, Func<Func<object?>, Task<object?>> onAppThread, Func<AgentAction, CancellationToken, Task<bool>> approve) =>
        new(manager, onAppThread, approve, new AgentAccess { Level = AgentLevel.Act, AskFirst = true }, AskCalls);

    /// <summary>The most a transfer list or history answer holds.</summary>
    public const int MostListed = 100;
    /// <summary>The longest <c>wait</c> holds a call.</summary>
    public const int LongestWaitSeconds = 300;

    private AgentAccess Access => _fixed ?? _manager.Settings.Agents;

    private static JsonObject Props(params (string Name, string Type, string About)[] p)
    {
        var props = new JsonObject();
        foreach (var (name, type, about) in p) props[name] = new JsonObject { ["type"] = type, ["description"] = about };
        return props;
    }
    private static JsonObject Schema(string[] required, params (string Name, string Type, string About)[] p)
    {
        var o = new JsonObject { ["type"] = "object", ["properties"] = Props(p) };
        if (required.Length > 0) o["required"] = new JsonArray(required.Select(r => (JsonNode?)r).ToArray());
        return o;
    }

    public static readonly IReadOnlyList<AgentTool> Tools = new AgentTool[]
    {
        new("list_transfers", "The transfers in VeraXfer's list, newest first: id, file, kind (download, upload, fetch), state, bytes done and total, where the file is, whether its SHA-256 was checked, and each server it goes to. Instant.",
            AgentLevel.Look, Schema(Array.Empty<string>(), ("limit", "integer", $"At most this many (default 20, at most {MostListed})"))),
        new("transfer", "One transfer in detail, by id from list_transfers or from download, send or fetch.",
            AgentLevel.Look, Schema(new[] { "id" }, ("id", "string", "The transfer's id"))),
        new("wait", $"Waits until a transfer is finished, failed or paused, or the time is up (at most {LongestWaitSeconds} s), then gives it as transfer does.",
            AgentLevel.Look, Schema(new[] { "id" }, ("id", "string", "The transfer's id"), ("seconds", "integer", $"How long to wait at most (default 60, at most {LongestWaitSeconds})"))),
        new("list_servers", "The servers you added to VeraXfer (SFTP, SCP, FTPS, your other PCs): name, kind, address and folder. Files are sent to them by name. No passwords.",
            AgentLevel.Look, Schema(Array.Empty<string>())),
        new("history", "Finished transfers from VeraXfer's history, newest first: file, source, when, size, result, SHA-256 and where it was delivered.",
            AgentLevel.Look, Schema(Array.Empty<string>(), ("limit", "integer", $"At most this many (default 20, at most {MostListed})"), ("since", "string", "Only those finished at or after this time, ISO 8601 such as 2026-12-01T00:00:00Z (optional)"))),
        new("download", "ACTS: downloads a file from an http(s) address into VeraXfer's download folder, with resume and several connections. With sha256 the file is kept only if it matches. Gives the transfer's id; follow it with wait. VeraXfer may ask the person first.",
            AgentLevel.Act, Schema(new[] { "url" }, ("url", "string", "http or https address of the file"), ("sha256", "string", "The file's SHA-256, 64 hex characters (optional)"), ("name", "string", "File name to save as (optional; a name only, no folder)"), ("servers", "array", "Server names from list_servers: after the download (and its SHA-256 check), the file is delivered there, checked on the server, and the copy it replaces kept as a backup if that server keeps backups (optional)"))),
        new("send", "ACTS: sends a file on this PC to one or more servers from list_servers, checked on the server afterwards. The file must be in VeraXfer's download folder (download puts files there). Gives the transfer's id. VeraXfer may ask the person first.",
            AgentLevel.Act, Schema(new[] { "file", "servers" }, ("file", "string", "Full path of the file"), ("servers", "array", "Server names from list_servers"), ("name", "string", "Name to give it on the servers (optional)"))),
        new("fetch", "ACTS: copies a file from a server in list_servers into VeraXfer's download folder. Gives the transfer's id. VeraXfer may ask the person first.",
            AgentLevel.Act, Schema(new[] { "server", "path" }, ("server", "string", "Server name from list_servers"), ("path", "string", "The file's path on that server"))),
        new("pause", "ACTS: pauses a transfer; it keeps what it has and can go on later.",
            AgentLevel.Act, Schema(new[] { "id" }, ("id", "string", "The transfer's id"))),
        new("resume", "ACTS: continues a paused or failed transfer from where it stopped.",
            AgentLevel.Act, Schema(new[] { "id" }, ("id", "string", "The transfer's id"))),
        new("diagnose", "Why transfers are slow or failed: for each running transfer its speed now and on average, connections, what the line can carry, how much the disk holds it back, resume, retries and VeraXfer's verdict (with how sure it is); the last failed ones with their error; the speed limit.",
            AgentLevel.Look, Schema(Array.Empty<string>())),
        new("verify", "The SHA-256 and size of a file in VeraXfer's download folder; with sha256, whether it matches.",
            AgentLevel.Look, Schema(new[] { "file" }, ("file", "string", "Full path of the file"), ("sha256", "string", "The SHA-256 it should have, 64 hex characters (optional)"))),
        new("cancel", "ACTS: stops a transfer and takes it off the list. An unfinished download's partial file goes too; a finished file is never touched. VeraXfer may ask the person first.",
            AgentLevel.Act, Schema(new[] { "id" }, ("id", "string", "The transfer's id"))),
        new("unfinished", "Everything not finished yet, also from before a restart or started by another agent: for each server whether it is done and checked, how many bytes are left, why it stopped and what it needs (Network, SignIn, ServerApproval, Space, FileChanged, YouToLook), and whether the file here changed. Start here to take over a delivery; retry_failed goes on with it.",
            AgentLevel.Look, Schema(Array.Empty<string>())),
        new("check_again", "ACTS: looks at a finished or partly finished delivery again: signs in to each server that got it and compares the SHA-256 of what is there now with what was sent. Changes nothing there. Takes the id from history or list_transfers. VeraXfer may ask the person first.",
            AgentLevel.Act, Schema(new[] { "id" }, ("id", "string", "The delivery's id"))),
        new("retry_failed", "ACTS: continues every transfer that failed or reached only some of its servers, from where it stopped. Servers that have the file are not sent it again. Gives them. VeraXfer may ask the person first.",
            AgentLevel.Act, Schema(Array.Empty<string>())),
        new("speed_limit", "ACTS: sets how fast VeraXfer downloads, in megabits per second, so the rest of the line stays free; 0 for no limit. Gives the limit now.",
            AgentLevel.Act, Schema(new[] { "mbps" }, ("mbps", "number", "Megabits per second, 0 for no limit"))),
    };

    /// <summary>The tools this level allows: an agent isn't shown what it may not use.</summary>
    public IReadOnlyList<AgentTool> Allowed() => Tools.Where(t => Access.Level >= t.Needs && (_only == null || _only.Contains(t.Name))).ToList();

    /// <summary>One call. Never throws for anything the agent sent: a refusal or failure comes back as text.</summary>
    public async Task<AgentResult> CallAsync(string tool, JsonElement args, CancellationToken ct)
    {
        var t = Tools.FirstOrDefault(x => x.Name == tool);
        if (t == null) return AgentResult.Fail($"VeraXfer has no tool '{tool}'.");
        if (_only != null && !_only.Contains(tool)) return AgentResult.Fail($"Ask doesn't use '{tool}'.");
        if (Access.Level == AgentLevel.Off) return AgentResult.Fail("AI apps are turned off in VeraXfer. The person can turn them on in Settings, under AI apps and agents.");
        if (Access.Level < t.Needs) return AgentResult.Fail($"VeraXfer lets AI apps look only. To let them {tool}, the person chooses 'Look and act' in Settings, under AI apps and agents.");
        if (args.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null)) return AgentResult.Fail("The arguments must be an object.");
        try
        {
            return tool switch
            {
                "list_transfers" => await App(() => ListTransfers(Int(args, "limit", 20, 1, MostListed))),
                "transfer" => await App(() => Describe(Find(args))),
                "wait" => await WaitAsync(args, ct),
                "list_servers" => await App(ListServers),
                "history" => await App(() => History(Int(args, "limit", 20, 1, MostListed), Since(args))),
                "download" => await DownloadAsync(args, ct),
                "send" => await SendAsync(args, ct),
                "fetch" => await FetchAsync(args, ct),
                "pause" => await ChangeAsync(args, pause: true, ct),
                "resume" => await ChangeAsync(args, pause: false, ct),
                "diagnose" => await App(() => Measure(_manager)),
                "verify" => await VerifyAsync(args, ct),
                "cancel" => await CancelAsync(args, ct),
                "retry_failed" => await RetryFailedAsync(ct),
                "unfinished" => await App(Unfinished),
                "check_again" => await CheckAgainAsync(args, ct),
                "speed_limit" => await LimitAsync(args, ct),
                _ => AgentResult.Fail($"VeraXfer has no tool '{tool}'."),
            };
        }
        catch (AgentRefusedException ex) { return AgentResult.Fail(ex.Message); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return AgentResult.Fail("stopped"); }
        /* Never throws for the caller: an error after the yes (a path refused by the engine, a store that couldn't be written)
           comes back as text, so AppDoor, the Terminal and Ask always get an answer. */
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException or FormatException or JsonException)
        {
            return AgentResult.Fail("VeraXfer couldn't do it: " + ex.Message);
        }
    }

    private async Task<AgentResult> App(Func<JsonNode> read) => AgentResult.Json((JsonNode)(await _onAppThread(() => read()))!);

    // ---- reading -------------------------------------------------------------------------------------------------------

    private static string? Str(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString()
            : throw new AgentRefusedException($"'{name}' must be text.") : null;

    private static int Int(JsonElement a, string name, int fallback, int min, int max)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n)) throw new AgentRefusedException($"'{name}' must be a whole number.");
        return Math.Clamp(n, min, max);
    }

    private static string Need(JsonElement a, string name) =>
        Str(a, name) is { Length: > 0 } s ? s : throw new AgentRefusedException($"'{name}' is missing.");

    private TransferJob Find(JsonElement a)
    {
        var id = Need(a, "id");
        if (!Guid.TryParse(id, out var g)) throw new AgentRefusedException($"'{id}' isn't a transfer id. list_transfers gives them.");
        return _manager.Jobs.FirstOrDefault(j => j.Id == g && !j.Removed && !j.DryRun)
               ?? throw new AgentRefusedException("No transfer with that id is in VeraXfer's list now. history has finished ones.");
    }

    private static string Kind(TransferJob j) => j.Kind switch { JobKind.Download => "download", JobKind.Upload => "upload", JobKind.RemoteFetch => "fetch", _ => j.Kind.ToString().ToLowerInvariant() };

    private static JsonObject Describe(TransferJob j)
    {
        var o = new JsonObject
        {
            ["id"] = j.Id.ToString(), ["file"] = j.DisplayName, ["kind"] = Kind(j), ["state"] = j.State.ToString(),
            ["bytes_done"] = j.State == JobState.Completed && j.TotalBytes is { } all ? all : j.ProgressBytes, ["bytes_total"] = j.TotalBytes, ["added"] = j.Added.ToString("o"),
        };
        if (j.Request?.Url is { } url) o["source"] = TransferRecord.Redact(url);
        if (j.RemoteSource != null) o["source"] = $"{j.RemoteSourceProfile?.Name}:{j.RemoteSource}";
        if (j.LocalPath != null) o["path"] = j.LocalPath;
        if (j.LocalSha256 != null) o["sha256"] = j.LocalSha256;
        if (j.Verification != null) o["checked"] = j.Verification.State.ToString();
        if (j.Error != null) o["error"] = j.Error;
        if (j.PausedFor != null) o["paused_for"] = j.PausedFor;
        if (j.FinishedAt is { } f) o["finished"] = f.ToString("o");
        if (j.Deliveries.Count > 0)
            o["servers"] = new JsonArray(j.Deliveries.Select(d => (JsonNode?)new JsonObject
            {
                ["server"] = d.Destination.Name, ["step"] = d.Step.ToString(), ["done"] = d.Succeeded,
                ["remote_path"] = d.RemotePath, ["message"] = d.Message.Length > 0 ? d.Message : null,
                ["checked"] = d.Check.ToString(), ["attempts"] = d.Attempts, ["needs"] = d.Needs == DeliveryNeed.Nothing ? null : d.Needs.ToString(),
                ["bytes_left"] = d.Succeeded ? 0 : Size(j) is { } size ? Math.Max(0, size - d.BytesSent) : null,
            }).ToArray());
        return o;
    }

    private static long? Size(TransferJob j)
    {
        try { return j.LocalPath != null && new FileInfo(j.LocalPath) is { Exists: true } f ? f.Length : j.TotalBytes; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return j.TotalBytes; }
    }

    private JsonNode Unfinished() =>
        new JsonArray(_manager.Jobs.Where(j => !j.Removed && !j.DryRun && j.State != JobState.Completed).OrderBy(j => j.Added).Take(MostListed).Select(j =>
        {
            var o = Describe(j);
            /* By its size here; its SHA-256 is worked out again before anything more is sent, and a changed file is refused. */
            if (j.Kind == JobKind.Upload && j.LocalPath != null)
                o["file_here"] = !File.Exists(j.LocalPath) ? "missing" : j.State == JobState.VerificationFailed || j.TotalBytes is { } was && Size(j) != was ? "changed" : "there";
            return (JsonNode?)o;
        }).ToArray());

    private async Task<AgentResult> CheckAgainAsync(JsonElement a, CancellationToken ct)
    {
        var id = Need(a, "id");
        if (!Guid.TryParse(id, out var g)) throw new AgentRefusedException($"'{id}' isn't a delivery's id. history and list_transfers give them.");
        var record = _manager.History.All.FirstOrDefault(r => r.Id == g) ?? throw new AgentRefusedException("No delivery with that id is in VeraXfer's history.");
        var got = record.Deliveries.Where(d => !d.Outcome.StartsWith("Failed", StringComparison.Ordinal) && d.RemotePath.Length > 0).ToList();
        if (record.Sha256 is not { } sha || got.Count == 0) throw new AgentRefusedException("No server got that one, so there is nothing to look at.");
        if (_manager.TargetFactory is not { } connect) throw new AgentRefusedException("VeraXfer can't reach servers here.");
        await AllowAsync(new AgentAction("check_again", $"Look at {record.FileName} again on {string.Join(", ", got.Select(d => d.Destination))}"), ct);
        var known = (List<DestinationProfile?>)(await _onAppThread(() => got.Select(d => _manager.Destination(d.Destination)).ToList()))!;
        using var gate = new SemaphoreSlim(4);
        var now = await Task.WhenAll(got.Select(async (d, i) =>
        {
            if (known[i] is not { } server) return new FleetCheckResult(d.Destination, d.RemotePath, FleetState.Error, null, "This server is no longer in VeraXfer.");
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { return (await FleetCheck.RunAsync(new[] { server }, connect, d.RemotePath, sha, null, 1, null, ct).ConfigureAwait(false))[0]; }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
        return AgentResult.Json(new JsonObject
        {
            ["id"] = record.Id.ToString(), ["file"] = record.FileName, ["sha256"] = sha, ["looked"] = DateTime.UtcNow.ToString("o"),
            ["all_same"] = now.All(r => r.State == FleetState.Same),
            ["servers"] = new JsonArray(now.Select(r => (JsonNode?)new JsonObject { ["server"] = r.Device, ["remote_path"] = r.Path, ["now"] = r.State.ToString(), ["sha256"] = r.Hash, ["note"] = r.Note }).ToArray()),
        });
    }

    private JsonNode ListTransfers(int limit) =>
        new JsonArray(_manager.Jobs.Where(j => !j.Removed && !j.DryRun).OrderByDescending(j => j.Added).Take(limit).Select(j => (JsonNode?)Describe(j)).ToArray());

    private JsonNode ListServers() =>
        new JsonArray(_manager.Settings.Destinations.Select(d => (JsonNode?)new JsonObject
        {
            ["name"] = d.Name, ["kind"] = d.ViaPc != null ? $"{d.Protocol} through {d.ViaPcName ?? "another PC"}" : d.Protocol.ToString(),
            ["address"] = $"{d.Host}:{d.Port}", ["folder"] = d.RemoteFolder,
        }).ToArray());

    private static DateTimeOffset? Since(JsonElement a) =>
        Str(a, "since") is not { } s ? null
        : DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t
        : throw new AgentRefusedException("'since' must be a time such as 2026-12-01T00:00:00Z.");

    /* Named fields only: a delivery's after-command and what it printed stay in VeraXfer, never shown to a program that may only look. */
    private JsonNode History(int limit, DateTimeOffset? since) =>
        new JsonArray(_manager.History.All.Where(r => since == null || new DateTimeOffset(r.Finished) >= since).OrderByDescending(r => r.Finished).Take(limit).Select(r => (JsonNode?)new JsonObject
        {
            ["id"] = r.Id.ToString(), ["file"] = r.FileName, ["source"] = r.Source, ["finished"] = r.Finished.ToString("o"), ["size"] = r.Size,
            ["result"] = r.State, ["checked"] = r.Verification, ["sha256"] = r.Sha256, ["path"] = r.LocalPath, ["error"] = r.Error,
            ["delivered_to"] = new JsonArray(r.Deliveries.Select(d => (JsonNode?)new JsonObject
            {
                ["server"] = d.Destination, ["remote_path"] = d.RemotePath, ["outcome"] = d.Outcome, ["checked"] = d.Verification,
                ["backup"] = d.BackupPath, ["protocol"] = d.Protocol, ["attempts"] = d.Attempts, ["at"] = d.At.ToString("o"),
            }).ToArray()),
        }).ToArray());

    private async Task<AgentResult> WaitAsync(JsonElement a, CancellationToken ct)
    {
        var seconds = Int(a, "seconds", 60, 1, LongestWaitSeconds);
        var job = (TransferJob)(await _onAppThread(() => Find(a)))!;
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until && job.State is JobState.Queued or JobState.Running or JobState.Delivering && !job.Removed)
            await Task.Delay(500, ct).ConfigureAwait(false);
        return await App(() => Describe(job));
    }

    // ---- acting --------------------------------------------------------------------------------------------------------

    /// <summary>Asks you when you chose to be asked. A no is the agent's answer, not an error of VeraXfer's.</summary>
    private async Task AllowAsync(AgentAction action, CancellationToken ct)
    {
        if (!Access.AskFirst) return;
        if (!await _approve(action, ct).ConfigureAwait(false))
            throw new AgentRefusedException(VxCommands.DeclinedText + " (said no, or didn't answer within a minute).");
    }

    /// <summary>The folders files may be sent from (the download folder), each as a full path.</summary>
    private IReadOnlyList<string> SendFolders() =>
        new[] { _manager.Settings.DefaultFolder }.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f))).ToList();

    /// <summary>A file an agent may send: a full path to a file that exists, inside an allowed folder, with no link on the way.</summary>
    public string CheckSendable(string file)
    {
        if (file.Length > 1024 || file.Any(char.IsControl) || !Path.IsPathFullyQualified(file))
            throw new AgentRefusedException("'file' must be a full path, such as C:\\Users\\me\\Downloads\\report.pdf.");
        var full = Path.GetFullPath(file);
        var inside = SendFolders().FirstOrDefault(f => full.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        if (inside == null)
            throw new AgentRefusedException($"VeraXfer sends files only from its download folder, {string.Join(" or ", SendFolders())}. The person can move the file there, or send it from VeraXfer.");
        if (!File.Exists(full)) throw new AgentRefusedException("There is no such file.");
        for (var p = full; p.Length > inside.Length; p = Path.GetDirectoryName(p)!)
            if (LocalFiles.IsLink(p)) throw new AgentRefusedException("That path goes through a link; VeraXfer doesn't send files reached through links.");
        return full;
    }

    private async Task<AgentResult> DownloadAsync(JsonElement a, CancellationToken ct)
    {
        var text = Need(a, "url");
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length > 0)
            throw new AgentRefusedException("'url' must be an http or https address, with no name or password in it.");
        var sha = Str(a, "sha256")?.Trim();
        if (sha != null && (sha.Length != 64 || !sha.All(Uri.IsHexDigit))) throw new AgentRefusedException("'sha256' must be 64 hex characters.");
        var name = Str(a, "name");
        if (name != null && (name.Length == 0 || SegmentedDownloader.SafeName(name) != name))
            throw new AgentRefusedException("'name' must be a plain file name, with no folder and no characters Windows refuses.");
        var folder = _manager.Settings.DefaultFolder;
        List<string>? deliver = null;
        if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("servers", out var sv) && sv.ValueKind != JsonValueKind.Null)
        {
            if (sv.ValueKind != JsonValueKind.Array || sv.GetArrayLength() is 0 or > 50) throw new AgentRefusedException("'servers' must be a list of 1 to 50 server names from list_servers.");
            var asked = sv.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : throw new AgentRefusedException("Each server must be a name.")).ToList();
            if (sha == null) throw new AgentRefusedException("Delivering to servers needs the file's 'sha256': nothing reaches a server unless the download matched it.");
            deliver = (List<string>)(await _onAppThread(() => asked.Select(n => _manager.Destination(n)?.Name
                ?? throw new AgentRefusedException($"VeraXfer has no server '{n}'. list_servers gives their names.")).Distinct().ToList()))!;
        }
        var then = deliver != null ? $", then deliver it to {string.Join(", ", deliver)}" : "";
        await AllowAsync(new AgentAction("download", $"Download {url.AbsoluteUri}{(name != null ? $" as {name}" : "")} into {folder}{(sha != null ? ", kept only if its SHA-256 matches" : "")}{then}"), ct);
        var job = (TransferJob)(await _onAppThread(() => _manager.AddDownload(new DownloadRequest
        {
            Url = url, OutputFolder = folder, FileName = name, ExpectedSha256 = sha?.ToLowerInvariant(), RequireSha256 = sha != null,
            DeliverTo = deliver, AsAsked = true,
        })))!;
        return await App(() => Describe(job));
    }

    private async Task<AgentResult> SendAsync(JsonElement a, CancellationToken ct)
    {
        var file = CheckSendable(Need(a, "file"));
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("servers", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            throw new AgentRefusedException("'servers' must be a list of server names from list_servers.");
        if (list.GetArrayLength() > 50) throw new AgentRefusedException("At most 50 servers at once.");
        var names = list.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : throw new AgentRefusedException("Each server must be a name.")).ToList();
        var servers = (List<DestinationProfile>)(await _onAppThread(() => names.Select(n => _manager.Destination(n)
            ?? throw new AgentRefusedException($"VeraXfer has no server '{n}'. list_servers gives their names.")).Distinct().ToList()))!;
        var name = Str(a, "name");
        if (name != null)
        {
            try { RemotePath.CheckText(name, "file name"); }
            catch (ArgumentException) { throw new AgentRefusedException("'name' must be a plain file name."); }
            if (name.Contains('/') || name.Contains('\\') || name is "." or "..") throw new AgentRefusedException("'name' must be a plain file name.");
        }
        await AllowAsync(new AgentAction("send", $"Send {file}{(name != null ? $" as {name}" : "")} to {string.Join(", ", servers.Select(s => s.Name))}"), ct);
        var job = (TransferJob)(await _onAppThread(() => _manager.AddUpload(file, servers, remoteName: name)))!;
        return await App(() => Describe(job));
    }

    private async Task<AgentResult> FetchAsync(JsonElement a, CancellationToken ct)
    {
        var path = Need(a, "path");
        if (path.Length > 1024 || path.Any(char.IsControl)) throw new AgentRefusedException("'path' isn't a path VeraXfer can use.");
        var serverName = Need(a, "server");
        var server = (DestinationProfile)(await _onAppThread(() => _manager.Destination(serverName)
            ?? throw new AgentRefusedException($"VeraXfer has no server '{serverName}'. list_servers gives their names.")))!;
        var folder = _manager.Settings.DefaultFolder;
        await AllowAsync(new AgentAction("fetch", $"Copy {path} from {server.Name} into {folder}"), ct);
        var job = (TransferJob)(await _onAppThread(() => _manager.AddRemoteFetch(server, path, folder)))!;
        return await App(() => Describe(job));
    }

    private async Task<AgentResult> ChangeAsync(JsonElement a, bool pause, CancellationToken ct)
    {
        var job = (TransferJob)(await _onAppThread(() => Find(a)))!;
        /* Pausing takes nothing anywhere, so it needs no yes (but Ask asks for every change); continuing does what the transfer did before, so it asks. */
        if (pause && _only != null) await AllowAsync(new AgentAction("pause", $"Pause {Kind(job)} of {job.DisplayName}"), ct);
        if (!pause) await AllowAsync(new AgentAction("resume", $"Continue {Kind(job)} of {job.DisplayName}"), ct);
        return await App(() =>
        {
            if (pause) _manager.Pause(job); else _manager.Resume(job);
            return Describe(job);
        });
    }

    /// <summary>What is running and how fast, what failed and why, and the speed limit (Ask measures with it too).</summary>
    public static JsonObject Measure(JobManager manager)
    {
        var list = new JsonArray();
        foreach (var j in manager.Jobs.Where(j => !j.Removed && !j.DryRun && j.State is JobState.Running or JobState.Delivering).Take(10))
        {
            var d = j.Downloader;
            var v = j.CurrentVerdict();
            list.Add(new JsonObject
            {
                ["id"] = j.Id.ToString(), ["file"] = j.DisplayName, ["state"] = j.State.ToString(), ["done"] = j.ProgressBytes, ["total"] = j.TotalBytes,
                ["bps"] = d?.Speed.Current, ["avg"] = d?.AverageBytesPerSecond, ["connections"] = d?.ActiveWorkers,
                ["linkBps"] = d?.LinkCapacityBytesPerSecond, ["disk"] = d?.DiskShare, ["resume"] = d?.CanResume,
                ["retries"] = j.AutoRetries, ["verdict"] = v?.Text, ["sure"] = v?.Confidence.ToString(),
            });
        }
        var failed = manager.Jobs.Where(j => !j.Removed && j.State is JobState.Failed or JobState.VerificationFailed or JobState.PartlyDelivered)
            .OrderByDescending(j => j.Added).Take(3).Select(j => (JsonNode?)new JsonObject { ["id"] = j.Id.ToString(), ["file"] = j.DisplayName, ["error"] = j.Error ?? string.Join("; ", j.Deliveries.Where(d => d.Step == DeliveryStep.Failed).Select(d => $"{d.Destination.Name}: {d.Message}")) }).ToArray();
        /* the limit that applies: yours, or polite mode's lower one while it holds back */
        var yours = manager.Limiter.LimitMbps is { } mbps ? mbps * 1_000_000 / 8 : (double?)null;
        var polite = manager.Limiter.CeilingBytesPerSecond;
        var limit = yours is { } y && polite is { } p ? Math.Min(y, p) : yours ?? polite;
        return new JsonObject { ["running"] = list, ["failed"] = new JsonArray(failed), ["limit"] = limit };
    }

    private async Task<AgentResult> VerifyAsync(JsonElement a, CancellationToken ct)
    {
        var file = CheckSendable(Need(a, "file"));
        var want = Str(a, "sha256")?.Trim().ToLowerInvariant();
        if (want != null && (want.Length != 64 || !want.All(Uri.IsHexDigit))) throw new AgentRefusedException("'sha256' must be 64 hex characters.");
        string sha;
        long size;
        try
        {
            await using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
            size = f.Length;
            sha = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(f, ct).ConfigureAwait(false)).ToLowerInvariant();
        }
        catch (IOException ex) { throw new AgentRefusedException("VeraXfer couldn't read it: " + ex.Message); }
        catch (UnauthorizedAccessException) { throw new AgentRefusedException("VeraXfer may not read that file."); }
        var o = new JsonObject { ["file"] = file, ["size"] = size, ["sha256"] = sha };
        if (want != null) o["matches"] = sha == want;
        return AgentResult.Json(o);
    }

    private async Task<AgentResult> CancelAsync(JsonElement a, CancellationToken ct)
    {
        var job = (TransferJob)(await _onAppThread(() => Find(a)))!;
        await AllowAsync(new AgentAction("cancel", $"Stop {Kind(job)} of {job.DisplayName} and take it off the list"), ct);
        return await App(() =>
        {
            _manager.Remove(job);
            return new JsonObject { ["id"] = job.Id.ToString(), ["file"] = job.DisplayName, ["removed"] = true };
        });
    }

    private async Task<AgentResult> RetryFailedAsync(CancellationToken ct)
    {
        var failed = (List<TransferJob>)(await _onAppThread(() => _manager.Jobs.Where(j => !j.Removed && !j.DryRun && j.State is JobState.Failed or JobState.PartlyDelivered).ToList()))!;
        if (failed.Count == 0) return AgentResult.Json(new JsonArray());
        await AllowAsync(new AgentAction("retry_failed", $"Continue {failed.Count} failed transfer{(failed.Count == 1 ? "" : "s")}: {string.Join(", ", failed.Take(5).Select(j => j.DisplayName))}{(failed.Count > 5 ? ", …" : "")}"), ct);
        return await App(() =>
        {
            foreach (var j in failed) if (!j.Removed) _manager.Resume(j);
            return new JsonArray(failed.Select(j => (JsonNode?)Describe(j)).ToArray());
        });
    }

    /* slowing down takes nothing anywhere, so, like pause, it needs no yes (but Ask asks for every change) */
    private async Task<AgentResult> LimitAsync(JsonElement a, CancellationToken ct)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("mbps", out var m) || m.ValueKind != JsonValueKind.Number || !m.TryGetDouble(out var mbps) || mbps < 0 || mbps > 100_000 || double.IsNaN(mbps))
            throw new AgentRefusedException("'mbps' must be a number from 0 (no limit) to 100000.");
        if (_only != null) await AllowAsync(new AgentAction("speed_limit", mbps > 0 ? $"Limit downloads to {mbps:0.##} Mbps" : "Take the speed limit off"), ct);
        return await App(() =>
        {
            _manager.Limiter.LimitMbps = mbps > 0 ? mbps : null;
            _manager.SaveSettings();
            return new JsonObject { ["mbps"] = _manager.Limiter.LimitMbps };
        });
    }
}
