using System.Globalization;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Remote;

namespace Veraxfer.Delivery;

/// <summary>
/// One SSH connection to a destination, optionally through a jump host. Both hops use strict
/// host-key checking against the HostKeyStore. Remote commands quote every path.
/// </summary>
internal sealed class SshSession : IDisposable
{
    private readonly SshClient? _jump;
    private readonly ForwardedPortLocal? _tunnel;
    private SshClient? _shell;
    private bool _shellUnavailable;
    public SftpClient Sftp { get; } = null!;
    public string Fingerprint { get; private set; } = "";

    /// <param name="extra">An extra connection for a parallel upload: a refused login there means "no more connections",
    /// not "wrong password", so the remembered password is never forgotten because of it.</param>
    /// <param name="ct">Cancelling closes whatever is connecting already, so a login that hangs ends at once.</param>
    public SshSession(DestinationProfile p, ISecretStore secrets, HostKeyStore hostKeys, TimeSpan timeout, bool extra = false, ProxyRoute? route = null, CancellationToken ct = default)
    {
        _extra = extra;
        _hostKeys = hostKeys;
        _profile = p;
        var host = p.Host;
        var port = p.Port;
        using var stop = ct.Register(() => { try { Dispose(); } catch (Exception) { } });
        try
        {
        ct.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(p.JumpHost))
        {
            var jumpUser = p.JumpUser ?? p.Username;
            var jumpInfo = Connection(p.JumpHost!, p.JumpPort, jumpUser, p, secrets, p.JumpSecretKey,
                $"Password for {jumpUser}@{p.JumpHost} (jump host for {p.Name})", timeout, viaProxy: true, route);
            _jump = new SshClient(jumpInfo);
            AttachHostKeyCheck(_jump, p.ViaPc == null ? p.JumpHost! : $"{p.JumpHost} behind {p.ViaPcName}", p.JumpPort, hostKeys, _ => { }, Refused);
            Authenticate(_jump, secrets, p.JumpSecretKey, ct);
            // Loopback only, random port, closed with the session: never reachable from the network.
            _tunnel = new ForwardedPortLocal("127.0.0.1", 0, p.Host, (uint)p.Port);
            _jump.AddForwardedPort(_tunnel);
            _tunnel.Start();
            host = "127.0.0.1";
            port = (int)_tunnel.BoundPort;
        }

        /* Through a jump host only the first hop uses the proxy; the second runs inside the tunnel. */
        Info = Connection(host, port, p.Username, p, secrets, p.SecretKey, $"Password for {p.Username}@{p.Host} ({p.Name})", timeout,
            viaProxy: _jump == null, route);
        // SFTP is the one connection a transfer needs; the command channel is opened later, only if used, so
        // SFTP-only servers (ForceCommand internal-sftp) work. The host key is checked against the real
        // destination name, even through a tunnel.
        Sftp = new SftpClient(Info) { OperationTimeout = TimeSpan.FromMinutes(2) };
        AttachHostKeyCheck(Sftp, p.KeyHost, p.Port, hostKeys, fp => Fingerprint = fp, Refused);
        Authenticate(Sftp, secrets, p.SecretKey, ct);
        /* Cancelled just as it got in: closed all the same. */
        ct.ThrowIfCancellationRequested();
        }
        catch
        {
            // a failure halfway (jump host up, destination refused) must not leave connections or the tunnel open
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// The SSH command channel, connected on first use. Null when the server allows SFTP only: callers then fall back
    /// to SFTP-only behaviour (read-back verification, SFTP rename).
    /// </summary>
    private SshClient? Shell()
    {
        if (_shell != null || _shellUnavailable) return _shell;
        var shell = new SshClient(Info);
        AttachHostKeyCheck(shell, _profile.KeyHost, _profile.Port, _hostKeys, _ => { }, Refused);
        try
        {
            shell.Connect();
            return _shell = shell;
        }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException)
        {
            shell.Dispose();
            if (_refusedHost != null) throw new HostKeyRejectedException(_refusedHost);
            _shellUnavailable = true;
            return null;
        }
    }

    private readonly HostKeyStore _hostKeys;
    private readonly DestinationProfile _profile;
    public ConnectionInfo Info { get; }

    /// <summary>A further client on the same server (SCP) gets the same strict host-key check.</summary>
    public T Open<T>(T client, CancellationToken ct = default) where T : BaseClient
    {
        AttachHostKeyCheck(client, _profile.KeyHost, _profile.Port, _hostKeys, _ => { }, Refused);
        try { client.ConnectAsync(ct).GetAwaiter().GetResult(); }
        catch (SshConnectionException) when (_refusedHost != null) { throw new HostKeyRejectedException(_refusedHost); }
        return client;
    }

    private readonly bool _extra;

