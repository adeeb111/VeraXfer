using System.Security.Cryptography;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

[Collection(AppDataCollection.Name)]
public class DeploymentTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxdeploy").FullName;
    public DeploymentTests() => Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    /// <summary>A device: an in-memory server that hashes its files and answers commands by a rule.</summary>
    private sealed class Device(Func<string, int> exitFor, bool printsNoConfig = false) : MemTarget, IRemoteCommand, IDeviceCheck, IDeliveryTarget
    {
        public readonly List<string> Ran = new();

        Task<DestinationCapabilities> IDeliveryTarget.PreflightAsync(long neededBytes, CancellationToken ct) =>
            Task.FromResult(new DestinationCapabilities(true, RemoteHashMethod.SshExecSha256, true, 1L << 40, "SHA256:test"));

        Task<string?> IDeliveryTarget.RemoteSha256Async(string p, CancellationToken ct) =>
            Task.FromResult(Files.TryGetValue(p, out var b) ? Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant() : null);

        public Task<CommandResult?> RunCommandAsync(string command, TimeSpan timeout, CancellationToken ct)
        {
            lock (Ran) Ran.Add(command);
            var exit = exitFor(command);
            return Task.FromResult<CommandResult?>(new CommandResult(exit, "out: " + command, exit == 0 ? "" : "failed"));
        }

        public Task<string?> RunCheckAsync(string command, CancellationToken ct)
        {
            lock (Ran) Ran.Add(command);
            return Task.FromResult<string?>(printsNoConfig ? null : "hostname r1\ninterface ge-0/0/0\n");
        }
    }

    private string Image(string content = "image v2")
    {
        var path = Path.Combine(_dir, "junos-24.4R1.tgz");
        File.WriteAllText(path, content);
        return path;
    }

    private static List<DestinationProfile> Devices(int n) =>
        Enumerable.Range(1, n).Select(i => new DestinationProfile { Name = $"r{i}", Host = $"10.0.0.{i}", RemoteFolder = "/var/tmp" }).ToList();

    [Fact]
    public async Task Everything_passes_in_order_with_canary_first()
    {
        var targets = Devices(3).ToDictionary(d => d.Name, _ => new Device(_ => 0));
        var plan = new DeploymentPlan
        {
            File = Image(), HealthCommand = "show version", BackupCommand = "show configuration",
            InstallCommand = "request system software add {path}", TestCommand = "show version | match 24.4R1", Canary = 1,
        };
        var run = await Deployment.RunAsync(plan, Devices(3), d => targets[d.Name], null, null, CancellationToken.None);
        Assert.All(run.Devices, d => Assert.Equal(DeployStage.Done, d.Stage));
        Assert.Null(run.StoppedBecause);
        var r1 = targets["r1"];
        Assert.Equal(new[] { "show version", "show configuration", "request system software add /var/tmp/junos-24.4R1.tgz", "show version | match 24.4R1" }, r1.Ran);
        Assert.True(r1.Files.ContainsKey("/var/tmp/junos-24.4R1.tgz"));
        Assert.All(run.Devices, d => Assert.NotNull(d.BackupFile));
        Assert.All(run.Devices, d => Assert.Equal(RemoteCheckLevel.Verified, d.Check));
    }

    [Fact]
    public async Task A_failing_canary_holds_everyone_else()
    {
        var targets = new Dictionary<string, Device>
        {
            ["r1"] = new(c => c.StartsWith("show version |") ? 1 : 0), ["r2"] = new(_ => 0), ["r3"] = new(_ => 0),
        };
        var plan = new DeploymentPlan { File = Image(), TestCommand = "show version | match 24.4R1", Canary = 1 };
        var run = await Deployment.RunAsync(plan, Devices(3), d => targets[d.Name], null, null, CancellationToken.None);
        Assert.Equal(new[] { DeployStage.Failed, DeployStage.Held, DeployStage.Held }, run.Devices.Select(d => d.Stage));
        Assert.Empty(targets["r2"].Files);
        Assert.Contains("canary", run.StoppedBecause);
    }

    [Fact]
    public async Task Stopping_after_the_canary_holds_the_rest()
    {
        var targets = Devices(2).ToDictionary(d => d.Name, _ => new Device(_ => 0));
        var plan = new DeploymentPlan { File = Image(), Canary = 1 };
        var run = await Deployment.RunAsync(plan, Devices(2), d => targets[d.Name], null, _ => Task.FromResult(false), CancellationToken.None);
        Assert.Equal(new[] { DeployStage.Done, DeployStage.Held }, run.Devices.Select(d => d.Stage));
        Assert.Empty(targets["r2"].Files);
    }

    [Fact]
    public async Task A_wrong_hash_sends_nothing()
    {
        var target = new Device(_ => 0);
        var plan = new DeploymentPlan { File = Image(), ExpectedSha256 = new string('a', 64) };
        await Assert.ThrowsAsync<InvalidDataException>(() => Deployment.RunAsync(plan, Devices(1), _ => target, null, null, CancellationToken.None));
        Assert.Empty(target.Files);
    }

    [Fact]
    public async Task A_failed_health_check_changes_nothing()
    {
        var target = new Device(c => c == "show chassis alarms" ? 1 : 0);
        var plan = new DeploymentPlan { File = Image(), HealthCommand = "show chassis alarms", Canary = 0 };
        var run = await Deployment.RunAsync(plan, Devices(1), _ => target, null, null, CancellationToken.None);
        Assert.Equal(DeployStage.Failed, run.Devices[0].Stage);
        Assert.Empty(target.Files);
        Assert.False(run.Devices[0].Changed);
    }

    [Fact]
    public async Task Rollback_puts_the_previous_file_back_and_keeps_the_copy()
    {
        var target = new Device(_ => 0);
        target.Dir("/var/tmp");
        target.Files["/var/tmp/junos-24.4R1.tgz"] = "image v1"u8.ToArray();
        var plan = new DeploymentPlan { File = Image("image v2"), Canary = 0 };
        var run = await Deployment.RunAsync(plan, Devices(1), _ => target, null, null, CancellationToken.None);
        var dd = run.Devices[0];
        Assert.Equal(DeployStage.Done, dd.Stage);
        Assert.Equal("image v2", System.Text.Encoding.UTF8.GetString(target.Files["/var/tmp/junos-24.4R1.tgz"]));
        Assert.NotNull(dd.PreviousCopy);

        await Deployment.RollBackAsync(plan, dd, _ => target, null, CancellationToken.None);
        Assert.Equal(DeployStage.RolledBack, dd.Stage);
        Assert.Equal("image v1", System.Text.Encoding.UTF8.GetString(target.Files["/var/tmp/junos-24.4R1.tgz"]));
        Assert.True(target.Files.ContainsKey(dd.PreviousCopy!));
    }

    [Fact]
    public async Task Rollback_with_no_previous_file_removes_the_new_one()
    {
        var target = new Device(_ => 0);
        var plan = new DeploymentPlan { File = Image("image v2"), Canary = 0 };
        var run = await Deployment.RunAsync(plan, Devices(1), _ => target, null, null, CancellationToken.None);
        var dd = run.Devices[0];
        Assert.True(dd.Changed);
        Assert.Null(dd.PreviousCopy);
        await Deployment.RollBackAsync(plan, dd, _ => target, null, CancellationToken.None);
        Assert.Equal(DeployStage.RolledBack, dd.Stage);
        Assert.False(target.Files.ContainsKey("/var/tmp/junos-24.4R1.tgz"));
    }

    [Fact]
    public async Task A_failing_rollback_command_leaves_the_file_as_it_is()
    {
        var target = new Device(c => c == "request system software rollback" ? 1 : 0);
        target.Dir("/var/tmp");
        target.Files["/var/tmp/junos-24.4R1.tgz"] = "image v1"u8.ToArray();
        var plan = new DeploymentPlan { File = Image("image v2"), Canary = 0, RollbackCommand = "request system software rollback" };
        var run = await Deployment.RunAsync(plan, Devices(1), _ => target, null, null, CancellationToken.None);
        var dd = run.Devices[0];
        await Deployment.RollBackAsync(plan, dd, _ => target, null, CancellationToken.None);
        Assert.Equal(DeployStage.RollbackFailed, dd.Stage);
        Assert.Equal("image v2", System.Text.Encoding.UTF8.GetString(target.Files["/var/tmp/junos-24.4R1.tgz"]));
    }

    [Fact]
    public async Task A_failed_install_after_delivery_can_be_rolled_back()
    {
        var target = new Device(c => c.StartsWith("request system software add", StringComparison.Ordinal) ? 1 : 0);
        target.Dir("/var/tmp");
        target.Files["/var/tmp/junos-24.4R1.tgz"] = "image v1"u8.ToArray();
        var plan = new DeploymentPlan { File = Image("image v2"), Canary = 0, InstallCommand = "request system software add {path}", TestCommand = "show version" };
        var run = await Deployment.RunAsync(plan, Devices(1), _ => target, null, null, CancellationToken.None);
        var dd = run.Devices[0];
        Assert.Equal(DeployStage.Failed, dd.Stage);
        Assert.True(dd.Changed);
        /* The test never runs after a failed install. */
        Assert.DoesNotContain("show version", target.Ran);
        await Deployment.RollBackAsync(plan, dd, _ => target, null, CancellationToken.None);
        Assert.Equal("image v1", System.Text.Encoding.UTF8.GetString(target.Files["/var/tmp/junos-24.4R1.tgz"]));
    }

    [Fact]
    public async Task A_failed_config_backup_sends_nothing()
    {
        var target = new Device(_ => 0, printsNoConfig: true);
        var plan = new DeploymentPlan { File = Image(), Canary = 0, BackupCommand = "show configuration" };
        var run = await Deployment.RunAsync(plan, Devices(1), _ => target, null, null, CancellationToken.None);
        Assert.Equal(DeployStage.Failed, run.Devices[0].Stage);
        Assert.Contains("Backup failed", run.Devices[0].Note);
        Assert.Empty(target.Files);
    }

    [Fact]
    public async Task Without_a_canary_a_failure_stops_new_devices()
    {
        var targets = new Dictionary<string, Device> { ["r1"] = new(c => c == "show version" ? 1 : 0), ["r2"] = new(_ => 0), ["r3"] = new(_ => 0) };
        var plan = new DeploymentPlan { File = Image(), Canary = 0, AtOnce = 1, StopOnFailure = true, TestCommand = "show version" };
        var run = await Deployment.RunAsync(plan, Devices(3), d => targets[d.Name], null, null, CancellationToken.None);
        Assert.Equal(new[] { DeployStage.Failed, DeployStage.Held, DeployStage.Held }, run.Devices.Select(d => d.Stage));
        Assert.Empty(targets["r2"].Files);
        Assert.NotNull(run.StoppedBecause);
    }

    /// <summary>Reports on the calling thread, in order (Progress&lt;T&gt; would post them later).</summary>
    private sealed class Now(Action<DeviceDeployment> report) : IProgress<DeviceDeployment>
    {
        public void Report(DeviceDeployment value) => report(value);
    }

    [Fact]
    public async Task Stop_holds_the_devices_not_started_and_finishes_the_one_running()
    {
        var targets = Devices(3).ToDictionary(d => d.Name, _ => new Device(_ => 0));
        using var stop = new CancellationTokenSource();
        var plan = new DeploymentPlan { File = Image(), Canary = 0, AtOnce = 1, InstallCommand = "request system software add {path}" };
        /* Stop is pressed while the first device installs. */
        var progress = new Now(dd => { if (dd.Device.Name == "r1" && dd.Stage == DeployStage.Installing) stop.Cancel(); });
        var run = await Deployment.RunAsync(plan, Devices(3), d => targets[d.Name], progress, null, stop.Token);
        Assert.Equal("Stopped by you", run.StoppedBecause);
        /* The install that had started is not cut off half-way. */
        Assert.Contains(targets["r1"].Ran, c => c.StartsWith("request system software add", StringComparison.Ordinal));
        Assert.Equal(DeployStage.Held, run.Devices[2].Stage);
        Assert.Empty(targets["r3"].Files);
    }

    /// <summary>A device whose uploads always fail.</summary>
    private sealed class Refusing(Func<string, int> exitFor) : MemTarget, IRemoteCommand, IDeviceCheck, IDeliveryTarget
    {
        Task<DestinationCapabilities> IDeliveryTarget.PreflightAsync(long neededBytes, CancellationToken ct) =>
            Task.FromResult(new DestinationCapabilities(true, RemoteHashMethod.SshExecSha256, true, 1L << 40, "SHA256:test"));
        Task IDeliveryTarget.UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct) =>
            throw new PermanentDeliveryException("Permission denied");
        public Task<CommandResult?> RunCommandAsync(string command, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult<CommandResult?>(new CommandResult(exitFor(command), "", ""));
        public Task<string?> RunCheckAsync(string command, CancellationToken ct) => Task.FromResult<string?>("config");
    }

    [Fact]
    public async Task A_failed_delivery_leaves_nothing_to_roll_back_and_the_old_file_alone()
    {
        var target = new Refusing(_ => 0);
        target.Dir("/var/tmp");
        target.Files["/var/tmp/junos-24.4R1.tgz"] = "image v1"u8.ToArray();
        var run = await Deployment.RunAsync(new DeploymentPlan { File = Image(), Canary = 0 }, Devices(1), _ => target, null, null, CancellationToken.None);
        var dd = run.Devices[0];
        Assert.Equal(DeployStage.Failed, dd.Stage);
        Assert.False(dd.Changed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Deployment.RollBackAsync(run.Plan, dd, _ => target, null, CancellationToken.None));
        Assert.Equal("image v1", System.Text.Encoding.UTF8.GetString(target.Files["/var/tmp/junos-24.4R1.tgz"]));
    }

    [Fact]
    public async Task A_skipped_delivery_is_never_rolled_back()
    {
        var target = new Device(_ => 0);
        target.Dir("/var/tmp");
        target.Files["/var/tmp/junos-24.4R1.tgz"] = "image v2"u8.ToArray();
        var run = await Deployment.RunAsync(new DeploymentPlan { File = Image("image v2"), Canary = 0 }, Devices(1), _ => target, null, null, CancellationToken.None);
        var dd = run.Devices[0];
        Assert.Equal(DeployStage.Done, dd.Stage);
        Assert.False(dd.Changed);
        /* Rollback is refused, and the file that was already there is untouched. */
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Deployment.RollBackAsync(run.Plan, dd, _ => target, null, CancellationToken.None));
        Assert.Contains("Nothing was changed", refused.Message);
        Assert.Equal("image v2", System.Text.Encoding.UTF8.GetString(target.Files["/var/tmp/junos-24.4R1.tgz"]));
    }

    [Fact]
    public async Task Unusable_commands_are_refused_before_anything_is_sent()
    {
        var target = new Device(_ => 0);
        var spaced = Path.Combine(_dir, "junos 24.4R1.tgz");
        File.WriteAllText(spaced, "image");
        /* The message proves which check refused it (other checks throw the same type). */
        var unsafePath = await Assert.ThrowsAsync<ArgumentException>(() => Deployment.RunAsync(new DeploymentPlan { File = spaced, InstallCommand = "add {path}" },
            Devices(1), _ => target, null, null, CancellationToken.None));
        Assert.Contains("can't be passed to a command safely", unsafePath.Message);
        var ftp = new DestinationProfile { Name = "f1", Protocol = DeliveryProtocol.Ftps, RemoteFolder = "/up" };
        var noShell = Assert.Throws<ArgumentException>(() => Deployment.Rehearse(new DeploymentPlan { File = Image(), TestCommand = "show version" }, new[] { ftp }));
        Assert.Contains("need an SSH", noShell.Message);
        Assert.Empty(target.Files);
    }

    [Fact]
    public void Commands_only_get_safe_paths()
    {
        var d = new DestinationProfile { Name = "r1", RemoteFolder = "/var/tmp" };
        Assert.Equal("request system software add /var/tmp/a.tgz", Deployment.Fill("request system software add {path}", d, "/var/tmp/a.tgz"));
        Assert.Throws<ArgumentException>(() => Deployment.Fill("add {path}", d, "/var/tmp/a;reboot.tgz"));
        /* A name that would be read as an option of the command. */
        Assert.Throws<ArgumentException>(() => Deployment.Fill("add {name}", d, "/var/tmp/-r"));
        Assert.Throws<ArgumentException>(() => Deployment.Fill("show\nreload", d, "/var/tmp/a.tgz"));
    }

    [Fact]
    public async Task The_report_is_signed_and_checks_out()
    {
        var target = new Device(_ => 0);
        var run = await Deployment.RunAsync(new DeploymentPlan { File = Image(), Canary = 0 }, Devices(1), _ => target, null, null, CancellationToken.None);
        using var key = Receipts.NewKey();
        var signed = Receipts.SignPayload(Deployment.ReportJson(run), key);
        Assert.True(Receipts.Verify(signed).Valid);
        Assert.True(Receipts.Verify(Deployment.ReportHtml(run, signed)).Valid);
        Assert.False(Receipts.Verify(signed.Replace("Done", "Failed")).Valid);
    }
}
