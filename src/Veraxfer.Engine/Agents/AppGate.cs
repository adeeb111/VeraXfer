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

/// <summary>A tool call held by <see cref="AppGate"/> until the person answers: what it really runs, as it will be sent.</summary>
public sealed record HeldCall(string Line, string Tool, string Arguments);

/// <summary>What <see cref="AppGate.ToApp"/> decided for one line.</summary>
public enum GateVerdict
{
    /// <summary>Send it to the app.</summary>
    Pass,
    /// <summary>Don't: give <see cref="GateAnswer.Reply"/> to the page instead (empty for a notification, which has no answer).</summary>
    Refuse,
    /// <summary>A change: held until the person answers on VeraXfer's Run bar (<see cref="AppGate.Release"/>).</summary>
    Ask,
}

public readonly record struct GateAnswer(GateVerdict Verdict, string Reply = "", HeldCall? Held = null);

/// <summary>
/// What may pass from Ask's page to another app, line by line (JSON-RPC, one message a line). The app's own tool list says
/// which tools only read (annotations.readOnlyHint). A call to any other tool, or to one the list didn't name, passes only
/// with Act, and only that very call: the gate holds it, VeraXfer shows its tool and arguments on its own Run bar, and a yes
/// releases exactly that line, once. Everything but starting, listing tools and calling them is refused. So a page that
/// went wrong still can't make another app change anything, nor get a yes for one call and use it for another.
/// </summary>
public sealed class AppGate
{
    private const int MostTools = 400;
    /// <summary>How much of a call's arguments the Run bar shows.</summary>
    public const int MostShown = 4000;
    private static readonly HashSet<string> Passes = new(StringComparer.Ordinal)
        { "initialize", "notifications/initialized", "notifications/cancelled", "ping", "tools/list", "tools/call" };

    /* A key given twice is refused: the gate and the app might each read a different one of the two. */
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    /* the page's lines come on the window's thread, the app's on its reader's */
    private readonly object _lock = new();
    private readonly Dictionary<string, bool> _reads = new(StringComparer.Ordinal);
    private readonly HashSet<string> _listing = new(StringComparer.Ordinal);
    private HeldCall? _held;

    public AppGate(string access) => Access = access;

    public string Access { get; set; }

    private static bool Twice(JsonObject o) => o.Select(p => p.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != o.Count;

    /// <summary>A line from the page to the app: whether it passes, is refused, or is held for the person's yes.</summary>
    public GateAnswer ToApp(string line)
    {
        JsonObject? m;
        JsonNode? id;
        string? method, tool;
        JsonNode? args;
        /* a message with a key twice is refused whole: which of the two the app would read can't be known */
        try
        {
            m = JsonNode.Parse(line, null, Strict) as JsonObject;
            if (m == null) return Refused(null, "not one message");
            id = m["id"]?.DeepClone();
            method = m["method"] is JsonValue mv && mv.TryGetValue<string>(out var s) ? s : null;
            tool = m["params"] is JsonObject p && p["name"] is JsonValue tv && tv.TryGetValue<string>(out var t) ? t : null;
            args = m["params"] is JsonObject p2 ? p2["arguments"] : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { return Refused(null, "not one message"); }
        /* "name" and "Name" in one message: an app that doesn't look at the case might read the other one. */
        if (Twice(m) || (m["params"] is JsonObject inner && Twice(inner))) return Refused(id, "a key is there twice");
        if (method == null) return Refused(id, "only requests go to the app");
        if (!Passes.Contains(method)) return Refused(id, $"VeraXfer doesn't pass '{method}' to other apps");
        if (Access == "off") return Refused(id, "that app is turned off");
        lock (_lock)
        {
            if (method == "tools/list" && id != null) _listing.Add(id.ToJsonString());
            if (method != "tools/call") return new GateAnswer(GateVerdict.Pass);
            if (string.IsNullOrEmpty(tool)) return Refused(id, "a tool call needs the tool's name");
            if (_reads.TryGetValue(tool, out var reads) && reads) return new GateAnswer(GateVerdict.Pass);
            /* a change, or a tool the app didn't say only reads */
            if (Access != "act") return Refused(id, "that changes something, and this app may only look");
            if (id == null) return Refused(null, "a change must be a request, so its answer can come back");
            if (_held != null) return Refused(id, "another change of this app is waiting for your answer");
            var shown = args?.ToJsonString() ?? "{}";
            /* Nobody can say yes to what isn't shown. */
            if (shown.Length > MostShown) return Refused(id, "that change is too long to show for a yes");
            _held = new HeldCall(line, new string(tool.Where(c => !char.IsControl(c)).Take(100).ToArray()),
                new string(shown.Where(c => !char.IsControl(c)).ToArray()));
            return new GateAnswer(GateVerdict.Ask, Held: _held);
        }
    }

    /// <summary>
    /// The person answered for <paramref name="call"/>: on yes, the line to send (that call and no other, once); on no, null
    /// and <paramref name="refusal"/> is the answer for the page.
    /// </summary>
    public string? Release(HeldCall call, bool yes, out string refusal)
    {
        refusal = "";
        lock (_lock)
        {
            if (!ReferenceEquals(_held, call)) return null;
            _held = null;
        }
        if (yes) return call.Line;
        JsonNode? id = null;
        try { id = (JsonNode.Parse(call.Line, null, Strict) as JsonObject)?["id"]?.DeepClone(); }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { }
        refusal = Refused(id, "you said no (or didn't answer) on VeraXfer's Run bar").Reply;
        return null;
    }

    /// <summary>A line from the app to the page: its tool list is read to learn which tools only read.</summary>
    public void FromApp(string line)
    {
        lock (_lock)
        {
            if (_listing.Count == 0) return;
            try
            {
                if (JsonNode.Parse(line, null, Strict) is not JsonObject m || m["id"] is not JsonNode id || !_listing.Remove(id.ToJsonString())) return;
                if (m["result"]?["tools"] is not JsonArray tools) return;
                foreach (var t in tools.Take(MostTools))
                    if (t?["name"] is JsonValue nv && nv.TryGetValue<string>(out var name) && name.Length > 0)
                        _reads[name] = t["annotations"]?["readOnlyHint"] is JsonValue rv && rv.TryGetValue<bool>(out var ro) && ro;
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { }
        }
    }

    private static GateAnswer Refused(JsonNode? id, string why) => new(GateVerdict.Refuse,
        id == null ? "" : new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32001, ["message"] = why } }.ToJsonString());
}
