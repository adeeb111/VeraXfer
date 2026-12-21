using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Agents;
using Veraxfer.Engine.Terminal;

/// <summary>
/// vxcli's commands that work on the running VeraXfer: its list, history, servers and speed limit. Each is one of the tools
/// AI agents use over MCP (AgentDesk), sent over the same pipe, which only this Windows user can open. So the terminal gets
/// exactly what agents get, under the same rules: off until allowed in VeraXfer, and anything that starts or ends a transfer
/// waits for a yes on VeraXfer's own screen unless "ask first" was turned off there.
/// </summary>
internal static class AppCommands
{
    public const int Ok = 0, Failed = 1, Usage = 2, Mismatch = 3, Paused = 4, Partly = 5, NotRunning = 9, NotAllowed = 10;
    private static readonly TimeSpan CallLimit = TimeSpan.FromMinutes(7);

    /* one list for vxcli and VeraXfer's Terminal (Veraxfer.Engine.Terminal.VxCommands) */
    public static IReadOnlyDictionary<string, string> Help => VxCommands.Help;

    public static bool Has(string command) => VxCommands.Has(command);

    public static async Task<int> RunAsync(string[] args)
    {
        var command = args[0].ToLowerInvariant();
        var pos = new List<string>();
        var opts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var takesValue = VxCommands.TakesValue;
        var isFlag = VxCommands.IsFlag;
        for (var i = 1; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) { pos.Add(a); continue; }
            var n = a.ToLowerInvariant();
            if (isFlag.Contains(n)) { flags.Add(n); continue; }
            if (!takesValue.Contains(n)) return Wrong($"'{a}' is not an option of {command}.");
            if (i + 1 >= args.Length) return Wrong($"{a} needs a value.");
            if (!opts.TryGetValue(n, out var l)) opts[n] = l = new List<string>();
            l.Add(args[++i]);
        }
        string? One(string n) => opts.TryGetValue(n, out var l) ? l[^1] : null;
        var json = flags.Contains("--json") || command == "call";
        /* Wrong usage is said before VeraXfer is looked for, so it never comes back as "not running". */
        if (command == "deliver" && !opts.ContainsKey("--server")) return Wrong("Use: vxcli deliver <url> --server <name>.");

        var pipe = AgentPipe.Name(Process.GetCurrentProcess().SessionId);
        if (await AgentPipe.AskAsync(pipe, new JsonObject { ["list"] = true }, TimeSpan.FromSeconds(5), CancellationToken.None) == null)
        {
            if (!flags.Contains("--start")) return Say(json, NotRunning, "VeraXfer isn't running. Open it, or add --start.");
            if (!await StartAsync(pipe)) return Say(json, NotRunning, "VeraXfer didn't start.");
        }

        async Task<(bool Ok, string Text)> Call(string tool, JsonObject a)
        {
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler h = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += h;
            try
            {
                var r = await AgentPipe.AskAsync(pipe, new JsonObject { ["call"] = tool, ["args"] = a }, CallLimit, stop.Token);
                if (r == null) return (false, "VeraXfer didn't answer.");
                return (r["ok"]?.GetValue<bool>() == true, r["text"]?.GetValue<string>() ?? "");
            }
            catch (OperationCanceledException) { return (false, "stopped"); }
            finally { Console.CancelKeyPress -= h; }
        }

        int Done((bool Ok, string Text) r, Func<JsonNode, string>? plain = null)
        {
            if (!r.Ok) return Say(json, VxCommands.Refusal(r.Text), r.Text);
            if (json) { Console.WriteLine(r.Text); return Ok; }
            JsonNode? n;
            try { n = JsonNode.Parse(r.Text); }
            catch (JsonException) { n = null; }
            Console.WriteLine(n != null && plain != null ? plain(n) : r.Text);
            return Ok;
        }

        async Task<int> Follow((bool Ok, string Text) started)
        {
            if (!started.Ok || !flags.Contains("--wait")) return Done(started, VxCommands.Line);
            var id = JsonNode.Parse(started.Text)?["id"]?.GetValue<string>();
            if (id == null) return Done(started, VxCommands.Line);
            while (true)
            {
                var r = await Call("wait", new JsonObject { ["id"] = id, ["seconds"] = 60 });
                if (!r.Ok) return Done(r);
                var state = JsonNode.Parse(r.Text)?["state"]?.GetValue<string>();
                if (VxCommands.StillGoing(state)) { if (!json && !flags.Contains("--quiet")) Console.Error.WriteLine("vxcli: " + VxCommands.Line(JsonNode.Parse(r.Text)!)); continue; }
                Done(r, VxCommands.Line);
                return VxCommands.ExitOf(state);
            }
        }

