using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Veraxfer.Engine.Store;

namespace Veraxfer.Engine.Delivery;

/// <summary>
/// One software image to a group of devices, as one workflow: check the file, check each device, back up its
/// configuration, deliver and verify, install, test, the canary devices first, then the rest in waves. Nothing here
/// decides on its own to undo anything: rollback is a separate, explicitly chosen step per device.
/// </summary>
public sealed class DeploymentPlan
{
    public string File { get; set; } = "";
    /// <summary>The SHA-256 the file must have (from the vendor's page or a SHA256SUMS); null: worked out and recorded only.</summary>
    public string? ExpectedSha256 { get; set; }
    /// <summary>What this PC found about the file's signature, for the report (e.g. "Signed by Juniper Networks"). Null: not checked.</summary>
    public string? Signature { get; set; }

    /// <summary>Before anything is sent: a command that must succeed on each device (e.g. "show version"). Null: connect and free space only.</summary>
    public string? HealthCommand { get; set; }
    /// <summary>Saves each device's configuration first (e.g. "show configuration"); null: no backup.</summary>
    public string? BackupCommand { get; set; }
    /// <summary>Copies kept per device. High, so a deployment never prunes copies a scheduled backup plan keeps.</summary>
    public int KeepBackups { get; set; } = 1000;
    /// <summary>After the file is verified in place: e.g. "request system software add {path}". Null: deliver only.</summary>
    public string? InstallCommand { get; set; }
    /// <summary>After install: a command that must succeed for the device to pass (e.g. "show version | match 24.4R1").</summary>
    public string? TestCommand { get; set; }
    /// <summary>Run only when you choose Roll back on a device (e.g. "request system software rollback").</summary>
    public string? RollbackCommand { get; set; }

    /// <summary>How many devices go first; the rest wait until all of them pass. 0: all together.</summary>
    public int Canary { get; set; } = 1;
    public int AtOnce { get; set; } = 4;
    /// <summary>A failure after the canary stops further devices from starting (those running finish).</summary>
    public bool StopOnFailure { get; set; } = true;
    public int CommandTimeoutSeconds { get; set; } = 1200;

    /// <summary>Plain checks before anything starts; throws with the reason.</summary>
    public void Check(int devices)
    {
        if (!System.IO.File.Exists(File)) throw new ArgumentException("Choose the file to deploy.");
        if (devices == 0) throw new ArgumentException("Choose at least one device.");
        if (ExpectedSha256 is { Length: > 0 } e && (e.Length != 64 || !e.All(Uri.IsHexDigit))) throw new ArgumentException("The expected SHA-256 must be 64 hex characters.");
        foreach (var (name, cmd) in new[] { ("health", HealthCommand), ("backup", BackupCommand), ("install", InstallCommand), ("test", TestCommand), ("rollback", RollbackCommand) })
            if (cmd != null && cmd.Any(char.IsControl)) throw new ArgumentException($"The {name} command must be one line.");
        if (Canary < 0 || AtOnce is < 1 or > 32) throw new ArgumentException("Canary is 0 or more; at once is 1 to 32.");
        if (CommandTimeoutSeconds is < 10 or > 7200) throw new ArgumentException("The command time limit is 10 seconds to 2 hours.");
    }
}

public enum DeployStage { Waiting, Checking, BackingUp, Sending, Installing, Testing, Done, Failed, Held, RolledBack, RollbackFailed }

