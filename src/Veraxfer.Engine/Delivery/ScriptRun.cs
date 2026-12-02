using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Veraxfer.Engine.Store;

namespace Veraxfer.Engine.Delivery;

/// <summary>A command's exit code (null when unknown), output and error output.</summary>
public sealed record CommandResult(int? ExitCode, string Output, string Errors);

/// <summary>A server that runs a command and reports its exit code and both outputs (SSH).</summary>
public interface IRemoteCommand
{
    /// <summary>Null when the server allows no commands (SFTP-only accounts).</summary>
    Task<CommandResult?> RunCommandAsync(string command, TimeSpan timeout, CancellationToken ct);
}

public enum ScriptWhere { OnDevice, OnThisPc }

/// <summary>What to run on each device of a group.</summary>
public sealed class ScriptPlan
{
    public ScriptWhere Where { get; set; }
    /// <summary>On the device: the local script to send. On this PC: not used.</summary>
    public string? ScriptFile { get; set; }
    /// <summary>On the device: the command, e.g. "sh {path}". On this PC: the arguments, e.g. "-a {host}:57400 get --path /system".</summary>
    public string Command { get; set; } = "";
    /// <summary>On this PC: the program to run, e.g. C:\tools\gnmic.exe. No shell is used.</summary>
    public string? Program { get; set; }
    /// <summary>On this PC: hand the device's password to the program in this environment variable (e.g. GNMIC_PASSWORD). Null: none.</summary>
    public string? PasswordVariable { get; set; }
    public int AtOnce { get; set; } = 4;
    public int TryFirst { get; set; }
    public int TimeoutSeconds { get; set; } = 120;
    /// <summary>On the device: remove the script after it ran.</summary>
    public bool RemoveAfter { get; set; } = true;
}

public enum ScriptOutcome { Ok, Failed, Held, Error }

public sealed record ScriptResult(string Device, ScriptOutcome Outcome, int? ExitCode, string Command, string Output, TimeSpan Took, string Note);

/// <summary>
/// Run a script on each device of a group: either sent to the device (checked by SHA-256) and run there over
/// SSH, or a program on this PC run once per device (gNMIc, Python, Ansible …). No shell is ever put between:
/// on this PC the program gets its arguments one by one; on a device only plain names and addresses are
/// filled in. A few devices at a time, the first ones first if asked, a time limit each, output kept per device.
/// </summary>
public static partial class ScriptRun
{
    public const int MaxOutput = 256 * 1024;

    // ---- the commands, previewable before anything runs -----------------------------------------

    /// <summary>The value a placeholder gets, refused when it holds anything but a plain name or address.</summary>
    private static string Plain(string value, string what)
    {
        if (value.Length == 0 || !PlainValue().IsMatch(value)) throw new ArgumentException($"The {what} \"{value}\" isn't a plain name or address, so it isn't passed on.");
        return value;
    }

    public static string RemotePathFor(DestinationProfile d, string scriptFile) =>
        RemotePath.Combine(d.RemoteFolder, ".vx-run-" + Path.GetFileName(scriptFile));

    /// <summary>The command a device runs: {path} {name} {folder} filled with plain paths only.</summary>
    public static string DeviceCommand(DestinationProfile d, ScriptPlan plan)
    {
        if (plan.Command.Any(char.IsControl)) throw new ArgumentException("The command must be one line.");
        var path = RemotePathFor(d, plan.ScriptFile ?? throw new ArgumentException("Choose the script to send."));
        if (!DeviceCheck.IsSafePath(path)) throw new ArgumentException($"The path {path} can't be passed to a command safely; rename the script or the folder.");
        if (plan.Command.Contains("{folder}", StringComparison.Ordinal) && !DeviceCheck.IsSafePath(d.RemoteFolder))
            throw new ArgumentException($"The folder {d.RemoteFolder} can't be passed to a command safely.");
        return plan.Command.Replace("{path}", path, StringComparison.Ordinal)
            .Replace("{name}", path[(path.LastIndexOf('/') + 1)..], StringComparison.Ordinal)
            .Replace("{folder}", d.RemoteFolder, StringComparison.Ordinal);
    }

    /// <summary>
    /// The program's arguments on this PC, split like a command line ("quotes" keep spaces), each placeholder
    /// filled inside its own argument, so a value can never become a new argument or option.
    /// </summary>
    public static List<string> LocalArguments(DestinationProfile d, ScriptPlan plan)
    {
        if (plan.Command.Any(char.IsControl)) throw new ArgumentException("The arguments must be one line.");
        var values = new Dictionary<string, string>
        {
            ["{host}"] = Plain(d.Host, "address"),
            ["{port}"] = d.Port.ToString(CultureInfo.InvariantCulture),
            ["{user}"] = d.Username.Length == 0 ? "" : Plain(d.Username, "user name"),
            ["{name}"] = Plain(d.Name.Replace(' ', '_'), "device name"),
            ["{folder}"] = d.RemoteFolder,
        };
        return Split(plan.Command).Select(arg => values.Aggregate(arg, (a, kv) => a.Replace(kv.Key, kv.Value, StringComparison.Ordinal))).ToList();
    }