        switch (command)
        {
            case "tools":
            {
                var list = await AgentPipe.AskAsync(pipe, new JsonObject { ["list"] = true }, TimeSpan.FromSeconds(10), CancellationToken.None);
                var tools = list?["tools"] as JsonArray ?? new JsonArray();
                if (json) { Console.WriteLine(tools.ToJsonString()); return Ok; }
                if (tools.Count == 0) Console.WriteLine("Nothing: AI apps and agents are turned off in VeraXfer's Settings.");
                foreach (var t in tools) Console.WriteLine($"{t!["name"]}\t{(t["acts"]?.GetValue<bool>() == true ? "acts" : "looks")}\t{t["description"]}");
                return Ok;
            }
            case "queue":
                return Done(await Call("list_transfers", VxCommands.Limit(One("--limit"))), VxCommands.QueueLines);
            case "status":
                return pos.Count == 0 ? Done(await Call("diagnose", new JsonObject()), VxCommands.Diagnosis) : Done(await Call("transfer", new JsonObject { ["id"] = pos[0] }), VxCommands.Line);
            case "diagnose":
                return Done(await Call("diagnose", new JsonObject()), VxCommands.Diagnosis);
            case "servers":
                return Done(await Call("list_servers", new JsonObject()), VxCommands.ServerLines);
            case "download" or "deliver":
            {
                if (pos.Count != 1) return Wrong($"Use: vxcli {command} <url>.");
                var a = new JsonObject { ["url"] = pos[0] };
                if (opts.TryGetValue("--server", out var to)) a["servers"] = new JsonArray(to.Select(x => (JsonNode?)x).ToArray());
                if (One("--sha256") is { } sha) a["sha256"] = sha;
                if (One("--name") is { } name) a["name"] = name;
                return await Follow(await Call("download", a));
            }
            case "upload" or "send":
            {
                if (pos.Count != 1 || !opts.TryGetValue("--server", out var servers)) return Wrong("Use: vxcli upload <file> --server <name>.");
                var a = new JsonObject { ["file"] = Path.GetFullPath(pos[0]), ["servers"] = new JsonArray(servers.Select(s => (JsonNode?)s).ToArray()) };
                if (One("--name") is { } name) a["name"] = name;
                return await Follow(await Call("send", a));
            }
            case "fetch":
                if (pos.Count != 2) return Wrong("Use: vxcli fetch <server> <path>.");
                return await Follow(await Call("fetch", new JsonObject { ["server"] = pos[0], ["path"] = pos[1] }));
            case "wait":
            {
                if (pos.Count != 1) return Wrong("Use: vxcli wait <id>.");
                var a = new JsonObject { ["id"] = pos[0] };
                if (One("--seconds") is { } s) { if (!int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return Wrong("--seconds is a whole number."); a["seconds"] = n; }
                return Done(await Call("wait", a), VxCommands.Line);
            }
            case "pause" or "resume" or "cancel":
                if (pos.Count != 1) return Wrong($"Use: vxcli {command} <id>.");
                return Done(await Call(command, new JsonObject { ["id"] = pos[0] }), VxCommands.ChangedLine);
            case "retry":
                if (!flags.Contains("--failed")) return Wrong("Use: vxcli retry --failed.");
                return Done(await Call("retry_failed", new JsonObject()), VxCommands.RetryLines);
            case "limit":
            {
                if (pos.Count != 1 || VxCommands.ParseSpeed(pos[0]) is not { } mbps) return Wrong("Use: vxcli limit 10MB/s  (or 80Mbps, or off).");
                return Done(await Call("speed_limit", new JsonObject { ["mbps"] = mbps }), VxCommands.LimitLine);
            }
            case "history":
            {
                var r = await Call("history", VxCommands.Limit(One("--limit") ?? "200"));
                if (!r.Ok || One("--last") is not { } last) return Done(r, VxCommands.HistoryLines);
                if (VxCommands.ParseAge(last) is not { } age) return Wrong("--last is like 24h, 7d or 30m.");
                var since = DateTimeOffset.UtcNow - age;
                var kept = new JsonArray(JsonNode.Parse(r.Text)!.AsArray().Where(x => DateTimeOffset.TryParse(x?["finished"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var f) && f >= since).Select(x => x!.DeepClone()).ToArray());
                return Done((true, kept.ToJsonString()), VxCommands.HistoryLines);
            }
            case "verify":
            {
                if (pos.Count != 1) return Wrong("Use: vxcli verify <file> [--sha256 <hash>].");
                var a = new JsonObject { ["file"] = Path.GetFullPath(pos[0]) };
                if (One("--sha256") is { } sha) a["sha256"] = sha;
                var r = await Call("verify", a);
                var code = Done(r, VxCommands.VerifyLine);
                return code == Ok && r.Ok && JsonNode.Parse(r.Text)?["matches"] is JsonValue m && !m.GetValue<bool>() ? Mismatch : code;
            }
            case "call":
            {
                if (pos.Count != 1) return Wrong("Use: vxcli call <tool> [--args <json>].");
                JsonObject a;
                try { a = One("--args") is { } j ? JsonNode.Parse(j) as JsonObject ?? throw new JsonException() : new JsonObject(); }
                catch (JsonException) { return Wrong("--args must be a JSON object."); }
                var r = await Call(pos[0], a);
                Console.WriteLine(new JsonObject { ["ok"] = r.Ok, ["result"] = Parsed(r.Text) }.ToJsonString());
                return r.Ok ? Ok : VxCommands.Refusal(r.Text);
            }
        }
        return Wrong($"Unknown command '{command}'.");
    }

    private static JsonNode? Parsed(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return JsonValue.Create(text); }
    }

    private static int Say(bool json, int code, string message)
    {
        if (json) Console.WriteLine(new JsonObject { ["ok"] = false, ["exit"] = code, ["error"] = message }.ToJsonString());
        else Console.Error.WriteLine("vxcli: " + message);
        return code;
    }

    private static int Wrong(string message)
    {
        Console.Error.WriteLine("vxcli: " + message + " Try vxcli --help.");
        return Usage;
    }

    /// <summary>Opens VeraXfer from beside vxcli, minimized, and waits up to 20 s for it to answer.</summary>
    private static async Task<bool> StartAsync(string pipe)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "VeraXfer.exe");
        if (!File.Exists(exe)) return false;
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized, WorkingDirectory = AppContext.BaseDirectory })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500);
            if (await AgentPipe.AskAsync(pipe, new JsonObject { ["list"] = true }, TimeSpan.FromSeconds(5), CancellationToken.None) != null) return true;
        }
        return false;
    }
}