/// <summary>One device's way through the deployment, updated as it goes (read on the UI thread through progress reports).</summary>
public sealed class DeviceDeployment
{
    public required DestinationProfile Device { get; init; }
    public bool Canary { get; init; }
    public DeployStage Stage { get; internal set; } = DeployStage.Waiting;
    public string Note { get; internal set; } = "";
    /// <summary>Bytes sent of the file, while sending.</summary>
    public long Sent { get; internal set; }
    /// <summary>The local copy of the configuration taken before the change.</summary>
    public string? BackupFile { get; internal set; }
    /// <summary>Where the file was placed, and where the server kept its previous copy (null: there was none).</summary>
    public string? RemotePath { get; internal set; }
    /// <summary>Where the file is on the device for install and test (also when it was already there).</summary>
    public string? InstalledPath { get; internal set; }
    public string? PreviousCopy { get; internal set; }
    public RemoteCheckLevel Check { get; internal set; }
    public DateTime? Started { get; internal set; }
    public DateTime? Finished { get; internal set; }
    /// <summary>What each step printed, kept short; passwords are never part of commands.</summary>
    public List<string> Log { get; } = new();

    /// <summary>The install command ran on the device (even if the file was already there), so it may be on the new version.</summary>
    public bool InstallRan { get; internal set; }
    /// <summary>The rollback command already succeeded: a retried rollback only puts the file back, it never runs the command twice.</summary>
    public bool RollbackCommandDone { get; internal set; }

    public bool Passed => Stage == DeployStage.Done;
    /// <summary>This run placed a file on the device or ran its install, so a rollback makes sense.</summary>
    public bool Changed => (RemotePath != null || InstallRan) && Stage is not (DeployStage.RolledBack or DeployStage.Waiting or DeployStage.Held);

    /// <summary>Log lines, copied under the lock (the engine adds while the window reads).</summary>
    public string[] LogSnapshot() { lock (Log) return Log.ToArray(); }
}

public sealed class DeploymentRun
{
    public required DeploymentPlan Plan { get; init; }
    public required string Sha256 { get; init; }
    public required long Size { get; init; }
    public required List<DeviceDeployment> Devices { get; init; }
    public DateTime Started { get; init; } = DateTime.Now;
    public DateTime? Finished { get; internal set; }
    /// <summary>Why the run stopped early, if it did.</summary>
    public string? StoppedBecause { get; internal set; }
}

public static class Deployment
{
    public const int MaxLog = 64 * 1024;

    /// <summary>A command with {path} {name} {folder} filled; only paths a shell can't misread are allowed in.</summary>
    public static string Fill(string template, DestinationProfile d, string remotePath)
    {
        if (template.Any(char.IsControl)) throw new ArgumentException("A command must be one line.");
        if (template.Contains("{path}", StringComparison.Ordinal) && !DeviceCheck.IsSafePath(remotePath))
            throw new ArgumentException($"The path {remotePath} can't be passed to a command safely; rename the file or the folder.");
        if (template.Contains("{folder}", StringComparison.Ordinal) && !DeviceCheck.IsSafePath(d.RemoteFolder))
            throw new ArgumentException($"The folder {d.RemoteFolder} can't be passed to a command safely.");
        var name = remotePath[(remotePath.LastIndexOf('/') + 1)..];
        if (template.Contains("{name}", StringComparison.Ordinal) && !DeviceCheck.IsSafePath(name))
            throw new ArgumentException($"The name {name} can't be passed to a command safely.");
        return template.Replace("{path}", remotePath, StringComparison.Ordinal)
            .Replace("{name}", name, StringComparison.Ordinal)
            .Replace("{folder}", d.RemoteFolder, StringComparison.Ordinal);
    }

