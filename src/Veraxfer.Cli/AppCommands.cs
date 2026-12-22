using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Agents;
using Veraxfer.Engine.Terminal;

/// <summary>
/// veraxfer's commands that work on the running VeraXfer: its list, history, servers and speed limit. Each is one of the
/// abilities AI agents use, called through AppDoor the way an agent calls it (<see cref="AppDoorClient"/>). So the terminal
/// gets exactly what agents get, under the same rules: off until allowed in VeraXfer, and anything that starts or ends a
/// transfer waits for the person's yes on AppDoor's card.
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

        /* AppDoor's helper opens VeraXfer when it isn't running; a script asks for that with --start */
        var starting = !Running();
        if (starting && !flags.Contains("--start")) return Say(json, VxCommands.NotRunning, "VeraXfer isn't running. Open it, or add --start.");
        using var door = await AppDoorClient.OpenAsync();
        if (door == null) return Say(json, VxCommands.NotRunning, "VeraXfer didn't answer.");

        async Task<Reply> Call(string tool, JsonObject a, bool stoppable = true)
        {
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler h = (_, e) => { e.Cancel = true; stop.Cancel(); };
            if (stoppable) Console.CancelKeyPress += h;
            try
            {
                /* AppDoor takes a list as one line, its parts separated by commas */
                foreach (var (k, v) in a.ToList())
                    if (v is JsonArray list) a[k] = string.Join(",", list.Select(x => x?.GetValue<string>()));
                /* VeraXfer's door opens some seconds after its window (longer when its abilities are made anew) */
                var until = DateTime.UtcNow + StartWait;
                while (true)
                {
                    var r = await door.CallAsync(tool, a, CallLimit, stop.Token);
                    if (r.Exit != VxCommands.NotRunning || DateTime.UtcNow > until) return new Reply(r.Ok, r.Exit == VxCommands.NotRunning ? "VeraXfer isn't open." : r.Text, r.Exit, r.Stopped);
                    await Task.Delay(500, stop.Token);
                }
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
                var listed = await door.ToolsAsync();
                /* none listed: off, or VeraXfer's door not open yet (AppDoor's own control tool tells which) */
                for (var until = DateTime.UtcNow + StartWait; listed != null && !listed.Any(x => AgentDesk.Tools.Any(t => t.Name == x?["name"]?.GetValue<string>())) && DateTime.UtcNow < until;)
                {
                    if ((await door.CallAsync("appdoor_control", new JsonObject { ["action"] = "jobs" }, TimeSpan.FromSeconds(10), CancellationToken.None)).Exit != VxCommands.NotRunning) break;
                    await Task.Delay(500);
                    listed = await door.ToolsAsync();
                }
                if (listed == null) return Say(json, VxCommands.Failed, "VeraXfer didn't answer.");
                /* only VeraXfer's own, as AppDoor lists them for an agent now; off is "not allowed", as for every other command */
                var tools = AgentDesk.Tools.Where(t => listed.Any(x => x?["name"]?.GetValue<string>() == t.Name)).ToList();
                if (tools.Count == 0) return Say(json, VxCommands.NotAllowed, "AI apps are turned off in VeraXfer. Turn them on in Settings, under AI apps and agents.");
                if (json) { Console.WriteLine(new JsonArray(tools.Select(t => (JsonNode?)new JsonObject { ["name"] = t.Name, ["acts"] = t.Needs == AgentLevel.Act, ["description"] = t.Description }).ToArray()).ToJsonString()); return Ok; }
                foreach (var t in tools) Console.WriteLine($"{t.Name}\t{(t.Needs == AgentLevel.Act ? "acts" : "looks")}\t{t.Description}");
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

    /// <summary>How long a call keeps trying while a VeraXfer that is starting opens its door.</summary>
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(30);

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

    /// <summary>Whether VeraXfer's window runs in this Windows session (its single-instance lock is held).</summary>
    private static bool Running()
    {
        if (!Mutex.TryOpenExisting("Local\\VeraXfer.SingleInstance", out var m)) return false;
        m.Dispose();
        return true;
    }
}
