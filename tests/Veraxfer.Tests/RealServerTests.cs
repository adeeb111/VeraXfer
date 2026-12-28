using System.Security.Cryptography;
using Veraxfer.Delivery;
using Veraxfer.Engine.Delivery;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>
/// 0.2.1's features against the real SSH server CI starts (VX_SFTP_*): parallel uploads and their resume,
/// changed blocks, after-delivery commands, scripts, config backups and device checks. Skipped locally.
/// </summary>
[Collection(AppDataCollection.Name)]
public sealed class RealServerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vxreal-" + Guid.NewGuid().ToString("N"));
    private readonly MemorySecretStore _secrets = new();
    private readonly HostKeyStore _keys;

    public RealServerTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
        _keys = new HostKeyStore(Path.Combine(_dir, "known_hosts.json")) { ApproveNewHost = (_, _) => true };
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private DestinationProfile? Server(string name = "ci-real")
    {
        if (Environment.GetEnvironmentVariable("VX_SFTP_HOST") is not { } host) return null;
        var p = new DestinationProfile
        {
            Name = name, Protocol = DeliveryProtocol.Sftp, Host = host, Port = int.Parse(Environment.GetEnvironmentVariable("VX_SFTP_PORT") ?? "22"),
            Username = Environment.GetEnvironmentVariable("VX_SFTP_USER")!, RemoteFolder = Environment.GetEnvironmentVariable("VX_SFTP_FOLDER") ?? "/config",
            MinimumCheck = RemoteCheckLevel.Verified,
            Auth = Environment.GetEnvironmentVariable("VX_SFTP_KEY") is { Length: > 0 } ? AuthMethod.PrivateKey : AuthMethod.Password, KeyPath = Environment.GetEnvironmentVariable("VX_SFTP_KEY"),
        };
        _secrets.Set(p.SecretKey, Environment.GetEnvironmentVariable("VX_SFTP_PASSWORD"));
        return p;
    }

    private Func<DestinationProfile, IDeliveryTarget> Connect => DeliveryTargets.Factory(_secrets, _keys);

    private (string Path, byte[] Bytes) File(string name, int size)
    {
        var path = Path.Combine(_dir, name);
        var bytes = RandomNumberGenerator.GetBytes(size);
        System.IO.File.WriteAllBytes(path, bytes);
        return (path, bytes);
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private async Task<DeliveryRun> Deliver(DestinationProfile p, string path, string sha, bool runAfter = false, CancellationToken ct = default, Action<DeliveryRun>? watch = null)
    {
        var run = new DeliveryRun { Destination = p, RunAfterCommand = runAfter };
        var coordinator = new DeliveryCoordinator(Connect) { MaxAttempts = 1 };
        await coordinator.DeliverAsync(run, path, sha, () => watch?.Invoke(run), ct);
        return run;
    }

    private async Task<List<RemoteEntry>> Leftovers(DestinationProfile p)
    {
        await using var t = Connect(p);
        await t.PreflightAsync(0, CancellationToken.None);
        return (await t.ListAsync(p.RemoteFolder, CancellationToken.None)).Where(e => e.Name.StartsWith(".vx-")).ToList();
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task Big_upload_goes_in_pieces_and_a_stopped_one_resumes()
    {
        if (Server() is not { } p) return;
        var (path, bytes) = File($"big-{Guid.NewGuid():N}.bin", 40 * 1024 * 1024);
        using var stop = new CancellationTokenSource();
        var first = new DeliveryRun { Destination = p };
        try
        {
            first = await Deliver(p, path, Sha(bytes), ct: stop.Token, watch: r => { if (r.BytesSent > 12 * 1024 * 1024) stop.Cancel(); });
        }
        catch (OperationCanceledException) { }
        Assert.True(stop.IsCancellationRequested);
        Assert.False(first.Succeeded);
        Assert.NotEmpty(await Leftovers(p)); /* the pieces sent so far are kept for the retry */

        var second = await Deliver(p, path, Sha(bytes));
        Assert.True(second.Succeeded, second.Message);
        Assert.Equal(RemoteCheckLevel.Verified, second.Check);
        Assert.NotNull(second.Parallel);
        Assert.Empty(await Leftovers(p));
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task Changed_blocks_sends_only_what_changed()
    {
        if (Server() is not { } p) return;
        p.SendChangedBlocks = true;
        var (path, bytes) = File($"blocks-{Guid.NewGuid():N}.bin", 40 * 1024 * 1024);
        Assert.True((await Deliver(p, path, Sha(bytes))).Succeeded);
        bytes[13 * 1024 * 1024] ^= 0xFF;
        System.IO.File.WriteAllBytes(path, bytes);
        var run = await Deliver(p, path, Sha(bytes));
        Assert.True(run.Succeeded, run.Message);
        Assert.Equal(9, run.ReusedBlocks);
        await using var t = Connect(p);
        await t.PreflightAsync(0, CancellationToken.None);
        Assert.Equal(Sha(bytes), await t.RemoteSha256Async(run.RemotePath!, CancellationToken.None));
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task After_delivery_command_runs_once_verified()
    {
        if (Server() is not { } p) return;
        p.AfterCommand = "wc -c {path}";
        var (path, bytes) = File($"after-{Guid.NewGuid():N}.bin", 12345);
        var run = await Deliver(p, path, Sha(bytes), runAfter: true);
        Assert.True(run.Succeeded, run.Message);
        Assert.Contains("12345", run.AfterOutput);
        var (other, otherBytes) = File($"after2-{Guid.NewGuid():N}.bin", 10);
        var failed = await Deliver(p, other, Sha(otherBytes), runAfter: false);
        Assert.Null(failed.AfterOutput); /* not approved for this job: not run */
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task Script_runs_on_the_device_and_is_removed()
    {
        if (Server() is not { } p) return;
        var script = Path.Combine(_dir, "hello.sh");
        System.IO.File.WriteAllText(script, "echo hello-from-script\necho to-stderr 1>&2\nexit 0\n");
        var plan = new ScriptPlan { Where = ScriptWhere.OnDevice, ScriptFile = script, Command = "sh {path}" };
        var r = Assert.Single(await ScriptRun.RunAsync(new[] { p }, plan, Connect, _secrets, null, CancellationToken.None));
        Assert.Equal(ScriptOutcome.Ok, r.Outcome);
        Assert.Contains("hello-from-script", r.Output);
        Assert.Contains("to-stderr", r.Output);
        Assert.Empty(await Leftovers(p));

        System.IO.File.WriteAllText(script, "exit 4\n");
        r = Assert.Single(await ScriptRun.RunAsync(new[] { p }, plan, Connect, _secrets, null, CancellationToken.None));
        Assert.Equal((ScriptOutcome.Failed, (int?)4), (r.Outcome, r.ExitCode));
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task Config_backup_keeps_a_copy_only_on_change()
    {
        if (Server() is not { } p) return;
        var first = await ConfigBackup.TakeAsync(p, Connect, "echo hostname r1", 5, CancellationToken.None);
        Assert.Equal(BackupOutcome.Saved, first.Outcome);
        var second = await ConfigBackup.TakeAsync(p, Connect, "echo hostname r1", 5, CancellationToken.None);
        Assert.Equal(BackupOutcome.Unchanged, second.Outcome);
        Assert.Single(ConfigBackup.List(p.Name));
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task Device_check_finds_same_and_missing()
    {
        if (Server() is not { } p) return;
        var (path, bytes) = File($"fleet-{Guid.NewGuid():N}.bin", 50_000);
        Assert.True((await Deliver(p, path, Sha(bytes))).Succeeded);
        p.DeviceCheckCommand = "sha256sum {path}";
        var results = await FleetCheck.RunAsync(new[] { p }, Connect, Path.GetFileName(path), Sha(bytes), null, 1, null, CancellationToken.None);
        Assert.Equal(FleetState.Same, Assert.Single(results).State);
        p.DeviceCheckCommand = null;
        results = await FleetCheck.RunAsync(new[] { p }, Connect, "not-there.bin", Sha(bytes), null, 1, null, CancellationToken.None);
        Assert.Equal(FleetState.Missing, Assert.Single(results).State);
    }
}
