using System.Text.Json;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;

namespace Veraxfer.Engine.Delivery;

/// <summary>Share = a Windows network share or folder; WebDav over https; S3 = Amazon S3 or a compatible store (MinIO, Wasabi…); RemotePc = one of your own PCs added under Remote.</summary>
public enum DeliveryProtocol { Sftp, Scp, Ftp, Ftps, Share, WebDav, S3, RemotePc }
/// <summary>Agent: keys stay in the Windows OpenSSH agent (or Pageant); VeraXfer never reads them.</summary>
public enum AuthMethod { Password, PrivateKey, Agent }
public enum ProxyKind { None, Socks5, Http }
public enum DeliveryStep { Waiting, Preflight, SkipIfPresent, Stage, VerifyRemote, Backup, Publish, Done, Failed }
/// <summary>What a delivery that stopped needs before it can go on. Network: only time, so VeraXfer goes on by itself when the line is back.</summary>
public enum DeliveryNeed { Nothing, Network, SignIn, ServerApproval, Space, FileChanged, YouToLook }
public enum RemoteHashMethod { None, SshExecSha256, FtpHashCommand, ReadBackCompare, StoredChecksum, RemotePc }
public enum RemoteCheckLevel { NotChecked = 0, SizeOnly = 1, Verified = 2 }

/// <summary>A saved server. Passwords and key passphrases live in the secret store, never here.</summary>
public sealed class DestinationProfile
{
    public string Name { get; set; } = "";
    public DeliveryProtocol Protocol { get; set; } = DeliveryProtocol.Sftp;
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string Username { get; set; } = "";
    public AuthMethod Auth { get; set; } = AuthMethod.Password;
    public string? KeyPath { get; set; }
    public string RemoteFolder { get; set; } = "/";
    public string? JumpHost { get; set; }
    public int JumpPort { get; set; } = 22;
    public string? JumpUser { get; set; }
    /// <summary>Reach this server from one of your own PCs added under Remote (its id there); null goes from this PC.</summary>
    public string? ViaPc { get; set; }
    public string? ViaPcName { get; set; }
    /// <summary>The name its key is remembered under: 10.0.0.1 behind one PC isn't 10.0.0.1 behind another.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string KeyHost => ViaPc == null ? Host : $"{Host} behind {ViaPcName} ({ViaPc[..Math.Min(8, ViaPc.Length)]})";
    public string? LinkId { get; set; }
    public RemoteCheckLevel MinimumCheck { get; set; } = RemoteCheckLevel.Verified;
    public bool KeepBackup { get; set; } = true;
    /// <summary>Off by default: the password is asked for once per session and kept only in memory.</summary>
    public bool RememberSecret { get; set; }
    /// <summary>Plain FTP sends the password and the file unencrypted; it is refused until the user confirms once.</summary>
    public bool PlainFtpAccepted { get; set; }
    /// <summary>Run one fixed command (sha256sum on the quoted path) to verify on the server. Off = read the file back.</summary>
    public bool AllowRemoteHashCommand { get; set; } = true;
    /// <summary>Off by default: SSH uses strong algorithms only. On (after a warning) for old equipment that offers nothing else.</summary>
    public bool AllowLegacySsh { get; set; }
    /// <summary>A device's own check command, e.g. "file checksum sha-256 {path}"; null uses the usual check.</summary>
    public string? DeviceCheckCommand { get; set; }
    public DeviceHash DeviceCheckHash { get; set; } = DeviceHash.Sha256;
    /// <summary>FTP active mode, for old servers that refuse passive data connections.</summary>
    public bool FtpActive { get; set; }
    /// <summary>Reach this server through a SOCKS5 or HTTP proxy (SSH and FTP); None goes direct.</summary>
    public ProxyKind Proxy { get; set; }
    public string? ProxyHost { get; set; }
    public int ProxyPort { get; set; } = 1080;
    /// <summary>When the file is already there, send only the 4 MB blocks that changed (SSH servers with a shell).</summary>
    public bool SendChangedBlocks { get; set; }
    /// <summary>A command run on the server after a verified delivery, e.g. "systemctl reload app"; {path} and {name} are filled in, quoted.</summary>
    public string? AfterCommand { get; set; }
    /// <summary>Run AfterCommand without asking first (for watch folders and recipes). Off: VeraXfer asks each time.</summary>
    public bool AfterCommandNoAsk { get; set; }
    /// <summary>Favourite folders on this server, for the Explorer's star menu.</summary>
    public List<string> Bookmarks { get; set; } = new();

    /// <summary>
    /// Set for a server typed into Explorer's quick connect: never saved, and its password slot is its own, so a
    /// one-off server can never pick up (or wipe) the remembered password of a saved server with the same name.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? OneOffId { get; init; }

    public string SecretKey => OneOffId != null ? $"oneoff:{OneOffId}" : $"dest:{Name}";
    public string JumpSecretKey => OneOffId != null ? $"oneoff-jump:{OneOffId}" : $"jump:{Name}";
    /// <summary>Where it is, in words for a list.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Place => Protocol switch
    {
        DeliveryProtocol.Share => "(this PC's network)",
        DeliveryProtocol.RemotePc => "(your own PC)",
        _ => $"{Username}@{Host}:{Port}" + (ViaPc == null ? "" : $" via {ViaPcName}"),
    };
    public override string ToString() => Protocol == DeliveryProtocol.RemotePc ? $"{Name} (your PC)" : $"{Name} ({Protocol.ToString().ToUpperInvariant()} {Username}@{Host})";
}

/// <summary>What a destination can actually do, discovered at preflight, never assumed.</summary>
public sealed record DestinationCapabilities(
    bool Resume,
    RemoteHashMethod HashMethod,
    bool AtomicReplace,
    long? FreeBytes,
    string HostKeyFingerprint,
    string? Security = null);

/// <summary>One item in a server folder. Mode is the Unix permission bits (e.g. 0644) when the server tells them.</summary>
public sealed record RemoteEntry(string Name, string FullPath, bool IsDirectory, long Size, DateTime Modified, int? Mode = null, bool IsLink = false);

