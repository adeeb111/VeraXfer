using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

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
    public static AgentResult Json(JsonNode node) => new(true, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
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

    /// <param name="manager">The engine.</param>
    /// <param name="onAppThread">Runs a step where the window runs its own (the engine is used from one thread).</param>
    /// <param name="approve">Asks you; false when you say no or don't answer.</param>
    /// <param name="access">Fixed access, for Ask (you are the one asking, and each start still asks you); null: Settings, for AI apps.</param>
    public AgentDesk(JobManager manager, Func<Func<object?>, Task<object?>> onAppThread, Func<AgentAction, CancellationToken, Task<bool>> approve, AgentAccess? access = null)
        => (_manager, _onAppThread, _approve, _fixed) = (manager, onAppThread, approve, access);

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
            AgentLevel.Look, Schema(Array.Empty<string>(), ("limit", "integer", $"At most this many (default 20, at most {MostListed})"))),
        new("download", "ACTS: downloads a file from an http(s) address into VeraXfer's download folder, with resume and several connections. With sha256 the file is kept only if it matches. Gives the transfer's id; follow it with wait. VeraXfer may ask the person first.",
            AgentLevel.Act, Schema(new[] { "url" }, ("url", "string", "http or https address of the file"), ("sha256", "string", "The file's SHA-256, 64 hex characters (optional)"), ("name", "string", "File name to save as (optional; a name only, no folder)"))),
        new("send", "ACTS: sends a file on this PC to one or more servers from list_servers, checked on the server afterwards. The file must be in VeraXfer's download folder (download puts files there). Gives the transfer's id. VeraXfer may ask the person first.",
            AgentLevel.Act, Schema(new[] { "file", "servers" }, ("file", "string", "Full path of the file"), ("servers", "array", "Server names from list_servers"), ("name", "string", "Name to give it on the servers (optional)"))),
        new("fetch", "ACTS: copies a file from a server in list_servers into VeraXfer's download folder. Gives the transfer's id. VeraXfer may ask the person first.",
            AgentLevel.Act, Schema(new[] { "server", "path" }, ("server", "string", "Server name from list_servers"), ("path", "string", "The file's path on that server"))),
        new("pause", "ACTS: pauses a transfer; it keeps what it has and can go on later.",
            AgentLevel.Act, Schema(new[] { "id" }, ("id", "string", "The transfer's id"))),
        new("resume", "ACTS: continues a paused or failed transfer from where it stopped.",
            AgentLevel.Act, Schema(new[] { "id" }, ("id", "string", "The transfer's id"))),
    };

    /// <summary>The tools this level allows: an agent isn't shown what it may not use.</summary>
    public IReadOnlyList<AgentTool> Allowed() => Tools.Where(t => Access.Level >= t.Needs).ToList();

    /// <summary>One call. Never throws for anything the agent sent: a refusal or failure comes back as text.</summary>
    public async Task<AgentResult> CallAsync(string tool, JsonElement args, CancellationToken ct)
    {
        var t = Tools.FirstOrDefault(x => x.Name == tool);
        if (t == null) return AgentResult.Fail($"VeraXfer has no tool '{tool}'.");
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
                "history" => await App(() => History(Int(args, "limit", 20, 1, MostListed))),
                "download" => await DownloadAsync(args, ct),
                "send" => await SendAsync(args, ct),
                "fetch" => await FetchAsync(args, ct),
                "pause" => await ChangeAsync(args, pause: true, ct),
                "resume" => await ChangeAsync(args, pause: false, ct),
                _ => AgentResult.Fail($"VeraXfer has no tool '{tool}'."),
            };
        }
        catch (AgentRefusedException ex) { return AgentResult.Fail(ex.Message); }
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
        if (j.Request?.Url is { } url) o["source"] = url.GetLeftPart(UriPartial.Path);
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
            }).ToArray());
        return o;
    }

    private JsonNode ListTransfers(int limit) =>
        new JsonArray(_manager.Jobs.Where(j => !j.Removed && !j.DryRun).OrderByDescending(j => j.Added).Take(limit).Select(j => (JsonNode?)Describe(j)).ToArray());

    private JsonNode ListServers() =>
        new JsonArray(_manager.Settings.Destinations.Select(d => (JsonNode?)new JsonObject
        {
            ["name"] = d.Name, ["kind"] = d.ViaPc != null ? $"{d.Protocol} through {d.ViaPcName ?? "another PC"}" : d.Protocol.ToString(),
            ["address"] = $"{d.Host}:{d.Port}", ["folder"] = d.RemoteFolder,
        }).ToArray());

    private JsonNode History(int limit) =>
        new JsonArray(_manager.History.All.OrderByDescending(r => r.Finished).Take(limit).Select(r => (JsonNode?)new JsonObject
        {
            ["file"] = r.FileName, ["source"] = r.Source, ["finished"] = r.Finished.ToString("o"), ["size"] = r.Size,
            ["result"] = r.State, ["checked"] = r.Verification, ["sha256"] = r.Sha256, ["path"] = r.LocalPath, ["error"] = r.Error,
            ["delivered_to"] = new JsonArray(r.Deliveries.Select(d => (JsonNode?)JsonSerializer.SerializeToNode(d)).ToArray()),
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
            throw new AgentRefusedException("The person didn't allow it (said no, or didn't answer within a minute).");
    }

    /// <summary>The folders files may be sent from (the download folder), each as a full path.</summary>
    public IReadOnlyList<string> SendFolders() =>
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
        await AllowAsync(new AgentAction("download", $"Download {url.GetLeftPart(UriPartial.Path)}{(name != null ? $" as {name}" : "")} into {folder}{(sha != null ? ", kept only if its SHA-256 matches" : "")}"), ct);
        var job = (TransferJob)(await _onAppThread(() => _manager.AddDownload(new DownloadRequest
        {
            Url = url, OutputFolder = folder, FileName = name, ExpectedSha256 = sha?.ToLowerInvariant(), RequireSha256 = sha != null,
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
        /* Pausing takes nothing anywhere, so it needs no yes; continuing does what the transfer did before, so it asks. */
        if (!pause) await AllowAsync(new AgentAction("resume", $"Continue {Kind(job)} of {job.DisplayName}"), ct);
        return await App(() =>
        {
            if (pause) _manager.Pause(job); else _manager.Resume(job);
            return Describe(job);
        });
    }
}