    /// <summary>
    /// Before anything is sent: every command filled in for every device (a path a shell could misread is refused
    /// here, not after the old file was replaced), and commands only where the server can run them.
    /// </summary>
    public static void Rehearse(DeploymentPlan plan, IReadOnlyList<DestinationProfile> devices, Func<DestinationProfile, IDeliveryTarget>? connect = null)
    {
        var commands = new[] { plan.HealthCommand, plan.BackupCommand, plan.InstallCommand, plan.TestCommand, plan.RollbackCommand }.OfType<string>().ToList();
        /* Two saved profiles for one box would install twice and keep each other's new file as "the previous copy". */
        if (devices.GroupBy(d => $"{d.Host.Trim().ToLowerInvariant()}:{d.Port}").FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new ArgumentException($"{string.Join(" and ", twice.Select(d => d.Name))} are the same device ({twice.Key}). Choose one of them.");
        foreach (var d in devices)
        {
            var path = RemotePath.Combine(d.RemoteFolder, Path.GetFileName(plan.File));
            foreach (var c in commands)
            {
                try { Fill(c, d, path); }
                catch (ArgumentException ex) { throw new ArgumentException($"{d.Name}: {ex.Message}"); }
            }
            if (commands.Count > 0 && d.Protocol is not (DeliveryProtocol.Sftp or DeliveryProtocol.Scp))
                throw new ArgumentException($"{d.Name} is {d.Protocol.ToString().ToUpperInvariant()}: commands need an SSH (SFTP or SCP) server. Untick the commands or that device.");
        }
    }

    /// <summary>What will happen on each device, step by step, before anything runs.</summary>
    public static List<string> Preview(DeploymentPlan plan, DestinationProfile d)
    {
        var path = RemotePath.Combine(d.RemoteFolder, Path.GetFileName(plan.File));
        string Show(string? cmd) { try { return cmd == null ? "" : Fill(cmd, d, path); } catch (ArgumentException ex) { return "Can't run: " + ex.Message; } }
        var steps = new List<string> { "Connect, check the host key and free space" };
        if (plan.HealthCommand != null) steps.Add("Health: " + Show(plan.HealthCommand));
        if (plan.BackupCommand != null) steps.Add("Back up: " + Show(plan.BackupCommand));
        steps.Add($"Send {Path.GetFileName(plan.File)} to {path}, verify, keep the old copy");
        if (plan.InstallCommand != null) steps.Add("Install: " + Show(plan.InstallCommand));
        if (plan.TestCommand != null) steps.Add("Test: " + Show(plan.TestCommand));
        return steps;
    }

    /// <summary>The file's SHA-256, read as a stream; checked against the expected one when given.</summary>
    public static async Task<string> HashAsync(DeploymentPlan plan, CancellationToken ct)
    {
        await using var s = new FileStream(plan.File, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        var sha = Convert.ToHexString(await SHA256.HashDataAsync(s, ct).ConfigureAwait(false)).ToLowerInvariant();
        if (plan.ExpectedSha256 is { Length: > 0 } want && !want.Equals(sha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The file's SHA-256 is {sha}, not the expected {want.ToLowerInvariant()}. Nothing was sent.");
        return sha;
    }

    /// <summary>
    /// Runs the plan. Canary devices go first; if any of them doesn't pass, or <paramref name="continueAfterCanary"/>
    /// says no, the rest are held. Then the rest go <see cref="DeploymentPlan.AtOnce"/> at a time.
    /// </summary>
    public static async Task<DeploymentRun> RunAsync(DeploymentPlan plan, IReadOnlyList<DestinationProfile> devices,
        Func<DestinationProfile, IDeliveryTarget> connect, IProgress<DeviceDeployment>? progress,
        Func<DeploymentRun, Task<bool>>? continueAfterCanary, CancellationToken ct)
    {
        plan.Check(devices.Count);
        Rehearse(plan, devices, connect);
        /* Held open (others may read, nobody may change it) for the whole run: every wave sends the file the hash
           and the signed report describe, even hours later. */
        await using var hold = new FileStream(plan.File, FileMode.Open, FileAccess.Read, FileShare.Read);
        var sha = await HashAsync(plan, ct).ConfigureAwait(false);
        var canary = Math.Clamp(plan.Canary, 0, devices.Count);
        var run = new DeploymentRun
        {
            Plan = plan, Sha256 = sha, Size = new FileInfo(plan.File).Length,
            Devices = devices.Select((d, i) => new DeviceDeployment { Device = d, Canary = i < canary }).ToList(),
        };
        var stop = false;

        async Task Wave(IEnumerable<DeviceDeployment> which)
        {
            using var gate = new SemaphoreSlim(Math.Clamp(plan.AtOnce, 1, 32));
            await Task.WhenAll(which.Select(async dd =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (stop) { Hold(dd, "Not started: an earlier device failed", progress); return; }
                    await OneAsync(plan, run, dd, connect, progress, ct).ConfigureAwait(false);
                    if (!dd.Passed && plan.StopOnFailure) stop = true;
                }
                finally { gate.Release(); }
            })).ConfigureAwait(false);
        }

        try
        {
            if (canary > 0)
            {
                await Wave(run.Devices.Take(canary)).ConfigureAwait(false);
                var failed = run.Devices.Take(canary).Count(d => !d.Passed);
                if (failed > 0) run.StoppedBecause = $"{failed} canary device{(failed == 1 ? "" : "s")} didn't pass";
                else if (canary < run.Devices.Count && continueAfterCanary != null)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!await continueAfterCanary(run).WaitAsync(ct).ConfigureAwait(false)) run.StoppedBecause = "Stopped after the canary";
                }
                if (run.StoppedBecause != null)
                {
                    foreach (var dd in run.Devices.Skip(canary)) Hold(dd, "Held: " + run.StoppedBecause, progress);
                    return run;
                }
            }
            await Wave(run.Devices.Skip(canary)).ConfigureAwait(false);
            if (stop) run.StoppedBecause ??= "A device failed, so no more were started";
        }
        catch (OperationCanceledException)
        {
            run.StoppedBecause = "Stopped by you";
            foreach (var dd in run.Devices.Where(d => d.Stage == DeployStage.Waiting)) Hold(dd, "Not started: stopped", progress);
        }
        finally { run.Finished = DateTime.Now; }
        return run;
    }