/// <summary>Servers whose files have Unix permissions that can be changed (SFTP, SCP, FTP with SITE CHMOD).</summary>
public interface IRemotePermissions
{
    Task SetModeAsync(string remotePath, int mode, CancellationToken ct);
    /// <summary>A file's permission bits; null when the server doesn't tell, nothing is there, or the name is a link or a folder.</summary>
    Task<int?> GetModeAsync(string remotePath, CancellationToken ct) => Task.FromResult<int?>(null);
}

public interface ISecretStore
{
    string? Get(string key);
    void Set(string key, string? value);
    /// <summary>Get the secret, asking the person if it is not known. Null when nobody can answer.</summary>
    string? Obtain(string key, string prompt) => Get(key);
    /// <summary>Whether a secret is saved under this name. Never asks anybody: a locked store answers from the names it keeps.</summary>
    bool Contains(string key) => Get(key) != null;
    /// <summary>The server refused this secret: forget the in-memory copy so the next attempt asks again.</summary>
    void Reject(string key) { }
}

/// <summary>
/// Where secrets come from, in order: this session's memory, the encrypted store (only for servers the person
/// chose to remember), then the person. Nothing is written to disk unless Remember was chosen.
/// </summary>
public sealed class SecretBroker : ISecretStore
{
    private readonly ISecretStore _saved;
    private readonly Dictionary<string, string> _session = new();
    private readonly object _lock = new();

    /// <summary>Asks the person (key, prompt). Unset when nobody is present: then nothing is asked.</summary>
    public Func<string, string, string?>? Ask { get; set; }

    public SecretBroker(ISecretStore saved) { _saved = saved; }

    public string? Get(string key)
    {
        lock (_lock) if (_session.TryGetValue(key, out var v)) return v;
        return _saved.Get(key);
    }

    /// <summary>
    /// A value is kept for this session only and never written to disk (only Keep with
    /// remember does that); a saved copy is left as it is. Null removes it everywhere.
    /// </summary>
    public void Set(string key, string? value)
    {
        if (value == null) { Forget(key); return; }
        lock (_lock) _session[key] = value;
    }

    public void Keep(string key, string? value, bool remember)
    {
        lock (_lock) { if (value == null) _session.Remove(key); else _session[key] = value; }
        _saved.Set(key, remember ? value : null);
    }

    /// <summary>Whether it is saved on disk. Never unlocks anything, so a list of servers can ask it freely.</summary>
    public bool IsSaved(string key) => _saved.Contains(key);

    /// <summary>Removes the secret everywhere: memory and the encrypted store.</summary>
    public void Forget(string key)
    {
        lock (_lock) _session.Remove(key);
        _saved.Set(key, null);
    }

    public string? Obtain(string key, string prompt)
    {
        var known = Get(key);
        if (!string.IsNullOrEmpty(known)) return known;
        var answer = Ask?.Invoke(key, prompt);
        if (string.IsNullOrEmpty(answer)) return null;
        lock (_lock) _session[key] = answer;
        return answer;
    }

    /// <summary>
    /// The server refused it: removed from memory and from the encrypted store, so the next
    /// attempt asks the person instead of offering the same wrong password forever.
    /// </summary>
    public void Reject(string key) => Forget(key);
}

public sealed class MemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, string> _values = new();
    private readonly object _lock = new();
    public string? Get(string key) { lock (_lock) return _values.TryGetValue(key, out var v) ? v : null; }
    public void Set(string key, string? value) { lock (_lock) { if (value == null) _values.Remove(key); else _values[key] = value; } }
}

/// <summary>
/// Strict host keys: a known host whose key changes is refused outright. A new host is
/// trusted only when the user approves its fingerprint (the callback), then remembered.
/// </summary>
public sealed class HostKeyStore
{
    private readonly string _path;
    private readonly Dictionary<string, string> _keys;
    private readonly object _lock = new();
    public Func<string, string, bool>? ApproveNewHost { get; set; }

    public HostKeyStore(string? path = null)
    {
        _path = path ?? AppPaths.KnownHosts;
        _keys = Insensitive(JsonFile.LoadOr(_path, () => new Dictionary<string, string>()));
    }

