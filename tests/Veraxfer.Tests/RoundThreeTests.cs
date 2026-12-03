using System.Net;
using System.Security.Cryptography;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Serve;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>Deployments that must stay undoable, devices that lie with exit code 0, and stores shared with vxcli.</summary>
[Collection(AppDataCollection.Name)]
public class RoundThreeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxround3").FullName;
    public RoundThreeTests() => Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A device: hashes its files, answers commands by a rule, and can lose every publish reply.</summary>
    private sealed class Box(Func<string, int> exitFor, Func<string, string>? output = null, bool losePublishReplies = false)
        : MemTarget, IRemoteCommand, IDeviceCheck, IDeliveryTarget
    {
        public readonly List<string> Ran = new();

        Task<DestinationCapabilities> IDeliveryTarget.PreflightAsync(long neededBytes, CancellationToken ct) =>
            Task.FromResult(new DestinationCapabilities(true, RemoteHashMethod.SshExecSha256, true, 1L << 40, "SHA256:test"));

        Task<string?> IDeliveryTarget.RemoteSha256Async(string p, CancellationToken ct) =>
            Task.FromResult(Files.TryGetValue(p, out var b) ? Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant() : null);

        async Task<bool> IDeliveryTarget.PublishAsync(string staged, string final, CancellationToken ct)
        {
            var done = await PublishAsync(staged, final, ct);
            if (losePublishReplies && !staged.Contains("rollback", StringComparison.Ordinal)) throw new IOException("Connection reset by peer");
            return done;
        }

        public Task<CommandResult?> RunCommandAsync(string command, TimeSpan timeout, CancellationToken ct)
        {
            lock (Ran) Ran.Add(command);
            return Task.FromResult<CommandResult?>(new CommandResult(exitFor(command), output?.Invoke(command) ?? "", ""));
        }

        public Task<string?> RunCheckAsync(string command, CancellationToken ct) => Task.FromResult<string?>("config");
    }

    private string Image(string content)
    {
        var path = Path.Combine(_dir, "junos-24.4R1.tgz");
        File.WriteAllText(path, content);
        return path;
    }

    private static DestinationProfile Device(string name = "r1", string host = "10.0.0.1") => new() { Name = name, Host = host, RemoteFolder = "/var/tmp" };

    [Fact]
    public async Task An_install_over_a_file_already_there_can_still_be_rolled_back_with_the_command()
    {
        var target = new Box(_ => 0);
        target.Dir("/var/tmp");
        target.Files["/var/tmp/junos-24.4R1.tgz"] = "image v2"u8.ToArray();
        var plan = new DeploymentPlan { File = Image("image v2"), Canary = 0, InstallCommand = "request system software add {path}", RollbackCommand = "request system software rollback" };
        var run = await Deployment.RunAsync(plan, new[] { Device() }, _ => target, null, null, CancellationToken.None);
        var dd = run.Devices[0];
        Assert.True(dd.InstallRan);
        Assert.True(dd.Changed);
        await Deployment.RollBackAsync(plan, dd, _ => target, null, CancellationToken.None);
        Assert.Equal(DeployStage.RolledBack, dd.Stage);
        Assert.Contains("request system software rollback", target.Ran);
        /* The file that was there before stays: it wasn't this run's. */
        Assert.Equal("image v2", System.Text.Encoding.UTF8.GetString(target.Files["/var/tmp/junos-24.4R1.tgz"]));
    }

    [Fact]
    public async Task A_publish_whose_replies_were_all_lost_is_still_undoable()
    {
        var target = new Box(_ => 0, losePublishReplies: true);
        target.Dir("/var/tmp");
        target.Files["/var/tmp/junos-24.4R1.tgz"] = "image v1"u8.ToArray();
        var plan = new DeploymentPlan { File = Image("image v2"), Canary = 0 };
        var run = await Deployment.RunAsync(plan, new[] { Device() }, _ => target, null, null, CancellationToken.None);
        var dd = run.Devices[0];
        Assert.Equal(DeployStage.Failed, dd.Stage);
        Assert.True(dd.Changed);
        Assert.Contains("may be in place", dd.Note);
        await Deployment.RollBackAsync(plan, dd, _ => target, null, CancellationToken.None);
        Assert.Equal("image v1", System.Text.Encoding.UTF8.GetString(target.Files["/var/tmp/junos-24.4R1.tgz"]));
    }

    /// <summary>A device whose copy fails once (the rollback command already ran by then).</summary>
    private sealed class CopyFailsOnce(Func<string, int> exitFor) : MemTarget, IRemoteCommand, IDeviceCheck, IDeliveryTarget
    {
        public readonly List<string> Ran = new();
        private int _copies;
        Task<DestinationCapabilities> IDeliveryTarget.PreflightAsync(long neededBytes, CancellationToken ct) =>
            Task.FromResult(new DestinationCapabilities(true, RemoteHashMethod.SshExecSha256, true, 1L << 40, "SHA256:test"));
        Task<string?> IDeliveryTarget.RemoteSha256Async(string p, CancellationToken ct) =>
            Task.FromResult(Files.TryGetValue(p, out var b) ? Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant() : null);
        Task IDeliveryTarget.CopyAsync(string from, string to, CancellationToken ct)
        {
            /* The first copy is the backup during delivery; the second is the rollback's, which fails once. */
            if (++_copies == 2) throw new IOException("Disk full");
            return CopyAsync(from, to, ct);
        }
        public Task<CommandResult?> RunCommandAsync(string command, TimeSpan timeout, CancellationToken ct)
        {
            lock (Ran) Ran.Add(command);
            return Task.FromResult<CommandResult?>(new CommandResult(exitFor(command), "", ""));
        }
        public Task<string?> RunCheckAsync(string command, CancellationToken ct) => Task.FromResult<string?>("config");
    }

    [Fact]
    public async Task A_retried_rollback_never_runs_the_rollback_command_twice()
    {
        var target = new CopyFailsOnce(_ => 0);
        target.Dir("/var/tmp");
        target.Files["/var/tmp/junos-24.4R1.tgz"] = "image v1"u8.ToArray();
        var plan = new DeploymentPlan { File = Image("image v2"), Canary = 0, RollbackCommand = "request system software rollback" };
        var run = await Deployment.RunAsync(plan, new[] { Device() }, _ => target, null, null, CancellationToken.None);
        var dd = run.Devices[0];
        await Deployment.RollBackAsync(plan, dd, _ => target, null, CancellationToken.None);
        Assert.Equal(DeployStage.RollbackFailed, dd.Stage);
        await Deployment.RollBackAsync(plan, dd, _ => target, null, CancellationToken.None);
        Assert.Equal(DeployStage.RolledBack, dd.Stage);
        Assert.Single(target.Ran, c => c == "request system software rollback");
        Assert.Equal("image v1", System.Text.Encoding.UTF8.GetString(target.Files["/var/tmp/junos-24.4R1.tgz"]));
    }

    [Fact]
    public async Task A_device_that_prints_an_error_with_exit_code_0_fails_the_test()
    {
        var target = new Box(_ => 0, c => c.StartsWith("show version", StringComparison.Ordinal) ? "error: syntax error, expecting <command>: match" : "");
        var plan = new DeploymentPlan { File = Image("image v2"), Canary = 0, TestCommand = "show version | match 24.4R1" };
        var run = await Deployment.RunAsync(plan, new[] { Device() }, _ => target, null, null, CancellationToken.None);
        Assert.Equal(DeployStage.Failed, run.Devices[0].Stage);
        Assert.NotNull(Deployment.CliError("MINOR: CLI Invalid element"));
        Assert.Null(Deployment.CliError("Junos: 24.4R1.9\nModel: vmx"));
    }

    [Fact]
    public void Two_profiles_for_one_box_are_refused()
    {
        var plan = new DeploymentPlan { File = Image("x"), InstallCommand = "add {path}" };
        var ex = Assert.Throws<ArgumentException>(() => Deployment.Rehearse(plan, new[] { Device("pe1", "10.0.0.9"), Device("pe1-mgmt", "10.0.0.9") }));
        Assert.Contains("same device", ex.Message);
    }

    [Fact]
    public void A_hash_in_the_echoed_path_is_never_read_as_the_files_hash()
    {
        var real = new string('b', 64);
        var folderHash = new string('a', 64);
        var path = $"/images/{folderHash}/x.tgz";
        Assert.Equal(real, DeviceCheck.Extract($"SHA256 ({path}) = {real}", DeviceHash.Sha256, path));
        /* A missing file: the only hex run is in the path, so there is no hash. */
        Assert.Null(DeviceCheck.Extract($"error: could not resolve file: {path}", DeviceHash.Sha256, path));
    }

    [Fact]
    public void A_segment_given_back_twice_is_never_owned_by_two_workers()
    {
        var plan = new SegmentPlan(8L << 20);
        var first = plan.Acquire("a")!;
        var lease = first.Lease;
        plan.Release(first, lease);
        /* Another worker takes it while the first one waits... */
        var second = plan.Acquire("b")!;
        Assert.Same(first, second);
        /* ...and the first one's late give-back changes nothing. */
        plan.Release(first, lease);
        Assert.True(second.Active);
        var third = plan.Acquire("c");
        Assert.NotSame(second, third);
    }

    [Fact]
    public void Deleting_in_one_process_is_not_undone_by_the_other()
    {
        var app = new HistoryStore();
        var cli = new HistoryStore();
        var id = Guid.NewGuid();
        app.Upsert(new TransferRecord { Id = id, FileName = "old.iso", Finished = DateTime.Now });
        var cliLoadedIt = new HistoryStore();
        app.Remove(new[] { id });
        cliLoadedIt.Upsert(new TransferRecord { Id = Guid.NewGuid(), FileName = "new.iso", Finished = DateTime.Now });
        var names = new HistoryStore().All.Select(r => r.FileName).ToList();
        Assert.DoesNotContain("old.iso", names);
        Assert.Contains("new.iso", names);
        /* Clear takes away what the other process added too. */
        cli.Upsert(new TransferRecord { Id = Guid.NewGuid(), FileName = "late.iso", Finished = DateTime.Now });
        app.Clear();
        Assert.Empty(new HistoryStore().All);
    }

    [Fact]
    public void Lab_server_with_no_list_serves_only_its_own_network()
    {
        var loop = FileServer.OwnNetwork(IPAddress.Loopback);
        Assert.Contains(loop, n => n.Contains(IPAddress.Parse("127.0.0.1")));
        Assert.DoesNotContain(loop, n => n.Contains(IPAddress.Parse("8.8.8.8")));
        /* An address no adapter has: only itself. */
        var lone = FileServer.OwnNetwork(IPAddress.Parse("192.0.2.77"));
        Assert.True(lone.Single().Contains(IPAddress.Parse("192.0.2.77")));
        Assert.False(lone.Single().Contains(IPAddress.Parse("192.0.2.78")));
    }

    [Fact]
    public void Ztp_lines_handle_ipv6_and_refuse_quotes()
    {
        Assert.Equal("http://[2001:db8::5]:8080/img.bin", ZtpHints.Option67(IPAddress.Parse("2001:db8::5"), "img.bin", true, 8080));
        Assert.Throws<ArgumentException>(() => ZtpHints.DhcpdLines(IPAddress.Parse("10.0.0.5"), "a\";evil.bin", false, 69));
    }

    [Fact]
    public void A_bare_hash_counts_only_in_the_files_own_sha256()
    {
        var hash = new string('c', 64);
        var sums = Path.Combine(_dir, "srv");
        Directory.CreateDirectory(sums);
        File.WriteAllText(Path.Combine(sums, "SHA256SUMS"), hash + "\n");
        File.WriteAllText(Path.Combine(sums, "x.iso.sha256"), hash + "\n");
        /* Read through the parser the downloader uses (a local handler serves the two files). */
        using var http = new HttpClient(new FilesHandler(sums));
        Assert.Equal(hash, HashVerifierTry(http, "http://h/x.iso"));
        File.Delete(Path.Combine(sums, "x.iso.sha256"));
        Assert.Null(HashVerifierTry(http, "http://h/x.iso"));
    }

    private static string? HashVerifierTry(HttpClient http, string url) =>
        Veraxfer.Engine.Verify.HashVerifier.TryFindSidecarAsync(http, new Uri(url), CancellationToken.None).GetAwaiter().GetResult();

    private sealed class FilesHandler(string root) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = Path.Combine(root, Path.GetFileName(request.RequestUri!.AbsolutePath));
            return Task.FromResult(File.Exists(path)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(path)) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
