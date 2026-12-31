using System.Security.Cryptography;
using FluentFTP;
using FluentFTP.Exceptions;
using FluentFTP.Proxy;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Remote;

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

    /* One FTP connection answers one command at a time: Explorer can ask for a listing while a folder size
       or a refresh is still running, so every operation waits its turn instead of mixing up the replies. */
    private readonly SemaphoreSlim _one = new(1, 1);

    private async Task<T> One<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try { return await work().ConfigureAwait(false); }
        finally { _one.Release(); }
    }

    private async Task One(Func<Task> work, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try { await work().ConfigureAwait(false); }
        finally { _one.Release(); }
    }

    public Task<bool> ExistsAsync(string remotePath, CancellationToken ct) => One(() => ExistsCore(remotePath, ct), ct);
    public Task<long?> RemoteSizeAsync(string remotePath, CancellationToken ct) => One(() => RemoteSizeCore(remotePath, ct), ct);
    public Task<string?> RemoteSha256Async(string remotePath, CancellationToken ct) => One(() => RemoteSha256Core(remotePath, ct), ct);
    public Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct) => One(() => UploadCore(localPath, remotePath, progress, ct), ct);
    public Task CopyAsync(string from, string to, CancellationToken ct) => One(() => CopyCore(from, to, ct), ct);
    public Task<bool> PublishAsync(string stagedPath, string finalPath, CancellationToken ct) => One(() => PublishCore(stagedPath, finalPath, ct), ct);
    public Task DeleteAsync(string remotePath, CancellationToken ct) => One(() => DeleteCore(remotePath, ct), ct);
    public Task CreateFolderAsync(string remotePath, CancellationToken ct) => One(() => CreateFolderCore(remotePath, ct), ct);
    public Task DeleteEmptyFolderAsync(string remotePath, CancellationToken ct) => One(() => DeleteEmptyFolderCore(remotePath, ct), ct);
    public Task SetModeAsync(string remotePath, int mode, CancellationToken ct) => One(() => SetModeCore(remotePath, mode, ct), ct);
    public Task<int?> GetModeAsync(string remotePath, CancellationToken ct) => One(() => GetModeCore(remotePath, ct), ct);
    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct) => One(() => ListCore(folder, ct), ct);
    public Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0) => One(() => DownloadCore(remotePath, localPath, progress, ct, resumeFrom), ct);
    public Task<DateTime?> RemoteModifiedAsync(string remotePath, CancellationToken ct) => One(() => RemoteModifiedCore(remotePath, ct), ct);


    private string _certFingerprint = "";

    /// <summary>The way to servers behind one of your own PCs.</summary>
    public RemoteGateway? Gateway { get; init; }

    private AsyncFtpClient NewClient(string password)
    {
        if (Profile.ViaPc != null)
        {
            if (Gateway == null) throw new InvalidOperationException($"{Profile.Name} is reached through {Profile.ViaPcName}, which only the VeraXfer window can do.");
            if (Profile.FtpActive) throw new InvalidOperationException($"{Profile.Name}: FTP active mode can't work through another PC. Turn it off for this server.");
            var route = Gateway.RouteFor(Profile)!;
            return new FluentFTP.Proxy.AsyncProxy.AsyncFtpClientHttp11Proxy(new FtpProxyProfile
            {
                ProxyHost = route.Host, ProxyPort = route.Port, ProxyCredentials = new System.Net.NetworkCredential(route.User, route.Password),
                FtpHost = Profile.Host, FtpPort = Profile.Port, FtpCredentials = new System.Net.NetworkCredential(Profile.Username, password),
            });
        }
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

    private static FtpCommandException? Answer(FtpException ex) => ex as FtpCommandException ?? ex.InnerException as FtpCommandException;

    public bool Browsing { get; set; }

    public async Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct)
    {
        if (_client == null)
        {
            // Plain FTP sends the password and the file in clear text: refused until the person confirmed it for this server.
            if (!Encrypted && !Profile.PlainFtpAccepted)
                throw new InvalidOperationException($"{Profile.Name} uses plain FTP, which is unencrypted. Edit the server and confirm, or switch it to FTPS or SFTP.");
            var password = _secrets.Obtain(Profile.SecretKey, $"Password for {Profile.Username}@{Profile.Host} ({Profile.Name})")
                           ?? throw new UnauthorizedAccessException($"No password for {Profile.Name}. VeraXfer asks for it only when someone is there to type it.");
            /* Not on the caller's thread: the way through another PC may still have to be opened. */
            bool? answered = null;
        again:
            var client = await Task.Run(() => NewClient(password), ct).ConfigureAwait(false);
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
            if (Profile.FtpActive && Profile.Proxy == ProxyKind.None && Profile.ViaPc == null)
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
                e.Accept = e.PolicyErrors == System.Net.Security.SslPolicyErrors.None;
                if (e.Accept) return;
                var asks = _hostKeys.Known(Profile.KeyHost, Profile.Port) == null;
                e.Accept = _hostKeys.Check(Profile.KeyHost, Profile.Port, fingerprint);
                if (asks) answered = e.Accept;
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
            /* The server gave up while the question about its certificate was open. The yes counts, however long it took: once more, and
               now nothing is asked. */
            catch (Exception) when (answered == true && !ct.IsCancellationRequested)
            {
                client.Dispose();
                answered = false;
                goto again;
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
        /* FluentFTP puts the server's answer inside an error of its own. */
        catch (FtpException ex) when (Answer(ex) is { } said)
        {
            var refused = said.CompletionCode is "550" or "553" or "532" or "530";
            if (!refused) throw new InvalidOperationException($"Could not write a test file in {Profile.RemoteFolder} on {Profile.Name} (server code {said.CompletionCode}).", ex);
            if (!Browsing) throw new UnauthorizedAccessException($"No write permission in {Profile.RemoteFolder} on {Profile.Name}.");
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

    private Task<bool> ExistsCore(string remotePath, CancellationToken ct) => Client.FileExists(remotePath, ct);

    private async Task<long?> RemoteSizeCore(string remotePath, CancellationToken ct)
    {
        var size = await Client.GetFileSize(remotePath, -1, ct).ConfigureAwait(false);
        return size < 0 ? null : size;
    }

    private async Task<string?> RemoteSha256Core(string remotePath, CancellationToken ct)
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

    private async Task UploadCore(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct)
    {
        var p = progress == null ? null : new Progress<FtpProgress>(x => progress.Report(x.TransferredBytes));
        await using var source = ThrottledStream.Wrap(File.OpenRead(localPath), UploadLimiter, ct);
        var status = await Client.UploadStream(source, remotePath, FtpRemoteExists.Overwrite, false, p, ct).ConfigureAwait(false);
        if (status == FtpStatus.Failed) throw new IOException($"Upload to {Profile.Name} failed.");
    }

    private async Task CopyCore(string from, string to, CancellationToken ct)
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

    /// <summary>
    /// FTP has no atomic replace. The current file is renamed aside first and put back if the new one can't take its
    /// name, so the destination is never left with no file (an overwrite-move deletes first, then renames).
    /// </summary>
    private async Task<bool> PublishCore(string stagedPath, string finalPath, CancellationToken ct)
    {
        string? aside = null;
        var moved = false;
        try
        {
            if (await Client.FileExists(finalPath, ct).ConfigureAwait(false))
            {
                aside = finalPath + ".vx-old-" + Guid.NewGuid().ToString("N")[..8];
                /* From here on a pause waits: stopped between the two renames, the server would have no file under this name. */
                if (!await Client.MoveFile(finalPath, aside, FtpRemoteExists.NoCheck, CancellationToken.None).ConfigureAwait(false))
                    throw new IOException($"Could not move the current {finalPath} aside on {Profile.Name}; nothing was replaced.");
                moved = true;
            }
            /* Not cut off by a pause: a rename stopped half-way leaves the connection out of step with the server. */
            if (!await Client.MoveFile(stagedPath, finalPath, FtpRemoteExists.NoCheck, CancellationToken.None).ConfigureAwait(false))
                throw new IOException($"Could not put the new file in place on {Profile.Name}.");
        }
        catch
        {
            if (aside != null)
            {
                /* The rename may have worked even though its answer was lost: then the new file is in place, and the
                   old one is not put back over it. Otherwise the original goes back under its name. */
                var landed = false;
                try { landed = moved && !await Client.FileExists(stagedPath, CancellationToken.None).ConfigureAwait(false) && await Client.FileExists(finalPath, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { }
                if (landed)
                {
                    try { await Client.DeleteFile(aside, CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
                    return false;
                }
                try
                {
                    /* Still at its own name when the first rename never happened. */
                    if (!await Client.FileExists(finalPath, CancellationToken.None).ConfigureAwait(false)
                        && !await Client.MoveFile(aside, finalPath, FtpRemoteExists.NoCheck, CancellationToken.None).ConfigureAwait(false))
                        throw new IOException("the server didn't rename it");
                }
                catch (Exception restore) { throw new IOException($"The new file couldn't take its place. If {finalPath} is missing on {Profile.Name}, the old one is at {aside}: rename it back. ({restore.Message})"); }
            }
            throw;
        }
        if (aside != null)
        {
            try { await Client.DeleteFile(aside, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
        }
        return false;
    }

    private async Task DeleteCore(string remotePath, CancellationToken ct)
    {
        if (await Client.FileExists(remotePath, ct).ConfigureAwait(false)) await Client.DeleteFile(remotePath, ct).ConfigureAwait(false);
    }

    private async Task CreateFolderCore(string remotePath, CancellationToken ct)
    {
        if (!await Client.DirectoryExists(remotePath, ct).ConfigureAwait(false))
            await Client.CreateDirectory(remotePath, false, ct).ConfigureAwait(false);
    }

    /// <summary>RMD, which servers refuse for a folder that is not empty (FluentFTP's own delete is recursive, so it is not used).</summary>
    private async Task DeleteEmptyFolderCore(string remotePath, CancellationToken ct)
    {
        if (remotePath.Any(char.IsControl)) throw new ArgumentException("That folder name can't be used.");
        var reply = await Client.Execute("RMD " + remotePath, ct).ConfigureAwait(false);
        if (!reply.Success) throw new IOException($"The server didn't remove {remotePath}: {reply.Message}");
    }

    /// <summary>SITE CHMOD; servers without it (most Windows FTP servers) answer with an error that is shown as it is.</summary>
    private async Task SetModeCore(string remotePath, int mode, CancellationToken ct)
    {
        await Client.Chmod(remotePath, RemoteFiles.OctalDigits(mode & 0x1FF), ct).ConfigureAwait(false);
    }

    /// <summary>From the server's listing; null when it gives no permissions (most Windows FTP servers) or it isn't a plain file.</summary>
    private async Task<int?> GetModeCore(string remotePath, CancellationToken ct)
    {
        try
        {
            if (!await Client.FileExists(remotePath, ct).ConfigureAwait(false)) return null;
            return await Client.GetFilePermissions(remotePath, ct).ConfigureAwait(false) is { Type: FtpObjectType.File } i ? ModeOf(i) : null;
        }
        catch (FtpCommandException) { return null; }
    }

    private static int? ModeOf(FtpListItem i) =>
        i.Chmod > 0 ? Convert.ToInt32(i.Chmod.ToString(System.Globalization.CultureInfo.InvariantCulture), 8) : null;

    private async Task<IReadOnlyList<RemoteEntry>> ListCore(string folder, CancellationToken ct)
    {
        var items = await Client.GetListing(folder, ct).ConfigureAwait(false);
        return items.Select(i => new RemoteEntry(i.Name, i.FullName, i.Type == FtpObjectType.Directory, i.Size, i.Modified, ModeOf(i), i.Type == FtpObjectType.Link))
            .OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(RemoteLimits.MaxListing).ToList();
    }

    private async Task DownloadCore(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0)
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

    private async Task<DateTime?> RemoteModifiedCore(string remotePath, CancellationToken ct)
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
            /* Lets an operation still running finish its reply first (a few seconds at most). */
            var mine = await _one.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            try { await Goodbye().ConfigureAwait(false); }
            finally { if (mine) _one.Release(); }
        }
    }

    private async Task Goodbye()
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
        RateLimiter? uploadLimiter = null, RateLimiter? downloadLimiter = null, RemoteGateway? gateway = null) =>
        p => p.Protocol switch
        {
            DeliveryProtocol.Sftp => new SftpTarget(p, secrets, hostKeys) { Gateway = gateway, UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            DeliveryProtocol.Scp => new ScpTarget(p, secrets, hostKeys) { Gateway = gateway, UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            DeliveryProtocol.Ftp or DeliveryProtocol.Ftps => new FtpTarget(p, secrets, hostKeys) { Gateway = gateway, UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            DeliveryProtocol.Share => new FolderTarget(p) { UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            DeliveryProtocol.WebDav => new WebDavTarget(p, secrets) { UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            DeliveryProtocol.S3 => new S3Target(p, secrets) { UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            DeliveryProtocol.RemotePc => new RemotePcTarget(p, gateway ?? throw new InvalidOperationException($"{p.Name} is one of your own PCs, which only the VeraXfer window can reach.")) { UploadLimiter = uploadLimiter, DownloadLimiter = downloadLimiter },
            _ => throw new NotSupportedException($"Unknown protocol {p.Protocol} for {p.Name}."),
        };
}