    /// <summary>Host names are not case-sensitive: Router:22 and router:22 are the same entry.</summary>
    private static Dictionary<string, string> Insensitive(Dictionary<string, string> loaded)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in loaded) d.TryAdd(k, v);
        return d;
    }

    /// <summary>The file as it is now, so this save keeps what another VeraXfer process approved or forgot.</summary>
    private Dictionary<string, string> OnDisk() =>
        Insensitive(JsonFile.ReadQuiet<Dictionary<string, string>>(_path) ?? new(_keys));

    /// <summary>Returns true when the connection may continue.</summary>
    private readonly SemaphoreSlim _approving = new(1, 1);
    private static int _open;

    /// <summary>
    /// Cancelled after <paramref name="time"/>, not counting the time a question about a new server stands open: somebody
    /// reading a fingerprint must not make a device "not answer".
    /// </summary>
    public static CancellationTokenSource Limit(TimeSpan time, CancellationToken ct)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Count();
        return limit;
        async Task Count()
        {
            var step = TimeSpan.FromMilliseconds(Math.Clamp(time.TotalMilliseconds / 10, 10, 1000));
            var last = Environment.TickCount64;
            try
            {
                var token = limit.Token;
                for (var left = time.TotalMilliseconds; left > 0;)
                {
                    await Task.Delay(step, token).ConfigureAwait(false);
                    var now = Environment.TickCount64;
                    if (Volatile.Read(ref _open) == 0) left -= now - last;
                    last = now;
                }
                await limit.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        }
    }

    public bool Check(string host, int port, string fingerprint)
    {
        var id = $"{host}:{port}";
        lock (_lock)
        {
            if (_keys.TryGetValue(id, out var known)) return SameKey(known, fingerprint);
        }
        /* One question at a time: two connections to the same new server ask once. */
        _approving.Wait();
        try
        {
            lock (_lock)
            {
                if (_keys.TryGetValue(id, out var known)) return SameKey(known, fingerprint);
            }
            Interlocked.Increment(ref _open);
            try { if (ApproveNewHost?.Invoke(id, fingerprint) != true) return false; }
            finally { Interlocked.Decrement(ref _open); }
            lock (_lock)
            {
                _keys[id] = fingerprint;
                /* Approved by the person: trusted for this session even if it cannot be saved. */
                try
                {
                    JsonFile.Exclusive(_path, () =>
                    {
                        var disk = OnDisk();
                        disk[id] = fingerprint;
                        JsonFile.Save(_path, disk);
                        return 0;
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return true;
        }
        finally { _approving.Release(); }
    }

    /// <summary>Base64 fingerprints ("SHA256:…") are case-sensitive; hex ones (certificate thumbprints) are not.</summary>
    private static bool SameKey(string known, string seen) =>
        string.Equals(known, seen, known.StartsWith("SHA256:", StringComparison.Ordinal) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary>The approved fingerprint for host:port, or null when it has never been approved.</summary>
    public string? Known(string host, int port)
    {
        lock (_lock) return _keys.TryGetValue($"{host}:{port}", out var fp) ? fp : null;
    }

    public void Forget(string host, int port)
    {
        lock (_lock)
        {
            /* Saved first: a failed save never leaves a forgotten key trusted again after restart. */
            if (JsonFile.IsHeldBack(_path))
                throw new IOException("The list of known servers couldn't be read when VeraXfer started, so forgetting this key can't be saved. Restart VeraXfer and try again.");
            JsonFile.Exclusive(_path, () =>
            {
                var remaining = OnDisk();
                remaining.Remove($"{host}:{port}");
                JsonFile.Save(_path, remaining);
                return 0;
            });
            _keys.Remove($"{host}:{port}");
        }
    }
}

/// <summary>A delivery failure that retrying cannot fix.</summary>
public sealed class PermanentDeliveryException(string message) : Exception(message);

/// <summary>The file on this PC is not the one that was checked.</summary>
public sealed class FileChangedException(string message) : Exception(message);

public sealed class NotEnoughSpaceException(string message) : InvalidOperationException(message);

public sealed class HostKeyRejectedException : Exception
{
    public HostKeyRejectedException(string host)
        : base($"The server key for {host} is unknown or has changed. The connection was stopped.") { }
}

public interface IDeliveryTarget : IAsyncDisposable
{
    DestinationProfile Profile { get; }
    bool Encrypted { get; }

    /// <summary>Opened only to look around or fetch, so a folder this user can't write in is fine. Sending always checks it.</summary>
    bool Browsing { get => false; set { } }

    /// <summary>Connectivity, authentication, strict host key, permissions, free space and capabilities.</summary>
    Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct);

    Task<bool> ExistsAsync(string remotePath, CancellationToken ct);

    /// <summary>SHA-256 of a remote file using the best method the destination supports, or null.</summary>
    Task<string?> RemoteSha256Async(string remotePath, CancellationToken ct);

    Task<long?> RemoteSizeAsync(string remotePath, CancellationToken ct);

    /// <summary>Uploads to the given (temporary) path.</summary>
    Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct);

    /// <summary>Copies the current file aside; the original stays at its name.</summary>
    Task CopyAsync(string from, string to, CancellationToken ct);

    /// <summary>Puts staged in place of final. Returns true when the replace was atomic.</summary>
    Task<bool> PublishAsync(string stagedPath, string finalPath, CancellationToken ct);

    Task DeleteAsync(string remotePath, CancellationToken ct);

    Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct);

    /// <summary>Creates one folder (its parent must exist); does nothing if it is already there.</summary>
    Task CreateFolderAsync(string remotePath, CancellationToken ct);

    /// <summary>Removes one folder only if it is empty; a folder with anything in it is refused by the server.</summary>
    Task DeleteEmptyFolderAsync(string remotePath, CancellationToken ct) =>
        throw new NotSupportedException("This server type can't remove folders.");

    /// <summary>
    /// Copies a remote file to localPath. With resumeFrom &gt; 0 the local file is kept and the rest is
    /// appended, starting at that byte. Progress reports the total bytes in the local file.
    /// </summary>
    Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0);

    /// <summary>The remote file's last-modified time (UTC), or null when the server cannot say.</summary>
    Task<DateTime?> RemoteModifiedAsync(string remotePath, CancellationToken ct);
}

public static class RemotePath
{
    /// <summary>
    /// folder + one name. The name must be a single segment (no '/', '\\', "." or "..") and nothing in either part may
    /// hold a control character: a CR/LF in a name would otherwise become a second FTP command.
    /// </summary>
    public static string Combine(string folder, string name)
    {
        CheckText(folder, nameof(folder));
        CheckText(name, nameof(name));
        if (name.Length == 0 || name is "." or ".." || name.Contains('/') || name.Contains('\\'))
            throw new ArgumentException($"Not a single file name: '{Printable(name)}'.", nameof(name));
        return (folder.EndsWith('/') ? folder : folder + "/") + name;
    }

    /// <summary>Rejects control characters (CR, LF, NUL, ESC ...) anywhere in a remote path.</summary>
    public static void CheckText(string value, string what)
    {
        foreach (var c in value)
            if (char.IsControl(c)) throw new ArgumentException($"The {what} holds a control character: '{Printable(value)}'.", what);
    }

    /// <summary>A name safe to show in a message or log: control characters become '?'.</summary>
    public static string Printable(string value) => new(value.Select(c => char.IsControl(c) ? '?' : c).ToArray());

    public static string Folder(string path)
    {
        var i = path.LastIndexOf('/');
        return i <= 0 ? "/" : path[..i];
    }

    /// <summary>
    /// Quotes one argument for a POSIX shell. Filenames are never pasted raw into commands:
    /// everything goes inside single quotes, and embedded quotes are closed and escaped.
    /// </summary>
    public static string ShellQuote(string value)
    {
        // any control character (NUL, CR/LF, ESC, TAB ...) is refused, not quoted: no terminal escapes, no line tricks
        if (value.Any(char.IsControl))
            throw new ArgumentException("Path contains characters that are not allowed.");
        return "'" + value.Replace("'", "'\\''") + "'";
    }
}