    /// <summary>Connects on this thread; cancelling ends even a server that never answers.</summary>
    private void Authenticate(BaseClient client, ISecretStore secrets, string key, CancellationToken ct)
    {
        try
        {
            try { client.ConnectAsync(ct).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is SshOperationTimeoutException or SshConnectionException or System.Net.Sockets.SocketException && _asked != null && !ct.IsCancellationRequested)
            {
                /* The connection gave up while the question about the server's key was open: the answer counts, however long it took. */
                var yes = _asked!.Task.WaitAsync(ct).GetAwaiter().GetResult();
                _asked = null;
                if (!yes) throw new HostKeyRejectedException(_refusedHost ?? client.ConnectionInfo.Host);
                client.ConnectAsync(ct).GetAwaiter().GetResult();
            }
        }
        catch (SshAuthenticationException)
        {
            if (!_extra) secrets.Reject(key);
            throw;
        }
        // VeraXfer itself refused the server's key: say so plainly, whatever wording the SSH library uses
        catch (SshConnectionException) when (_refusedHost != null) { throw new HostKeyRejectedException(_refusedHost); }
    }

    private string? _refusedHost;
    private volatile TaskCompletionSource<bool>? _asked;

    /// <summary>
    /// Sign-in per method. Agent: the key never enters VeraXfer. Key file: the passphrase is asked for only if the
    /// key is encrypted. Password: asked for when not known. Nothing is asked for a method that does not need it.
    /// </summary>
    private static ConnectionInfo Connection(string host, int port, string user, DestinationProfile p, ISecretStore secrets,
        string key, string prompt, TimeSpan timeout, bool viaProxy, ProxyRoute? route)
    {
        AuthenticationMethod auth;
        switch (p.Auth)
        {
            case AuthMethod.Agent:
                auth = new PrivateKeyAuthenticationMethod(user, AgentKeys());
                break;
            case AuthMethod.PrivateKey:
                /* Key sign-in never quietly turns into password sign-in: a missing key is an error. */
                if (string.IsNullOrEmpty(p.KeyPath) || !File.Exists(p.KeyPath))
                    throw new UnauthorizedAccessException($"The key file for {p.Name} is missing ({p.KeyPath ?? "none set"}). Edit the server and choose the key again.");
                PrivateKeyFile file;
                try { file = new PrivateKeyFile(p.KeyPath); }
                catch (SshPassPhraseNullOrEmptyException)
                {
                    var pass = secrets.Obtain(key, $"Passphrase for the key {Path.GetFileName(p.KeyPath)} ({p.Name})")
                               ?? throw new UnauthorizedAccessException($"The key for {p.Name} needs its passphrase, and nobody was there to type it.");
                    try { file = new PrivateKeyFile(p.KeyPath, pass); }
                    catch (Exception) { secrets.Reject(key); throw new UnauthorizedAccessException($"Wrong passphrase for the key of {p.Name}."); }
                }
                auth = new PrivateKeyAuthenticationMethod(user, file);
                break;
            default:
                var password = secrets.Obtain(key, prompt)
                               ?? throw new UnauthorizedAccessException($"No password for {p.Name}. VeraXfer asks for it only when someone is there to type it.");
                auth = new PasswordAuthenticationMethod(user, password);
                break;
        }
        if (viaProxy && route != null)
        {
            /* From one of your PCs: the proxy is VeraXfer's own, on this PC, and comes out there. */
            var there = new ConnectionInfo(host, port, user, ProxyTypes.Http, route.Host, route.Port, route.User, route.Password, auth) { Timeout = timeout };
            if (!p.AllowLegacySsh) SshAlgorithms.StrongOnly(there);
            return there;
        }
        var proxy = viaProxy ? ProxyOf(p) : ProxyTypes.None;
        /* The proxy gets no user name or password: VeraXfer never stores a proxy secret. */
        var info = proxy == ProxyTypes.None
            ? new ConnectionInfo(host, port, user, auth) { Timeout = timeout }
            : new ConnectionInfo(host, port, user, proxy, p.ProxyHost!, p.ProxyPort, null!, null!, auth) { Timeout = timeout };
        if (!p.AllowLegacySsh) SshAlgorithms.StrongOnly(info);
        return info;
    }

    internal static ProxyTypes ProxyOf(DestinationProfile p) =>
        string.IsNullOrWhiteSpace(p.ProxyHost) ? ProxyTypes.None : p.Proxy switch
        {
            ProxyKind.Socks5 => ProxyTypes.Socks5,
            ProxyKind.Http => ProxyTypes.Http,
            _ => ProxyTypes.None,
        };

    /// <summary>Identities from the Windows OpenSSH agent, else from Pageant. Signing happens inside the agent.</summary>
    private static IPrivateKeySource[] AgentKeys()
    {
        var problems = new List<string>();
        foreach (var (name, agent) in new (string, Func<SshNet.Agent.SshAgent>)[]
                 {
                     ("OpenSSH agent", () => new SshNet.Agent.SshAgent(TimeSpan.FromSeconds(5))),
                     ("Pageant", () => new SshNet.Agent.Pageant()),
                 })
        {
            object? instance = null;
            try
            {
                var a = agent();
                instance = a;
                var keys = a.RequestIdentities();
                if (keys.Length > 0) return keys.Cast<IPrivateKeySource>().ToArray();
                problems.Add($"{name}: no keys");
            }
            catch (Exception ex) { problems.Add($"{name}: {ex.Message}"); }
            finally { (instance as IDisposable)?.Dispose(); }
        }
        throw new UnauthorizedAccessException(
            "No keys found in the SSH agent. Start the \"OpenSSH Authentication Agent\" service and run ssh-add, or open Pageant with your key. (" +
            string.Join("; ", problems) + ")");
    }

