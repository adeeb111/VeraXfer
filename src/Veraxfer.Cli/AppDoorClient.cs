using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Terminal;

/// <summary>
/// veraxfer's way into the running VeraXfer: the same as an AI app's. It starts <c>VeraXfer.exe --mcp</c> (AppDoor's helper) and
/// calls VeraXfer's abilities over MCP, so a script gets exactly what an agent gets: off until allowed in VeraXfer's Settings,
/// and every download or transfer it starts waits for the person's yes on AppDoor's card.
/// </summary>
internal sealed class AppDoorClient : IDisposable
{
    private readonly Process _helper;
    private readonly StreamWriter _to;
    private readonly StreamReader _from;
    private long _next = 1;

    /// <summary>What a call gave back. <see cref="Exit"/> is set when AppDoor or VeraXfer refused it, as veraxfer's exit code.</summary>
    public sealed record Answer(bool Ok, string Text, int? Exit = null, bool Stopped = false);

    private AppDoorClient(Process helper)
    {
        _helper = helper;
        _to = new StreamWriter(helper.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        _from = helper.StandardOutput;
    }

    /// <summary>Starts the helper and says hello. Null when this program can't be started again.</summary>
    public static async Task<AppDoorClient?> OpenAsync()
    {
        if (Environment.ProcessPath is not { } exe) return null;
        var start = new ProcessStartInfo(exe, "--mcp")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false), WorkingDirectory = AppContext.BaseDirectory,
        };
        Process? p;
        try { p = Process.Start(start); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
        if (p == null) return null;
        var c = new AppDoorClient(p);
        var hello = await c.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "veraxfer", ["version"] = "1" },
        }, TimeSpan.FromSeconds(20), CancellationToken.None).ConfigureAwait(false);
        if (hello == null) { c.Dispose(); return null; }
        await c.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }).ConfigureAwait(false);
        return c;
    }

    /// <summary>The tools AppDoor lists for this caller now: none when agents are off in VeraXfer.</summary>
    public async Task<JsonArray?> ToolsAsync() =>
        (await RequestAsync("tools/list", new JsonObject(), TimeSpan.FromSeconds(20), CancellationToken.None).ConfigureAwait(false))?["result"]?["tools"] as JsonArray;

    /// <summary>
    /// One of VeraXfer's abilities, by its id (its tool's name), with its inputs. A call that takes longer than AppDoor waits
    /// (its card, or a long wait) comes back as a job, followed here until it ends; Ctrl+C cancels the job.
    /// </summary>
    public async Task<Answer> CallAsync(string tool, JsonObject args, TimeSpan limit, CancellationToken ct)
    {
        var until = DateTime.UtcNow + limit;
        string? job = null;
        try
        {
            var m = await RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args.DeepClone() }, limit, ct).ConfigureAwait(false);
            if (m == null) return new Answer(false, "VeraXfer didn't answer.");
            job = JobOf(m);
            while (job != null)
            {
                if (DateTime.UtcNow > until) return new Answer(false, "VeraXfer didn't finish in time; it may still do it.");
                var j = await RequestAsync("tools/call", new JsonObject { ["name"] = Control, ["arguments"] = new JsonObject { ["action"] = "job", ["job_id"] = job, ["wait_s"] = 20 } }, TimeSpan.FromSeconds(40), ct).ConfigureAwait(false);
                if (j == null) return new Answer(false, "VeraXfer didn't answer.");
                if (j["error"] != null) return Read(j);
                var view = j["result"]?["structuredContent"] as JsonObject;
                if (view?["state"]?.GetValue<string>() is "waiting_for_yes" or "running") continue;
                return Ended(view);
            }
            return Read(m);
        }
        catch (OperationCanceledException)
        {
            if (job != null)
                try { await RequestAsync("tools/call", new JsonObject { ["name"] = Control, ["arguments"] = new JsonObject { ["action"] = "cancel", ["job_id"] = job } }, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            return new Answer(false, "stopped", VxCommands.Paused, Stopped: true);
        }
    }

    /// <summary>AppDoor's own tool for jobs.</summary>
    private const string Control = "appdoor_control";

    /// <summary>The job a call became, while it still goes on; null for an answer.</summary>
    public static string? JobOf(JsonObject m) =>
        m["result"]?["structuredContent"] is JsonObject sc && sc["job_id"] is JsonValue id && id.TryGetValue<string>(out var job)
        && sc["status"] is JsonValue st && st.GetValue<string>() is "waiting_for_yes" or "running" ? job : null;

    /// <summary>A job that ended: refused (its error), withheld, or the call's own answer.</summary>
    public static Answer Ended(JsonObject? view)
    {
        if (view == null) return new Answer(false, "VeraXfer didn't answer.");
        foreach (var k in new[] { "error", "withheld" })
            if (view[k] is JsonObject e)
            {
                var text = e["message"]?.GetValue<string>() ?? "It was refused.";
                return new Answer(false, text, ExitOf(e["code"]?.GetValue<string>() ?? "", text));
            }
        if (view["answer"] is JsonObject a) return FromContent(a, view["state"]?.GetValue<string>() == "failed");
        return new Answer(false, view["note"]?.GetValue<string>() ?? "It ended without an answer.");
    }

    /// <summary>An MCP answer from AppDoor, as veraxfer says it.</summary>
    public static Answer Read(JsonObject m)
    {
        if (m["error"] is JsonObject e)
        {
            var code = e["data"]?["appdoor_code"]?.GetValue<string>() ?? "";
            var text = code switch
            {
                /* AppDoor's words are for any app; these say where in VeraXfer to change it */
                "CAPABILITY_UNAVAILABLE" => "VeraXfer lets AI apps look only. To let them do this, choose Look and act in Settings, under AI apps and agents.",
                "ACCESS_DISABLED" => "AI apps are turned off in VeraXfer. Turn them on in Settings, under AI apps and agents.",
                _ => e["message"]?.GetValue<string>() ?? "It was refused.",
            };
            return new Answer(false, text, ExitOf(code, text));
        }
        var r = m["result"] as JsonObject;
        var bad = r?["isError"] is JsonValue b && b.TryGetValue<bool>(out var isBad) && isBad;
        if (r?["structuredContent"] is JsonObject sc) return FromContent(sc, bad);
        var plain = string.Join("\n", (r?["content"] as JsonArray ?? new JsonArray()).Select(x => x?["text"]?.GetValue<string>() ?? ""));
        return bad ? new Answer(false, plain, ExitOf("", plain)) : new Answer(true, plain);
    }

    /// <summary>AppDoor's envelope around VeraXfer's answer: its result, or the error VeraXfer gave.</summary>
    private static Answer FromContent(JsonObject sc, bool bad)
    {
        static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToJsonString() ?? "";
        if (!bad) return new Answer(true, Text(sc["result"] ?? sc));
        var why = sc["error"] is { } e ? Text(e is JsonObject eo ? eo["message"] : e) : sc["message"] is { } msg ? Text(msg) : Text(sc["result"] ?? sc);
        var code = sc["code"] is JsonValue cv && cv.TryGetValue<string>(out var c) ? c : "";
        return new Answer(false, why, ExitOf(code, why));
    }

    /// <summary>AppDoor's refusal codes as veraxfer's exit codes; any other failure is VeraXfer's own, said in its text.</summary>
    public static int ExitOf(string appdoorCode, string text) => appdoorCode switch
    {
        "APPROVAL_DENIED" or "APPROVAL_TIMEOUT" or "ASKING_PAUSED" => VxCommands.Declined,
        "ACCESS_DISABLED" or "CAPABILITY_UNAVAILABLE" or "STOPPED" or "DESTINATION_DENIED" => VxCommands.NotAllowed,
        "RATE_LIMITED" => VxCommands.Busy,
        "HOST_DISPOSED" => VxCommands.NotRunning,
        "INVALID_INPUT" => VxCommands.Usage,
        _ => VxCommands.Refusal(text),
    };

    private async Task<JsonObject?> RequestAsync(string method, JsonObject p, TimeSpan limit, CancellationToken ct)
    {
        var id = _next++;
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p }).ConfigureAwait(false);
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(limit);
        try
        {
            while (true)
            {
                var line = await _from.ReadLineAsync(time.Token).ConfigureAwait(false);
                if (line == null) return null;
                JsonObject? m;
                try { m = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (m?["id"] is JsonValue v && v.TryGetValue<long>(out var got) && got == id) return m;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            /* Ctrl+C: AppDoor is told, so a card still showing for it closes */
            try { await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled", ["params"] = new JsonObject { ["requestId"] = id, ["reason"] = "stopped" } }).ConfigureAwait(false); }
            catch (IOException) { }
            throw;
        }
    }

    private Task SendAsync(JsonObject m) => _to.WriteLineAsync(m.ToJsonString());

    public void Dispose()
    {
        try { _to.Close(); }
        catch (IOException) { }
        try { if (!_helper.WaitForExit(3000)) _helper.Kill(); }
        catch (InvalidOperationException) { }
        _helper.Dispose();
    }
}
