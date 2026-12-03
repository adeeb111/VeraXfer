using System.Security.Cryptography;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>Data that must never be lost or put back wrong: rollback after a lost reply, stores that can't be read, shared files.</summary>
[Collection(AppDataCollection.Name)]
public class RoundTwoTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxround2").FullName;
    public RoundTwoTests() => Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
    public void Dispose()
    {
        QueueStore.Protect = null;
        QueueStore.Unprotect = null;
        try { Directory.Delete(_dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// A device whose first publish happens but whose reply is lost (the connection drops right after the rename).
    /// With <paramref name="hashes"/> it can compute a SHA-256; without, it only reads files back.
    /// </summary>
    private sealed class LosesFirstReply(bool hashes) : MemTarget, IRemoteCommand, IDeviceCheck, IDeliveryTarget
    {
        public int Publishes;

        Task<DestinationCapabilities> IDeliveryTarget.PreflightAsync(long neededBytes, CancellationToken ct) =>
            Task.FromResult(new DestinationCapabilities(true, hashes ? RemoteHashMethod.SshExecSha256 : RemoteHashMethod.ReadBackCompare, true, 1L << 40, "SHA256:test"));

        Task<string?> IDeliveryTarget.RemoteSha256Async(string p, CancellationToken ct) =>
            Task.FromResult(Files.TryGetValue(p, out var b) ? Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant() : null);

        async Task<bool> IDeliveryTarget.PublishAsync(string staged, string final, CancellationToken ct)
        {
            var done = await PublishAsync(staged, final, ct);
            if (++Publishes == 1) throw new IOException("Connection reset by peer");
            return done;
        }

        public Task<CommandResult?> RunCommandAsync(string command, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        public Task<string?> RunCheckAsync(string command, CancellationToken ct) => Task.FromResult<string?>("config");
    }

    private string Image(string content)
    {
        var path = Path.Combine(_dir, "junos-24.4R1.tgz");
        File.WriteAllText(path, content);
        return path;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rollback_after_a_lost_publish_reply_puts_the_real_previous_file_back(bool hashes)
    {
        var target = new LosesFirstReply(hashes);
        target.Dir("/var/tmp");
        target.Files["/var/tmp/junos-24.4R1.tgz"] = "image v1"u8.ToArray();
        var device = new DestinationProfile { Name = "r1", Host = "10.0.0.1", RemoteFolder = "/var/tmp" };
        var run = await Deployment.RunAsync(new DeploymentPlan { File = Image("image v2"), Canary = 0 }, new[] { device }, _ => target, null, null, CancellationToken.None);
        var dd = run.Devices[0];
        Assert.Equal(DeployStage.Done, dd.Stage);
        /* The retry saw the new file already in place: it still counts as changed, not "already there". */
        Assert.True(dd.Changed);
        Assert.Equal("image v2", System.Text.Encoding.UTF8.GetString(target.Files["/var/tmp/junos-24.4R1.tgz"]));

        await Deployment.RollBackAsync(run.Plan, dd, _ => target, null, CancellationToken.None);
        Assert.Equal(DeployStage.RolledBack, dd.Stage);
        Assert.Equal("image v1", System.Text.Encoding.UTF8.GetString(target.Files["/var/tmp/junos-24.4R1.tgz"]));
    }

    [Fact]
    public void A_store_that_could_not_be_read_is_never_written_over()
    {
        var path = Path.Combine(_dir, "held.json");
        File.WriteAllText(path, "[\"keep me\"]");
        using (var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            /* Windows refuses a second open; elsewhere a lock is only advisory, so the read succeeds and there is nothing to test. */
            if (!OperatingSystem.IsWindows()) return;
            var loaded = JsonFile.LoadOr(path, () => new List<string>());
            Assert.Empty(loaded);
            Assert.True(JsonFile.IsHeldBack(path));
        }
        JsonFile.Save(path, new List<string>());
        Assert.Equal("[\"keep me\"]", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".bak"));
    }

    [Fact]
    public void Two_processes_keep_each_others_host_keys()
    {
        var path = Path.Combine(_dir, "known_hosts.json");
        var app = new HostKeyStore(path) { ApproveNewHost = (_, _) => true };
        var cli = new HostKeyStore(path) { ApproveNewHost = (_, _) => true };
        Assert.True(app.Check("router", 22, "SHA256:aaa"));
        Assert.True(cli.Check("switch", 22, "SHA256:bbb"));
        var later = new HostKeyStore(path);
        Assert.Equal("SHA256:aaa", later.Known("router", 22));
        Assert.Equal("SHA256:bbb", later.Known("switch", 22));
        /* Host names are not case-sensitive, after a restart too. */
        Assert.Equal("SHA256:aaa", later.Known("Router", 22));

        /* A key one forgets is not brought back by the other's next save. */
        app.Forget("switch", 22);
        Assert.True(app.Check("firewall", 22, "SHA256:ccc"));
        Assert.True(cli.Check("vpn", 22, "SHA256:ddd"));
        Assert.Null(new HostKeyStore(path).Known("switch", 22));
    }

    [Fact]
    public void History_written_by_vxcli_survives_the_apps_next_save()
    {
        var app = new HistoryStore();
        var cli = new HistoryStore();
        cli.Upsert(new TransferRecord { Id = Guid.NewGuid(), FileName = "from-cli.iso", Finished = DateTime.Now });
        app.Upsert(new TransferRecord { Id = Guid.NewGuid(), FileName = "from-app.iso", Finished = DateTime.Now });
        var names = new HistoryStore().All.Select(r => r.FileName).ToList();
        Assert.Contains("from-cli.iso", names);
        Assert.Contains("from-app.iso", names);
    }

    [Fact]
    public void A_paused_download_of_another_address_keeps_its_partial_file()
    {
        var folder = Path.Combine(_dir, "dl");
        Directory.CreateDirectory(folder);
        var final = Path.Combine(folder, "file.zip");
        File.WriteAllBytes(final + ".part", new byte[10]);
        new Checkpoint { Url = "https://a.example/file.zip", Length = 10, Segments = { new long[] { 0, 4, 10 } } }.Save(final + ".part");

        /* The same address resumes its own .part; another address gets a name of its own. */
        Assert.Equal(final, SegmentedDownloader.UniquePath(final, ownerUrl: "https://a.example/file.zip"));
        Assert.Equal(Path.Combine(folder, "file (1).zip"), SegmentedDownloader.UniquePath(final, ownerUrl: "https://b.example/file.zip"));
    }

    [Fact]
    public async Task Sync_never_walks_into_a_linked_folder()
    {
        var local = Directory.CreateDirectory(Path.Combine(_dir, "pc")).FullName;
        var remote = Directory.CreateDirectory(Path.Combine(_dir, "share")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "elsewhere")).FullName;
        File.WriteAllText(Path.Combine(outside, "precious.txt"), "not yours");
        try { Directory.CreateSymbolicLink(Path.Combine(remote, "linked"), outside); }
        /* Windows without Developer Mode can't make the link; nothing to test then. */
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        var target = new Veraxfer.Delivery.FolderTarget(new DestinationProfile { Name = "share", Protocol = DeliveryProtocol.Share, RemoteFolder = Norm(remote) });
        var plan = await FolderSync.PlanAsync(local, Norm(remote), target, removeExtras: true, null, CancellationToken.None);
        Assert.DoesNotContain(plan.Steps, s => s.Relative.Contains("precious", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(outside, "precious.txt")));
    }

    private static string Norm(string path) => Veraxfer.Delivery.FolderTarget.Normal(path);

    [Fact]
    public void Terminal_names_never_carry_a_second_command()
    {
        var p = new DestinationProfile { Name = "Lab;calc", Protocol = DeliveryProtocol.Sftp, Host = "x;calc", Username = "admin", Port = 22, RemoteFolder = "/" };
        Assert.Throws<ArgumentException>(() => TerminalCommand.SshArguments(p));
        Assert.Equal("Labcalc", TerminalCommand.Title("Lab;calc"));
        Assert.Equal("SSH", TerminalCommand.Title(";;"));
        var key = new DestinationProfile { Name = "k", Protocol = DeliveryProtocol.Sftp, Host = "h", Username = "u", Port = 22, RemoteFolder = "/",
            Auth = AuthMethod.PrivateKey, KeyPath = @"\\attacker\share\id_rsa" };
        Assert.Throws<ArgumentException>(() => TerminalCommand.SshArguments(key));
    }

    [Fact]
    public void Device_commands_never_get_a_name_that_reads_as_an_option()
    {
        Assert.False(DeviceCheck.IsSafePath("-r"));
        Assert.False(DeviceCheck.IsSafePath("--help"));
        Assert.True(DeviceCheck.IsSafePath("/var/tmp/-r"));
        Assert.True(DeviceCheck.IsSafePath("junos-24.4R1.tgz"));
    }

    [Fact]
    public void Signed_addresses_are_sealed_in_the_queue_and_come_back()
    {
        QueueStore.Protect = s => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(new string(s.Reverse().ToArray())));
        QueueStore.Unprotect = s => new string(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(s)).Reverse().ToArray());
        const string signed = "https://bucket.example/image.iso?X-Amz-Signature=abc123";
        var saved = QueueStore.Hide(signed);
        Assert.DoesNotContain("abc123", saved);
        Assert.Equal(signed, QueueStore.Reveal(saved));
        /* A plain address stays readable. */
        Assert.Equal("https://example.com/a.iso", QueueStore.Hide("https://example.com/a.iso"));
        /* Sealed by another Windows account: not usable, never a crash. */
        QueueStore.Unprotect = _ => throw new CryptographicException("not yours");
        Assert.Null(QueueStore.Reveal(saved));
    }

    [Fact]
    public void A_page_with_two_receipts_is_not_valid()
    {
        using var key = Receipts.NewKey();
        var signed = Receipts.SignPayload("{\"file\":\"a.iso\"}", key);
        var page = Receipts.PassportHtml(Receipts.Sign(new TransferRecord { Id = Guid.NewGuid(), FileName = "a.iso", Finished = DateTime.Now }, key));
        Assert.True(Receipts.Verify(page).Valid);
        var doubled = page.Replace("</body>", $"<script type=\"application/json\" id=\"vx-receipt\">{signed}</script></body>", StringComparison.Ordinal);
        Assert.False(Receipts.Verify(doubled).Valid);
    }

    [Fact]
    public void A_config_backup_saved_after_the_clock_went_back_is_still_the_newest()
    {
        var t = new DateTime(2026, 11, 1, 1, 30, 0);
        Assert.Equal(BackupOutcome.Saved, ConfigBackup.Store("dst1", "version 1\n", 2, t).Outcome);
        /* An hour later by the wall clock, which went back: the stamp is "earlier". */
        Assert.Equal(BackupOutcome.Saved, ConfigBackup.Store("dst1", "version 2\n", 2, t.AddMinutes(-30)).Outcome);
        var copies = ConfigBackup.List("dst1");
        Assert.Contains("version 2", File.ReadAllText(copies[0].Path));
        Assert.Equal(BackupOutcome.Unchanged, ConfigBackup.Store("dst1", "version 2\n", 2, t).Outcome);
    }
}