    private void Refused(string hostPort) => _refusedHost = hostPort;

    private void AttachHostKeyCheck(BaseClient client, string host, int port, HostKeyStore store, Action<string> seen, Action<string> refused)
    {
        client.HostKeyReceived += (_, e) =>
        {
            var fp = "SHA256:" + e.FingerPrintSHA256;
            seen(fp);
            /* A new server: the person is asked, and may take longer than the connection waits. */
            var asked = store.Known(host, port) == null ? _asked = new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            e.CanTrust = false;
            try
            {
                e.CanTrust = store.Check(host, port, fp);
                if (!e.CanTrust) refused($"{host}:{port}");
            }
            finally { asked?.TrySetResult(e.CanTrust); }
        };
    }

    /// <summary>Runs a command and returns stdout, or null when it fails or the server allows no commands (SFTP only).</summary>
    public string? Run(string command)
    {
        if (Shell() is not { } shell) return null;
        try
        {
            using var cmd = shell.CreateCommand(command);
            cmd.CommandTimeout = TimeSpan.FromMinutes(30);
            var output = cmd.Execute();
            return cmd.ExitStatus == 0 ? output : null;
        }
        catch (SshException)
        {
            // exec refused (SFTP-only account) or the channel closed: treat as "command not available"
            _shellUnavailable = true;
            return null;
        }
    }

    /// <summary>A command with its exit code, output and errors; null when the server allows no commands.</summary>
    public CommandResult? RunFull(string command, TimeSpan timeout)
    {
        if (Shell() is not { } shell) return null;
        try
        {
            using var cmd = shell.CreateCommand(command);
            cmd.CommandTimeout = timeout;
            var output = cmd.Execute();
            return new CommandResult((int?)cmd.ExitStatus, output, cmd.Error ?? "");
        }
        catch (SshOperationTimeoutException)
        {
            return new CommandResult(null, "", $"Stopped waiting after {timeout.TotalSeconds:0} seconds.");
        }
        catch (SshException ex) when (!shell.IsConnected)
        {
            /* The connection dropped while the command ran (an install that reboots the device does this): not "no commands". */
            return new CommandResult(null, "", "The connection was lost while the command ran: " + ex.Message);
        }
        catch (SshException)
        {
            _shellUnavailable = true;
            return null;
        }
    }

    public void Dispose()
    {
        try { Sftp?.Dispose(); } catch (Exception) { }
        try { _shell?.Dispose(); } catch (Exception) { }
        try { _tunnel?.Stop(); } catch (Exception) { }
        try { _jump?.Dispose(); } catch (Exception) { }
    }
}

/// <summary>SFTP (and the SCP variant): stage, sha256sum over SSH exec, posix-rename publish.</summary>
public class SftpTarget : IDeliveryTarget, IRemotePermissions, IParallelUpload, IDeviceCheck, IBlockReuse, IRemoteCommand
{
    private readonly ISecretStore _secrets;
    private readonly HostKeyStore _hostKeys;
    private SshSession? _session;
    private bool _hasSha256sum;
    private bool _posixRename = true;

    public DestinationProfile Profile { get; }
    public bool Encrypted => true;

    /// <summary>Shared speed limits (null = unlimited): uploads read the local file through one, downloads write through the other.</summary>
    public RateLimiter? UploadLimiter { get; init; }
    public RateLimiter? DownloadLimiter { get; init; }
    /// <summary>Hears how far reading a file back is, in bytes. Throwing from it ends the reading.</summary>
    public Action<long>? ReadBack { get; init; }
    /// <summary>The way to servers behind one of your own PCs.</summary>
    public RemoteGateway? Gateway { get; init; }
    private ProxyRoute? Route() => Profile.ViaPc == null ? null : (Gateway ?? throw new InvalidOperationException($"{Profile.Name} is reached through {Profile.ViaPcName}, which only the VeraXfer window can do.")).RouteFor(Profile);

    public SftpTarget(DestinationProfile profile, ISecretStore secrets, HostKeyStore hostKeys)
    {
        Profile = profile;
        _secrets = secrets;
        _hostKeys = hostKeys;
    }

    internal SshSession Session => _session ?? throw new InvalidOperationException("Not connected.");