    private static void Hold(DeviceDeployment dd, string why, IProgress<DeviceDeployment>? progress)
    {
        dd.Stage = DeployStage.Held;
        dd.Note = why;
        progress?.Report(dd);
    }

    private static void Say(DeviceDeployment dd, DeployStage stage, string note, IProgress<DeviceDeployment>? progress)
    {
        dd.Stage = stage;
        dd.Note = note;
        lock (dd.Log) dd.Log.Add($"{DateTime.Now:HH:mm:ss}  {note}");
        progress?.Report(dd);
    }

    private static async Task OneAsync(DeploymentPlan plan, DeploymentRun run, DeviceDeployment dd, Func<DestinationProfile, IDeliveryTarget> connect,
        IProgress<DeviceDeployment>? progress, CancellationToken ct)
    {
        var d = dd.Device;
        dd.Started = DateTime.Now;
        var finalPath = RemotePath.Combine(d.RemoteFolder, Path.GetFileName(plan.File));
        var timeout = TimeSpan.FromSeconds(plan.CommandTimeoutSeconds);
        try
        {
            /* 1. Health: reachable, host key as known, room for the file, and the health command if any. */
            Say(dd, DeployStage.Checking, "Checking the device", progress);
            await using (var target = connect(d))
            {
                await target.PreflightAsync(run.Size, ct).ConfigureAwait(false);
                if (plan.HealthCommand != null && !await CommandAsync(target, dd, Fill(plan.HealthCommand, d, finalPath), "Health", timeout, ct).ConfigureAwait(false))
                {
                    Say(dd, DeployStage.Failed, "Health check failed; nothing was changed", progress);
                    return;
                }
            }

            /* 2. Backup of the configuration, kept on this PC. */
            if (plan.BackupCommand != null)
            {
                Say(dd, DeployStage.BackingUp, "Backing up the configuration", progress);
                var b = await ConfigBackup.TakeAsync(d, connect, Fill(plan.BackupCommand, d, finalPath), plan.KeepBackups, ct).ConfigureAwait(false);
                if (b.Outcome == BackupOutcome.Failed)
                {
                    Say(dd, DeployStage.Failed, "Backup failed, so nothing was sent: " + b.Note, progress);
                    return;
                }
                dd.BackupFile = b.File;
                /* Kept for this deployment's rollback even if a scheduled backup plan keeps only a few copies. */
                if (b.File != null) ConfigBackup.Pin(d.Name, b.File);
                lock (dd.Log) dd.Log.Add($"{DateTime.Now:HH:mm:ss}  Backup: {b.Note}");
            }

            /* 3. Deliver: staged, verified (SHA-256 or the device's own check), the server's previous copy kept. */
            Say(dd, DeployStage.Sending, "Sending", progress);
            var delivery = new DeliveryRun { Destination = d, KeepBackup = true };
            var coordinator = new DeliveryCoordinator(connect);
            var tick = Stopwatch.StartNew();
            await coordinator.DeliverAsync(delivery, plan.File, run.Sha256, () =>
            {
                dd.Sent = delivery.BytesSent;
                if (tick.ElapsedMilliseconds < 250) return;
                tick.Restart();
                progress?.Report(dd);
            }, ct).ConfigureAwait(false);
            dd.Check = delivery.Check;
            if (delivery.Step != DeliveryStep.Done)
            {
                /* The publish was attempted, so the new file may be in place even though the delivery failed afterwards
                   (a lost reply, then retries that couldn't connect): keep what a rollback needs. */
                if (delivery.PublishTried)
                {
                    dd.RemotePath = delivery.RemotePath;
                    dd.PreviousCopy = delivery.BackupPath;
                    dd.InstalledPath = delivery.RemotePath;
                }
                Say(dd, DeployStage.Failed, (delivery.PublishTried ? "Not confirmed (the new file may be in place; Roll back is available): " : "Not delivered: ") + delivery.Message, progress);
                return;
            }
            /* Only a file this run actually put in place can be rolled back. A skipped delivery (the same file was
               already there) changed nothing, so rollback must never touch it. */
            dd.InstalledPath = delivery.RemotePath;
            if (!delivery.Skipped)
            {
                dd.RemotePath = delivery.RemotePath;
                dd.PreviousCopy = delivery.BackupPath;
            }
            dd.Sent = run.Size;
            lock (dd.Log) dd.Log.Add($"{DateTime.Now:HH:mm:ss}  Delivered: {delivery.Message}");

            /* 4. Install and 5. test, only after the file is verified in place. */
            if (plan.InstallCommand != null || plan.TestCommand != null)
            {
                await using var target = connect(d);
                await target.PreflightAsync(0, ct).ConfigureAwait(false);
                if (plan.InstallCommand != null)
                {
                    Say(dd, DeployStage.Installing, "Installing", progress);
                    dd.InstallRan = true;
                    if (!await CommandAsync(target, dd, Fill(plan.InstallCommand, d, dd.InstalledPath ?? finalPath), "Install", timeout, ct).ConfigureAwait(false))
                    {
                        Say(dd, DeployStage.Failed, "Install failed", progress);
                        return;
                    }
                }
                if (plan.TestCommand != null)
                {
                    /* Stop takes effect between steps: after the install finished, before the test starts. */
                    ct.ThrowIfCancellationRequested();
                    Say(dd, DeployStage.Testing, "Testing", progress);
                    if (!await CommandAsync(target, dd, Fill(plan.TestCommand, d, dd.InstalledPath ?? finalPath), "Test", timeout, ct).ConfigureAwait(false))
                    {
                        Say(dd, DeployStage.Failed, "Test failed", progress);
                        return;
                    }
                }
            }
            Say(dd, DeployStage.Done, dd.Check == RemoteCheckLevel.Verified ? "Done · verified on the device" : "Done", progress);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Say(dd, DeployStage.Failed, "Stopped by you", progress);
            throw;
        }
        catch (OperationCanceledException)
        {
            /* A timeout inside a connection (not your Stop) is this device's failure, not the whole run's. */
            Say(dd, DeployStage.Failed, "No answer in time", progress);
        }
        catch (Exception ex)
        {
            /* Any connection, server or refused-command error is this device's result; the others carry on. */
            Say(dd, DeployStage.Failed, DeliveryCoordinator.Describe(ex), progress);
        }
        finally { dd.Finished = DateTime.Now; }
    }

