using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Veraxfer.Engine.Store;

namespace Veraxfer.Engine.Delivery;

/// <summary>A named set of servers or devices to send one file to, e.g. "Lab routers".</summary>
public sealed class DeviceGroup
{
    public string Name { get; set; } = "";
    public List<string> Servers { get; set; } = new();
    public override string ToString() => $"{Name} ({Servers.Count})";
}

/// <summary>Strong hashes only: MD5 is broken and VeraXfer's build refuses it.</summary>
public enum DeviceHash { Sha256, Sha512 }

/// <summary>A ready-made check command for a kind of device; {path} is the file on the device.</summary>
public sealed record DeviceCheckPreset(string Name, string Command, DeviceHash Hash);

/// <summary>
/// Checking a file on a network device with the device's own command, over SSH, after the upload.
/// The answer is untrusted text: only a hex run of exactly the hash's length counts.
/// </summary>
public static partial class DeviceCheck
{
    public static readonly DeviceCheckPreset[] Presets =
    {
        new("Juniper Junos", "file checksum sha-256 {path}", DeviceHash.Sha256),
        new("Cisco IOS / IOS-XE", "verify /sha512 {path}", DeviceHash.Sha512),
        new("Linux / BSD (sha256sum)", "sha256sum {path}", DeviceHash.Sha256),
    };

    /// <summary>
    /// The command with the path put in. Device shells aren't POSIX shells and can't be quoted the same way,
    /// so a path with anything but letters, digits and . _ - / : + @ is refused instead.
    /// </summary>
    public static string Command(string template, string path)
    {
        if (!template.Contains("{path}", StringComparison.Ordinal)) throw new ArgumentException("The check command needs {path} where the file goes.");
        if (template.Any(char.IsControl) || template.Contains(';') || template.Contains('|') || template.Contains('`') || template.Contains("$("))
            throw new ArgumentException("The check command can't chain other commands.");
        if (path.Length == 0 || !SafePath().IsMatch(path)) throw new ArgumentException($"The path {path} can't be passed to a device command safely.");
        return template.Replace("{path}", path, StringComparison.Ordinal);
    }

    /// <summary>
    /// The hash in a device's answer: the first hex run of exactly the right length, lower case. Devices echo the path,
    /// so the path and file name are taken out first: a file named after a hash is never read as its own hash.
    /// </summary>
    public static string? Extract(string? output, DeviceHash kind, string? path = null)
    {
        if (output == null) return null;
        if (!string.IsNullOrEmpty(path))
        {
            output = output.Replace(path, " ", StringComparison.OrdinalIgnoreCase);
            var name = path[(path.LastIndexOfAny(new[] { '/', ':' }) + 1)..];
            if (name.Length > 0) output = output.Replace(name, " ", StringComparison.OrdinalIgnoreCase);
        }
        var len = Length(kind);
        foreach (Match m in HexRun().Matches(output))
            if (m.Value.Length == len) return m.Value.ToLowerInvariant();
        return null;
    }

    public static int Length(DeviceHash kind) => kind == DeviceHash.Sha512 ? 128 : 64;

    /// <summary>
    /// The local file as it is now, read once: its SHA-256 and its hash of the device's kind (lower-case hex), so the
    /// device's answer can be tied back to the SHA-256 the file was checked against.
    /// </summary>
    public static async Task<(string Sha256, string Device)> LocalAsync(string path, DeviceHash kind, CancellationToken ct)
    {
        await using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var other = kind == DeviceHash.Sha512 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA512) : null;
        var buffer = new byte[1 << 20];
        int n;
        while ((n = await f.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            sha256.AppendData(buffer, 0, n);
            other?.AppendData(buffer, 0, n);
        }
        var sha = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
        return (sha, other != null ? Convert.ToHexString(other.GetHashAndReset()).ToLowerInvariant() : sha);
    }

    /// <summary>
    /// Letters, digits and . _ / : + @ - only: nothing a shell or device CLI reads as syntax. Never starting with '-',
    /// which a command would take as one of its options (a server file named "-r").
    /// </summary>
    public static bool IsSafePath(string path) => !path.StartsWith('-') && SafePath().IsMatch(path);

    [GeneratedRegex(@"^[A-Za-z0-9._/:+@\-]+$")]
    private static partial Regex SafePath();

    [GeneratedRegex("[0-9A-Fa-f]+")]
    private static partial Regex HexRun();
}

/// <summary>A server type that can run a device's own check command (SSH).</summary>
public interface IDeviceCheck
{
    /// <summary>The command's output, or null when the device refused or the command failed.</summary>
    Task<string?> RunCheckAsync(string command, CancellationToken ct);
}

/// <summary>One file sent to many places: a table of where it went and how it was checked, as CSV or a readable page.</summary>
public static class DeliveryReport
{
    public static string Csv(TransferRecord r)
    {
        var sb = new StringBuilder("file,sha256,destination,outcome,check,path,attempts,host_key,finished,after_output\n");
        foreach (var d in r.Deliveries)
            sb.AppendLine(string.Join(",", new[] { r.FileName, r.Sha256 ?? "", d.Destination, d.Outcome, d.Verification, d.RemotePath, d.Attempts.ToString(CultureInfo.InvariantCulture), d.HostKey ?? "", d.At.ToString("s", CultureInfo.InvariantCulture), d.AfterOutput ?? "" }.Select(Cell)));
        return sb.ToString();
    }