    /// <summary>
    /// SSH.NET calls block. Cancelling closes the connection, which makes the blocked call return at once; the
    /// target is then finished (a cancelled delivery is retried with a new connection).
    /// </summary>
    private async Task<T> Io<T>(Func<T> work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stop = ct.Register(() => { try { _session?.Dispose(); } catch (Exception) { } });
        try { return await Task.Run(work, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
    }

    private Task Io(Action work, CancellationToken ct) => Io<bool>(() => { work(); return true; }, ct);

    public bool Browsing { get; set; }

    public Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct) => Io(() =>
    {
        try
        {
            _session ??= new SshSession(Profile, _secrets, _hostKeys, TimeSpan.FromSeconds(20), route: Route(), ct: ct);
        }
        catch (SshConnectionException ex) when (ex.DisconnectReason == DisconnectReason.HostKeyNotVerifiable)
        {
            throw new HostKeyRejectedException($"{Profile.Host}:{Profile.Port}");
        }
        catch (SshAuthenticationException)
        {
            throw new UnauthorizedAccessException($"Login to {Profile.Name} was refused. Check the user name, password or key. You will be asked again next time.");
        }
        /* No algorithm in common (key exchange, cipher, MAC or host key type) is an algorithm
           problem, not a host-key problem: say so, with the per-server way out. */
        catch (SshConnectionException ex) when (!Profile.AllowLegacySsh
            && (ex.Message.Contains("matching", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("Key exchange", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("negotiat", StringComparison.OrdinalIgnoreCase)))
        {
            /* Name the part with nothing in common, read from the server's own offer (direct connections only). */
            var gaps = string.IsNullOrEmpty(Profile.JumpHost) && Profile.ViaPc == null ? SshOffer.TryRead(Profile.Host, Profile.Port, TimeSpan.FromSeconds(8))?.Explain() : null;
            throw new System.Security.Authentication.AuthenticationException(
                $"{Profile.Name} only offers older, weaker SSH algorithms ({gaps ?? ex.Message}). Ask for the server to be updated, " +
                "or edit the server and allow older algorithms for it.", ex);
        }

        var folder = Profile.RemoteFolder;
        if (!Session.Sftp.Exists(folder) || !Session.Sftp.GetAttributes(folder).IsDirectory)
            throw new InvalidOperationException($"Folder {folder} does not exist on {Profile.Name}.");

        // Permission probe: create and remove a tiny file.
        var probe = RemotePath.Combine(folder, $".vx-probe-{Guid.NewGuid():N}");
        try
        {
            using (var ms = new MemoryStream(Encoding.ASCII.GetBytes("ok"))) Session.Sftp.UploadFile(ms, probe);
        }
        catch (SftpPermissionDeniedException) when (Browsing) { }
        catch (SftpPermissionDeniedException)
        {
            throw new UnauthorizedAccessException($"No write permission in {folder} on {Profile.Name}.");
        }
        catch (SshException ex)
        {
            /* A full disk makes the empty file, but takes nothing into it. */
            try { Session.Sftp.DeleteFile(probe); } catch (SshException) { }
            if (Free() is < 1 << 16) throw new NotEnoughSpaceException($"{Profile.Name} is full.");
            throw new InvalidOperationException($"Could not write a test file in {folder} on {Profile.Name}: {ex.Message}", ex);
        }
        /* The test file is removed; if that fails it is only left behind, never a reason to fail. */
        try { Session.Sftp.DeleteFile(probe); } catch (SshException) { }

        // One fixed command, only if this server allows it; otherwise verification reads the file back.
        _hasSha256sum = Profile.AllowRemoteHashCommand && Session.Run("command -v sha256sum") != null;
        var free = Free();
        var method = _hasSha256sum ? RemoteHashMethod.SshExecSha256 : RemoteHashMethod.ReadBackCompare;
        /* Resume: false, nothing resumes an upload. AtomicReplace is what this server offers
           (posix-rename), confirmed on first publish. */
        var info = Session.Sftp.ConnectionInfo;
        var security = $"{info.CurrentKeyExchangeAlgorithm} · {info.CurrentHostKeyAlgorithm} · {info.CurrentServerEncryption}"
                       + (info.CurrentServerEncryption?.Contains("gcm", StringComparison.Ordinal) == true || info.CurrentServerEncryption?.StartsWith("chacha", StringComparison.Ordinal) == true
                           ? "" : $" · {info.CurrentServerHmacAlgorithm}");
        return new DestinationCapabilities(Resume: false, method, AtomicReplace: _posixRename, free, Session.Fingerprint, security);
    }, ct);

    /// <summary>Bytes free where the destination folder is; null when the server doesn't say.</summary>
    private long? Free()
    {
        var folder = Profile.RemoteFolder;
        long? free = null;
        var df = Session.Run($"df -Pk -- {RemotePath.ShellQuote(folder)}");
        if (df != null)
        {
            var lines = df.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var cols = lines.Length > 1 ? lines[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
            if (cols.Length >= 4 && long.TryParse(cols[3], out var kb)) free = kb * 1024;
        }
        /* An SFTP-only account has no df; OpenSSH then answers the same question over SFTP. */
        if (free == null)
        {
            try { var fs = Session.Sftp.GetStatus(folder); free = (long)(fs.AvailableBlocks * fs.BlockSize); }
            catch (Exception ex) when (ex is SshException or NotSupportedException) { }
        }
        return free;
    }

    /// <summary>The same, asked at any time: an SFTP server that is full only says "Failure".</summary>
    public Task<long?> FreeAsync(CancellationToken ct) => Io(Free, ct);

    public Task<bool> ExistsAsync(string remotePath, CancellationToken ct) => Io(() => Session.Sftp.Exists(remotePath), ct);

    public Task<long?> RemoteSizeAsync(string remotePath, CancellationToken ct) => Io<long?>(() =>
    {
        try { return Session.Sftp.GetAttributes(remotePath).Size; }
        catch (SftpPathNotFoundException) { return null; }
    }, ct);

    public Task<string?> RemoteSha256Async(string remotePath, CancellationToken ct) => Io<string?>(() =>
    {
        if (_hasSha256sum)
        {
            var output = Session.Run($"sha256sum -- {RemotePath.ShellQuote(remotePath)}");
            // the server's answer is untrusted text: only exactly 64 hex characters count as a hash
            if (Sha256Text.TryParse(output?.Split(' ', 2)[0], out var hash)) return hash;
        }
        // Read-back compare: stream the remote file and hash it here.
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var stream = new HashingStream(sha, ReadBack, ct);
        Session.Sftp.DownloadFile(remotePath, stream);
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }, ct);

    /// <summary>A device's own check command over SSH exec; null when the device refuses or the command fails.</summary>
    public Task<string?> RunCheckAsync(string command, CancellationToken ct) => Io(() => Session.Run(command), ct);

    public Task<CommandResult?> RunCommandAsync(string command, TimeSpan timeout, CancellationToken ct) => Io(() => Session.RunFull(command, timeout), ct);

    /// <summary>
    /// Changed blocks only: the server copies its current file to the staged name, cuts it to the new size and
    /// hashes it in blocks. Needs the shell and sha256sum; otherwise null and the whole file is sent.
    /// </summary>
    public Task<IReadOnlyList<string>?> SeedFromAsync(string from, string to, long size, long blockSize, int blocks, CancellationToken ct) => Io(() =>
    {
        if (!Profile.AllowRemoteHashCommand || blocks <= 0 || blockSize <= 0) return (IReadOnlyList<string>?)null;
        var f = RemotePath.ShellQuote(from);
        var t = RemotePath.ShellQuote(to);
        /* rm first: cp and truncate would follow a link planted at the staged name; -P keeps cp from following one. */
        var copied = Session.Run($"rm -f -- {t} && cp -P -- {f} {t} && [ ! -L {t} ] && truncate -s {size.ToString(CultureInfo.InvariantCulture)} -- {t}");
        if (copied == null) return null;
        var output = Session.Run(
            $"i=0; while [ $i -lt {blocks.ToString(CultureInfo.InvariantCulture)} ]; do " +
            $"dd if={t} bs={blockSize.ToString(CultureInfo.InvariantCulture)} skip=$i count=1 2>/dev/null | sha256sum; i=$((i+1)); done");
        return (IReadOnlyList<string>?)ChangedBlocks.ParseHashes(output, blocks);
    }, ct);

    // ---- several connections into one file ------------------------------------------------

    /// <summary>Files from 32 MB go in pieces; smaller ones aren't worth the extra logins.</summary>
    public virtual bool WantsParallel(long size) => size >= 32L * 1024 * 1024;

    /// <summary>8 MB pieces, larger for huge files so there are never more than 4,096.</summary>
    public long PieceSize(long size) => Math.Max(8L * 1024 * 1024, (size + 4095) / 4096);

    /// <summary>Six at most: many servers allow ten sessions per login (OpenSSH MaxSessions), and a jump host doubles them.</summary>
    public int MaxConnections => 6;

    /// <summary>A new staged file is created empty (the name is VeraXfer's own, never a real file); a resumed one is kept.</summary>
    public Task BeginAsync(string remotePath, long size, UploadRecord record, bool resume, CancellationToken ct) => Io(() =>
    {
        /* Never write through a link: someone who planted a link at the staged name (it is predictable) would otherwise
           have VeraXfer overwrite whatever it points to. A link is removed, not followed; a resumed copy must be a file. */
        if (StagedIsLink(remotePath))
        {
            Session.Sftp.DeleteFile(remotePath);
            resume = false;
        }
        if (!resume) Session.Sftp.Create(remotePath).Dispose();
    }, ct);

    /// <summary>lstat, not stat: true when the name itself is a symbolic link.</summary>
    private bool StagedIsLink(string path)
    {
        try { return Session.Sftp.GetAttributes(path).IsSymbolicLink; }
        catch (Renci.SshNet.Common.SftpPathNotFoundException) { return false; }
    }

    /// <summary>Its own SSH login, checked against the same approved host key; the password is the one already given.</summary>
    public Task<IPieceWriter> OpenWriterAsync(CancellationToken ct) => Task.Run<IPieceWriter>(() =>
    {
        try { return new SftpPieceWriter(new SshSession(Profile, _secrets, _hostKeys, TimeSpan.FromSeconds(20), extra: true, Route(), ct)); }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
    }, ct);

    public Task FinishAsync(string remotePath, UploadRecord record, CancellationToken ct) => Task.CompletedTask;

    public Task AbortAsync(string remotePath, UploadRecord record, CancellationToken ct) => Task.CompletedTask;

    private sealed class SftpPieceWriter(SshSession session) : IPieceWriter
    {
        private Renci.SshNet.Sftp.SftpFileStream? _file;

        public Task<string?> WriteAsync(string remotePath, int index, long offset, ReadOnlyMemory<byte> data, string sha256Base64, CancellationToken ct) => Task.Run(() =>
        {
            using var stop = ct.Register(() => { try { session.Dispose(); } catch (Exception) { } });
            if (_file == null)
            {
                /* Each connection checks again just before it opens: a link swapped in while it was logging in is refused, not written through. */
                if (session.Sftp.GetAttributes(remotePath).IsSymbolicLink)
                    throw new UnauthorizedAccessException($"{remotePath} became a link while it was being sent; VeraXfer never writes through one.");
                _file = session.Sftp.Open(remotePath, FileMode.Open, FileAccess.Write);
            }
            _file.Position = offset;
            _file.Write(data.Span);
            /* Only a piece the server has confirmed counts as sent. */
            _file.Flush();
            ct.ThrowIfCancellationRequested();
            return (string?)null;
        }, CancellationToken.None);

        public ValueTask DisposeAsync()
        {
            try { _file?.Dispose(); } catch (Exception) { }
            session.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    public virtual Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct) => Io(() =>
    {
        using var fs = ThrottledStream.Wrap(File.OpenRead(localPath), UploadLimiter, ct);
        Session.Sftp.UploadFile(fs, remotePath, canOverride: false, uploaded => progress?.Report((long)uploaded));
        ct.ThrowIfCancellationRequested();
    }, ct);

    public Task CopyAsync(string from, string to, CancellationToken ct) => Io(() =>
    {
        if (Session.Run($"cp -p -- {RemotePath.ShellQuote(from)} {RemotePath.ShellQuote(to)}") == null)
        {
            // No shell copy available: copy through this PC, via a temporary file (never the whole file in memory).
            var tmp = Path.GetTempFileName();
            try
            {
                using (var down = new FileStream(tmp, FileMode.Create, FileAccess.Write)) Session.Sftp.DownloadFile(from, down);
                using var up = File.OpenRead(tmp);
                Session.Sftp.UploadFile(up, to);
            }
            finally
            {
                try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }, ct);

    public async Task<bool> PublishAsync(string stagedPath, string finalPath, CancellationToken ct)
    {
        if (await Io(() => Replace(stagedPath, finalPath), ct).ConfigureAwait(false)) return true;
        ct.ThrowIfCancellationRequested();
        /* A pause waits for these few renames: cancelling closes the connection, and between them the server has no file under this name. */
        await Io(() => ReplaceInSteps(stagedPath, finalPath), CancellationToken.None).ConfigureAwait(false);
        return false;
    }

    /// <summary>In one step, by posix-rename or mv; false when the server does neither.</summary>
    private bool Replace(string stagedPath, string finalPath)
    {
        try
        {
            Session.Sftp.RenameFile(stagedPath, finalPath, isPosix: true); /* atomic overwrite */
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or SshException)
        {
            _posixRename = false;
            // Fallback: mv over SSH is atomic on the same filesystem.
            /* -T: if the final name is a link to a folder, the file replaces the name, it never goes into that folder. */
            return Session.Run($"mv -fT -- {RemotePath.ShellQuote(stagedPath)} {RemotePath.ShellQuote(finalPath)}") != null;
        }
    }

    /// <summary>
    /// Last resort, never leaving the destination with no file: the current file is moved
    /// aside first and put back if the new one cannot take its place.
    /// </summary>
    private void ReplaceInSteps(string stagedPath, string finalPath)
    {
        string? aside = null;
        try
        {
            if (Session.Sftp.Exists(finalPath))
            {
                /* Only a file is ever moved aside: a folder (or a link) with that name is the user's, and is left alone. */
                var there = Session.Sftp.GetAttributes(finalPath);
                if (!there.IsRegularFile) throw new IOException($"{finalPath} on {Profile.Name} is a folder or a link, not a file: nothing was replaced.");
                aside = RemotePath.Combine(RemotePath.Folder(finalPath), $".vx-old-{Guid.NewGuid():N}");
                Session.Sftp.RenameFile(finalPath, aside);
            }
            Session.Sftp.RenameFile(stagedPath, finalPath);
        }
        catch
        {
            if (aside != null)
            {
                /* Something is there when the first rename never happened, or when the second did and only its answer was lost. */
                try { if (!Session.Sftp.Exists(finalPath)) Session.Sftp.RenameFile(aside, finalPath); }
                catch (Exception restore) { throw new IOException($"The new file couldn't take its place. If {finalPath} is missing on {Profile.Name}, the old one is at {aside}: rename it back. ({restore.Message})"); }
            }
            throw;
        }
        if (aside != null) { try { Session.Sftp.DeleteFile(aside); } catch (SshException) { } }
    }

    public Task DeleteAsync(string remotePath, CancellationToken ct) => Io(() =>
    {
        if (Session.Sftp.Exists(remotePath)) Session.Sftp.DeleteFile(remotePath);
    }, ct);

    public Task CreateFolderAsync(string remotePath, CancellationToken ct) => Io(() =>
    {
        if (!Session.Sftp.Exists(remotePath)) Session.Sftp.CreateDirectory(remotePath);
    }, ct);

    /// <summary>The server refuses a folder that still has anything in it, so this never removes content.</summary>
    public Task DeleteEmptyFolderAsync(string remotePath, CancellationToken ct) => Io(() => Session.Sftp.DeleteDirectory(remotePath), ct);

    public Task SetModeAsync(string remotePath, int mode, CancellationToken ct) => Io(() =>
    {
        var a = Session.Sftp.GetAttributes(remotePath);
        /* The library reads the number as octal digits (755) and drops setuid, setgid and sticky unless they are in it.
           Only what differs from the attributes just read is sent: size, owner and times stay as they are. */
        var special = (a.IsUIDBitSet ? 0x800 : 0) | (a.IsGroupIDBitSet ? 0x400 : 0) | (a.IsStickyBitSet ? 0x200 : 0);
        a.SetPermissions((short)RemoteFiles.OctalDigits((mode & 0x1FF) | special));
        Session.Sftp.SetAttributes(remotePath, a);
    }, ct);

    public Task<int?> GetModeAsync(string remotePath, CancellationToken ct) => Io<int?>(() =>
    {
        try
        {
            /* A link's own mode is always 777: never a mode to copy. */
            var a = Session.Sftp.GetAttributes(remotePath);
            if (!a.IsRegularFile) return null;
            return (a.OwnerCanRead ? 0x100 : 0) | (a.OwnerCanWrite ? 0x80 : 0) | (a.OwnerCanExecute ? 0x40 : 0) |
                   (a.GroupCanRead ? 0x20 : 0) | (a.GroupCanWrite ? 0x10 : 0) | (a.GroupCanExecute ? 0x8 : 0) |
                   (a.OthersCanRead ? 0x4 : 0) | (a.OthersCanWrite ? 0x2 : 0) | (a.OthersCanExecute ? 0x1 : 0);
        }
        catch (SftpPathNotFoundException) { return null; }
    }, ct);

    private static int ModeOf(Renci.SshNet.Sftp.ISftpFile f) =>
        (f.OwnerCanRead ? 0x100 : 0) | (f.OwnerCanWrite ? 0x80 : 0) | (f.OwnerCanExecute ? 0x40 : 0) |
        (f.GroupCanRead ? 0x20 : 0) | (f.GroupCanWrite ? 0x10 : 0) | (f.GroupCanExecute ? 0x8 : 0) |
        (f.OthersCanRead ? 0x4 : 0) | (f.OthersCanWrite ? 0x2 : 0) | (f.OthersCanExecute ? 0x1 : 0);

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct) => Io<IReadOnlyList<RemoteEntry>>(() =>
        Session.Sftp.ListDirectory(folder)
            .Where(f => f.Name is not "." and not "..")
            .Select(f => new RemoteEntry(f.Name, f.FullName, f.IsDirectory, f.Length, f.LastWriteTimeUtc.ToLocalTime(), ModeOf(f), f.IsSymbolicLink))
            /* Sorted first, then capped: a huge folder shows its first 10,000 by name, not an
               arbitrary 10,000. (The library reads the whole listing either way.) */
            .OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(RemoteLimits.MaxListing)
            .ToList(), ct);

    public Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0) => Io(() =>
    {
        using var file = new FileStream(localPath, resumeFrom > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write);
        if (resumeFrom > 0) { file.SetLength(resumeFrom); file.Position = resumeFrom; }
        using var local = ThrottledStream.Wrap(file, DownloadLimiter, ct);
        if (resumeFrom == 0)
        {
            Session.Sftp.DownloadFile(remotePath, local, done => progress?.Report((long)done));
        }
        else
        {
            /* Continue from where the last attempt stopped: read the remote file from that byte. */
            using var remote = Session.Sftp.Open(remotePath, FileMode.Open, FileAccess.Read);
            remote.Seek(resumeFrom, SeekOrigin.Begin);
            var buffer = new byte[128 * 1024];
            long total = resumeFrom;
            int read;
            while ((read = remote.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                local.Write(buffer, 0, read);
                total += read;
                progress?.Report(total);
            }
        }
        file.Flush(flushToDisk: true);
    }, ct);

    public Task<DateTime?> RemoteModifiedAsync(string remotePath, CancellationToken ct) => Io<DateTime?>(() =>
    {
        try { return Session.Sftp.GetAttributes(remotePath).LastWriteTimeUtc; }
        catch (SftpPathNotFoundException) { return null; }
    }, ct);

    public ValueTask DisposeAsync()
    {
        _session?.Dispose();
        _session = null;
        return ValueTask.CompletedTask;
    }
}

/// <summary>SCP upload over the same SSH session; verification and publish reuse the SFTP/exec path.</summary>
public sealed class ScpTarget : SftpTarget
{
    public ScpTarget(DestinationProfile profile, ISecretStore secrets, HostKeyStore hostKeys) : base(profile, secrets, hostKeys) { }

    /// <summary>SCP writes a file start to finish only, so it never goes in pieces.</summary>
    public override bool WantsParallel(long size) => false;

    public override Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct) => Task.Run(() =>
    {
        // Its own connection, so it gets the same strict host-key check, and remote paths are POSIX shell-quoted
        // (SSH.NET's SCP path handling before 2026.0.0 was exploitable: CVE-2026-85756).
        using var scp = new ScpClient(Session.Info) { RemotePathTransformation = RemotePathTransformation.ShellQuote };
        /* SCP blocks until the file is through: pause and cancel close its connection, which ends it at once. */
        using var stop = ct.Register(() => { try { scp.Dispose(); } catch (Exception) { } });
        try
        {
            ct.ThrowIfCancellationRequested();
            scp.Uploading += (_, e) => progress?.Report(e.Uploaded);
            Session.Open(scp, ct);
            using var fs = ThrottledStream.Wrap(File.OpenRead(localPath), UploadLimiter, ct);
            scp.Upload(fs, remotePath);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException) { throw new OperationCanceledException(ct); }
    }, ct);
}

/// <summary>Write-only stream that feeds a hash; used for read-back verification.</summary>
internal sealed class HashingStream : Stream
{
    private readonly System.Security.Cryptography.HashAlgorithm _hash;
    private readonly Action<long>? _read;
    private readonly CancellationToken _ct;
    private long _at;
    public HashingStream(System.Security.Cryptography.HashAlgorithm hash, Action<long>? read = null, CancellationToken ct = default) => (_hash, _read, _ct) = (hash, read, ct);
    public override void Write(byte[] buffer, int offset, int count)
    {
        _ct.ThrowIfCancellationRequested();
        _hash.TransformBlock(buffer, offset, count, null, 0);
        _read?.Invoke(_at += count);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => 0;
    public override long Position { get => 0; set { } }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}


/// <summary>
/// SSH algorithms VeraXfer accepts (Nokia hardening guideline / CIS: no SHA-1 key exchange, no CBC or 3DES, no SHA-1
/// MACs, no SHA-1 RSA signatures). Everything else SSH.NET knows is removed from the offer before connecting.
/// </summary>
public static class SshAlgorithms
{
    public static readonly HashSet<string> KeyExchange = new(StringComparer.Ordinal)
    {
        "mlkem768x25519-sha256", "sntrup761x25519-sha512", "sntrup761x25519-sha512@openssh.com",
        "curve25519-sha256", "curve25519-sha256@libssh.org",
        "ecdh-sha2-nistp256", "ecdh-sha2-nistp384", "ecdh-sha2-nistp521",
        "diffie-hellman-group-exchange-sha256", "diffie-hellman-group16-sha512", "diffie-hellman-group18-sha512",
        "diffie-hellman-group14-sha256",
    };

    public static readonly HashSet<string> Ciphers = new(StringComparer.Ordinal)
    {
        "chacha20-poly1305@openssh.com", "aes256-gcm@openssh.com", "aes128-gcm@openssh.com",
        "aes256-ctr", "aes192-ctr", "aes128-ctr",
    };

    public static readonly HashSet<string> Macs = new(StringComparer.Ordinal)
    {
        "hmac-sha2-512-etm@openssh.com", "hmac-sha2-256-etm@openssh.com", "hmac-sha2-512", "hmac-sha2-256",
    };

    public static readonly HashSet<string> HostKeys = new(StringComparer.Ordinal)
    {
        "ssh-ed25519", "ssh-ed25519-cert-v01@openssh.com",
        "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521",
        "ecdsa-sha2-nistp256-cert-v01@openssh.com", "ecdsa-sha2-nistp384-cert-v01@openssh.com", "ecdsa-sha2-nistp521-cert-v01@openssh.com",
        "rsa-sha2-512", "rsa-sha2-256", "rsa-sha2-512-cert-v01@openssh.com", "rsa-sha2-256-cert-v01@openssh.com",
    };

    public static void StrongOnly(ConnectionInfo info)
    {
        Keep(info.KeyExchangeAlgorithms, KeyExchange);
        Keep(info.Encryptions, Ciphers);
        Keep(info.HmacAlgorithms, Macs);
        Keep(info.HostKeyAlgorithms, HostKeys);
    }

    private static void Keep<T>(IDictionary<string, T> offer, HashSet<string> allowed)
    {
        foreach (var name in offer.Keys.ToList())
            if (!allowed.Contains(name)) offer.Remove(name);
    }
}
