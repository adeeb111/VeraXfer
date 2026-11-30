using System.Text.Json;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;

namespace Veraxfer.Engine.Delivery;

public enum DeliveryProtocol { Sftp, Scp, Ftp, Ftps }
/// <summary>Agent: keys stay in the Windows OpenSSH agent (or Pageant); VeraXfer never reads them.</summary>
public enum AuthMethod { Password, PrivateKey, Agent }
public enum DeliveryStep { Waiting, Preflight, SkipIfPresent, Stage, VerifyRemote, Backup, Publish, Done, Failed }
public enum RemoteHashMethod { None, SshExecSha256, FtpHashCommand, ReadBackCompare }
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

    public string SecretKey => $"dest:{Name}";
    public string JumpSecretKey => $"jump:{Name}";
    public override string ToString() => $"{Name} ({Protocol.ToString().ToUpperInvariant()} {Username}@{Host})";
}

/// <summary>What a destination can actually do, discovered at preflight, never assumed.</summary>
public sealed record DestinationCapabilities(
    bool Resume,
    RemoteHashMethod HashMethod,
    bool AtomicReplace,
    long? FreeBytes,
    string HostKeyFingerprint);

public sealed record RemoteEntry(string Name, string FullPath, bool IsDirectory, long Size, DateTime Modified);

public interface ISecretStore
{
    string? Get(string key);
    void Set(string key, string? value);
    /// <summary>Get the secret, asking the person if it is not known. Null when nobody can answer.</summary>
    string? Obtain(string key, string prompt) => Get(key);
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

    public bool IsSaved(string key) => _saved.Get(key) != null;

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
    public string? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;
    public void Set(string key, string? value) { if (value == null) _values.Remove(key); else _values[key] = value; }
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
        _keys = JsonFile.LoadOr(_path, () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Returns true when the connection may continue.</summary>
    public bool Check(string host, int port, string fingerprint)
    {
        var id = $"{host}:{port}";
        lock (_lock)
        {
            if (_keys.TryGetValue(id, out var known)) return string.Equals(known, fingerprint, StringComparison.Ordinal);
        }
        if (ApproveNewHost?.Invoke(id, fingerprint) != true) return false;
        lock (_lock)
        {
            _keys[id] = fingerprint;
            JsonFile.Save(_path, _keys);
        }
        return true;
    }

    public void Forget(string host, int port)
    {
        lock (_lock) { _keys.Remove($"{host}:{port}"); JsonFile.Save(_path, _keys); }
    }
}

public sealed class HostKeyRejectedException : Exception
{
    public HostKeyRejectedException(string host)
        : base($"The server key for {host} is unknown or has changed. The connection was stopped.") { }
}

public interface IDeliveryTarget : IAsyncDisposable
{
    DestinationProfile Profile { get; }
    bool Encrypted { get; }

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

    Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct);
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
    public DeliveryStep Step { get; set; } = DeliveryStep.Waiting;
    public string Message { get; set; } = "";
    public RemoteCheckLevel Check { get; set; }
    public bool AtomicPublish { get; set; }
    public string? RemotePath { get; set; }
    public string? BackupPath { get; set; }
    public int Attempts { get; set; }
    public long BytesSent { get; set; }
    public bool Skipped { get; set; }
    /// <summary>When this delivery last finished (delivered, skipped or failed).</summary>
    public DateTime? FinishedAt { get; set; }
    public bool Succeeded => Step == DeliveryStep.Done;
}

/// <summary>
/// Transactional delivery: preflight, skip if already there, stage under a temporary name,
/// verify at the destination, keep a backup, publish, record. The original file stays at
/// its name the whole time, so an interruption never leaves the destination without one.
/// </summary>
public sealed class DeliveryCoordinator
{
    private readonly Func<DestinationProfile, IDeliveryTarget> _targetFactory;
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
        var size = new FileInfo(localPath).Length;
        var name = Path.GetFileName(localPath);
        if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unverified .part files are never delivered.");
        var final = RemotePath.Combine(run.Destination.RemoteFolder, name);
        run.RemotePath = final;

