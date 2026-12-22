using System.Text.Json;
using System.Text.Json.Nodes;

namespace Veraxfer.Engine.Agents;

/// <summary>
/// VeraXfer's actions as AppDoor sees them: one command each, in the shape of MindBot's shell catalog (ShellTool), made from
/// <see cref="AgentDesk.Tools"/> so there is still one list. MindBot's <c>abilitiesOf</c> turns it into AppDoor's abilities:
/// a look is P0, an act P2 with AppDoor's yes card. A command's name is its tool's name, so an ability's id is the tool's.
/// </summary>
public static class AgentCatalog
{
    /// <summary>The catalog as JSON: what Ask's page gives <c>abilitiesOf</c>.</summary>
    public static JsonArray Commands() => new(AgentDesk.Tools.Select(t => (JsonNode?)Command(t)).ToArray());

    private static JsonObject Command(AgentTool t)
    {
        var props = t.Input["properties"] as JsonObject ?? new JsonObject();
        var required = (t.Input["required"] as JsonArray)?.Select(r => r!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        var inputs = new JsonArray();
        foreach (var (name, p) in props)
        {
            var type = p?["type"]?.GetValue<string>() ?? "string";
            var what = p?["description"]?.GetValue<string>() ?? "";
            var input = new JsonObject
            {
                ["name"] = name,
                ["type"] = type switch { "integer" or "number" => "number", _ when name == "file" => "file", _ => "text" },
                ["what"] = Short(type == "array" ? what + ". Several: separate them with commas" : what),
            };
            if (name == "url") input["format"] = "uri";
            if (required.Contains(name))
            {
                input["required"] = true;
                /* a command's one needed input goes bare after its name: `download https://...`, `pause 3f2a...` */
                if (required.Count == 1) input["positional"] = true;
            }
            inputs.Add(input);
        }
        var c = new JsonObject
        {
            ["name"] = t.Name,
            ["group"] = "transfers",
            ["what"] = Short(What(t)),
            ["needs"] = t.Needs == AgentLevel.Act ? "act" : "look",
            ["inputs"] = inputs,
            ["time_s"] = t.Name == "wait" ? AgentDesk.LongestWaitSeconds : 5,
        };
        if (t.Needs == AgentLevel.Act)
        {
            c["changes"] = t.Name switch { "download" or "fetch" => "new_file", "send" or "retry_failed" => "network", _ => "setting" };
            if (t.Name is "pause" or "resume" or "cancel" or "speed_limit") c["idempotent"] = true;
        }
        return c;
    }

    /* the tool's words without what AppDoor now says itself: that it acts, and that the person is asked. It heads the yes card, so it
       starts as a sentence does. */
    private static string What(AgentTool t)
    {
        var w = t.Description.Replace("ACTS: ", "", StringComparison.Ordinal).Replace(" VeraXfer may ask the person first.", "", StringComparison.Ordinal);
        return w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..];
    }

    private static string Short(string s) => s.Length <= 300 ? s : s[..300];

    /// <summary>
    /// An ability's inputs, as AppDoor checked them, back in the shape the tool takes: a list given as "a, b" becomes ["a", "b"].
    /// Null when the tool is not VeraXfer's.
    /// </summary>
    public static JsonElement? ArgsFor(string tool, string argsJson)
    {
        var t = AgentDesk.Tools.FirstOrDefault(x => x.Name == tool);
        if (t == null) return null;
        JsonObject args;
        try { args = (string.IsNullOrWhiteSpace(argsJson) ? null : JsonNode.Parse(argsJson) as JsonObject) ?? new JsonObject(); }
        catch (JsonException) { args = new JsonObject(); }
        var props = t.Input["properties"] as JsonObject ?? new JsonObject();
        var shaped = new JsonObject();
        foreach (var (name, v) in args)
        {
            /* AppDoor's own inputs (_dry_run, _reason...) are not the tool's */
            if (name.StartsWith('_') || !props.ContainsKey(name) || v == null) continue;
            if (props[name]?["type"]?.GetValue<string>() == "array" && v is JsonValue one && one.TryGetValue<string>(out var list))
                shaped[name] = new JsonArray(list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => (JsonNode?)x).ToArray());
            else shaped[name] = v.DeepClone();
        }
        return JsonSerializer.SerializeToElement(shaped);
    }
}
