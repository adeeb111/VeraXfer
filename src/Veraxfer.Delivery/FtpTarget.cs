using System.Security.Cryptography;
using FluentFTP;
using FluentFTP.Exceptions;
using FluentFTP.Proxy;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;

namespace Veraxfer.Delivery;

/// <summary>
/// FTP and FTPS (explicit TLS). Remote hash via HASH/XSHA256 when the server offers it,
/// otherwise read-back compare. FTP rename over an existing file is not atomic on most
/// servers, so publish reports non-atomic. Plain FTP is flagged as unencrypted.
/// </summary>
public sealed class FtpTarget : IDeliveryTarget, IRemotePermissions
{
    private readonly ISecretStore _secrets;
    private readonly HostKeyStore _hostKeys;
    private AsyncFtpClient? _client;
    private bool _serverHash;

    public DestinationProfile Profile { get; }
    public bool Encrypted => Profile.Protocol == DeliveryProtocol.Ftps;

    /// <summary>Shared speed limits (null = unlimited): uploads read the local file through one, downloads write through the other.</summary>
    public RateLimiter? UploadLimiter { get; init; }
    public RateLimiter? DownloadLimiter { get; init; }

    public FtpTarget(DestinationProfile profile, ISecretStore secrets, HostKeyStore hostKeys)
    {
        Profile = profile;
        _secrets = secrets;
        _hostKeys = hostKeys;
    }

    private AsyncFtpClient Client => _client ?? throw new InvalidOperationException("Not connected.");

    private string _certFingerprint = "";

    private AsyncFtpClient NewClient(string password)
    {
        if (Profile.Proxy == ProxyKind.None || string.IsNullOrWhiteSpace(Profile.ProxyHost))
            return new AsyncFtpClient(Profile.Host, Profile.Username, password, Profile.Port);
        if (Profile.FtpActive)
            throw new InvalidOperationException($"{Profile.Name}: FTP active mode can't work through a proxy. Turn one of them off.");
        var proxy = new FtpProxyProfile
        {
            ProxyHost = Profile.ProxyHost,
            ProxyPort = Profile.ProxyPort,
            FtpHost = Profile.Host,
            FtpPort = Profile.Port,
            FtpCredentials = new System.Net.NetworkCredential(Profile.Username, password),
        };
        return Profile.Proxy == ProxyKind.Socks5
            ? new FluentFTP.Proxy.AsyncProxy.AsyncFtpClientSocks5Proxy(proxy)
            : new FluentFTP.Proxy.AsyncProxy.AsyncFtpClientHttp11Proxy(proxy);
    }

