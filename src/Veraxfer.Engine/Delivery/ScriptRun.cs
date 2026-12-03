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
    /// <summary>12 random hex characters, new for every plan: part of the script's name on each device.</summary>
    public string RunId { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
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
        /* A leading '-' would let a value act as an option of the program (an address like "-oProxyCommand=…"). */
        if (value.Length == 0 || !PlainValue().IsMatch(value) || value[0] == '-')
            throw new ArgumentException($"The {what} \"{value}\" isn't a plain name or address, so it isn't passed on.");
        return value;
    }

    /// <summary>
    /// Where the script goes on a device: a name unique to this run (".vx-run-" + 12 random hex + the script's name),
    /// so two runs of the same script, from this PC or another, never overwrite or delete each other's copy.
    /// </summary>
    public static string RemotePathFor(DestinationProfile d, ScriptPlan plan) =>
        RemotePath.Combine(d.RemoteFolder, $".vx-run-{RunTag(d, plan)}-" + Path.GetFileName(plan.ScriptFile ?? throw new ArgumentException("Choose the script to send.")));

    /// <summary>The run's id plus a short tag of the device's name: two devices that share one disk never share a copy.</summary>
    public static string RunTag(DestinationProfile d, ScriptPlan plan) =>
        plan.RunId + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(d.Name)))[..4].ToLowerInvariant();

    /// <summary>The command a device runs: {path} {name} {folder} filled with plain paths only.</summary>
    public static string DeviceCommand(DestinationProfile d, ScriptPlan plan)
    {
        if (plan.Command.Any(char.IsControl)) throw new ArgumentException("The command must be one line.");
        var path = RemotePathFor(d, plan);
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
        /* Only the placeholders the command uses are checked: a device called "R1 (core)" is fine until {name} is used. */
        bool Uses(string key) => plan.Command.Contains(key, StringComparison.Ordinal);
        var values = new Dictionary<string, string>
        {
            ["{host}"] = Uses("{host}") ? Plain(d.Host, "address") : "",
            ["{port}"] = d.Port.ToString(CultureInfo.InvariantCulture),
            ["{user}"] = !Uses("{user}") || d.Username.Length == 0 ? "" : Plain(d.Username, "user name"),
            ["{name}"] = Uses("{name}") ? Plain(d.Name.Replace(' ', '_'), "device name") : "",
            ["{folder}"] = Uses("{folder}") ? SafeFolder(d.RemoteFolder) : "",
        };
        return Split(plan.Command).Select(arg => values.Aggregate(arg, (a, kv) => a.Replace(kv.Key, kv.Value, StringComparison.Ordinal))).ToList();
    }

    /// <summary>
    /// Letters, digits and . _ / : + @ - only, not starting with '-': nothing a program, or cmd.exe running a .bat or
    /// .cmd, reads as an option, a quote, a pipe or a variable.
    /// </summary>
    private static string SafeFolder(string folder)
    {
        if (folder.Length == 0 || folder[0] == '-' || !DeviceCheck.IsSafePath(folder))
            throw new ArgumentException($"The folder \"{folder}\" can't be passed on safely.");
        return folder;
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
                ? $"send {Path.GetFileName(plan.ScriptFile)} → {RemotePathFor(d, plan)}, then: {DeviceCommand(d, plan)}"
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
            /* Read as a stream: a large script (or a wrong file chosen by mistake) is never loaded whole into memory. */
            await using var stream = new FileStream(plan.ScriptFile!, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            scriptSha = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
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
        /* Sending and checking the script get their own generous limit; the time limit you set is for the command. */
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(30) + timeout);
        var path = RemotePathFor(d, plan);
        IDeliveryTarget? target = null;
        var sent = false;
        string? leftBehind = null;
        ScriptResult result;
        try
        {
            target = connect(d);
            result = await SendAndRunAsync(d, plan, target, path, command, scriptSha, timeout, clock, () => sent = true, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result = new(d.Name, ScriptOutcome.Error, null, command, "", clock.Elapsed, "No answer in time.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            /* Any connection or server error is that device's result; the others carry on. */
            result = new(d.Name, ScriptOutcome.Error, null, command, "", clock.Elapsed, ex.Message);
        }
        finally
        {
            /* Removed whatever happened: run, refused, failed or stopped. A copy that couldn't be removed is reported. */
            if (target != null)
            {
                if (sent && plan.RemoveAfter) leftBehind = await RemoveAsync(target, d, path, connect).ConfigureAwait(false);
                await target.DisposeAsync().ConfigureAwait(false);
            }
        }
        return leftBehind == null ? result : result with { Note = $"{result.Note} · {leftBehind}" };
    }

    /// <summary>
    /// Removes the copy over the same connection, or (when that one was stopped or broke) over a fresh one.
    /// Returns what couldn't be removed, or null.
    /// </summary>
    private static async Task<string?> RemoveAsync(IDeliveryTarget target, DestinationProfile d, string path, Func<DestinationProfile, IDeliveryTarget> connect)
    {
        string? problem = null;
        foreach (var attempt in new[] { 0, 1 })
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            IDeliveryTarget? fresh = null;
            try
            {
                var t = target;
                if (attempt == 1)
                {
                    fresh = connect(d);
                    await fresh.PreflightAsync(0, grace.Token).ConfigureAwait(false);
                    t = fresh;
                }
                if (await t.ExistsAsync(path, grace.Token).ConfigureAwait(false)) await t.DeleteAsync(path, grace.Token).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex) { problem = $"the script copy {path} couldn't be removed ({ex.Message})"; }
            finally { if (fresh != null) await fresh.DisposeAsync().ConfigureAwait(false); }
        }
        return problem;
    }

    private static async Task<ScriptResult> SendAndRunAsync(DestinationProfile d, ScriptPlan plan, IDeliveryTarget target, string path, string command,
        string scriptSha, TimeSpan timeout, Stopwatch clock, Action sending, CancellationToken ct)
    {
        if (target is not IRemoteCommand shell) return new(d.Name, ScriptOutcome.Error, null, command, "", clock.Elapsed, "Needs an SSH (SFTP or SCP) server.");
        await target.PreflightAsync(0, ct).ConfigureAwait(false);
        sending();
        await target.UploadAsync(plan.ScriptFile!, path, null, ct).ConfigureAwait(false);
        /* The script that runs is the one you chose. Not checked = not run: the server's own SHA-256 first,
           then a read-back copy hashed here. */
        var remote = await RemoteHashAsync(target, path, ct).ConfigureAwait(false);
        if (remote == null)
            return new(d.Name, ScriptOutcome.Error, null, command, "", clock.Elapsed, "The script on the device couldn't be checked, so it wasn't run.");
        if (!remote.Equals(scriptSha, StringComparison.OrdinalIgnoreCase))
            return new(d.Name, ScriptOutcome.Error, null, command, "", clock.Elapsed, "The script arrived damaged; not run.");
        using var commandLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        commandLimit.CancelAfter(timeout + TimeSpan.FromSeconds(30));
        var result = await shell.RunCommandAsync(command, timeout, commandLimit.Token).ConfigureAwait(false);
        if (result == null) return new(d.Name, ScriptOutcome.Error, null, command, "", clock.Elapsed, "This server allows no commands.");
        return Finish(d.Name, command, result, clock.Elapsed);
    }

    /// <summary>The file's SHA-256 on the server, or (when the server can't work it out) of a copy read back here; null if neither works.</summary>
    internal static async Task<string?> RemoteHashAsync(IDeliveryTarget target, string path, CancellationToken ct)
    {
        try
        {
            if (await target.RemoteSha256Async(path, ct).ConfigureAwait(false) is { Length: 64 } sha) return sha;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        var copy = Path.Combine(Path.GetTempPath(), "vx-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            await target.DownloadAsync(path, copy, null, ct).ConfigureAwait(false);
            await using var s = File.OpenRead(copy);
            return Convert.ToHexString(await SHA256.HashDataAsync(s, ct).ConfigureAwait(false)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        finally { try { File.Delete(copy); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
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
            /* Relative paths in the arguments (a Python script, a config file) are read from your own folder, not the program's. */
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        string? password = null;
        if (plan.PasswordVariable is { Length: > 0 } variable)
        {
            /* Only this one process gets the password, in its environment; never on the command line. */
            /* Password log-ins share the server's password. A key's passphrase is never handed to a program: those
               servers get a slot of their own for this. */
            var key = d.Auth == AuthMethod.Password ? d.SecretKey : "tool:" + d.SecretKey;
            password = secrets.Obtain(key, $"Password for {d.Username}@{d.Host} ({d.Name}), for the program");
            if (password == null) return new(d.Name, ScriptOutcome.Error, null, shown, "", clock.Elapsed, "No password given.");
            psi.Environment[variable] = password;
        }
        /* A program may print what it was given: the password is masked in everything kept or shown. */
        string Mask(string text) => Masked(text, password);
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
                StopTree(process);
                if (ct.IsCancellationRequested) throw;
                return new(d.Name, ScriptOutcome.Failed, null, shown, Mask(await Drained(output).ConfigureAwait(false)), clock.Elapsed, $"Stopped after {plan.TimeoutSeconds} seconds.");
            }
            var outText = await Drained(output).ConfigureAwait(false);
            var errText = await Drained(errors).ConfigureAwait(false);
            /* Something the program started still holds the output open: it goes too, it isn't left running. */
            if (outText == StillOpen || errText == StillOpen) StopTree(process);
            return Finish(d.Name, shown, new CommandResult(process.ExitCode, Mask(outText), Mask(errText)), clock.Elapsed);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new(d.Name, ScriptOutcome.Error, null, shown, "", clock.Elapsed, ex.Message);
        }
    }

    /// <summary>
    /// The output read so far, waiting at most 5 seconds more: a child the program started may keep the output open
    /// after the program itself ended or was stopped, and that must not hold the run past its time limit.
    /// </summary>
    private const string StillOpen = "(output still open after the program ended; not waited for)";

    /// <summary>Stops the program and what it started. Never throws: a process that already ended is fine.</summary>
    private static void StopTree(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or AggregateException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    private static async Task<string> Drained(Task<string> reading)
    {
        try { return await reading.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException) { return StillOpen; }
    }

    /// <summary>Every copy of the secret replaced by ••••••, so a program that prints it doesn't leak it into results or reports.</summary>
    public static string Masked(string text, string? secret) =>
        string.IsNullOrEmpty(secret) ? text : text.Replace(secret, "••••••", StringComparison.Ordinal);

    /// <summary>
    /// Reads a little past the limit and leaves the cut to Finish, which comes after masking: a password that
    /// straddles the limit is masked whole, never left half visible.
    /// </summary>
    private static async Task<string> ReadCapped(StreamReader reader)
    {
        const int keep = MaxOutput + 4096;
        var sb = new StringBuilder();
        var buffer = new char[8192];
        int n;
        while ((n = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            if (sb.Length < keep) sb.Append(buffer, 0, Math.Min(n, keep - sb.Length));
        return sb.ToString();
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

    /// <summary>
    /// One folder per run, one text file per device plus a CSV summary. Returns the folder. The folder name carries
    /// milliseconds and a random part, so two runs never share one; two devices whose names reduce to the same file name
    /// get "(2)", "(3)"; every file is written whole or not at all.
    /// </summary>
    public static string Save(IEnumerable<ScriptResult> results, DateTime when)
    {
        var folder = Path.Combine(AppPaths.Root, "runs",
            when.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant());
        Directory.CreateDirectory(folder);
        var csv = new StringBuilder("device,result,exit_code,seconds,note,command,file\n");
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "summary.csv" };
        foreach (var r in results)
        {
            var file = UniqueName(ConfigBackup.SafeName(r.Device), ".txt", used);
            SafeFile.WriteAllBytesAtomic(Path.Combine(folder, file), Encoding.UTF8.GetBytes($"$ {r.Command}\n\n{r.Output}\n"));
            csv.AppendLine(string.Join(",", new[]
            {
                r.Device, r.Outcome.ToString(), r.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.Took.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture), r.Note, r.Command, file,
            }.Select(DeliveryReport.Cell)));
        }
        SafeFile.WriteAllBytesAtomic(Path.Combine(folder, "summary.csv"), Encoding.UTF8.GetBytes(csv.ToString()));
        return folder;
    }

    /// <summary>name.ext, or name (2).ext, name (3).ext … the first one not used yet in this run.</summary>
    public static string UniqueName(string stem, string ext, HashSet<string> used)
    {
        var name = stem + ext;
        for (var n = 2; !used.Add(name); n++) name = $"{stem} ({n}){ext}";
        return name;
    }

    [GeneratedRegex(@"^[A-Za-z0-9._:\-\[\]@]+$")]
    private static partial Regex PlainValue();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex EnvName();
}
