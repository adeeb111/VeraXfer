using System.Security.Cryptography;
using Veraxfer.Delivery;
using Veraxfer.Engine.Delivery;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>
/// Transactional delivery against real servers. CI starts an SSH/SFTP container and an FTP
/// container and sets VX_SFTP_* / VX_FTP_*; locally these tests are skipped.
/// </summary>
[Trait("Category", "Security")]
[Collection(AppDataCollection.Name)]
public sealed class DeliveryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vxdeliver-" + Guid.NewGuid().ToString("N"));
    private readonly MemorySecretStore _secrets = new();

    public DeliveryTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
    }

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name);

    private DestinationProfile? Sftp(DeliveryProtocol protocol = DeliveryProtocol.Sftp, string folder = "/config")
    {
        if (Env("VX_SFTP_HOST") is not { } host) return null;
        var p = new DestinationProfile
        {
            Name = "ci-" + protocol, Protocol = protocol, Host = host, Port = int.Parse(Env("VX_SFTP_PORT") ?? "22"),
            Username = Env("VX_SFTP_USER")!, RemoteFolder = Env("VX_SFTP_FOLDER") ?? folder, MinimumCheck = RemoteCheckLevel.Verified,
            Auth = Env("VX_SFTP_KEY") is { Length: > 0 } ? AuthMethod.PrivateKey : AuthMethod.Password, KeyPath = Env("VX_SFTP_KEY"),
        };
        _secrets.Set(p.SecretKey, Env("VX_SFTP_PASSWORD"));
        return p;
    }

    private (string path, string sha) LocalFile(string name, int size = 3_000_000)
    {
        var path = Path.Combine(_dir, name);
        var bytes = RandomNumberGenerator.GetBytes(size);
        File.WriteAllBytes(path, bytes);
        return (path, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private HostKeyStore TrustingStore() => new(Path.Combine(_dir, "known_hosts.json")) { ApproveNewHost = (_, _) => true };

    private async Task<DeliveryRun> Deliver(DestinationProfile p, string path, string sha, HostKeyStore keys)
    {
        var coordinator = new DeliveryCoordinator(DeliveryTargets.Factory(_secrets, keys)) { MaxAttempts = 1 };
        var run = new DeliveryRun { Destination = p };
        await coordinator.DeliverAsync(run, path, sha, null, CancellationToken.None);
        return run;
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task Sftp_delivers_verifies_backs_up_and_skips()
    {
        if (Sftp() is not { } p) return;
        var keys = TrustingStore();
        /* A part file somebody else's interrupted upload left to continue from is not this test's. */
        var before = new HashSet<string>(StringComparer.Ordinal);
        await using (var look = DeliveryTargets.Factory(_secrets, keys)(p))
        {
            await look.PreflightAsync(0, CancellationToken.None);
            foreach (var e in await look.ListAsync(p.RemoteFolder, CancellationToken.None)) before.Add(e.Name);
        }
        var (path, sha) = LocalFile($"firmware-{Guid.NewGuid():N}.bin");

        var first = await Deliver(p, path, sha, keys);
        Assert.True(first.Succeeded, first.Message);
        Assert.Equal(RemoteCheckLevel.Verified, first.Check);
        Assert.True(first.AtomicPublish);

        var again = await Deliver(p, path, sha, keys);
        Assert.True(again.Skipped, again.Message); /* same hash already there */

        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(1_000_000));
        var newSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        var replaced = await Deliver(p, path, newSha, keys);
        Assert.True(replaced.Succeeded, replaced.Message);
        Assert.NotNull(replaced.BackupPath);

        await using var t = DeliveryTargets.Factory(_secrets, keys)(p);
        await t.PreflightAsync(0, CancellationToken.None);
        Assert.Equal(newSha, await t.RemoteSha256Async(first.RemotePath!, CancellationToken.None));
        Assert.True(await t.ExistsAsync(replaced.BackupPath!, CancellationToken.None));
        var leftovers = (await t.ListAsync(p.RemoteFolder, CancellationToken.None)).Where(e => e.Name.StartsWith(".vx-") && !before.Contains(e.Name)).ToList();
        Assert.Empty(leftovers); /* no staged or probe files left behind */
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task Hostile_file_name_is_delivered_safely()
    {
        if (Sftp() is not { } p) return;
        var (path, sha) = LocalFile("it's $(touch pwned); rm -rf x.bin");
        var run = await Deliver(p, path, sha, TrustingStore());
        Assert.True(run.Succeeded, run.Message);
        await using var t = DeliveryTargets.Factory(_secrets, TrustingStore())(p);
        await t.PreflightAsync(0, CancellationToken.None);
        Assert.False(await t.ExistsAsync(RemotePath.Combine(p.RemoteFolder, "pwned"), CancellationToken.None));
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task Scp_delivers_and_verifies()
    {
        if (Sftp(DeliveryProtocol.Scp) is not { } p) return;
        var (path, sha) = LocalFile($"scp-{Guid.NewGuid():N}.bin");
        var run = await Deliver(p, path, sha, TrustingStore());
        Assert.True(run.Succeeded, run.Message);
        Assert.Equal(RemoteCheckLevel.Verified, run.Check);
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task Changed_host_key_stops_the_connection()
    {
        if (Sftp() is not { } p) return;
        var store = new HostKeyStore(Path.Combine(_dir, "known_hosts.json")) { ApproveNewHost = (_, _) => true };
        var (path, sha) = LocalFile("hk.bin", 1000);
        Assert.True((await Deliver(p, path, sha, store)).Succeeded);

        // Pretend the server's key changed: replace the stored key with a different one.
        store.Forget(p.Host, p.Port);
        var tampered = new HostKeyStore(Path.Combine(_dir, "known_hosts.json")) { ApproveNewHost = (_, _) => true };
        tampered.Check(p.Host, p.Port, "SHA256:not-the-real-key");
        tampered.ApproveNewHost = (_, _) => false;
        var run = await Deliver(p, path, sha, tampered);
        Assert.False(run.Succeeded);
        Assert.Contains("key", run.Message, StringComparison.OrdinalIgnoreCase);
    }

    [ServerFact("VX_FTP_HOST")]
    public async Task Ftp_delivers_with_size_or_readback_check()
    {
        if (Env("VX_FTP_HOST") is not { } host) return;
        var p = new DestinationProfile
        {
            Name = "ci-ftp", Protocol = DeliveryProtocol.Ftp, PlainFtpAccepted = true, Host = host, Port = int.Parse(Env("VX_FTP_PORT") ?? "21"),
            Username = Env("VX_FTP_USER")!, RemoteFolder = Env("VX_FTP_FOLDER") ?? "/", MinimumCheck = RemoteCheckLevel.Verified,
        };
        _secrets.Set(p.SecretKey, Env("VX_FTP_PASSWORD"));
        var (path, sha) = LocalFile($"ftp-{Guid.NewGuid():N}.bin", 500_000);
        var run = await Deliver(p, path, sha, TrustingStore());
        Assert.True(run.Succeeded, run.Message);
        Assert.Equal(RemoteCheckLevel.Verified, run.Check); /* HASH command or read-back compare */
        Assert.False(run.AtomicPublish);
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task Dry_run_changes_nothing()
    {
        if (Sftp() is not { } p) return;
        var (path, sha) = LocalFile($"dry-{Guid.NewGuid():N}.bin", 1000);
        var coordinator = new DeliveryCoordinator(DeliveryTargets.Factory(_secrets, TrustingStore()));
        var run = new DeliveryRun { Destination = p };
        await coordinator.DeliverAsync(run, path, sha, null, CancellationToken.None, dryRun: true);
        Assert.True(run.Succeeded, run.Message);
        await using var t = DeliveryTargets.Factory(_secrets, TrustingStore())(p);
        await t.PreflightAsync(0, CancellationToken.None);
        Assert.False(await t.ExistsAsync(RemotePath.Combine(p.RemoteFolder, Path.GetFileName(path)), CancellationToken.None));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (Exception) { }
    }
}


[Trait("Category", "Security")]
public class PlainFtpGuardTests
{
    [Fact]
    public async Task Plain_ftp_is_refused_until_confirmed()
    {
        var p = new DestinationProfile { Name = "legacy", Protocol = DeliveryProtocol.Ftp, Host = "192.0.2.1", Username = "u" };
        var target = Veraxfer.Delivery.DeliveryTargets.Factory(new MemorySecretStore(), new HostKeyStore(Path.GetTempFileName()))(p);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => target.PreflightAsync(1, CancellationToken.None));
        Assert.Contains("unencrypted", ex.Message);
    }
}

[Trait("Category", "Security")]
public class SshAlgorithmTests
{
    [Fact]
    public void Weak_algorithms_are_never_offered()
    {
        var info = new Renci.SshNet.ConnectionInfo("example.invalid", "u", new Renci.SshNet.PasswordAuthenticationMethod("u", "p"));
        SshAlgorithms.StrongOnly(info);
        foreach (var weak in new[] { "diffie-hellman-group1-sha1", "diffie-hellman-group14-sha1", "diffie-hellman-group-exchange-sha1" })
            Assert.DoesNotContain(weak, info.KeyExchangeAlgorithms.Keys);
        foreach (var weak in new[] { "aes128-cbc", "aes192-cbc", "aes256-cbc", "3des-cbc" })
            Assert.DoesNotContain(weak, info.Encryptions.Keys);
        Assert.DoesNotContain("hmac-sha1", info.HmacAlgorithms.Keys);
        Assert.DoesNotContain("hmac-sha1-etm@openssh.com", info.HmacAlgorithms.Keys);
        Assert.DoesNotContain("ssh-rsa", info.HostKeyAlgorithms.Keys);
        Assert.Contains("curve25519-sha256", info.KeyExchangeAlgorithms.Keys);
        Assert.Contains("aes256-gcm@openssh.com", info.Encryptions.Keys);
        Assert.Contains("ssh-ed25519", info.HostKeyAlgorithms.Keys);
    }
}

[Trait("Category", "Security")]
public class ServerAnswerTests
{
    /// <summary>Never ends, and says nothing about its length.</summary>
    private sealed class Endless : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) { Array.Fill(buffer, (byte)'a', offset, count); return count; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_server_that_never_stops_talking_is_cut_off()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Capped.TextAsync(new StreamContent(new Endless()), Capped.Small, CancellationToken.None));
        var said = new ByteArrayContent(new byte[10]);
        said.Headers.ContentLength = 100_000_000;
        await Assert.ThrowsAsync<InvalidDataException>(() => Capped.TextAsync(said, Capped.Listing, CancellationToken.None));
        Assert.Equal("<a/>", await Capped.TextAsync(new ByteArrayContent("\uFEFF<a/>"u8.ToArray()), Capped.Small, CancellationToken.None));
    }

    [Fact]
    public async Task Cancel_ends_an_SSH_login_that_hangs()
    {
        /* Takes the connection and never says a word. */
        var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        try
        {
            var p = new DestinationProfile { Name = "silent", Protocol = DeliveryProtocol.Sftp, Host = "127.0.0.1", Port = ((System.Net.IPEndPoint)silent.LocalEndpoint).Port, Username = "u", RemoteFolder = "/" };
            var secrets = new MemorySecretStore();
            secrets.Set(p.SecretKey, "p");
            await using var target = DeliveryTargets.Factory(secrets, new HostKeyStore(Path.GetTempFileName()))(p);
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            var took = System.Diagnostics.Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => target.PreflightAsync(0, stop.Token));
            Assert.True(took.Elapsed < TimeSpan.FromSeconds(10), $"Took {took.Elapsed}");
        }
        finally { silent.Stop(); }
    }
}