    /// <summary>A cell that a spreadsheet won't run as a formula, with quotes doubled.</summary>
    public static string Cell(string v)
    {
        if (v.Length > 0 && "=+-@\t\r".Contains(v[0])) v = "'" + v;
        return v.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    public static string Html(TransferRecord r)
    {
        var ok = r.Deliveries.Count(d => d.Outcome.StartsWith("Delivered", StringComparison.Ordinal) || d.Outcome.StartsWith("Skipped", StringComparison.Ordinal));
        var total = Math.Max(1, r.Deliveries.Count);
        string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var rows = string.Concat(r.Deliveries.Select(d =>
        {
            var good = d.Outcome.StartsWith("Delivered", StringComparison.Ordinal) || d.Outcome.StartsWith("Skipped", StringComparison.Ordinal);
            return $"<tr><td><span class=\"dot {(good ? "ok" : "bad")}\"></span>{E(d.Destination)}</td><td>{E(d.Outcome)}</td><td>{E(d.Verification)}</td><td class=\"m\">{E(d.RemotePath)}{(d.AfterOutput != null ? $"<div class=\"mut\">After: {E(d.AfterOutput.Length > 300 ? d.AfterOutput[..300] + "…" : d.AfterOutput)}</div>" : "")}</td><td>{d.At:yyyy-MM-dd HH:mm}</td></tr>";
        }));
        return $$"""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
            <title>Delivery report · {{E(r.FileName)}}</title>
            <style>body{font:15px/1.5 system-ui,sans-serif;color:#0f172a;background:#f3f5fa;margin:0;padding:32px}main{max-width:960px;margin:auto;background:#fff;border:1px solid #e4e7f0;border-radius:16px;padding:28px}
            h1{font-size:22px;margin:0 0 4px}.m{font-family:Consolas,monospace;font-size:13px;word-break:break-all}.mut{color:#64748b}
            .bar{height:8px;background:#e8ebf4;border-radius:4px;overflow:hidden;margin:16px 0 20px}.bar i{display:block;height:100%;background:#5b5bf7}
            table{width:100%;border-collapse:collapse}td,th{text-align:left;padding:8px 6px;border-top:1px solid #e4e7f0;vertical-align:top}th{color:#64748b;font-weight:600;font-size:13px}
            .dot{display:inline-block;width:8px;height:8px;border-radius:50%;margin-right:8px}.ok{background:#5b5bf7}.bad{background:#b45309}</style></head>
            <body><main><h1>{{E(r.FileName)}}</h1><div class="mut">{{ok}} of {{r.Deliveries.Count}} delivered · finished {{r.Finished:yyyy-MM-dd HH:mm}}</div>
            <div class="m mut">SHA-256 {{E(r.Sha256)}}</div><div class="bar"><i style="width:{{100 * ok / total}}%"></i></div>
            <table><tr><th>Destination</th><th>Result</th><th>Check</th><th>Path</th><th>When</th></tr>{{rows}}</table></main></body></html>
            """;
    }
}

/// <summary>
/// The command a server runs after a delivery is verified and in place (install, reload, restart).
/// {path} and {name} are filled with the delivered file; only plain paths are passed, so the command you wrote
/// is the only command that runs. Output is kept short; it stops waiting after a minute.
/// </summary>
public static class AfterDelivery
{
    public const int MaxOutput = 4096;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static string Fill(string template, string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (path.Length == 0 || !DeviceCheck.IsSafePath(path)) throw new ArgumentException($"The path {path} can't be passed to a command safely.");
        if (template.Any(char.IsControl)) throw new ArgumentException("The command must be one line.");
        return template.Replace("{path}", path, StringComparison.Ordinal).Replace("{name}", name, StringComparison.Ordinal);
    }

    /// <summary>Runs it and returns what to record: the output (cut to 4 KB) or why it didn't work.</summary>
    public static async Task<string> RunAsync(object? target, string template, string path, CancellationToken ct)
    {
        if (target is not (IRemoteCommand or IDeviceCheck)) return "Not run: this server type can't run commands.";
        string command;
        try { command = Fill(template, path); }
        catch (ArgumentException ex) { return "Not run: " + ex.Message; }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout + TimeSpan.FromSeconds(15));
        try
        {
            if (target is IRemoteCommand full)
            {
                /* The SSH channel closes at the time limit; most servers then stop the command. */
                var r = await full.RunCommandAsync(command, Timeout, limit.Token).ConfigureAwait(false);
                if (r == null) return "Not run: this server allows no commands.";
                var text = Short((r.Output + (r.Errors.Length > 0 ? "\n" + r.Errors : "")).Trim());
                return r.ExitCode switch
                {
                    0 => text.Length == 0 ? "Done (no output)." : text,
                    null => $"Stopped after {Timeout.TotalSeconds:0} seconds; the server may still finish it. {text}".TrimEnd(),
                    var code => $"Failed (exit code {code}). {text}".TrimEnd(),
                };
            }
            var output = await ((IDeviceCheck)target).RunCheckAsync(command, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            if (output == null) return "The command failed (it ended with an error).";
            output = Short(output.Trim());
            return output.Length == 0 ? "Done (no output)." : output;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "Stopped waiting after 60 seconds; it may still be running on the server."; }
    }

    private static string Short(string s) => s.Length > MaxOutput ? s[..MaxOutput] + "…" : s;
}
