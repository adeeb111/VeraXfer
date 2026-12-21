// VeraXfer Terminal: VeraXfer's own commands, the same as vxcli's (VxCommands.Help), with the same arguments, the same tool
// calls and the same exit codes as AppCommands. They reach the app only through the host's Call (AgentDesk.CallAsync), so a
// transfer started here is a row in VeraXfer's list like any other, under the same rules and the same yes.
#nullable disable
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Agents;

namespace Veraxfer.Engine.Terminal;

public sealed partial class Shell
{
    /// <summary>How often --wait reports progress while it follows a transfer.</summary>
    const int VxWaitSeconds = 5;

    // one call to VeraXfer, from the shell's worker thread (never the window's). Ctrl+C stops it
    AgentResult VxCall(string tool, JsonObject args, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(args.ToJsonString());
            return host.Call(tool, doc.RootElement.Clone(), ct).GetAwaiter().GetResult() ?? AgentResult.Fail("VeraXfer didn't answer.");
        }
        catch (OperationCanceledException) { return AgentResult.Fail("stopped"); }
    }

    // the commands' needs: looking is Look; starting, stopping or changing a transfer or the limit is Act (and moving bytes
    // is traffic too); call is what its tool is. -1: not one of them
    int VxNeeds(string low, List<string> args, List<string> why)
    {
        if (low == "vxcli") { if (args.Count == 0) return 0; low = args[0].ToLowerInvariant(); args = args.Skip(1).ToList(); if (!VxCommands.Has(low)) return 0; }
        if (!VxCommands.Has(low)) return -1;
        if (low == "wait" && !IsVxWait(args)) return -1;
        if (low == "call")
        {
            var tool = args.FirstOrDefault(z => !z.StartsWith("--", StringComparison.Ordinal));
            var t = AgentDesk.Tools.FirstOrDefault(x => x.Name == tool);
            if (t == null) { why.Add("call of a tool that can't be told first"); return NeedAct; }
            if (t.Needs != AgentLevel.Act) return 0;
            why.Add(tool + " changes VeraXfer's transfers");
            return NeedAct | (tool is "download" or "send" or "fetch" or "resume" or "retry_failed" ? NeedTraffic : 0);
        }
        if (!VxCommands.Acts.Contains(low)) return 0;
        why.Add(low + (VxCommands.Moves.Contains(low) ? " starts a transfer" : " changes VeraXfer's transfers or its limit"));
        return NeedAct | (VxCommands.Moves.Contains(low) ? NeedTraffic : 0);
    }

    // bash's own wait (no id, %1, a job number) stays the shell's; a transfer id or --seconds/--json is VeraXfer's
    static bool IsVxWait(List<string> args) => args.Count > 0 && (Guid.TryParse(args[0], out _) || args.Any(z => z.StartsWith("--", StringComparison.Ordinal)));

    // int.MinValue: not one of VeraXfer's commands
    int VxCmd(string low, List<string> args, ShCtx c)
    {
        bool typedVx = low == "vxcli";
        if (typedVx)
        {
            /* people paste vxcli lines: vxcli <command> ... runs the same command here */
            if (args.Count == 0 || args[0] is "-h" or "--help" or "help")
            {
                foreach (var h in VxCommands.Help.Values) OL(c, h, ShFg);
                return args.Count == 0 ? VxCommands.Usage : VxCommands.Ok;
            }
            low = args[0].ToLowerInvariant(); args = args.Skip(1).ToList();
            if (!VxCommands.Has(low)) { Err(c, "vxcli: " + low + " - in the Terminal, vxcli runs VeraXfer's own commands (help vxcli lists them); the others are vxcli's own, outside VeraXfer"); return VxCommands.Usage; }
        }
        else if (!VxCommands.Has(low)) return int.MinValue;
        if (low == "wait" && !typedVx && !IsVxWait(args)) return int.MinValue;
        return VxRun(low, args, c);
    }

    int VxRun(string command, List<string> args, ShCtx c)
    {
        var pos = new List<string>();
        var opts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        int Wrong(string message) { Err(c, command + ": " + message + " (help " + command + ")"); return VxCommands.Usage; }
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) { pos.Add(a); continue; }
            var n = a.ToLowerInvariant();
            if (VxCommands.IsFlag.Contains(n)) { flags.Add(n); continue; }
            if (!VxCommands.TakesValue.Contains(n)) return Wrong($"'{a}' is not an option of {command}.");
            if (i + 1 >= args.Count) return Wrong($"{a} needs a value.");
            if (!opts.TryGetValue(n, out var l)) opts[n] = l = new List<string>();
            l.Add(args[++i]);
        }
        string One(string n) => opts.TryGetValue(n, out var l) ? l[^1] : null;
        var json = flags.Contains("--json") || command == "call";
        var ct = c.Job.Cts.Token;
        if (command == "deliver" && !opts.ContainsKey("--server")) return Wrong("Use: deliver <url> --server <name> --sha256 <hash>.");
        /* VeraXfer delivers to a server only a download that matched its SHA-256: said here, before anything is asked */
        if ((command == "deliver" || (command == "download" && opts.ContainsKey("--server"))) && !opts.ContainsKey("--sha256"))
            return Wrong($"Use: {command} <url> --server <name> --sha256 <hash> - nothing reaches a server unless the download matched its SHA-256.");

        AgentResult Call(string tool, JsonObject a) => VxCall(tool, a, ct);

        int Done(AgentResult r, Func<JsonNode, string> plain = null)
        {
            if (!r.Ok)
            {
                if (c.Job.Cancel) return 130;
                Err(c, command + ": " + r.Text);
                return VxCommands.Refusal(r.Text);
            }
            if (json) { OL(c, r.Text.TrimEnd('\n')); return VxCommands.Ok; }
            JsonNode n;
            try { n = JsonNode.Parse(r.Text); }
            catch (JsonException) { n = null; }
            string text = n != null && plain != null ? plain(n) : r.Text;
            if (text.Length > 0) OL(c, text.TrimEnd('\n'));
            return VxCommands.Ok;
        }

        int Follow(AgentResult started)
        {
            if (!started.Ok || !flags.Contains("--wait")) return Done(started, VxCommands.Line);
            string id;
            try { id = (string)JsonNode.Parse(started.Text)?["id"]; }
            catch (JsonException) { id = null; }
            if (id == null) return Done(started, VxCommands.Line);
            if (!json && !flags.Contains("--quiet")) ErrRaw(c, VxCommands.Line(JsonNode.Parse(started.Text)) + "\n", ShDim);
            while (true)
            {
                if (c.Job.Cancel) return 130;
                var r = Call("wait", new JsonObject { ["id"] = id, ["seconds"] = VxWaitSeconds });
                if (!r.Ok) return Done(r);
                JsonNode now = JsonNode.Parse(r.Text);
                var state = (string)now?["state"];
                if (VxCommands.StillGoing(state)) { if (!json && !flags.Contains("--quiet")) ErrRaw(c, VxCommands.Line(now) + "\n", ShDim); continue; }
                Done(r, VxCommands.Line);
                return VxCommands.ExitOf(state);
            }
        }

        // a path in the shell -> the real file VeraXfer is given. Only /downloads: VeraXfer sends and checks only files in its
        // download folder (it checks that again)
        string RealFile(string p, out int fail)
        {
            fail = 0;
            string v = Abs(p), r = Real(v);
            if (!v.StartsWith("/downloads/", StringComparison.Ordinal)) { Err(c, command + ": " + p + ": only files in /downloads - VeraXfer sends and checks files in its download folder (cp it there first)"); fail = VxCommands.Failed; return null; }
            if (r == null || !File.Exists(r)) { Err(c, command + ": " + p + ": no such file in /downloads" + Near(p)); fail = VxCommands.Failed; return null; }
            return Path.GetFullPath(r);
        }

        switch (command)
        {
            case "tools":
            {
                /* every tool AgentDesk has; which of them VeraXfer allows now is its Settings' choice, and a refusal says so */
                if (json)
                {
                    OL(c, new JsonArray(AgentDesk.Tools.Select(t => (JsonNode)new JsonObject { ["name"] = t.Name, ["acts"] = t.Needs == AgentLevel.Act, ["description"] = t.Description }).ToArray()).ToJsonString());
                    return VxCommands.Ok;
                }
                foreach (var t in AgentDesk.Tools) OL(c, $"{t.Name}\t{(t.Needs == AgentLevel.Act ? "acts" : "looks")}\t{t.Description}");
                return VxCommands.Ok;
            }
            case "queue":
                return Done(Call("list_transfers", VxCommands.Limit(One("--limit"))), VxCommands.QueueLines);
            case "status":
                return pos.Count == 0 ? Done(Call("diagnose", new JsonObject()), VxCommands.Diagnosis) : Done(Call("transfer", new JsonObject { ["id"] = pos[0] }), VxCommands.Line);
            case "diagnose":
                return Done(Call("diagnose", new JsonObject()), VxCommands.Diagnosis);
            case "servers":
                return Done(Call("list_servers", new JsonObject()), VxCommands.ServerLines);
            case "download" or "deliver":
            {
                if (pos.Count != 1) return Wrong($"Use: {command} <url>.");
                var a = new JsonObject { ["url"] = pos[0] };
                if (opts.TryGetValue("--server", out var to)) a["servers"] = new JsonArray(to.Select(x => (JsonNode)x).ToArray());
                if (One("--sha256") is { } sha) a["sha256"] = sha;
                if (One("--name") is { } name) a["name"] = name;
                return Follow(Call("download", a));
            }
            case "upload" or "send":
            {
                if (pos.Count != 1 || !opts.TryGetValue("--server", out var servers)) return Wrong("Use: upload <file> --server <name>.");
                var file = RealFile(pos[0], out var fail); if (file == null) return fail;
                var a = new JsonObject { ["file"] = file, ["servers"] = new JsonArray(servers.Select(s => (JsonNode)s).ToArray()) };
                if (One("--name") is { } name) a["name"] = name;
                return Follow(Call("send", a));
            }
            case "fetch":
                if (pos.Count != 2) return Wrong("Use: fetch <server> <path>.");
                return Follow(Call("fetch", new JsonObject { ["server"] = pos[0], ["path"] = pos[1] }));
            case "wait":
            {
                if (pos.Count != 1) return Wrong("Use: wait <id>.");
                var a = new JsonObject { ["id"] = pos[0] };
                if (One("--seconds") is { } s) { if (!int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return Wrong("--seconds is a whole number."); a["seconds"] = n; }
                return Done(Call("wait", a), VxCommands.Line);
            }
            case "pause" or "resume" or "cancel":
                if (pos.Count != 1) return Wrong($"Use: {command} <id>.");
                return Done(Call(command, new JsonObject { ["id"] = pos[0] }), VxCommands.ChangedLine);
            case "retry":
                if (!flags.Contains("--failed")) return Wrong("Use: retry --failed.");
                return Done(Call("retry_failed", new JsonObject()), VxCommands.RetryLines);
            case "limit":
            {
                if (pos.Count != 1 || VxCommands.ParseSpeed(pos[0]) is not { } mbps) return Wrong("Use: limit 10MB/s  (or 80Mbps, or off).");
                return Done(Call("speed_limit", new JsonObject { ["mbps"] = mbps }), VxCommands.LimitLine);
            }
            case "history":
            {
                var r = Call("history", VxCommands.Limit(One("--limit") ?? "200"));
                if (!r.Ok || One("--last") is not { } last) return Done(r, VxCommands.HistoryLines);
                if (VxCommands.ParseAge(last) is not { } age) return Wrong("--last is like 24h, 7d or 30m.");
                var since = DateTimeOffset.UtcNow - age;
                var kept = new JsonArray(JsonNode.Parse(r.Text)!.AsArray().Where(x => DateTimeOffset.TryParse((string)x?["finished"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var f) && f >= since).Select(x => x!.DeepClone()).ToArray());
                return Done(new AgentResult(true, kept.ToJsonString()), VxCommands.HistoryLines);
            }
            case "verify":
            {
                if (pos.Count != 1) return Wrong("Use: verify <file> [--sha256 <hash>].");
                var file = RealFile(pos[0], out var fail); if (file == null) return fail;
                var a = new JsonObject { ["file"] = file };
                if (One("--sha256") is { } sha) a["sha256"] = sha;
                var r = Call("verify", a);
                int code = Done(r, VxCommands.VerifyLine);
                try { return code == VxCommands.Ok && r.Ok && JsonNode.Parse(r.Text)?["matches"] is JsonValue m && !m.GetValue<bool>() ? VxCommands.Mismatch : code; }
                catch (JsonException) { return code; }
            }
            case "call":
            {
                if (pos.Count != 1) return Wrong("Use: call <tool> [--args <json>].");
                JsonObject a;
                try { a = One("--args") is { } j ? JsonNode.Parse(j) as JsonObject ?? throw new JsonException() : new JsonObject(); }
                catch (JsonException) { return Wrong("--args must be a JSON object."); }
                var r = Call(pos[0], a);
                JsonNode result;
                try { result = JsonNode.Parse(r.Text); }
                catch (JsonException) { result = JsonValue.Create(r.Text); }
                OL(c, new JsonObject { ["ok"] = r.Ok, ["result"] = result }.ToJsonString());
                return r.Ok ? VxCommands.Ok : VxCommands.Refusal(r.Text);
            }
        }
        return Wrong($"Unknown command '{command}'.");
    }
}