    /// <summary>
    /// Runs one command; true when it ended with exit code 0. Its output goes into the device's log. Install, test and
    /// rollback are never cut off by Stop (a half-done install is worse than waiting): only their time limit ends them.
    /// </summary>
    private static async Task<bool> CommandAsync(IDeliveryTarget target, DeviceDeployment dd, string command, string what, TimeSpan timeout, CancellationToken ct)
    {
        if (target is not IRemoteCommand shell) throw new InvalidOperationException($"{what} needs an SSH (SFTP or SCP) server that allows commands.");
        var finishAnyway = what is "Install" or "Test" or "Rollback";
        using var limit = finishAnyway ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout + TimeSpan.FromSeconds(30));
        CommandResult? r;
        try { r = await shell.RunCommandAsync(command, timeout, limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (finishAnyway || !ct.IsCancellationRequested)
        {
            Keep(dd, $"{what}: $ {command}\n(no answer within {timeout.TotalSeconds:0} s)");
            return false;
        }
        if (r == null)
        {
            Keep(dd, $"{what}: $ {command}\n(the server allows no commands)");
            return false;
        }
        Keep(dd, $"{what}: $ {command}\n{(r.Output + (r.Errors.Length > 0 ? "\n" + r.Errors : "")).TrimEnd()}\n(exit code {r.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"})");
        if (r.ExitCode != 0) return false;
        /* Many device CLIs answer exit code 0 even when the command was refused: their own error lines count too. */
        if (CliError(r.Output + "\n" + r.Errors) is { } line)
        {
            Keep(dd, $"{what}: counted as failed, the device printed an error: {line}");
            return false;
        }
        return true;
    }