    public async Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct)
    {
        if (_client == null)
        {
            // Plain FTP sends the password and the file in clear text: refused until the person confirmed it for this server.
            if (!Encrypted && !Profile.PlainFtpAccepted)
                throw new InvalidOperationException($"{Profile.Name} uses plain FTP, which is unencrypted. Edit the server and confirm, or switch it to FTPS or SFTP.");
            var password = _secrets.Obtain(Profile.SecretKey, $"Password for {Profile.Username}@{Profile.Host} ({Profile.Name})")
                           ?? throw new UnauthorizedAccessException($"No password for {Profile.Name}. VeraXfer asks for it only when someone is there to type it.");
            var client = NewClient(password);
            client.Config.ConnectTimeout = 20000;
            client.Config.ReadTimeout = 20000;              /* a server that stops answering cannot hold VeraXfer forever */
            client.Config.DataConnectionConnectTimeout = 20000;
            client.Config.DataConnectionReadTimeout = 30000;
            /* Port 990 is FTPS where TLS starts at once ("implicit"); any other port asks for TLS first ("explicit"). */
            client.Config.EncryptionMode = !Encrypted ? FtpEncryptionMode.None
                : Profile.Port == 990 ? FtpEncryptionMode.Implicit : FtpEncryptionMode.Explicit;
            /* Passive data connections always go to the server VeraXfer is talking to, never to an
               address the server names in its reply (which could point anywhere on your network). */
            client.Config.DataConnectionType = FtpDataConnectionType.PASVUSE;
            /* Active mode: the server connects back to this PC. Only for old servers that refuse passive;
               chosen per server, never automatic, and never through a proxy (it can't carry the call back). */
            if (Profile.FtpActive && Profile.Proxy == ProxyKind.None)
                client.Config.DataConnectionType = FtpDataConnectionType.AutoActive;
            if (Encrypted)
            {
                /* Only TLS 1.2 and 1.3 are offered, so the password never crosses an older version: the
                   floor is set before connecting, not checked after logging in. The data channel is
                   always encrypted too. */
                /* Suppression reason (CA5398): a fixed allow-list is the floor the security guideline
                   requires (TLS 1.2+); letting the OS choose would allow TLS 1.0/1.1 before any check could run. */
#pragma warning disable CA5398
                client.Config.SslProtocols = System.Security.Authentication.SslProtocols.Tls12
                                             | System.Security.Authentication.SslProtocols.Tls13;
#pragma warning restore CA5398
                client.Config.DataConnectionEncryption = true;
            }
            client.ValidateCertificate += (_, e) =>
            {
                var fingerprint = "TLS:" + e.Certificate.GetCertHashString(HashAlgorithmName.SHA256);
                _certFingerprint = fingerprint;
                // A publicly valid certificate passes; anything else must be approved once by the user.
                e.Accept = e.PolicyErrors == System.Net.Security.SslPolicyErrors.None
                           || _hostKeys.Check(Profile.Host, Profile.Port, fingerprint);
            };
            try
            {
                await client.Connect(ct).ConfigureAwait(false);
            }
            catch (FtpAuthenticationException)
            {
                client.Dispose();
                _secrets.Reject(Profile.SecretKey);
                throw new UnauthorizedAccessException($"Login to {Profile.Name} was refused. Check the user name and password.");
            }
            catch (System.Security.Authentication.AuthenticationException ex) when (Encrypted)
            {
                client.Dispose();
                throw new System.Security.Authentication.AuthenticationException(
                    $"No secure connection to {Profile.Name}: it offers no TLS 1.2 or newer, or its certificate was not approved. Nothing was sent.", ex);
            }
            catch
            {
                client.Dispose();
                throw;
            }
            _client = client;
        }

        if (!await Client.DirectoryExists(Profile.RemoteFolder, ct).ConfigureAwait(false))
            throw new InvalidOperationException($"Folder {Profile.RemoteFolder} does not exist on {Profile.Name}.");

        var probe = RemotePath.Combine(Profile.RemoteFolder, $".vx-probe-{Guid.NewGuid():N}");
        try
        {
            if (await Client.UploadBytes(new byte[] { 0x6f, 0x6b }, probe, FtpRemoteExists.Overwrite, false, null, ct).ConfigureAwait(false) == FtpStatus.Failed)
                throw new UnauthorizedAccessException($"Could not write a test file in {Profile.RemoteFolder} on {Profile.Name}.");
        }
        catch (FtpCommandException ex) when (ex.CompletionCode is "550" or "553" or "532" or "530")
        {
            throw new UnauthorizedAccessException($"No write permission in {Profile.RemoteFolder} on {Profile.Name}.");
        }
        catch (FtpCommandException ex)
        {
            throw new InvalidOperationException($"Could not write a test file in {Profile.RemoteFolder} on {Profile.Name} (server code {ex.CompletionCode}).", ex);
        }
        /* The test file is removed; if that fails it is only left behind, never a reason to fail. */
        try { await Client.DeleteFile(probe, ct).ConfigureAwait(false); } catch (FtpCommandException) { }

        _serverHash = Client.HashAlgorithms.HasFlag(FtpHashAlgorithm.SHA256);
        var method = _serverHash ? RemoteHashMethod.FtpHashCommand : RemoteHashMethod.ReadBackCompare;
        /* FTP has no standard free-space query, so FreeBytes is unknown (a full disk shows as a
           failed upload). Resume: false, nothing resumes an upload. */
        return new DestinationCapabilities(Resume: false, method, AtomicReplace: false, FreeBytes: null, HostKeyFingerprint: _certFingerprint,
            Security: Encrypted ? "TLS 1.2 or 1.3 (older versions refused)" : "none: plain FTP sends the password and the file readable");
    }

    public Task<bool> ExistsAsync(string remotePath, CancellationToken ct) => Client.FileExists(remotePath, ct);

    public async Task<long?> RemoteSizeAsync(string remotePath, CancellationToken ct)
    {
        var size = await Client.GetFileSize(remotePath, -1, ct).ConfigureAwait(false);
        return size < 0 ? null : size;
    }

    public async Task<string?> RemoteSha256Async(string remotePath, CancellationToken ct)
    {
        if (_serverHash)
        {
            try
            {
                var hash = await Client.GetChecksum(remotePath, FtpHashAlgorithm.SHA256, ct).ConfigureAwait(false);
                // the server's reply is untrusted text: only exactly 64 hex characters count
                if (hash.IsValid && Sha256Text.TryParse(hash.Value, out var hex)) return hex;
            }
            catch (FtpCommandException) { }
        }
        // Read-back compare: stream the remote copy through a hash (never the whole file in memory).
        using var sha = SHA256.Create();
        await using var sink = new HashingStream(sha);
        if (!await Client.DownloadStream(sink, remotePath, token: ct).ConfigureAwait(false)) return null;
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    public async Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct)
    {
        var p = progress == null ? null : new Progress<FtpProgress>(x => progress.Report(x.TransferredBytes));
        await using var source = ThrottledStream.Wrap(File.OpenRead(localPath), UploadLimiter, ct);
        var status = await Client.UploadStream(source, remotePath, FtpRemoteExists.Overwrite, false, p, ct).ConfigureAwait(false);
        if (status == FtpStatus.Failed) throw new IOException($"Upload to {Profile.Name} failed.");
    }

    public async Task CopyAsync(string from, string to, CancellationToken ct)
    {
        // FTP has no server-side copy: copy through this PC.
        var tmp = Path.GetTempFileName();
        try
        {
            /* A failed step is an error: a backup that does not exist is never reported as kept. */
            if (await Client.DownloadFile(tmp, from, FtpLocalExists.Overwrite, FtpVerify.None, null, ct).ConfigureAwait(false) == FtpStatus.Failed)
                throw new IOException($"Could not read {from} on {Profile.Name} to back it up.");
            if (await Client.UploadFile(tmp, to, FtpRemoteExists.Overwrite, false, FtpVerify.None, null, ct).ConfigureAwait(false) == FtpStatus.Failed)
                throw new IOException($"Could not write the backup {to} on {Profile.Name}.");
        }
        finally
        {
            /* A temp file that cannot be deleted never hides the real error. */
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public async Task<bool> PublishAsync(string stagedPath, string finalPath, CancellationToken ct)
    {
        await Client.MoveFile(stagedPath, finalPath, FtpRemoteExists.Overwrite, ct).ConfigureAwait(false);
        return false;
    }

    public async Task DeleteAsync(string remotePath, CancellationToken ct)
    {
        if (await Client.FileExists(remotePath, ct).ConfigureAwait(false)) await Client.DeleteFile(remotePath, ct).ConfigureAwait(false);
    }

    public async Task CreateFolderAsync(string remotePath, CancellationToken ct)
    {
        if (!await Client.DirectoryExists(remotePath, ct).ConfigureAwait(false))
            await Client.CreateDirectory(remotePath, false, ct).ConfigureAwait(false);
    }

    /// <summary>RMD, which servers refuse for a folder that is not empty (FluentFTP's own delete is recursive, so it is not used).</summary>
    public async Task DeleteEmptyFolderAsync(string remotePath, CancellationToken ct)
    {
        if (remotePath.Any(char.IsControl)) throw new ArgumentException("That folder name can't be used.");
        var reply = await Client.Execute("RMD " + remotePath, ct).ConfigureAwait(false);
        if (!reply.Success) throw new IOException($"The server didn't remove {remotePath}: {reply.Message}");
    }

    /// <summary>SITE CHMOD; servers without it (most Windows FTP servers) answer with an error that is shown as it is.</summary>
    public async Task SetModeAsync(string remotePath, int mode, CancellationToken ct)
    {
        var digits = int.Parse(Convert.ToString(mode & 0x1FF, 8), System.Globalization.CultureInfo.InvariantCulture);
        await Client.Chmod(remotePath, digits, ct).ConfigureAwait(false);
    }

    private static int? ModeOf(FtpListItem i) =>
        i.Chmod > 0 ? Convert.ToInt32(i.Chmod.ToString(System.Globalization.CultureInfo.InvariantCulture), 8) : null;

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct)
    {
        var items = await Client.GetListing(folder, ct).ConfigureAwait(false);
        return items.Select(i => new RemoteEntry(i.Name, i.FullName, i.Type == FtpObjectType.Directory, i.Size, i.Modified, ModeOf(i), i.Type == FtpObjectType.Link))
            .OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(RemoteLimits.MaxListing).ToList();
    }

    public async Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0)
    {
        var p = progress == null ? null : new Progress<FtpProgress>(x => progress.Report(resumeFrom + x.TransferredBytes));
        var file = new FileStream(localPath, resumeFrom > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write);
        if (resumeFrom > 0) { file.SetLength(resumeFrom); file.Position = resumeFrom; }
        await using (var local = ThrottledStream.Wrap(file, DownloadLimiter, ct))
        {
            /* restartPosition: the server sends from that byte on (REST), so a resumed copy only fetches the rest. */
            if (!await Client.DownloadStream(local, remotePath, resumeFrom, p, ct).ConfigureAwait(false))
                throw new IOException($"Download of {remotePath} from {Profile.Name} failed.");
            await local.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<DateTime?> RemoteModifiedAsync(string remotePath, CancellationToken ct)
    {
        try
        {
            var t = await Client.GetModifiedTime(remotePath, ct).ConfigureAwait(false);
            return t == DateTime.MinValue ? null : t.ToUniversalTime();
        }
        catch (FtpCommandException) { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client != null)
        {
            /* A polite goodbye, but a silent server gets 5 seconds at most. */
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await _client.Disconnect(timeout.Token).ConfigureAwait(false); } catch (Exception) { }
            _client.Dispose();
            _client = null;
        }
    }
}

public static class DeliveryTargets
{
    /// <summary>The factory handed to JobManager.TargetFactory.</summary>
    public static Func<DestinationProfile, IDeliveryTarget> Factory(ISecretStore secrets, HostKeyStore hostKeys,
        RateLimiter? uploadLimiter = null, RateLimiter? downloadLimiter = null) =>
        p => p.Protocol switch
        {
            DeliveryProtocol.Sftp => new SftpTarget(p, secrets, hostKeys) { UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            DeliveryProtocol.Scp => new ScpTarget(p, secrets, hostKeys) { UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            DeliveryProtocol.Ftp or DeliveryProtocol.Ftps => new FtpTarget(p, secrets, hostKeys) { UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            DeliveryProtocol.Share => new FolderTarget(p) { UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            DeliveryProtocol.WebDav => new WebDavTarget(p, secrets) { UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            DeliveryProtocol.S3 => new S3Target(p, secrets) { UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            _ => throw new NotSupportedException($"Unknown protocol {p.Protocol} for {p.Name}."),
        };
}