        while (true)
        {
            run.Attempts++;
            try
            {
                await DeliverOnceAsync(run, localPath, localSha256, size, final, changed, ct, dryRun).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (IsPermanent(ex) || run.Attempts >= MaxAttempts || ct.IsCancellationRequested)
            {
                run.Step = DeliveryStep.Failed;
                run.Message = Describe(ex);
                changed?.Invoke();
                return;
            }
            catch (Exception ex)
            {
                run.Message = $"Retrying ({Describe(ex)})";
                changed?.Invoke();
                await Task.Delay(TimeSpan.FromSeconds(2 * run.Attempts), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The message plus its root cause, so "see InnerException" never reaches the user.</summary>
    public static string Describe(Exception ex)
    {
        var root = ex.GetBaseException();
        return root == ex || ex.Message.Contains(root.Message) ? ex.Message : $"{ex.Message.Replace(" See InnerException for more info.", "")} ({root.Message})";
    }

    private static bool IsPermanent(Exception ex) =>
        ex is HostKeyRejectedException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
        || ex.GetType().Name.Contains("Authentication", StringComparison.Ordinal)
        || ex.GetType().Name.Contains("Permission", StringComparison.Ordinal);

    private async Task DeliverOnceAsync(DeliveryRun run, string localPath, string localSha256, long size, string final,
        Action? changed, CancellationToken ct, bool dryRun)
    {
        await using var target = _targetFactory(run.Destination);
        void Step(DeliveryStep s, string msg) { run.Step = s; run.Message = msg; changed?.Invoke(); }

        Step(DeliveryStep.Preflight, "Checking connection, login, permissions and free space");
        var caps = await target.PreflightAsync(size, ct).ConfigureAwait(false);
        if (caps.FreeBytes is { } free && free < size)
            throw new InvalidOperationException($"Not enough space at {run.Destination.Name}: {free / 1_048_576:N0} MB free.");
        var possible = caps.HashMethod != RemoteHashMethod.None ? RemoteCheckLevel.Verified : RemoteCheckLevel.SizeOnly;
        if (possible < run.Destination.MinimumCheck)
            throw new InvalidOperationException($"{run.Destination.Name} cannot reach the minimum check ({run.Destination.MinimumCheck}).");

        if (dryRun)
        {
            Step(DeliveryStep.Done, $"Dry run passed · {(caps.AtomicReplace ? "atomic publish" : "non-atomic publish")} · " +
                                    $"{(caps.HashMethod == RemoteHashMethod.None ? "size check only" : "hash check")}");
            return;
        }

        Step(DeliveryStep.SkipIfPresent, "Checking whether the same file is already there");
        if (caps.HashMethod != RemoteHashMethod.ReadBackCompare && await target.ExistsAsync(final, ct).ConfigureAwait(false))
        {
            var existing = await target.RemoteSha256Async(final, ct).ConfigureAwait(false);
            if (string.Equals(existing, localSha256, StringComparison.OrdinalIgnoreCase))
            {
                run.Skipped = true;
                run.Check = RemoteCheckLevel.Verified;
                Step(DeliveryStep.Done, "Already there with the same hash — skipped");
                return;
            }
        }

        var staged = RemotePath.Combine(RemotePath.Folder(final), $".vx-{Guid.NewGuid():N}.part");
        Step(DeliveryStep.Stage, "Uploading under a temporary name");
        try
        {
            var progress = new Progress<long>(b => { run.BytesSent = b; changed?.Invoke(); });
            await target.UploadAsync(localPath, staged, progress, ct).ConfigureAwait(false);

            Step(DeliveryStep.VerifyRemote, "Verifying the copy at the destination");
            var remoteSize = await target.RemoteSizeAsync(staged, ct).ConfigureAwait(false);
            if (remoteSize != size) throw new IOException($"Size mismatch at destination ({remoteSize} vs {size}).");
            run.Check = RemoteCheckLevel.SizeOnly;
            if (caps.HashMethod != RemoteHashMethod.None)
            {
                var remoteHash = await target.RemoteSha256Async(staged, ct).ConfigureAwait(false);
                if (remoteHash == null && run.Destination.MinimumCheck == RemoteCheckLevel.Verified)
                    throw new IOException("The destination could not hash the file.");
                if (remoteHash != null)
                {
                    if (!string.Equals(remoteHash, localSha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Verification failed at the destination: hashes differ.");
                    run.Check = RemoteCheckLevel.Verified;
                }
            }
            if (run.Check < run.Destination.MinimumCheck)
                throw new InvalidOperationException("Below the minimum check level for this destination.");

            if (run.Destination.KeepBackup && await target.ExistsAsync(final, ct).ConfigureAwait(false))
            {
                Step(DeliveryStep.Backup, "Keeping a copy of the current file");
                var backup = $"{final}.bak-{DateTime.Now:yyyyMMdd-HHmmss}";
                await target.CopyAsync(final, backup, ct).ConfigureAwait(false);
                run.BackupPath = backup;
            }

            Step(DeliveryStep.Publish, "Putting the new file in place");
            run.AtomicPublish = await target.PublishAsync(staged, final, ct).ConfigureAwait(false);
            staged = null!;
            Step(DeliveryStep.Done, run.AtomicPublish ? "Delivered and verified" : "Delivered (non-atomic publish)");
        }
        finally
        {
            if (staged != null)
            {
                try { await target.DeleteAsync(staged, CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
            }
        }
    }
}

/// <summary>CSV or JSON list of URLs, expected hashes and destinations, imported as jobs.</summary>
public static class ManifestParser
{
    public sealed record Entry(Uri Url, string? Sha256, IReadOnlyList<string> Destinations);

    /// <summary>Bounds for an imported list, so a huge or hostile file cannot exhaust memory.</summary>
    public const long MaxFileBytes = 5_000_000;
    public const int MaxEntries = 10_000;

    public static IReadOnlyList<Entry> Parse(string path)
    {
        if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException($"The list is larger than {MaxFileBytes / 1_000_000} MB.");
        return Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)
            ? ParseJson(File.ReadAllText(path))
            : ParseCsv(File.ReadAllLines(path));
    }

    public static IReadOnlyList<Entry> ParseCsv(IEnumerable<string> lines)
    {
        var result = new List<Entry>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("url,", StringComparison.OrdinalIgnoreCase)) continue;
            var cols = line.Split(',');
            if (!Uri.TryCreate(cols[0].Trim(), UriKind.Absolute, out var uri)) continue;
            var sha = cols.Length > 1 && Sha256Text.TryParse(cols[1], out var h) ? h : null;
            var dests = cols.Length > 2 ? cols[2].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Array.Empty<string>();
            result.Add(new Entry(uri, sha, dests));
            if (result.Count > MaxEntries) throw new InvalidDataException($"The list has more than {MaxEntries} entries.");
        }
        return result;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, MaxDepth = 8 };

    private sealed class JsonEntry
    {
        public string? Url { get; set; }
        public string? Sha256 { get; set; }
        public List<string>? Destinations { get; set; }
    }

    public static IReadOnlyList<Entry> ParseJson(string json)
    {
        if (json.Length > MaxFileBytes) throw new InvalidDataException($"The list is larger than {MaxFileBytes / 1_000_000} MB.");
        var items = JsonSerializer.Deserialize<List<JsonEntry>>(json, JsonOptions) ?? new();
        if (items.Count > MaxEntries) throw new InvalidDataException($"The list has more than {MaxEntries} entries.");
        return items.Where(i => Uri.TryCreate(i.Url, UriKind.Absolute, out _))
            .Select(i => new Entry(new Uri(i.Url!), Sha256Text.TryParse(i.Sha256, out var h) ? h : null, (IReadOnlyList<string>?)i.Destinations ?? Array.Empty<string>()))
            .ToList();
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