    public static List<string> Split(string line)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var any = false;
        foreach (var c in line)
        {
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any) { args.Add(current.ToString()); current.Clear(); any = false; }
                continue;
            }
            current.Append(c);
            any = true;
        }
        if (quoted) throw new ArgumentException("A quote isn't closed.");
        if (any) args.Add(current.ToString());
        return args;
    }

    /// <summary>What will run on each device, as text, for the preview.</summary>
    public static string Preview(DestinationProfile d, ScriptPlan plan)
    {
        try
        {
            return plan.Where == ScriptWhere.OnDevice
                ? $"send {Path.GetFileName(plan.ScriptFile)} → {RemotePathFor(d, plan.ScriptFile!)}, then: {DeviceCommand(d, plan)}"
                : $"{Path.GetFileName(plan.Program)} {string.Join(" ", LocalArguments(d, plan).Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}"
                  + (plan.PasswordVariable is { Length: > 0 } v ? $"   ({v} = password)" : "");
        }
        catch (ArgumentException ex) { return "Can't run: " + ex.Message; }
    }

    public static void CheckPlan(ScriptPlan plan)
    {
        if (string.IsNullOrWhiteSpace(plan.Command) && plan.Where == ScriptWhere.OnDevice) throw new ArgumentException("Type the command that runs the script, e.g. sh {path}.");
        if (plan.Where == ScriptWhere.OnDevice && (plan.ScriptFile == null || !File.Exists(plan.ScriptFile))) throw new ArgumentException("Choose the script to send.");
        if (plan.Where == ScriptWhere.OnThisPc && (plan.Program == null || !File.Exists(plan.Program))) throw new ArgumentException("Choose the program to run (for example gnmic.exe or python.exe).");
        if (plan.PasswordVariable is { Length: > 0 } v && !EnvName().IsMatch(v)) throw new ArgumentException("The variable name can have letters, digits and _ only.");
        if (plan.TimeoutSeconds is < 5 or > 3600) throw new ArgumentException("The time limit is 5 seconds to an hour.");
    }

    // ---- running ----------------------------------------------------------------------------------

    public static async Task<List<ScriptResult>> RunAsync(IReadOnlyList<DestinationProfile> devices, ScriptPlan plan,
        Func<DestinationProfile, IDeliveryTarget> connect, ISecretStore secrets, IProgress<ScriptResult>? progress, CancellationToken ct)
    {
        CheckPlan(plan);
        var scriptSha = "";
        if (plan.Where == ScriptWhere.OnDevice)
        {
            var bytes = await File.ReadAllBytesAsync(plan.ScriptFile!, ct).ConfigureAwait(false);
            scriptSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
        var results = new ScriptResult?[devices.Count];
        async Task Batch(IEnumerable<int> which)
        {
            using var gate = new SemaphoreSlim(Math.Clamp(plan.AtOnce, 1, 32));
            await Task.WhenAll(which.Select(async i =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var d = devices[i];
                    results[i] = plan.Where == ScriptWhere.OnDevice
                        ? await OnDeviceAsync(d, plan, scriptSha, connect, ct).ConfigureAwait(false)
                        : await OnThisPcAsync(d, plan, secrets, ct).ConfigureAwait(false);
                    progress?.Report(results[i]!);
                }
                finally { gate.Release(); }
            })).ConfigureAwait(false);
        }
        var first = Math.Clamp(plan.TryFirst, 0, devices.Count);
        await Batch(Enumerable.Range(0, first)).ConfigureAwait(false);
        if (first > 0 && results.Take(first).Any(r => r?.Outcome != ScriptOutcome.Ok))
        {
            for (var i = first; i < devices.Count; i++)
            {
                results[i] = new ScriptResult(devices[i].Name, ScriptOutcome.Held, null, Preview(devices[i], plan), "", TimeSpan.Zero, "Held: the first devices didn't all succeed");
                progress?.Report(results[i]!);
            }
        }
        else await Batch(Enumerable.Range(first, devices.Count - first)).ConfigureAwait(false);
        return results.Select(r => r!).ToList();
    }

    private static async Task<ScriptResult> OnDeviceAsync(DestinationProfile d, ScriptPlan plan, string scriptSha,
        Func<DestinationProfile, IDeliveryTarget> connect, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        string command;
        try { command = DeviceCommand(d, plan); }
        catch (ArgumentException ex) { return new(d.Name, ScriptOutcome.Error, null, "", "", clock.Elapsed, ex.Message); }
        var timeout = TimeSpan.FromSeconds(plan.TimeoutSeconds);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout + TimeSpan.FromMinutes(2));
        var path = RemotePathFor(d, plan.ScriptFile!);
        try
        {
            await using var target = connect(d);
            if (target is not IRemoteCommand shell) return new(d.Name, ScriptOutcome.Error, null, command, "", clock.Elapsed, "Needs an SSH (SFTP or SCP) server.");
            await target.PreflightAsync(0, limit.Token).ConfigureAwait(false);
            await target.UploadAsync(plan.ScriptFile!, path, null, limit.Token).ConfigureAwait(false);
            /* The script that runs is the one you chose: checked by SHA-256 where the server can. */
            var remote = await target.RemoteSha256Async(path, limit.Token).ConfigureAwait(false);
            if (remote != null && !remote.Equals(scriptSha, StringComparison.OrdinalIgnoreCase))
                return new(d.Name, ScriptOutcome.Error, null, command, "", clock.Elapsed, "The script arrived damaged; not run.");
            var result = await shell.RunCommandAsync(command, timeout, limit.Token).ConfigureAwait(false);
            if (plan.RemoveAfter)
            {
                try { await target.DeleteAsync(path, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { }
            }
            if (result == null) return new(d.Name, ScriptOutcome.Error, null, command, "", clock.Elapsed, "This server allows no commands.");
            return Finish(d.Name, command, result, clock.Elapsed);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(d.Name, ScriptOutcome.Error, null, command, "", clock.Elapsed, "No answer in time.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            /* Any connection or server error is that device's result; the others carry on. */
            return new(d.Name, ScriptOutcome.Error, null, command, "", clock.Elapsed, ex.Message);
        }
    }

    private static async Task<ScriptResult> OnThisPcAsync(DestinationProfile d, ScriptPlan plan, ISecretStore secrets, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        List<string> args;
        try { args = LocalArguments(d, plan); }
        catch (ArgumentException ex) { return new(d.Name, ScriptOutcome.Error, null, "", "", clock.Elapsed, ex.Message); }
        var shown = Preview(d, plan);
        var psi = new ProcessStartInfo(plan.Program!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(plan.Program!)!,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (plan.PasswordVariable is { Length: > 0 } variable)
        {
            /* Only this one process gets the password, in its environment; never on the command line, never saved. */
            var password = secrets.Obtain(d.SecretKey, $"Password for {d.Username}@{d.Host} ({d.Name})");
            if (password == null) return new(d.Name, ScriptOutcome.Error, null, shown, "", clock.Elapsed, "No password given.");
            psi.Environment[variable] = password;
        }
        try
        {
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("The program didn't start.");
            var output = ReadCapped(process.StandardOutput);
            var errors = ReadCapped(process.StandardError);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(plan.TimeoutSeconds));
            try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                if (ct.IsCancellationRequested) throw;
                return new(d.Name, ScriptOutcome.Failed, null, shown, await output.ConfigureAwait(false), clock.Elapsed, $"Stopped after {plan.TimeoutSeconds} seconds.");
            }
            return Finish(d.Name, shown, new CommandResult(process.ExitCode, await output.ConfigureAwait(false), await errors.ConfigureAwait(false)), clock.Elapsed);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new(d.Name, ScriptOutcome.Error, null, shown, "", clock.Elapsed, ex.Message);
        }
    }

    private static async Task<string> ReadCapped(StreamReader reader)
    {
        var sb = new StringBuilder();
        var buffer = new char[8192];
        int n;
        while ((n = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            if (sb.Length < MaxOutput) sb.Append(buffer, 0, Math.Min(n, MaxOutput - sb.Length));
        return sb.Length >= MaxOutput ? sb + "\n… (cut at 256 KB)" : sb.ToString();
    }

    private static ScriptResult Finish(string device, string command, CommandResult r, TimeSpan took)
    {
        var output = (r.Output + (r.Errors.Length > 0 ? (r.Output.Length > 0 ? "\n" : "") + r.Errors : "")).TrimEnd();
        if (output.Length > MaxOutput) output = output[..MaxOutput] + "\n… (cut at 256 KB)";
        var ok = r.ExitCode == 0;
        return new(device, ok ? ScriptOutcome.Ok : ScriptOutcome.Failed, r.ExitCode, command, output, took,
            ok ? "Done" : r.ExitCode is { } code ? $"Ended with exit code {code}" : r.Errors.Length > 0 ? r.Errors.Split('\n')[0] : "No exit code");
    }

    // ---- keeping the results -----------------------------------------------------------------------

    /// <summary>One folder per run, one text file per device plus a CSV summary. Returns the folder.</summary>
    public static string Save(IEnumerable<ScriptResult> results, DateTime when)
    {
        var folder = Path.Combine(AppPaths.Root, "runs", when.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        var csv = new StringBuilder("device,result,exit_code,seconds,note,command\n");
        foreach (var r in results)
        {
            File.WriteAllText(Path.Combine(folder, ConfigBackup.SafeName(r.Device) + ".txt"), $"$ {r.Command}\n\n{r.Output}\n");
            csv.AppendLine(string.Join(",", new[]
            {
                r.Device, r.Outcome.ToString(), r.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.Took.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture), r.Note, r.Command,
            }.Select(DeliveryReport.Cell)));
        }
        File.WriteAllText(Path.Combine(folder, "summary.csv"), csv.ToString());
        return folder;
    }

    [GeneratedRegex(@"^[A-Za-z0-9._:\-\[\]@]+$")]
    private static partial Regex PlainValue();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex EnvName();
}