    /// <summary>How network CLIs start an error line (Junos, SR OS, IOS/NX-OS, EOS, VRP). Null when there is none.</summary>
    public static string? CliError(string output)
    {
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("error:", StringComparison.OrdinalIgnoreCase) || line.StartsWith("syntax error", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("% Invalid", StringComparison.Ordinal) || line.StartsWith("% Incomplete", StringComparison.Ordinal)
                || line.StartsWith("% Ambiguous", StringComparison.Ordinal) || line.StartsWith("% Unknown", StringComparison.Ordinal)
                || line.StartsWith("% Error", StringComparison.Ordinal) || line.StartsWith("Error:", StringComparison.Ordinal)
                || line.StartsWith("MINOR: ", StringComparison.Ordinal) || line.StartsWith("MAJOR: ", StringComparison.Ordinal)
                || line.StartsWith("CRITICAL: ", StringComparison.Ordinal))
                return line.Length > 160 ? line[..160] : line;
        }
        return null;
    }

    private static void Keep(DeviceDeployment dd, string text)
    {
        if (text.Length > MaxLog) text = text[..MaxLog] + "\n… (cut)";
        lock (dd.Log) dd.Log.Add($"{DateTime.Now:HH:mm:ss}  {text}");
    }

    /// <summary>
    /// Undo on one device, only when you ask: the rollback command if there is one, then the server's previous copy put
    /// back in place (copied, so the kept copy stays), or the new file removed when there was no previous one. The
    /// configuration backup is never pushed back automatically; its file is named in the note.
    /// </summary>
    public static async Task RollBackAsync(DeploymentPlan plan, DeviceDeployment dd, Func<DestinationProfile, IDeliveryTarget> connect,
        IProgress<DeviceDeployment>? progress, CancellationToken ct)
    {
        if (!dd.Changed) throw new InvalidOperationException("Nothing was changed on this device.");
        var path = dd.RemotePath ?? dd.InstalledPath;
        if (path == null) throw new InvalidOperationException("Nothing was changed on this device.");
        var d = dd.Device;
        var timeout = TimeSpan.FromSeconds(plan.CommandTimeoutSeconds);
        try
        {
            await using var target = connect(d);
            await target.PreflightAsync(0, ct).ConfigureAwait(false);
            if (plan.RollbackCommand != null && !dd.RollbackCommandDone)
            {
                if (!await CommandAsync(target, dd, Fill(plan.RollbackCommand, d, path), "Rollback", timeout, ct).ConfigureAwait(false))
                {
                    Say(dd, DeployStage.RollbackFailed, "The rollback command failed; the file was left as it is", progress);
                    return;
                }
                dd.RollbackCommandDone = true;
            }
            if (dd.RemotePath == null)
            {
                /* The file was already there before this run (only the install ran): it stays, the command did the undo. */
                Say(dd, DeployStage.RolledBack, plan.RollbackCommand != null
                    ? "Rolled back with the rollback command (the file was already there before, so it stays)"
                    : "Nothing to put back: the file was already there before this run, and there is no rollback command", progress);
                return;
            }
            if (dd.PreviousCopy is { } previous)
            {
                var staged = RemotePath.Combine(d.RemoteFolder, $".vx-rollback-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}-{Path.GetFileName(path)}");
                await target.CopyAsync(previous, staged, ct).ConfigureAwait(false);
                await target.PublishAsync(staged, path, ct).ConfigureAwait(false);
                Say(dd, DeployStage.RolledBack, "Rolled back: the previous file is in place again"
                    + (dd.BackupFile != null ? $" · config backup on this PC: {Path.GetFileName(dd.BackupFile)}" : ""), progress);
            }
            else
            {
                await target.DeleteAsync(path, ct).ConfigureAwait(false);
                Say(dd, DeployStage.RolledBack, "Rolled back: the new file was removed (there was no previous one)", progress);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Say(dd, DeployStage.RollbackFailed, "Rollback failed: " + DeliveryCoordinator.Describe(ex), progress);
        }
    }

    // ---- the report ------------------------------------------------------------------------------

    /// <summary>The run as JSON, to sign: what was deployed (name, size, SHA-256, signature), the plan, and every device's result.</summary>
    public static string ReportJson(DeploymentRun run)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("Kind", "Deployment");
            w.WriteString("FileName", Path.GetFileName(run.Plan.File));
            w.WriteNumber("Size", run.Size);
            w.WriteString("Sha256", run.Sha256);
            w.WriteBoolean("MatchedExpected", run.Plan.ExpectedSha256 is { Length: > 0 });
            if (run.Plan.Signature != null) w.WriteString("Signature", run.Plan.Signature);
            w.WriteString("Started", run.Started.ToString("o", CultureInfo.InvariantCulture));
            w.WriteString("Finished", (run.Finished ?? DateTime.Now).ToString("o", CultureInfo.InvariantCulture));
            if (run.StoppedBecause != null) w.WriteString("StoppedBecause", run.StoppedBecause);
            w.WriteStartObject("Plan");
            w.WriteString("Health", run.Plan.HealthCommand);
            w.WriteString("Backup", run.Plan.BackupCommand);
            w.WriteString("Install", run.Plan.InstallCommand);
            w.WriteString("Test", run.Plan.TestCommand);
            w.WriteString("Rollback", run.Plan.RollbackCommand);
            w.WriteNumber("Canary", run.Plan.Canary);
            w.WriteNumber("AtOnce", run.Plan.AtOnce);
            w.WriteBoolean("StopOnFailure", run.Plan.StopOnFailure);
            w.WriteNumber("CommandTimeoutSeconds", run.Plan.CommandTimeoutSeconds);
            w.WriteEndObject();
            w.WriteStartArray("Devices");
            foreach (var dd in run.Devices)
            {
                w.WriteStartObject();
                w.WriteString("Device", dd.Device.Name);
                w.WriteString("Host", dd.Device.Host);
                w.WriteBoolean("Canary", dd.Canary);
                w.WriteString("Result", dd.Stage.ToString());
                w.WriteString("Note", dd.Note);
                w.WriteString("Check", dd.Check.ToString());
                if (dd.RemotePath != null) w.WriteString("RemotePath", dd.RemotePath);
                if (dd.InstalledPath != null) w.WriteString("InstalledPath", dd.InstalledPath);
                w.WriteBoolean("InstallRan", dd.InstallRan);
                if (dd.BackupFile != null) w.WriteString("ConfigBackup", Path.GetFileName(dd.BackupFile));
                if (dd.Started is { } s) w.WriteString("Started", s.ToString("o", CultureInfo.InvariantCulture));
                if (dd.Finished is { } f) w.WriteString("Finished", f.ToString("o", CultureInfo.InvariantCulture));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>A readable page of the signed report, with the signed JSON inside so it can still be checked.</summary>
    public static string ReportHtml(DeploymentRun run, string signedJson)
    {
        static string E(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
        var passed = run.Devices.Count(d => d.Passed);
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Deployment report - ").Append(E(Path.GetFileName(run.Plan.File))).Append("</title>")
          .Append("<style>body{font-family:Segoe UI,system-ui,sans-serif;color:#0F172A;background:#F3F5FA;margin:0;padding:32px}main{max-width:980px;margin:auto;background:#fff;border:1px solid #E4E7F0;border-radius:12px;padding:28px}")
          .Append("h1{font-size:22px;margin:0 0 4px}.m{color:#64748B}table{width:100%;border-collapse:collapse;margin-top:18px;font-size:14px}th{text-align:left;color:#64748B;font-weight:600;border-bottom:1px solid #E4E7F0;padding:8px}")
          .Append("td{padding:8px;border-bottom:1px solid #F1F3F8}.ok{color:#15803D}.bad{color:#B91C1C}.rb{color:#B45309}code{font-size:12px;word-break:break-all}</style></head><body><main>")
          .Append("<h1>").Append(E(Path.GetFileName(run.Plan.File))).Append("</h1>")
          .Append("<p class=\"m\">").Append(passed).Append(" of ").Append(run.Devices.Count).Append(" devices done · ")
          .Append(E(run.Started.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))).Append(run.StoppedBecause != null ? " · " + E(run.StoppedBecause) : "").Append("</p>")
          .Append("<p>SHA-256 <code>").Append(E(run.Sha256)).Append("</code>").Append(run.Plan.ExpectedSha256 is { Length: > 0 } ? " · matched the expected hash" : "")
          .Append(run.Plan.Signature != null ? " · " + E(run.Plan.Signature) : "").Append("</p>")
          .Append("<table><tr><th>Device</th><th>Result</th><th>Check</th><th>Note</th></tr>");
        foreach (var dd in run.Devices)
            sb.Append("<tr><td>").Append(E(dd.Device.Name)).Append(dd.Canary ? " <span class=\"m\">(canary)</span>" : "").Append("</td><td class=\"")
              .Append(dd.Passed ? "ok" : dd.Stage == DeployStage.RolledBack ? "rb" : dd.Stage == DeployStage.Held ? "m" : "bad").Append("\">").Append(E(dd.Stage.ToString()))
              .Append("</td><td>").Append(E(dd.Check.ToString())).Append("</td><td>").Append(E(dd.Note)).Append("</td></tr>");
        sb.Append("</table><p class=\"m\">Signed on this PC. Check it with <code>veraxfer verify-receipt</code>.</p>")
          .Append("<script type=\"application/json\" id=\"vx-receipt\">").Append(signedJson.Replace("</", "<\\/", StringComparison.Ordinal)).Append("</script></main></body></html>");
        return sb.ToString();
    }

    /// <summary>The per-device logs as one text file, beside the report.</summary>
    public static string LogText(DeploymentRun run) =>
        string.Join("\n\n", run.Devices.Select(dd => $"== {dd.Device.Name} ({dd.Stage})\n" + string.Join("\n", dd.LogSnapshot())));
}
