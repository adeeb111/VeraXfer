using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Agents;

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

    public static readonly Dictionary<string, string> Help = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tools"] = "vxcli tools [--json]\n  What VeraXfer lets agents and scripts do now (depends on Settings > AI apps and agents).",
        ["queue"] = "vxcli queue [--limit <n>] [--json]\n  The transfers in VeraXfer's list, newest first.",
        ["status"] = "vxcli status [<id>] [--json]\n  One transfer, or with no id: what is running, how fast and why, what failed, and the speed limit.",
        ["download"] = "vxcli download <url> [--sha256 <hash>] [--name <file>] [--server <name>]... [--wait] [--json]\n  Add a download to VeraXfer's list. --wait follows it to the end (exit 0 done, 1 failed, 3 hash mismatch, 4 paused, 5 delivered to only some servers).",
        ["deliver"] = "vxcli deliver <url> --server <name>... [--sha256 <hash>] [--name <file>] [--wait] [--json]\n  Download, check the SHA-256, deliver to your servers, check it there, and keep the copy it replaces as a backup (if that server keeps backups).\n  Nothing reaches a server unless the download matched. download --server does the same.",
        ["upload"] = "vxcli upload <file> --server <name>... [--name <file>] [--wait] [--json]\n  Send a file from VeraXfer's download folder to servers you added in VeraXfer, checked there afterwards. (send is the same.)",
        ["fetch"] = "vxcli fetch <server> <path> [--wait] [--json]\n  Copy a file from one of your servers into VeraXfer's download folder.",
        ["wait"] = "vxcli wait <id> [--seconds <n>] [--json]\n  Wait for a transfer to finish, fail or pause.",
        ["pause"] = "vxcli pause <id>  |  vxcli resume <id>  |  vxcli cancel <id>\n  Pause, continue, or stop and take off the list (an unfinished download's partial file goes too).",
        ["retry"] = "vxcli retry --failed [--json]\n  Continue every failed transfer from where it stopped.",
        ["limit"] = "vxcli limit <speed>  (e.g. 10MB/s, 80Mbps, off)\n  Set VeraXfer's download speed limit.",
        ["history"] = "vxcli history [--limit <n>] [--last <24h|7d|30m>] [--json]\n  Finished transfers, newest first.",
        ["servers"] = "vxcli servers [--json]\n  Your servers in VeraXfer, by name. No passwords.",
        ["diagnose"] = "vxcli diagnose [--json]\n  Why transfers are slow or failed, with VeraXfer's verdict.",
        ["call"] = "vxcli call <tool> [--args <json>]\n  Any tool from vxcli tools, with its arguments as JSON (for agents). Always prints JSON.",
    };

    private static readonly HashSet<string> Names = new(Help.Keys.Concat(new[] { "resume", "cancel", "send" }), StringComparer.OrdinalIgnoreCase);

    public static bool Has(string command) => Names.Contains(command);

    public static async Task<int> RunAsync(string[] args)
    {
        var command = args[0].ToLowerInvariant();
        var pos = new List<string>();
        var opts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var takesValue = new HashSet<string>(StringComparer.Ordinal) { "--sha256", "--name", "--server", "--seconds", "--limit", "--last", "--args" };
        var isFlag = new HashSet<string>(StringComparer.Ordinal) { "--json", "--wait", "--failed", "--start", "--quiet" };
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
            if (!r.Ok) return Say(json, Refusal(r.Text), r.Text);
            if (json) { Console.WriteLine(r.Text); return Ok; }
            JsonNode? n;
            try { n = JsonNode.Parse(r.Text); }
            catch (JsonException) { n = null; }
            Console.WriteLine(n != null && plain != null ? plain(n) : r.Text);
            return Ok;
        }

        async Task<int> Follow((bool Ok, string Text) started)
        {
            if (!started.Ok || !flags.Contains("--wait")) return Done(started, Line);
            var id = JsonNode.Parse(started.Text)?["id"]?.GetValue<string>();
            if (id == null) return Done(started, Line);
            while (true)
            {
                var r = await Call("wait", new JsonObject { ["id"] = id, ["seconds"] = 60 });
                if (!r.Ok) return Done(r);
                var state = JsonNode.Parse(r.Text)?["state"]?.GetValue<string>();
                if (state is "Running" or "Queued" or "Delivering" or "Verifying" or "Waiting") { if (!json && !flags.Contains("--quiet")) Console.Error.WriteLine("vxcli: " + Line(JsonNode.Parse(r.Text)!)); continue; }
                Done(r, Line);
                return state switch { "Completed" => Ok, "VerificationFailed" => Mismatch, "Paused" => Paused, "PartlyDelivered" => Partly, _ => Failed };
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
                return Done(await Call("list_transfers", Limit(One("--limit"))), n => string.Join("\n", n.AsArray().Select(x => Line(x!))));
            case "status":
                return pos.Count == 0 ? Done(await Call("diagnose", new JsonObject()), Diagnosis) : Done(await Call("transfer", new JsonObject { ["id"] = pos[0] }), Line);
            case "diagnose":
                return Done(await Call("diagnose", new JsonObject()), Diagnosis);
            case "servers":
                return Done(await Call("list_servers", new JsonObject()), n => string.Join("\n", n.AsArray().Select(x => $"{x!["name"]}\t{x["kind"]}\t{x["address"]}\t{x["folder"]}")));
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
                return Done(await Call("wait", a), Line);
            }
            case "pause" or "resume" or "cancel":
                if (pos.Count != 1) return Wrong($"Use: vxcli {command} <id>.");
                return Done(await Call(command, new JsonObject { ["id"] = pos[0] }), n => n["removed"] != null ? $"{n["file"]}: removed" : Line(n));
            case "retry":
                if (!flags.Contains("--failed")) return Wrong("Use: vxcli retry --failed.");
                return Done(await Call("retry_failed", new JsonObject()), n => n.AsArray().Count == 0 ? "Nothing has failed." : string.Join("\n", n.AsArray().Select(x => Line(x!))));
            case "limit":
            {
                if (pos.Count != 1 || ParseSpeed(pos[0]) is not { } mbps) return Wrong("Use: vxcli limit 10MB/s  (or 80Mbps, or off).");
                return Done(await Call("speed_limit", new JsonObject { ["mbps"] = mbps }), n => n["mbps"] is JsonValue v ? $"Limit: {v.GetValue<double>().ToString("0.##", CultureInfo.InvariantCulture)} Mbps" : "No limit.");
            }
            case "history":
            {
                var r = await Call("history", Limit(One("--limit") ?? "200"));
                if (!r.Ok || One("--last") is not { } last) return Done(r, HistoryLines);
                if (ParseAge(last) is not { } age) return Wrong("--last is like 24h, 7d or 30m.");
                var since = DateTimeOffset.UtcNow - age;
                var kept = new JsonArray(JsonNode.Parse(r.Text)!.AsArray().Where(x => DateTimeOffset.TryParse(x?["finished"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var f) && f >= since).Select(x => x!.DeepClone()).ToArray());
                return Done((true, kept.ToJsonString()), HistoryLines);
            }
            case "call":
            {
                if (pos.Count != 1) return Wrong("Use: vxcli call <tool> [--args <json>].");
                JsonObject a;
                try { a = One("--args") is { } j ? JsonNode.Parse(j) as JsonObject ?? throw new JsonException() : new JsonObject(); }
                catch (JsonException) { return Wrong("--args must be a JSON object."); }
                var r = await Call(pos[0], a);
                Console.WriteLine(new JsonObject { ["ok"] = r.Ok, ["result"] = Parsed(r.Text) }.ToJsonString());
                return r.Ok ? Ok : Refusal(r.Text);
            }
        }
        return Wrong($"Unknown command '{command}'.");
    }

    private static JsonNode? Parsed(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return JsonValue.Create(text); }
    }

    private static JsonObject Limit(string? n) =>
        n != null && int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? new JsonObject { ["limit"] = v } : new JsonObject();

    /// <summary>10MB/s, 10 MB/s, 80Mbps, 80, off: megabits per second (0 for no limit). Null when it isn't one.</summary>
    internal static double? ParseSpeed(string s)
    {
        s = s.Trim().Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
        if (s is "off" or "none" or "0") return 0;
        double factor = 1;
        foreach (var (end, f) in new[] { ("mb/s", 8.0), ("mbps", 1.0), ("kb/s", 0.008), ("kbps", 0.001), ("gbps", 1000.0), ("gb/s", 8000.0) })
            if (s.EndsWith(end, StringComparison.Ordinal)) { factor = f; s = s[..^end.Length]; break; }
        return double.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) && v > 0 && v * factor <= 100_000 ? v * factor : null;
    }

    internal static TimeSpan? ParseAge(string s)
    {
        if (s.Length < 2 || !int.TryParse(s[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0) return null;
        return char.ToLowerInvariant(s[^1]) switch { 'm' => TimeSpan.FromMinutes(n), 'h' => TimeSpan.FromHours(n), 'd' => TimeSpan.FromDays(n), _ => null };
    }

    /* the desk's refusals, as exit codes a script can tell apart */
    internal static int Refusal(string text) =>
        text.Contains("turned off", StringComparison.Ordinal) || text.Contains("look only", StringComparison.Ordinal) || text.Contains("Look and act", StringComparison.Ordinal) ? NotAllowed : Failed;

    private static string Line(JsonNode j)
    {
        var done = j["bytes_done"]?.GetValue<long>() ?? 0;
        var total = j["bytes_total"] is JsonValue t ? t.GetValue<long>() : (long?)null;
        var pct = total is > 0 ? $" {done * 100 / total.Value}%" : "";
        return $"{j["id"]}\t{j["kind"]}\t{j["state"]}{pct}\t{j["file"]}{(j["error"] is { } e ? "\t" + e : "")}";
    }

    private static string HistoryLines(JsonNode n) =>
        n.AsArray().Count == 0 ? "Nothing in that time." : string.Join("\n", n.AsArray().Select(x => $"{x!["finished"]}\t{x["result"]}\t{x["file"]}\t{x["sha256"]}"));

    private static string Diagnosis(JsonNode n)
    {
        var lines = new List<string>();
        foreach (var r in n["running"]?.AsArray() ?? new JsonArray())
        {
            var bps = r!["bps"] is JsonValue b ? b.GetValue<double>() : 0;
            lines.Add($"{r["file"]}: {bps / 1e6:0.00} MB/s, {r["connections"]} connections. {r["verdict"]}");
        }
        foreach (var f in n["failed"]?.AsArray() ?? new JsonArray()) lines.Add($"{f!["file"]}: failed. {f["error"]}");
        if (lines.Count == 0) lines.Add("Nothing is running and nothing has failed.");
        lines.Add(n["limit"] is JsonValue l && l.GetValue<double>() is > 0 and var v ? $"Limit: {v / 1e6:0.00} MB/s" : "No speed limit.");
        return string.Join("\n", lines);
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
