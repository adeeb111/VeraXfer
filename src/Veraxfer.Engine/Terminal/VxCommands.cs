using System.Globalization;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.Engine.Terminal;

/// <summary>
/// The commands on the running VeraXfer, one list for veraxfer (AppCommands, through AppDoor) and the Terminal (Shell, through
/// AgentDesk): each is one of the tools AI agents use, under the same rules. Their help, exit codes and the plain-text forms
/// of the tools' answers live here so both say the same.
/// </summary>
public static class VxCommands
{
    public const int Ok = 0, Failed = 1, Usage = 2, Mismatch = 3, Paused = 4, Partly = 5, RulePaused = 8, NotRunning = 9, NotAllowed = 10, Busy = 11, Declined = 12;

    public static readonly IReadOnlyDictionary<string, string> Help = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["tools"] = "veraxfer tools [--json]\n  What VeraXfer lets agents and scripts do now (depends on Settings > AI apps and agents).",
        ["queue"] = "veraxfer queue [--limit <n>] [--json]\n  The transfers in VeraXfer's list, newest first.",
        ["status"] = "veraxfer status [<id>] [--json]\n  One transfer, or with no id: what is running, how fast and why, what failed, and the speed limit.",
        ["download"] = "veraxfer download <url> [--sha256 <hash>] [--name <file>] [--server <name>]... [--wait] [--json]\n  Add a download to VeraXfer's list. --wait follows it to the end (exit 0 done, 1 failed, 3 hash mismatch, 4 paused (Ctrl+C pauses it), 5 delivered to only some servers, 8 paused by a rule).",
        ["deliver"] = "veraxfer deliver <url> --server <name>... --sha256 <hash> [--name <file>] [--wait] [--json]\n  Download, check the SHA-256, deliver to your servers, check it there, and keep the copy it replaces as a backup (if that server keeps backups).\n  Nothing reaches a server unless the download matched. download --server does the same.",
        ["upload"] = "veraxfer upload <file> --server <name>... [--name <file>] [--wait] [--json]\n  Send a file from VeraXfer's download folder to servers you added in VeraXfer, checked there afterwards. (send is the same.)",
        ["fetch"] = "veraxfer fetch <server> <path> [--wait] [--json]\n  Copy a file from one of your servers into VeraXfer's download folder.",
        ["wait"] = "veraxfer wait <id> [--seconds <n>] [--json]\n  Wait for a transfer to finish, fail or pause.",
        ["pause"] = "veraxfer pause <id>  |  veraxfer resume <id>  |  veraxfer cancel <id>\n  Pause, continue, or stop and take off the list (an unfinished download's partial file goes too).",
        ["retry"] = "veraxfer retry --failed [--json]\n  Continue every failed transfer from where it stopped.",
        ["limit"] = "veraxfer limit <speed>  (e.g. 10MB/s, 80Mbps, off)\n  Set VeraXfer's download speed limit.",
        ["history"] = "veraxfer history [--limit <n>] [--last <24h|7d|30m>] [--json]\n  Finished transfers, newest first.",
        ["servers"] = "veraxfer servers [--json]\n  Your servers in VeraXfer, by name. No passwords.",
        ["diagnose"] = "veraxfer diagnose [--json]\n  Why transfers are slow or failed, with VeraXfer's verdict.",
        ["verify"] = "veraxfer verify <file> [--sha256 <hash>] [--json]\n  The SHA-256 and size of a file in VeraXfer's download folder; with --sha256, whether it matches (exit 3 if not).",
        ["call"] = "veraxfer call <tool> [--args <json>]\n  Any tool from veraxfer tools, with its arguments as JSON (for agents). Always prints JSON.",
    };

    /// <summary>Every command name, with the ones that share a help entry (resume, cancel under pause; send under upload).</summary>
    public static readonly IReadOnlySet<string> Names = new HashSet<string>(Help.Keys.Concat(new[] { "resume", "cancel", "send" }), StringComparer.OrdinalIgnoreCase);

    public static bool Has(string command) => Names.Contains(command);

    /// <summary>Options that take a value, and plain flags (every one any command takes).</summary>
    public static readonly IReadOnlySet<string> TakesValue = new HashSet<string>(StringComparer.Ordinal) { "--sha256", "--name", "--server", "--seconds", "--limit", "--last", "--args" };
    public static readonly IReadOnlySet<string> IsFlag = new HashSet<string>(StringComparer.Ordinal) { "--json", "--wait", "--failed", "--start", "--quiet" };

    /// <summary>The options each command takes, beyond --json, --start and --quiet, which every one does.</summary>
    private static readonly IReadOnlyDictionary<string, string[]> OptionsOf = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["tools"] = Array.Empty<string>(), ["queue"] = new[] { "--limit" }, ["status"] = Array.Empty<string>(), ["diagnose"] = Array.Empty<string>(),
        ["servers"] = Array.Empty<string>(), ["download"] = new[] { "--sha256", "--name", "--server", "--wait" }, ["deliver"] = new[] { "--sha256", "--name", "--server", "--wait" },
        ["upload"] = new[] { "--name", "--server", "--wait" }, ["send"] = new[] { "--name", "--server", "--wait" }, ["fetch"] = new[] { "--wait" },
        ["wait"] = new[] { "--seconds" }, ["pause"] = Array.Empty<string>(), ["resume"] = Array.Empty<string>(), ["cancel"] = Array.Empty<string>(),
        ["retry"] = new[] { "--failed" }, ["limit"] = Array.Empty<string>(), ["history"] = new[] { "--limit", "--last" },
        ["verify"] = new[] { "--sha256" }, ["call"] = new[] { "--args" },
    };

    /// <summary>Whether <paramref name="command"/> takes <paramref name="option"/> (lower case, with its dashes).</summary>
    public static bool Takes(string command, string option) =>
        option is "--json" or "--start" or "--quiet" || OptionsOf.TryGetValue(command, out var o) && o.Contains(option, StringComparer.Ordinal);

    /// <summary>
    /// A command line split into positional arguments, options with their values and flags. Null, with why, when an option
    /// isn't one of this command's, or a value is missing or is another option (<c>--name --wait</c>).
    /// </summary>
    public static (List<string> Pos, Dictionary<string, List<string>> Opts, HashSet<string> Flags)? Parse(string command, IReadOnlyList<string> args, int from, out string why)
    {
        why = "";
        var pos = new List<string>();
        var opts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (var i = from; i < args.Count; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) { pos.Add(a); continue; }
            var n = a.ToLowerInvariant();
            if (!Takes(command, n) || !(IsFlag.Contains(n) || TakesValue.Contains(n))) { why = $"'{a}' is not an option of {command}."; return null; }
            if (IsFlag.Contains(n)) { flags.Add(n); continue; }
            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal)) { why = $"{a} needs a value."; return null; }
            if (!opts.TryGetValue(n, out var l)) opts[n] = l = new List<string>();
            l.Add(args[++i]);
        }
        return (pos, opts, flags);
    }

    /// <summary>Starts, stops or changes a transfer or the limit (the person's yes may be asked in VeraXfer).</summary>
    public static readonly IReadOnlySet<string> Acts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "download", "deliver", "upload", "send", "fetch", "pause", "resume", "cancel", "retry", "limit" };

    /// <summary>Also moves bytes over the network (VeraXfer does it, through its engine).</summary>
    public static readonly IReadOnlySet<string> Moves = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "download", "deliver", "upload", "send", "fetch", "resume", "retry" };

    /// <summary>The transfer states a --wait keeps following (JobState's names, as the tools give them).</summary>
    public static bool StillGoing(string? state) => state is nameof(JobState.Running) or nameof(JobState.Queued) or nameof(JobState.Delivering);

    /// <summary>The exit code of a transfer that stopped in this state.</summary>
    public static int ExitOf(string? state) => state switch
    {
        nameof(JobState.Completed) => Ok, nameof(JobState.VerificationFailed) => Mismatch, nameof(JobState.Paused) => Paused,
        nameof(JobState.PartlyDelivered) => Partly, _ => Failed,
    };

    /// <summary>The exit code of a transfer as the tools give it: paused by a rule (battery, schedule: paused_for) is 8, as veraxfer get says.</summary>
    public static int ExitOf(JsonNode transfer)
    {
        var state = transfer["state"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return state == nameof(JobState.Paused) && transfer["paused_for"] != null ? RulePaused : ExitOf(state);
    }

    /// <summary>10MB/s, 10 MB/s, 80Mbps, 80, off: megabits per second (0 for no limit). Null when it isn't one.</summary>
    public static double? ParseSpeed(string s)
    {
        s = s.Trim().Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
        if (s is "off" or "none" or "0") return 0;
        double factor = 1;
        foreach (var (end, f) in new[] { ("mb/s", 8.0), ("mbps", 1.0), ("kb/s", 0.008), ("kbps", 0.001), ("gbps", 1000.0), ("gb/s", 8000.0) })
            if (s.EndsWith(end, StringComparison.Ordinal)) { factor = f; s = s[..^end.Length]; break; }
        if (s.Length == 0 || !double.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v)) return null;
        /* 0, 0.0 or 0MB/s is no limit, like off */
        return v == 0 ? 0 : v * factor <= 100_000 ? v * factor : null;
    }

    /// <summary>24h, 7d, 30m. Null when it isn't one.</summary>
    public static TimeSpan? ParseAge(string s)
    {
        if (s.Length < 2 || !int.TryParse(s[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0) return null;
        return char.ToLowerInvariant(s[^1]) switch { 'm' => TimeSpan.FromMinutes(n), 'h' => TimeSpan.FromHours(n), 'd' => TimeSpan.FromDays(n), _ => null };
    }

    /// <summary>The desk's refusals, as exit codes a script can tell apart.</summary>
    public static int Refusal(string text) =>
        text.Contains("turned off", StringComparison.Ordinal) || text.Contains("look only", StringComparison.Ordinal) || text.Contains("Look and act", StringComparison.Ordinal) ? NotAllowed
        : text.StartsWith(DeclinedText, StringComparison.Ordinal) ? Declined : Failed;

    /// <summary>How the desk says the person answered no (or did not answer); <see cref="Refusal"/> keys on it.</summary>
    public const string DeclinedText = "The person didn't allow it";

    /// <summary>{"limit": n} for a whole number above 0, {} for none; null when it isn't one (a usage error).</summary>
    public static JsonObject? TryLimit(string? n) =>
        n == null ? new JsonObject()
        : int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v > 0 ? new JsonObject { ["limit"] = v } : null;

    /// <summary>One transfer on one line: id, kind, state and percent, file, error.</summary>
    public static string Line(JsonNode j)
    {
        var done = j["bytes_done"]?.GetValue<long>() ?? 0;
        var total = j["bytes_total"] is JsonValue t ? t.GetValue<long>() : (long?)null;
        var pct = total is > 0 ? $" {done * 100 / total.Value}%" : "";
        return $"{j["id"]}\t{j["kind"]}\t{j["state"]}{pct}\t{j["file"]}{(j["error"] is { } e ? "\t" + e : "")}";
    }

    public static string QueueLines(JsonNode n) => string.Join("\n", n.AsArray().Select(x => Line(x!)));

    public static string ServerLines(JsonNode n) => string.Join("\n", n.AsArray().Select(x => $"{x!["name"]}\t{x["kind"]}\t{x["address"]}\t{x["folder"]}"));

    public static string HistoryLines(JsonNode n) =>
        n.AsArray().Count == 0 ? "Nothing in that time." : string.Join("\n", n.AsArray().Select(x => $"{x!["finished"]}\t{x["result"]}\t{x["file"]}\t{x["sha256"]}"));

    public static string ChangedLine(JsonNode n) => n["removed"] != null ? $"{n["file"]}: removed" : Line(n);

    public static string RetryLines(JsonNode n) => n.AsArray().Count == 0 ? "Nothing has failed." : string.Join("\n", n.AsArray().Select(x => Line(x!)));

    public static string LimitLine(JsonNode n) => n["mbps"] is JsonValue v ? $"Limit: {v.GetValue<double>().ToString("0.##", CultureInfo.InvariantCulture)} Mbps" : "No limit.";

    public static string VerifyLine(JsonNode n) => $"{n["sha256"]}  {n["file"]}  {n["size"]} bytes{(n["matches"] is JsonValue m ? (m.GetValue<bool>() ? "  matches" : "  DOES NOT MATCH") : "")}";

    public static string Diagnosis(JsonNode n)
    {
        var lines = new List<string>();
        foreach (var r in n["running"]?.AsArray() ?? new JsonArray())
        {
            var bps = r!["bps"] is JsonValue b ? b.GetValue<double>() : 0;
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"{r["file"]}: {bps / 1e6:0.00} MB/s, {r["connections"]} connections. {r["verdict"]}"));
        }
        foreach (var f in n["failed"]?.AsArray() ?? new JsonArray()) lines.Add($"{f!["file"]}: failed. {f["error"]}");
        if (lines.Count == 0) lines.Add("Nothing is running and nothing has failed.");
        lines.Add(n["limit"] is JsonValue l && l.GetValue<double>() is > 0 and var v ? string.Create(CultureInfo.InvariantCulture, $"Limit: {v / 1e6:0.00} MB/s") : "No speed limit.");
        return string.Join("\n", lines);
    }
}