/// <summary>One destination's progress inside a job, shown as a row of steps.</summary>
public sealed class DeliveryRun
{
    public required DestinationProfile Destination { get; init; }
    /// <summary>Name on the server when it differs from the local one ("keep both"); a single name, checked like any other.</summary>
    public string? RemoteName { get; init; }
    /// <summary>From a recipe; null = the server's own Keep backup setting.</summary>
    public bool? KeepBackup { get; init; }
    public DeliveryStep Step { get; set; } = DeliveryStep.Waiting;
    public string Message { get; set; } = "";
    /// <summary>Why it stopped, for whoever takes it up again: you, or another agent tomorrow.</summary>
    public DeliveryNeed Needs { get; set; }
    public RemoteCheckLevel Check { get; set; }
    public bool AtomicPublish { get; set; }
    public string? RemotePath { get; set; }
    public string? BackupPath { get; set; }
    public int Attempts { get; set; }
    public long BytesSent { get; set; }
    /// <summary>Set while a file goes up in pieces over several connections (for the live view).</summary>
    public UploadProgress? Parallel { get; set; }
    /// <summary>Run the destination's after-delivery command once verified and published (approved for this job).</summary>
    public bool RunAfterCommand { get; set; }
    /// <summary>What the after-delivery command answered (first 4 KB) and its exit code.</summary>
    public string? AfterOutput { get; set; }
    /// <summary>Changed blocks only: how many blocks were already the same on the server and not sent.</summary>
    public int ReusedBlocks { get; set; }
    public bool Skipped { get; set; }
    /// <summary>
    /// An attempt of this delivery reached the publish step. Its reply may have been lost, so the file
    /// at the final name may already be the new one: a later attempt keeps the backup taken before
    /// that publish (the real previous file) and never backs up or skips over what is there now.
    /// </summary>
    internal bool PublishTried { get; set; }
    /// <summary>Called just before the file is put in place, with the old copy's name known: the caller's last moment to write that down.</summary>
    internal Action? Publishing { get; set; }
    /// <summary>The server's SSH host key fingerprint as checked at connect (empty for FTP).</summary>
    public string HostKey { get; set; } = "";
    /// <summary>When this delivery last finished (delivered, skipped or failed).</summary>
    public DateTime? FinishedAt { get; set; }
    public bool Succeeded => Step == DeliveryStep.Done;
}

/// <summary>
/// Transactional delivery: preflight, skip if already there, stage under a temporary name,
/// verify at the destination, keep a backup, publish, record. The original file stays at
/// its name the whole time, so an interruption never leaves the destination without one.
/// </summary>
public sealed class DeliveryCoordinator : IAsyncDisposable
{
    private readonly Func<DestinationProfile, IDeliveryTarget> _targetFactory;
    /// <summary>
    /// Many files to one server, one after another: the connection is kept between them instead of signing in for each.
    /// Only for one server, one delivery at a time, and the coordinator must then be disposed. After an error it signs in anew.
    /// </summary>
    internal bool KeepOpen { get; init; }
    private (IDeliveryTarget Target, DestinationCapabilities Caps)? _open;

    public async ValueTask DisposeAsync()
    {
        if (_open is not { } o) return;
        _open = null;
        await o.Target.DisposeAsync().ConfigureAwait(false);
    }

    public int MaxAttempts { get; init; } = 3;

    public DeliveryCoordinator(Func<DestinationProfile, IDeliveryTarget> targetFactory)
    {
        _targetFactory = targetFactory;
    }

    public async Task DeliverAsync(DeliveryRun run, string localPath, string localSha256, Action? changed, CancellationToken ct,
        bool dryRun = false)
    {
        try { await DeliverCoreAsync(run, localPath, localSha256, changed, ct, dryRun).ConfigureAwait(false); }
        finally { run.FinishedAt = DateTime.Now; }
    }

    private async Task DeliverCoreAsync(DeliveryRun run, string localPath, string localSha256, Action? changed, CancellationToken ct,
        bool dryRun)
    {
        long size;
        string final;
        /* A file gone, a .part or a name no server may take: this delivery fails with the reason, the others go on. */
        try
        {
            size = new FileInfo(localPath).Length;
            var name = run.RemoteName ?? Path.GetFileName(localPath);
            /* VeraXfer's own unfinished downloads (a .part with its resume checkpoint beside it) are
               never delivered; a genuine file that happens to end in .part is. */
            if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && File.Exists(localPath + ".vxstate"))
                throw new InvalidOperationException("Unfinished downloads (.part) are never delivered.");
            final = RemotePath.Combine(run.Destination.RemoteFolder, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            run.Attempts++;
            run.Step = DeliveryStep.Failed;
            run.Message = Describe(ex);
            run.Needs = DeliveryNeed.YouToLook;
            changed?.Invoke();
            return;
        }
        run.RemotePath = final;
        /* PublishTried and its BackupPath are kept from an earlier call on this same delivery (a pause during the
           publish, then Resume): the reply may have been lost, so the file there may already be the new one. */

        while (true)
        {
            run.Attempts++;
            try
            {
                await DeliverOnceAsync(run, localPath, localSha256, size, final, changed, ct, dryRun).ConfigureAwait(false);
                return;
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                /* Paused, not failed: Resume picks this delivery up again. */
                run.Step = DeliveryStep.Waiting;
                run.Message = "Paused";
                changed?.Invoke();
                throw new OperationCanceledException(ct);
            }
            catch (Exception ex) when (IsPermanent(ex) || run.Attempts >= MaxAttempts)
            {
                run.Step = DeliveryStep.Failed;
                run.Message = Describe(ex);
                run.Needs = NeedOf(ex);
                changed?.Invoke();
                return;
            }
            catch (Exception ex)
            {
                run.Message = $"Retrying ({Describe(ex)})";
                changed?.Invoke();
                try { await Task.Delay(TimeSpan.FromSeconds(2 * run.Attempts), ct).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    /* Paused while waiting to retry: shown as paused, like a pause during a step. */
                    run.Step = DeliveryStep.Waiting;
                    run.Message = "Paused";
                    changed?.Invoke();
                    throw;
                }
            }
        }
    }

