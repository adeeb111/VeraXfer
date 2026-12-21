using System.Text.Json;
using System.Text.Json.Nodes;

namespace Veraxfer.Engine.Agents;

/// <summary>
/// Another app on this PC that Ask may use (MindBot's mindbot/apps): its own MCP server, started by VeraXfer from the program
/// and arguments the person chose in VeraXfer (never from the page). <see cref="Access"/>: "look" runs only what the app
/// itself marks as reading; "act" may also change something, each time after a yes on VeraXfer's own Run bar.
/// </summary>
public sealed class AskApp
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string Program { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string Access { get; set; } = "look";
}

/// <summary>
/// What may pass from Ask's page to another app, line by line (JSON-RPC, one message a line). The app's own tool list says
/// which tools only read (annotations.readOnlyHint). A call to any other tool, or to one the list didn't name, passes only
/// with Act and a yes given on VeraXfer's Run bar in the last minute, used once. Everything but starting, listing tools and
/// calling them is refused. So a page that went wrong still can't make another app change anything.
/// </summary>
public sealed class AppGate
{
    public static readonly TimeSpan YesFor = TimeSpan.FromMinutes(1);
    private const int MostTools = 400;
    private static readonly HashSet<string> Passes = new(StringComparer.Ordinal)
        { "initialize", "notifications/initialized", "notifications/cancelled", "ping", "tools/list", "tools/call" };

    private readonly Dictionary<string, bool> _reads = new(StringComparer.Ordinal);
    private readonly HashSet<string> _listing = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _now;
    private DateTime? _yesUntil;

    public AppGate(string access, Func<DateTime>? now = null)
    {
        Access = access;
        _now = now ?? (() => DateTime.UtcNow);
    }

    public string Access { get; set; }

    /// <summary>The person said yes on VeraXfer's Run bar: one change may pass in the next minute.</summary>
    public void Yes() => _yesUntil = _now() + YesFor;

    /// <summary>
    /// A line from the page to the app. Null when it may pass; otherwise the JSON-RPC error line to give the page in its place
    /// (or an empty string for a notification, which has no answer).
    /// </summary>
    public string? ToApp(string line)
    {
        JsonObject? m;
        try { m = JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { return Refuse(null, "not one message"); }
        if (m == null) return Refuse(null, "not one message");
        var id = m["id"]?.DeepClone();
        var method = m["method"] is JsonValue mv && mv.TryGetValue<string>(out var s) ? s : null;
        if (method == null) return Refuse(id, "only requests go to the app");
        if (!Passes.Contains(method)) return Refuse(id, $"VeraXfer doesn't pass '{method}' to other apps");
        if (Access == "off") return Refuse(id, "that app is turned off");
        if (method == "tools/list" && id != null) _listing.Add(id.ToJsonString());
        if (method != "tools/call") return null;
        var tool = m["params"]?["name"] is JsonValue tv && tv.TryGetValue<string>(out var t) ? t : null;
        if (string.IsNullOrEmpty(tool)) return Refuse(id, "a tool call needs the tool's name");
        if (_reads.TryGetValue(tool, out var reads) && reads) return null;
        /* a change, or a tool the app didn't say only reads */
        if (Access != "act") return Refuse(id, "that changes something, and this app may only look");
        if (_yesUntil is not { } until || _now() > until) return Refuse(id, "that changes something, so it needs your yes on VeraXfer's Run bar first");
        _yesUntil = null;
        return null;
    }

    /// <summary>A line from the app to the page: its tool list is read to learn which tools only read.</summary>
    public void FromApp(string line)
    {
        if (_listing.Count == 0) return;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject m || m["id"] is not JsonNode id || !_listing.Remove(id.ToJsonString())) return;
            if (m["result"]?["tools"] is not JsonArray tools) return;
            foreach (var t in tools.Take(MostTools))
                if (t?["name"] is JsonValue nv && nv.TryGetValue<string>(out var name) && name.Length > 0)
                    _reads[name] = t["annotations"]?["readOnlyHint"] is JsonValue rv && rv.TryGetValue<bool>(out var ro) && ro;
        }
        catch (JsonException) { }
    }

    private static string Refuse(JsonNode? id, string why) =>
        id == null ? "" : new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32001, ["message"] = why } }.ToJsonString();
}
