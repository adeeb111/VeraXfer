using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Agents;
using Veraxfer.Engine.Terminal;

/// <summary>
/// veraxfer's commands that work on the running VeraXfer: its list, history, servers and speed limit. Each is one of the tools
/// AI agents use over MCP (AgentDesk), sent over the same pipe, which only this Windows user can open. So the terminal gets
/// exactly what agents get, under the same rules: off until allowed in VeraXfer, and anything that starts or ends a transfer
/// waits for a yes on VeraXfer's own screen unless "ask first" was turned off there.
/// </summary>
internal static class AppCommands
{
    private const int Ok = VxCommands.Ok, Mismatch = VxCommands.Mismatch, Usage = VxCommands.Usage;
    private static readonly TimeSpan CallLimit = TimeSpan.FromMinutes(7);

    /* one list for veraxfer and VeraXfer's Terminal (Veraxfer.Engine.Terminal.VxCommands) */
    public static IReadOnlyDictionary<string, string> Help => VxCommands.Help;

    public static bool Has(string command) => VxCommands.Has(command);

    private sealed record Reply(bool Ok, string Text, int? Exit = null, bool Stopped = false);

    public static async Task<int> RunAsync(string[] args)
    {
        var command = args[0].ToLowerInvariant();
        if (VxCommands.Parse(command, args, 1, out var why) is not { } parsed) return Wrong(why);
        var (pos, opts, flags) = parsed;
        string? One(string n) => opts.TryGetValue(n, out var l) ? l[^1] : null;
        var json = flags.Contains("--json") || command == "call";
        /* Wrong usage is said before VeraXfer is looked for, so it never comes back as "not running". */
        if (command == "deliver" && (!opts.ContainsKey("--server") || One("--sha256") == null))
            return Wrong("Use: veraxfer deliver <url> --server <name> --sha256 <hash> (nothing reaches a server unless the download matched it).");
        var limit = VxCommands.TryLimit(One("--limit"));
        if (limit == null) return Wrong("--limit is a whole number above 0.");
        TimeSpan? age = null;
        if (One("--last") is { } last && (age = VxCommands.ParseAge(last)) == null) return Wrong("--last is like 24h, 7d or 30m.");

        var pipe = AgentPipe.Name(Process.GetCurrentProcess().SessionId);
        var probe = await AgentPipe.SendAsync(pipe, new JsonObject { ["list"] = true }, TimeSpan.FromSeconds(10), CancellationToken.None);
        switch (probe.Outcome)
        {
            case PipeOutcome.Busy:
                return Say(json, VxCommands.Busy, BusyText);
            case PipeOutcome.NotRunning when !flags.Contains("--start"):
                return Say(json, VxCommands.NotRunning, "VeraXfer isn't running. Open it, or add --start.");
            case PipeOutcome.NotRunning:
                if (!await StartAsync(pipe)) return Say(json, VxCommands.NotRunning, "VeraXfer didn't start.");
                probe = await AgentPipe.SendAsync(pipe, new JsonObject { ["list"] = true }, TimeSpan.FromSeconds(10), CancellationToken.None);
                break;
        }

        async Task<Reply> Call(string tool, JsonObject a, bool stoppable = true)
        {
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler h = (_, e) => { e.Cancel = true; stop.Cancel(); };
            if (stoppable) Console.CancelKeyPress += h;
            try
            {
                var r = await AgentPipe.SendAsync(pipe, new JsonObject { ["call"] = tool, ["args"] = a }, CallLimit, stop.Token);
                return r.Outcome switch
                {
                    PipeOutcome.Busy => new Reply(false, BusyText, VxCommands.Busy),
                    PipeOutcome.NotRunning => new Reply(false, "VeraXfer isn't running any more.", VxCommands.NotRunning),
                    PipeOutcome.NoAnswer => new Reply(false, "VeraXfer didn't answer."),
                    _ => new Reply(r.Answer!["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var b) && b,
                        r.Answer["text"] is JsonValue t && t.TryGetValue<string>(out var text) ? text : ""),
                };
            }
            catch (OperationCanceledException) { return new Reply(false, "stopped", VxCommands.Paused, Stopped: true); }
            finally { if (stoppable) Console.CancelKeyPress -= h; }
        }

        int Done(Reply r, Func<JsonNode, string>? plain = null)
        {
            if (!r.Ok) return Say(json, r.Exit ?? VxCommands.Refusal(r.Text), r.Text);
            if (json) { Console.WriteLine(r.Text); return Ok; }
            JsonNode? n;
            try { n = JsonNode.Parse(r.Text); }
            catch (JsonException) { n = null; }
            Console.WriteLine(n != null && plain != null ? plain(n) : r.Text);
            return Ok;
        }

        async Task<int> Follow(Reply started)
        {
            if (!started.Ok || !flags.Contains("--wait")) return Done(started, VxCommands.Line);
            var id = Parsed(started.Text)?["id"] is JsonValue iv && iv.TryGetValue<string>(out var s) ? s : null;
            if (id == null) return Done(started, VxCommands.Line);
            while (true)
            {
                var r = await Call("wait", new JsonObject { ["id"] = id, ["seconds"] = 60 });
                if (r.Stopped)
                {
                    /* Ctrl+C pauses it, as veraxfer get does: it keeps what it has and can go on later */
                    var paused = await Call("pause", new JsonObject { ["id"] = id }, stoppable: false);
                    if (!json && !flags.Contains("--quiet")) Console.Error.WriteLine("veraxfer: " + (paused.Ok ? "paused. veraxfer resume " + id + " goes on." : "stopped following it; it wasn't paused: " + paused.Text));
                    return Say(json, VxCommands.Paused, "stopped (Ctrl+C)");
                }
                if (!r.Ok) return Done(r);
                if (Parsed(r.Text) is not JsonObject now) return Done(r);
                if (VxCommands.StillGoing(now["state"] is JsonValue sv && sv.TryGetValue<string>(out var st) ? st : null))
                {
                    if (!json && !flags.Contains("--quiet")) Console.Error.WriteLine("veraxfer: " + VxCommands.Line(now));
                    continue;
                }
                Done(r, VxCommands.Line);
                return VxCommands.ExitOf(now);
            }
        }

        switch (command)
        {
            case "tools":
            {
                if (probe.Answer == null) return Say(json, VxCommands.Failed, "VeraXfer didn't answer.");
                var tools = probe.Answer["tools"] as JsonArray ?? new JsonArray();
                /* off is "not allowed", as for every other command */
                if (tools.Count == 0) return Say(json, VxCommands.NotAllowed, "AI apps are turned off in VeraXfer. Turn them on in Settings, under AI apps and agents.");
                if (json) { Console.WriteLine(tools.ToJsonString()); return Ok; }
                foreach (var t in tools) Console.WriteLine($"{t!["name"]}\t{(t["acts"] is JsonValue a && a.TryGetValue<bool>(out var acts) && acts ? "acts" : "looks")}\t{t["description"]}");
                return Ok;
            }
            case "queue":
                return Done(await Call("list_transfers", limit), VxCommands.QueueLines);
            case "status":
                return pos.Count == 0 ? Done(await Call("diagnose", new JsonObject()), VxCommands.Diagnosis) : Done(await Call("transfer", new JsonObject { ["id"] = pos[0] }), VxCommands.Line);
            case "diagnose":
                return Done(await Call("diagnose", new JsonObject()), VxCommands.Diagnosis);
            case "servers":
                return Done(await Call("list_servers", new JsonObject()), VxCommands.ServerLines);
            case "download" or "deliver":
            {
                if (pos.Count != 1) return Wrong($"Use: veraxfer {command} <url>.");
                var a = new JsonObject { ["url"] = pos[0] };
                if (opts.TryGetValue("--server", out var to)) a["servers"] = new JsonArray(to.Select(x => (JsonNode?)x).ToArray());
                if (One("--sha256") is { } sha) a["sha256"] = sha;
                if (One("--name") is { } name) a["name"] = name;
                return await Follow(await Call("download", a));
            }
            case "upload" or "send":
            {
                if (pos.Count != 1 || !opts.TryGetValue("--server", out var servers)) return Wrong("Use: veraxfer upload <file> --server <name>.");
                var a = new JsonObject { ["file"] = Path.GetFullPath(pos[0]), ["servers"] = new JsonArray(servers.Select(s => (JsonNode?)s).ToArray()) };
                if (One("--name") is { } name) a["name"] = name;
                return await Follow(await Call("send", a));
            }
            case "fetch":
                if (pos.Count != 2) return Wrong("Use: veraxfer fetch <server> <path>.");
                return await Follow(await Call("fetch", new JsonObject { ["server"] = pos[0], ["path"] = pos[1] }));
            case "wait":
            {
                if (pos.Count != 1) return Wrong("Use: veraxfer wait <id>.");
                var a = new JsonObject { ["id"] = pos[0] };
                if (One("--seconds") is { } s) { if (!int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return Wrong("--seconds is a whole number."); a["seconds"] = n; }
                return Done(await Call("wait", a), VxCommands.Line);
            }
            case "pause" or "resume" or "cancel":
                if (pos.Count != 1) return Wrong($"Use: veraxfer {command} <id>.");
                return Done(await Call(command, new JsonObject { ["id"] = pos[0] }), VxCommands.ChangedLine);
            case "retry":
                if (!flags.Contains("--failed")) return Wrong("Use: veraxfer retry --failed.");
                return Done(await Call("retry_failed", new JsonObject()), VxCommands.RetryLines);
            case "limit":
            {
                if (pos.Count != 1 || VxCommands.ParseSpeed(pos[0]) is not { } mbps) return Wrong("Use: veraxfer limit 10MB/s  (or 80Mbps, or off).");
                return Done(await Call("speed_limit", new JsonObject { ["mbps"] = mbps }), VxCommands.LimitLine);
            }
            case "history":
            {
                var a = One("--limit") == null ? new JsonObject { ["limit"] = AgentDesk.MostListed } : limit;
                if (age is { } span) a["since"] = (DateTimeOffset.UtcNow - span).ToString("o", CultureInfo.InvariantCulture);
                return Done(await Call("history", a), VxCommands.HistoryLines);
            }
            case "verify":
            {
                if (pos.Count != 1) return Wrong("Use: veraxfer verify <file> [--sha256 <hash>].");
                var a = new JsonObject { ["file"] = Path.GetFullPath(pos[0]) };
                if (One("--sha256") is { } sha) a["sha256"] = sha;
                var r = await Call("verify", a);
                var code = Done(r, VxCommands.VerifyLine);
                return code == Ok && Parsed(r.Text)?["matches"] is JsonValue m && m.TryGetValue<bool>(out var same) && !same ? Mismatch : code;
            }
            case "call":
            {
                if (pos.Count != 1) return Wrong("Use: veraxfer call <tool> [--args <json>].");
                JsonObject a;
                try { a = One("--args") is { } j ? JsonNode.Parse(j) as JsonObject ?? throw new JsonException() : new JsonObject(); }
                catch (JsonException) { return Wrong("--args must be a JSON object."); }
                var r = await Call(pos[0], a);
                Console.WriteLine(new JsonObject { ["ok"] = r.Ok, ["result"] = Parsed(r.Text) }.ToJsonString());
                return r.Ok ? Ok : r.Exit ?? VxCommands.Refusal(r.Text);
            }
        }
        return Wrong($"Unknown command '{command}'.");
    }

    private const string BusyText = "VeraXfer is busy with other calls (4 at once). Try again in a moment.";

    private static JsonNode? Parsed(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return JsonValue.Create(text); }
    }

    private static int Say(bool json, int code, string message)
    {
        if (json) Console.WriteLine(new JsonObject { ["ok"] = false, ["exit"] = code, ["error"] = message }.ToJsonString());
        else Console.Error.WriteLine("veraxfer: " + message);
        return code;
    }

    private static int Wrong(string message)
    {
        Console.Error.WriteLine("veraxfer: " + message + " Try veraxfer --help.");
        return Usage;
    }

    /// <summary>Opens VeraXfer's window (this same program), minimized, and waits up to 20 s for it to answer.</summary>
    private static async Task<bool> StartAsync(string pipe)
    {
        if (Environment.ProcessPath is not { } exe) return false;
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized, WorkingDirectory = AppContext.BaseDirectory })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500);
            if ((await AgentPipe.SendAsync(pipe, new JsonObject { ["list"] = true }, TimeSpan.FromSeconds(5), CancellationToken.None)).Outcome != PipeOutcome.NotRunning) return true;
        }
        return false;
    }
}