    /// <summary>The message plus its root cause, so "see InnerException" never reaches the user.</summary>
    public static string Describe(Exception ex)
    {
        var root = ex.GetBaseException();
        return root == ex || ex.Message.Contains(root.Message) ? ex.Message : $"{ex.Message.Replace(" See InnerException for more info.", "")} ({root.Message})";
    }

    /// <summary>By type, never by the words of a message. What isn't known for sure is yours to look at.</summary>
    public static DeliveryNeed NeedOf(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            var type = e.GetType().FullName ?? "";
            if (e is NotEnoughSpaceException) return DeliveryNeed.Space;
            if (e is FileChangedException) return DeliveryNeed.FileChanged;
            if (e is HostKeyRejectedException) return DeliveryNeed.ServerApproval;
            if (e is System.Security.Authentication.AuthenticationException || type is "Renci.SshNet.Common.SshAuthenticationException" or "FluentFTP.Exceptions.FtpAuthenticationException") return DeliveryNeed.SignIn;
            if (e is System.Net.Sockets.SocketException or TimeoutException or HttpRequestException { StatusCode: null }
                || type is "Renci.SshNet.Common.SshConnectionException" or "Renci.SshNet.Common.SshOperationTimeoutException") return DeliveryNeed.Network;
        }
        return DeliveryNeed.YouToLook;
    }

    /// <summary>
    /// Failures that a retry cannot fix: refused keys or logins, missing permission, a policy
    /// the destination cannot meet. Network trouble and a damaged copy are retried. An explicit
    /// list of types, never a guess from the type's name.
    /// </summary>
    private static bool IsPermanent(Exception ex) =>
        ex is HostKeyRejectedException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
            or System.Security.Authentication.AuthenticationException or PermanentDeliveryException or FileChangedException
        || PermanentTypeNames.Contains(ex.GetType().FullName ?? "");

    /// <summary>Library exceptions (SSH.NET, FluentFTP) that mean a retry cannot help, named exactly.</summary>
    private static readonly HashSet<string> PermanentTypeNames = new(StringComparer.Ordinal)
    {
        "Renci.SshNet.Common.SshAuthenticationException",
        "Renci.SshNet.Common.SftpPermissionDeniedException",
        "FluentFTP.Exceptions.FtpAuthenticationException",
        "FluentFTP.Exceptions.FtpSecurityNotAvailableException",
    };

    private static FileChangedException ChangedHere() => new("The file on this PC changed while it was being sent. Send it again.");

    /// <summary>
    /// One gate per staged name, kept only while a delivery holds or waits for it: the count says how many do, and the
    /// last one out removes it.
    /// </summary>
    private sealed class StagedGate
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public int Users;
    }

    private static readonly Dictionary<string, StagedGate> StagedGates = new(StringComparer.Ordinal);

    private static StagedGate EnterGate(string key)
    {
        lock (StagedGates)
        {
            if (!StagedGates.TryGetValue(key, out var gate)) StagedGates[key] = gate = new StagedGate();
            gate.Users++;
            return gate;
        }
    }

    private static void LeaveGate(string key, StagedGate gate, bool held)
    {
        if (held) gate.Lock.Release();
        lock (StagedGates)
            if (--gate.Users == 0) StagedGates.Remove(key);
    }

    /// <summary>A gate is kept for this staged name now (tests).</summary>
    internal static bool HasStagedGate(string key)
    {
        lock (StagedGates) return StagedGates.ContainsKey(key);
    }

    private async Task DeliverOnceAsync(DeliveryRun run, string localPath, string localSha256, long size, string final,
        Action? changed, CancellationToken ct, bool dryRun)
    {
        if (!KeepOpen)
        {
            await using var target = _targetFactory(run.Destination);
            await DeliverWithAsync(target, null, run, localPath, localSha256, size, final, changed, ct, dryRun).ConfigureAwait(false);
            return;
        }
        var (kept, known) = _open is { } o ? (o.Target, o.Caps) : (_targetFactory(run.Destination), null);
        _open = null;
        try { _open = (kept, await DeliverWithAsync(kept, known, run, localPath, localSha256, size, final, changed, ct, dryRun).ConfigureAwait(false)); }
        finally { if (_open == null) await kept.DisposeAsync().ConfigureAwait(false); }
    }

    /// <summary>
    /// The new file gets the permissions of the one it replaces (a script stays runnable, a private file stays private).
    /// False when the server refused: said with the delivery, never a reason to fail it.
    /// </summary>
    private static async Task<bool> KeepModeAsync(IRemotePermissions perms, string final, string staged, CancellationToken ct)
    {
        try
        {
            if (await perms.GetModeAsync(final, ct).ConfigureAwait(false) is not { } mode) return true;
            if (await perms.GetModeAsync(staged, ct).ConfigureAwait(false) != mode) await perms.SetModeAsync(staged, mode, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    private async Task<DestinationCapabilities> DeliverWithAsync(IDeliveryTarget target, DestinationCapabilities? known, DeliveryRun run, string localPath, string localSha256, long size, string final,
        Action? changed, CancellationToken ct, bool dryRun)
    {
        void Step(DeliveryStep s, string msg)
        {
            run.Step = s;
            run.Message = msg;
            if (s == DeliveryStep.Done) run.Needs = DeliveryNeed.Nothing;
            changed?.Invoke();
        }
        /* Every attempt proves itself again: a "Verified" from an earlier, failed attempt never carries over. */
        run.Check = RemoteCheckLevel.NotChecked;
        run.Skipped = false;
        /* Kept only from an attempt that took it before publishing: it holds the file that was there before this delivery. */
        if (!run.PublishTried) run.BackupPath = null;

        Step(DeliveryStep.Preflight, "Checking connection, login, permissions and free space");
        var caps = known ?? await target.PreflightAsync(size, ct).ConfigureAwait(false);
        run.HostKey = caps.HostKeyFingerprint ?? "";
        if (caps.FreeBytes is { } free && free < size)
            throw new NotEnoughSpaceException($"Not enough space at {run.Destination.Name}: {free / 1_000_000:N0} MB free.");
        var deviceCheck = !string.IsNullOrWhiteSpace(run.Destination.DeviceCheckCommand) && target is IDeviceCheck ? (IDeviceCheck)target : null;
        var possible = caps.HashMethod != RemoteHashMethod.None || deviceCheck != null ? RemoteCheckLevel.Verified : RemoteCheckLevel.SizeOnly;
        if (possible < run.Destination.MinimumCheck)
            throw new InvalidOperationException($"{run.Destination.Name} cannot reach the minimum check ({run.Destination.MinimumCheck}).");

        if (dryRun)
        {
            Step(DeliveryStep.Done, $"Dry run passed · {(caps.AtomicReplace ? "atomic publish" : "non-atomic publish")} · " +
                                    $"{(caps.HashMethod == RemoteHashMethod.None ? "size check only" : "hash check")}");
            return caps;
        }

        Step(DeliveryStep.SkipIfPresent, "Checking whether the same file is already there");
        if (!run.PublishTried && caps.HashMethod != RemoteHashMethod.ReadBackCompare && await target.ExistsAsync(final, ct).ConfigureAwait(false))
        {
            var existing = await target.RemoteSha256Async(final, ct).ConfigureAwait(false);
            if (string.Equals(existing, localSha256, StringComparison.OrdinalIgnoreCase))
            {
                run.Skipped = true;
                run.Check = RemoteCheckLevel.Verified;
                Step(DeliveryStep.Done, "Already there with the same hash — skipped");
                return caps;
            }
        }

        /* Big files to servers that take pieces go over several connections, under a staged name that is the
           same every attempt, so a retry, a pause or a restart sends only the pieces still missing. */
        var parallel = target as IParallelUpload;
        UploadRecord? record = null;
        string staged;
        StagedGate? gate = null;
        var key = "";
        if (parallel != null && parallel.WantsParallel(size))
        {
            key = UploadRecord.KeyFor(localSha256, run.Destination.Name, final);
            /* Two jobs sending the same file to the same place share the staged name: one at a time, so neither can
               rewrite the other's verified copy before it is published. */
            var entered = EnterGate(key);
            try
            {
                if (!await entered.Lock.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    Step(DeliveryStep.Stage, "Waiting for another transfer of the same file to the same place");
                    await entered.Lock.WaitAsync(ct).ConfigureAwait(false);
                }
            }
            catch
            {
                LeaveGate(key, entered, held: false);
                throw;
            }
            gate = entered;
            staged = RemotePath.Combine(RemotePath.Folder(final), $".vx-{key}.part");
            /* Changed blocks only: fixed 4 MB blocks so the server's hashes line up with the pieces. */
            var reuse = run.Destination.SendChangedBlocks ? target as IBlockReuse : null;
            try
            {
                record = UploadRecord.LoadOrNew(key, size, reuse != null ? ChangedBlocks.BlockSize : parallel.PieceSize(size));
                record.FileSha256 = localSha256;
                if (reuse != null && record.Done.Count == 0 && await target.ExistsAsync(final, ct).ConfigureAwait(false))
                {
                    Step(DeliveryStep.Stage, "Comparing blocks with the file already there");
                    var local = await ChangedBlocks.LocalHashesAsync(localPath, record.PieceSize, ct).ConfigureAwait(false);
                    var remote = await reuse.SeedFromAsync(final, staged, size, record.PieceSize, record.PieceCount, ct).ConfigureAwait(false);
                    if (remote != null)
                    {
                        var same = ChangedBlocks.MarkSame(record, local, remote);
                        run.ReusedBlocks = same;
                        record.Save();
                    }
                }
            }
            catch
            {
                LeaveGate(key, gate, held: true);
                throw;
            }
        }
        else staged = RemotePath.Combine(RemotePath.Folder(final), $".vx-{Guid.NewGuid():N}.part");
        var keepStaged = false;
        bool Keep(Exception ex)
        {
            /* A paused or dropped upload keeps its pieces; a refused one or a damaged copy starts clean next time. */
            keepStaged = record != null && !IsPermanent(ex) && !ex.Message.StartsWith("Verification failed", StringComparison.Ordinal)
                         && !ex.Message.StartsWith("Size mismatch", StringComparison.Ordinal);
            return false;
        }
        try
        {
            /* Inside the try: if the change handler throws (the window closing), the gate is still released. */
            Step(DeliveryStep.Stage, "Uploading under a temporary name");
            var progress = new Progress<long>(b => { run.BytesSent = b; changed?.Invoke(); });
            if (record != null)
            {
                var resume = record.Done.Count > 0 && (record.Token != null || await target.ExistsAsync(staged, ct).ConfigureAwait(false));
                if (!resume)
                {
                    /* An upload the server started for us but that sent nothing yet is ended, not left open (S3 bills open uploads). */
                    if (record.Token != null)
                    {
                        try { await parallel!.AbortAsync(staged, record, CancellationToken.None).ConfigureAwait(false); }
                        catch (Exception) { }
                    }
                    record.Done.Clear(); record.PieceSha256.Clear(); record.Token = null;
                }
                await parallel!.BeginAsync(staged, size, record, resume, ct).ConfigureAwait(false);
                record.Save();
                run.Parallel = new UploadProgress
                {
                    Pieces = record.PieceCount, PieceSize = record.PieceSize, Size = size,
                    Fill = new float[record.PieceCount], Owner = new int[record.PieceCount],
                };
                Step(DeliveryStep.Stage, resume
                    ? $"Sending the {record.PieceCount - record.Done.Count} missing pieces under a temporary name"
                    : $"Uploading in {record.PieceCount} pieces under a temporary name");
                await ParallelUploader.RunAsync(parallel, localPath, staged, record, run.Parallel, progress, parallel.UploadLimiter, ct).ConfigureAwait(false);
                await parallel.FinishAsync(staged, record, ct).ConfigureAwait(false);
                /* The pieces were hashed as they were read. If the file on this PC changed while it was sent, they no
                   longer add up to the SHA-256 it was checked against: read it once more and refuse to publish then. */
                Step(DeliveryStep.VerifyRemote, "Checking the file here didn't change while it was sent");
                await using (var again = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
                {
                    var now = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(again, ct).ConfigureAwait(false));
                    if (!now.Equals(localSha256, StringComparison.OrdinalIgnoreCase)) throw ChangedHere();
                }
            }
            else await target.UploadAsync(localPath, staged, progress, ct).ConfigureAwait(false);

            Step(DeliveryStep.VerifyRemote, "Verifying the copy at the destination");
            var remoteSize = await target.RemoteSizeAsync(staged, ct).ConfigureAwait(false);
            /* A destination that cannot report a size is not a mismatch: the hash check decides. */
            if (remoteSize is { } got && got != size) throw new IOException($"Size mismatch at destination ({got:N0} vs {size:N0} bytes).");
            if (remoteSize != null) run.Check = RemoteCheckLevel.SizeOnly;
            if (deviceCheck != null)
            {
                /* The device's own command, over SSH: the answer is untrusted text, only a hex run of the right length counts. */
                Step(DeliveryStep.VerifyRemote, "Checking on the device with its own command");
                var kind = run.Destination.DeviceCheckHash;
                var local = localSha256.ToLowerInvariant();
                if (kind != DeviceHash.Sha256)
                {
                    /* The device's hash is of another kind: it is compared with the file as it is now, so the file now
                       must still be the one checked (its SHA-256), or a file changed since would be called Verified. */
                    var (shaNow, deviceNow) = await DeviceCheck.LocalAsync(localPath, kind, ct).ConfigureAwait(false);
                    if (!shaNow.Equals(localSha256, StringComparison.OrdinalIgnoreCase)) throw ChangedHere();
                    local = deviceNow;
                }
                var answer = await deviceCheck.RunCheckAsync(DeviceCheck.Command(run.Destination.DeviceCheckCommand!, staged), ct).ConfigureAwait(false);
                var remote = DeviceCheck.Extract(answer, kind, staged)
                    ?? throw new PermanentDeliveryException($"{run.Destination.Name}'s check command gave no {kind.ToString().ToUpperInvariant()} hash.");
                if (remote != local) throw new IOException("Verification failed at the destination: hashes differ.");
                run.Check = RemoteCheckLevel.Verified;
            }
            else if (caps.HashMethod != RemoteHashMethod.None)
            {
                var remoteHash = await target.RemoteSha256Async(staged, ct).ConfigureAwait(false);
                if (remoteHash == null && run.Destination.MinimumCheck == RemoteCheckLevel.Verified)
                    throw new PermanentDeliveryException($"{run.Destination.Name} could not compute a SHA-256, and this server requires Verified.");
                if (remoteHash != null)
                {
                    if (!string.Equals(remoteHash, localSha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Verification failed at the destination: hashes differ.");
                    run.Check = RemoteCheckLevel.Verified;
                }
            }
            if (run.Check < run.Destination.MinimumCheck)
                throw new InvalidOperationException("Below the minimum check level for this destination.");
            /* Only a size check, and sent in one stream (the pieces path read it again already): the file here must still
               be the one checked, or the records would name a SHA-256 the server never got. */
            if (record == null && run.Check < RemoteCheckLevel.Verified)
            {
                Step(DeliveryStep.VerifyRemote, "Checking the file here didn't change while it was sent");
                if (!(await DeviceCheck.LocalAsync(localPath, DeviceHash.Sha256, ct).ConfigureAwait(false)).Sha256.Equals(localSha256, StringComparison.OrdinalIgnoreCase))
                    throw ChangedHere();
            }

            /* One at a time for this name on this server, from the backup until the file is in place: two transfers side by side
               would back up the same old file, or move each other's aside, and one of the versions would be lost. */
            var placeKey = $"place\n{run.Destination.KeyHost}:{run.Destination.Port}\n{final}";
            var place = EnterGate(placeKey);
            var placeHeld = false;
            var modeKept = true;
            try
            {
                await place.Lock.WaitAsync(ct).ConfigureAwait(false);
                placeHeld = true;
                if (!run.PublishTried && (run.KeepBackup ?? run.Destination.KeepBackup) && await target.ExistsAsync(final, ct).ConfigureAwait(false))
                {
                    Step(DeliveryStep.Backup, "Keeping a copy of the current file");
                    /* Milliseconds plus a short random part: two backups in the same second never collide. */
                    var backup = $"{final}.bak-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..4]}";
                    await target.CopyAsync(final, backup, ct).ConfigureAwait(false);
                    run.BackupPath = backup;
                }

                Step(DeliveryStep.Publish, "Putting the new file in place");
                if (target is IRemotePermissions perms) modeKept = await KeepModeAsync(perms, final, staged, ct).ConfigureAwait(false);
                run.PublishTried = true;
                run.Publishing?.Invoke();
                run.AtomicPublish = await target.PublishAsync(staged, final, ct).ConfigureAwait(false);
            }
            finally { LeaveGate(placeKey, place, placeHeld); }
            staged = null!;
            record?.Delete();
            if (run.RunAfterCommand && !string.IsNullOrWhiteSpace(run.Destination.AfterCommand))
            {
                /* Only now: the file is verified and in place. A failing command doesn't undo the delivery; it's reported. */
                Step(DeliveryStep.Publish, "Running the after-delivery command");
                /* The file is already verified and in place: whatever happens to the command (refused, dropped,
                   paused) is its own result, never a reason to send the file again or call the delivery failed. */
                try { run.AfterOutput = await AfterDelivery.RunAsync(target, run.Destination.AfterCommand!, final, ct).ConfigureAwait(false); }
                catch (Exception ex) { run.AfterOutput = (ex is OperationCanceledException ? "Not finished: paused while it ran" : "Didn't run: " + Describe(ex)); }
            }
            /* "Verified" only when a hash proved it. */
            Step(DeliveryStep.Done, (run.Check switch
            {
                RemoteCheckLevel.Verified => "Delivered and verified",
                RemoteCheckLevel.SizeOnly => "Delivered, only its size was checked",
                _ => "Delivered, not checked",
            }) + (run.AtomicPublish ? "" : " (non-atomic publish)") + (modeKept ? "" : " · the old file's permissions couldn't be kept"));
            return caps with { FreeBytes = caps.FreeBytes - size };
        }
        catch (Exception ex) when (Keep(ex))
        {
            throw;
        }
        finally
        {
            if (staged != null && !keepStaged)
            {
                if (record != null)
                {
                    try { await parallel!.AbortAsync(staged, record, CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
                    record.Delete();
                }
                try { await target.DeleteAsync(staged, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception)
                {
                    /* A pause closes the connection under the upload: the leftover is removed over a fresh one (30 s at most). */
                    try
                    {
                        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        await using var fresh = _targetFactory(run.Destination);
                        await fresh.PreflightAsync(0, limit.Token).ConfigureAwait(false);
                        await fresh.DeleteAsync(staged, limit.Token).ConfigureAwait(false);
                    }
                    catch (Exception) { }
                }
            }
            if (gate != null) LeaveGate(key, gate, held: true);
        }
    }
}

/// <summary>CSV (url,sha256,destinations,recipe) or JSON list of URLs, expected hashes, destinations and recipes, imported as jobs.</summary>
public static class ManifestParser
{
    public sealed record Entry(Uri Url, string? Sha256, IReadOnlyList<string> Destinations, string? Recipe = null);

    /// <summary>Bounds for an imported list, so a huge or hostile file cannot exhaust memory.</summary>
    public const long MaxFileBytes = 5_000_000;
    public const int MaxEntries = 10_000;

    /// <param name="skipped">Receives one short line per entry that was not imported, with its reason.</param>
    public static IReadOnlyList<Entry> Parse(string path, List<string>? skipped = null)
    {
        if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException($"The list is larger than {MaxFileBytes / 1_000_000} MB.");
        return Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)
            ? ParseJson(File.ReadAllText(path), skipped)
            : ParseCsv(File.ReadAllLines(path), skipped);
    }

    /// <summary>One entry, or the reason it is refused. Only http(s) links; a hash must be a real SHA-256.</summary>
    private static Entry? Check(string? url, string? sha, IReadOnlyList<string> dests, string? recipe, out string? problem)
    {
        problem = null;
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)) { problem = "not a web address"; return null; }
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) { problem = "only http and https links can be downloaded"; return null; }
        string? hash = null;
        /* A hash that is present but malformed is an error, never silently dropped: the person
           expects that file to be checked. */
        if (!string.IsNullOrWhiteSpace(sha) && !Sha256Text.TryParse(sha, out hash!)) { problem = "the SHA-256 is not 64 hex characters"; return null; }
        return new Entry(uri, string.IsNullOrEmpty(hash) ? null : hash, dests, string.IsNullOrWhiteSpace(recipe) ? null : recipe.Trim());
    }

    public static IReadOnlyList<Entry> ParseCsv(IEnumerable<string> lines, List<string>? skipped = null)
    {
        var result = new List<Entry>();
        var number = 0;
        foreach (var raw in lines)
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("url,", StringComparison.OrdinalIgnoreCase)) continue;
            var cols = SplitCsv(line);
            var dests = cols.Count > 2 ? cols[2].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Array.Empty<string>();
            if (Check(cols[0], cols.Count > 1 ? cols[1] : null, dests, cols.Count > 3 ? cols[3] : null, out var problem) is { } entry) result.Add(entry);
            else skipped?.Add($"Line {number}: {problem}");
            if (result.Count > MaxEntries) throw new InvalidDataException($"The list has more than {MaxEntries} entries.");
        }
        return result;
    }

    /// <summary>CSV fields; a field in double quotes may contain commas ("" is a quote).</summary>
    private static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else current.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(current.ToString().Trim()); current.Clear(); }
            else current.Append(c);
        }
        fields.Add(current.ToString().Trim());
        return fields;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, MaxDepth = 8 };

    private sealed class JsonEntry
    {
        public string? Url { get; set; }
        public string? Sha256 { get; set; }
        public List<string>? Destinations { get; set; }
        public string? Recipe { get; set; }
    }

    public static IReadOnlyList<Entry> ParseJson(string json, List<string>? skipped = null)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
            throw new InvalidDataException($"The list is larger than {MaxFileBytes / 1_000_000} MB.");
        List<JsonEntry> items;
        try { items = JsonSerializer.Deserialize<List<JsonEntry>>(json, JsonOptions) ?? new(); }
        catch (JsonException ex) { throw new InvalidDataException($"The list is not valid JSON ({ex.Message}).", ex); }
        if (items.Count > MaxEntries) throw new InvalidDataException($"The list has more than {MaxEntries} entries.");
        var result = new List<Entry>();
        for (var i = 0; i < items.Count; i++)
        {
            if (Check(items[i].Url, items[i].Sha256, (IReadOnlyList<string>?)items[i].Destinations ?? Array.Empty<string>(), items[i].Recipe, out var problem) is { } entry)
                result.Add(entry);
            else skipped?.Add($"Entry {i + 1}: {problem}");
        }
        return result;
    }
}

/// <summary>Bounds on what a remote server can make VeraXfer hold in memory.</summary>
public static class RemoteLimits
{
    public const int MaxListing = 10_000;
}

/// <summary>A SHA-256 as text from an untrusted source (a server's reply, a sidecar file).</summary>
public static class Sha256Text
{
    /// <summary>True only for exactly 64 hexadecimal characters; the result is lower-case.</summary>
    public static bool TryParse(string? text, out string hex)
    {
        hex = "";
        var t = text?.Trim();
        if (t is not { Length: 64 } || !t.All(Uri.IsHexDigit)) return false;
        hex = t.ToLowerInvariant();
        return true;
    }
}
