using System.Text.Json;
using System.Text.Json.Serialization;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.Engine.Store;

public static class AppPaths
{
    public static string Root
    {
        get
        {
            var overrideDir = Environment.GetEnvironmentVariable("VERAXFER_DATA");
            var dir = !string.IsNullOrEmpty(overrideDir)
                ? overrideDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "VeraXfer");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string Settings => Path.Combine(Root, "settings.json");
    public static string History => Path.Combine(Root, "history.json");
    public static string KnownHosts => Path.Combine(Root, "known_hosts.json");
    public static string Secrets => Path.Combine(Root, "secrets.bin");
    public static string SigningKey => Path.Combine(Root, "signing.key");
    public static string CrashLog => Path.Combine(Root, "crash.log");

    /// <summary>The Downloads folder Windows reports (it may be redirected by policy), else the usual one.</summary>
    public static string DefaultDownloads =>
        KnownDownloads() ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>Linux desktops keep the folder's place, which can have another name or language, in user-dirs.dirs.</summary>
    private static string? DesktopDownloads()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "user-dirs.dirs");
            const string key = "XDG_DOWNLOAD_DIR=";
            if (!File.Exists(file) || File.ReadLines(file).FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal)) is not { } line) return null;
            var path = line[key.Length..].Trim().Trim('"').Replace("$HOME", home, StringComparison.Ordinal);
            /* The home folder itself means: this desktop has none. */
            return Path.IsPathRooted(path) && Path.TrimEndingDirectorySeparator(path) != home ? Path.TrimEndingDirectorySeparator(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? KnownDownloads()
    {
        if (!OperatingSystem.IsWindows()) return DesktopDownloads();
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        try
        {
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var p) != 0) return null;
            try { return System.Runtime.InteropServices.Marshal.PtrToStringUni(p); }
            finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(p); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
}

internal static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// Loads a file. A damaged file is never silently replaced: it is kept as .broken-&lt;time&gt;,
    /// the last good copy (.bak, kept by every save) is used instead, and a notice is queued
    /// for the app to show once.
    /// </summary>
    public static T LoadOr<T>(string path, Func<T> fallback)
    {
        if (!File.Exists(path) && !BackAgain(path)) return LastGood<T>(path) is { } last ? last : fallback();
        try
        {
            return JsonSerializer.Deserialize<T>(ReadWithRetry(path), Options) ?? fallback();
        }
        catch (JsonException)
        {
            var kept = path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            try { File.Move(path, kept); } catch (IOException) { kept = path; } catch (UnauthorizedAccessException) { kept = path; }
            /* Couldn't be moved aside: a save would turn the damaged file into the .bak, over the last good copy. */
            if (kept == path) HoldBack(path);
            var backup = path + ".bak";
            try
            {
                if (File.Exists(backup) && JsonSerializer.Deserialize<T>(File.ReadAllText(backup), Options) is { } good)
                {
                    StoreNotices.Add($"{Path.GetFileName(path)} was damaged. The last good copy was restored; the damaged file is kept as {Path.GetFileName(kept)}.");
                    return good;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
            StoreNotices.Add($"{Path.GetFileName(path)} was damaged and no good copy exists, so it starts empty. The damaged file is kept as {Path.GetFileName(kept)}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            /* The file is there but locked (antivirus, a sync client, another copy of VeraXfer).
               Its content is unknown, so nothing may be written over it until the next start. */
            HoldBack(path);
            StoreNotices.Add($"{Path.GetFileName(path)} could not be read ({ex.Message}). It is left as it is, and changes to it are not saved until VeraXfer starts again.");
        }
        return fallback();
    }

    /// <summary>A save by another VeraXfer process swaps the files, and for a moment only the .bak is there: a short wait, then the answer.</summary>
    private static bool BackAgain(string path)
    {
        for (var i = 0; i < 5 && File.Exists(path + ".bak"); i++)
        {
            if (File.Exists(path)) return true;
            Thread.Sleep(100);
        }
        return File.Exists(path);
    }

    /// <summary>The file is gone but its .bak isn't: a save was cut off half-way (a power cut, a virus scanner), so the copy is used and said.</summary>
    private static T? LastGood<T>(string path)
    {
        try
        {
            if (!File.Exists(path + ".bak") || JsonSerializer.Deserialize<T>(ReadWithRetry(path + ".bak"), Options) is not { } good) return default;
            StoreNotices.Add($"{Path.GetFileName(path)} was missing. The last good copy was restored; the newest change may not be in it.");
            return good;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return default; }
    }

    /// <summary>Files that could not be read at load time: never overwritten by this run.</summary>
    private static readonly HashSet<string> Unreadable = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Nothing is written over this file until the next start.</summary>
    internal static void HoldBack(string path)
    {
        lock (Unreadable) Unreadable.Add(Path.GetFullPath(path));
    }

    public static bool IsHeldBack(string path)
    {
        lock (Unreadable) return Unreadable.Contains(Path.GetFullPath(path));
    }

    /// <summary>A short wait for a file another program has open for a moment.</summary>
    private static string ReadWithRetry(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (IOException) when (attempt < 5 && File.Exists(path)) { Thread.Sleep(200); }
        }
    }

    /// <summary>
    /// Atomic write that keeps the previous good copy as .bak. Skipped for a file that could not be read: false then,
    /// so a caller never claims a write that did not happen.
    /// </summary>
    public static bool Save<T>(string path, T value)
    {
        if (IsHeldBack(path)) return false;
        SafeFile.WriteAtomic(path, fs => JsonSerializer.Serialize(fs, value, Options), keepBackup: true);
        return true;
    }

    /// <summary>The file as it is on disk now, or null when missing, unreadable or damaged. Never queues a notice.</summary>
    public static T? ReadQuiet<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(ReadWithRetry(path), Options) : null; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static FileStream LockFile(string path)
    {
        for (var waited = 0; ; waited++)
        {
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1); }
            catch (IOException) when (waited < 100) { Thread.Sleep(100); }
        }
    }

    /// <summary>
    /// One writer at a time for this file across every VeraXfer process of this user (the window and veraxfer commands),
    /// so a read-change-write by one never drops what the other just wrote.
    /// </summary>
    public static T Exclusive<T>(string path, Func<T> body)
    {
        if (!OperatingSystem.IsWindows())
        {
            /* A named mutex there needs a home folder that can be written to, which a service often doesn't have. */
            using var held = LockFile(path);
            return body();
        }
        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())))[..24];
        using var m = new Mutex(false, @"Local\VeraXfer.store." + id);
        var owned = false;
        try
        {
            try { owned = m.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { owned = true; }
            /* Never written without the lock: that is the lost update the lock is there to prevent. */
            if (!owned) throw new IOException($"{Path.GetFileName(path)} is busy in another VeraXfer window or command; try again.");
            return body();
        }
        finally { if (owned) m.ReleaseMutex(); }
    }
}

/// <summary>Messages about damaged or unreadable data files, shown once by the app.</summary>
public static class StoreNotices
{
    private static readonly List<string> Pending = new();
    public static void Add(string message) { lock (Pending) Pending.Add(message); }
    public static IReadOnlyList<string> Take()
    {
        lock (Pending) { var all = Pending.ToList(); Pending.Clear(); return all; }
    }
}

/// <summary>Writes that are never half-done and never follow a planted link.</summary>
public static class SafeFile
{
    public static void WriteAtomic(string path, Action<Stream> write, bool keepBackup = false)
    {
        /* A fresh, unpredictable temp name created with CreateNew: a link planted at a known
           name cannot redirect this write anywhere else. */
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(fs);
                fs.Flush(flushToDisk: true);
            }
            if (keepBackup && File.Exists(path)) File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
            else File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public static void WriteAllBytesAtomic(string path, byte[] bytes, bool keepBackup = false) =>
        WriteAtomic(path, fs => fs.Write(bytes), keepBackup);
}

public sealed class WindowPlacement
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Maximized { get; set; }
    public string? Section { get; set; }
    /// <summary>The details beside the transfers were closed.</summary>
    public bool DetailsClosed { get; set; }
}

public sealed class Settings
{
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)] public HashSet<string> MeteredAllowed { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>"Leave X Mbps free": total download speed cap in megabits per second; null = no cap.</summary>
    public double? SpeedLimitMbps { get; set; }
    /// <summary>Same for uploads (deliveries to servers), all destinations together; null = no cap.</summary>
    public double? UploadLimitMbps { get; set; }
    /// <summary>Download limit per link (by link id), on top of the overall limit.</summary>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)] public Dictionary<string, double> LinkLimitsMbps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Web proxy: System (Windows settings, the default), None, or Manual with ProxyAddress.</summary>
    public Links.ProxyMode Proxy { get; set; } = Links.ProxyMode.System;
    public string? ProxyAddress { get; set; }
    /// <summary>Where the window was last time (restored only if it still fits a screen).</summary>
    public WindowPlacement? Window { get; set; }
    /// <summary>Show speeds in megabits (Mbps, how internet plans are sold) instead of megabytes (MB/s, how files are sized).</summary>
    public bool SpeedInBits { get; set; }
    public bool WatchClipboard { get; set; } = true;
    public bool AutoFindHashes { get; set; } = true;
    public int MaxConcurrentJobs { get; set; } = 3;
    public string DefaultFolder { get; set; } = AppPaths.DefaultDownloads;
    public List<DestinationProfile> Destinations { get; set; } = new();
    /// <summary>When a cable is plugged in, don't use Wi-Fi or mobile links.</summary>
    public bool PreferWired { get; set; }
    /// <summary>Slow down while other programs use the network, speed back up when they stop.</summary>
    public bool PoliteNetwork { get; set; }
    /// <summary>Pause transfers while the PC runs on battery; continue them on power.</summary>
    public bool PauseOnBattery { get; set; }
    /// <summary>Retry a download that stopped because the network went away, once it is back.</summary>
    public bool ResumeWhenOnline { get; set; } = true;
    /// <summary>Scheduled hours (e.g. 01:00-07:00, may cross midnight); null = not set. Only transfers marked to wait use them.</summary>
    public TimeSpan? ScheduleFrom { get; set; }
    public TimeSpan? ScheduleTo { get; set; }

    /// <summary>Whether a moment falls inside the scheduled hours (always true when none are set).</summary>
    public bool InScheduledHours(DateTime now)
    {
        if (ScheduleFrom is not { } from || ScheduleTo is not { } to || from == to) return true;
        var t = now.TimeOfDay;
        return from < to ? t >= from && t < to : t >= from || t < to;
    }

    [JsonIgnore]
    public string ScheduleText => ScheduleFrom is { } f && ScheduleTo is { } t ? $"{f:hh\\:mm}–{t:hh\\:mm}" : "";

    public List<Recipe> Recipes { get; set; } = new();
    /// <summary>Certificate calendar: folders and sites to watch, and reminders already shown.</summary>
    public Verify.CertificateWatch Certificates { get; set; } = new();
    /// <summary>Online checks for downloaded files (run only on Start). Keys live in the encrypted store.</summary>
    public Verify.OnlineCheckSettings OnlineChecks { get; set; } = new();
    /// <summary>Sites (scheme://host:port) you allowed to use your Windows sign-in.</summary>
    public List<string> WindowsSignInSites { get; set; } = new();
    /// <summary>Sites with a sign-in you chose to remember (the sign-in itself is in the encrypted store).</summary>
    public List<string> RememberedSignInSites { get; set; } = new();
    /// <summary>Default recipe per category (Documents, Software, Archives, Media, Other), by recipe name.</summary>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)] public Dictionary<string, string> CategoryRecipes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Finished transfers leave the Transfers list after this many hours (History keeps them); null = never.</summary>
    public int? ClearFinishedAfterHours { get; set; } = 24;
    /// <summary>Recipe for downloads sent from the browser; null = none.</summary>
    public string? BrowserRecipe { get; set; }
    /// <summary>Named sets of servers to send one file to.</summary>
    public List<Delivery.DeviceGroup> DeviceGroups { get; set; } = new();
    /// <summary>Deployment Studio's last plan (commands, canary, waves), so the next image starts from it.</summary>
    public Delivery.DeploymentPlan? LastDeployment { get; set; }
    /// <summary>Config backups: a group, the command that prints the config, how often.</summary>
    public List<Delivery.BackupPlan> Backups { get; set; } = new();
    /// <summary>Explorer shows dot-files and hidden files.</summary>
    public bool ShowHiddenFiles { get; set; }
    /// <summary>Folders whose new files are delivered with a recipe.</summary>
    public List<Jobs.WatchFolder> WatchFolders { get; set; } = new();
    /// <summary>Off by default: look for newer releases of downloaded software now and then, and say so (never downloads).</summary>
    public bool WatchReleases { get; set; }
    public int ReleaseCheckDays { get; set; } = 7;
    public DateTime? ReleasesCheckedAt { get; set; }
    /// <summary>"source|new version" already shown, so each new release is mentioned once.</summary>
    public List<string> ReleasesShown { get; set; } = new();
    /// <summary>What AI apps, agents and Ask may do (off until you choose).</summary>
    public Agents.AgentAccess Agents { get; set; } = new();
    /// <summary>Other apps on this PC that Ask may use over MCP (none until the person adds one in Ask).</summary>
    public List<Agents.AskApp> AskApps { get; set; } = new();
    /// <summary>Where Ask's window was left: x, y, width, height (null until it has been closed once).</summary>
    public int[]? AskWindow { get; set; }

    public static Settings Load() => JsonFile.LoadOr(AppPaths.Settings, () => new Settings());
    public void Save() => JsonFile.Save(AppPaths.Settings, this);
}

/// <summary>
/// A named way of handling a download: where it is saved, whether it must match a SHA-256 before
/// it goes anywhere, which servers it is delivered to, and whether replaced files are backed up.
/// </summary>
public sealed class Recipe
{
    public string Name { get; set; } = "";
    /// <summary>Save folder; null = the folder chosen when adding (or the default).</summary>
    public string? Folder { get; set; }
    public bool RequireSha256 { get; set; }
    public List<string> Destinations { get; set; } = new();
    /// <summary>null = each server's own setting.</summary>
    public bool? KeepBackup { get; set; }

    /// <summary>The request with this recipe applied. Destinations add to any already chosen; a hash requirement is never removed.</summary>
    public Download.DownloadRequest ApplyTo(Download.DownloadRequest r) => r with
    {
        OutputFolder = string.IsNullOrWhiteSpace(Folder) ? r.OutputFolder : Folder!,
        DeliverTo = (r.DeliverTo ?? Array.Empty<string>()).Concat(Destinations).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        RequireSha256 = r.RequireSha256 || RequireSha256,
        KeepBackup = KeepBackup ?? r.KeepBackup,
        Recipe = Name,
    };

    public override string ToString() => Name;
}

/// <summary>One moment in a transfer. Kind: Info, Link, Problem, Pause, Done.</summary>
/// <summary>A file's code signature: Valid, Invalid or Unsigned, and who signed it (Windows programs and installers).</summary>
public sealed record SignatureInfo(string Status, string? Subject, string? Issuer, string? Thumbprint)
{
    public override string ToString() => Status switch
    {
        "Valid" => $"Signed by {Subject} (issued by {Issuer})",
        "Invalid" => $"Signature NOT valid (claims {Subject ?? "unknown"})",
        _ => "Not signed",
    };
}

public sealed record TimelineEvent(DateTime At, string Kind, string Text);

/// <summary>Speed at a moment, in bytes per second, with the connections running then.</summary>
public sealed record SpeedPoint(DateTime At, double Bps, int Connections);

public sealed class DeliveryRecord
{
    public string Destination { get; set; } = "";
    public string RemotePath { get; set; } = "";
    public string Outcome { get; set; } = "";
    public string Verification { get; set; } = "";
    public bool AtomicPublish { get; set; }
    public string? BackupPath { get; set; }
    public string? Protocol { get; set; }
    public string? HostKey { get; set; }
    public int Attempts { get; set; }
    public DateTime At { get; set; } = DateTime.Now;
    /// <summary>The after-delivery command and what it printed (first 4 KB), when one ran.</summary>
    public string? AfterCommand { get; set; }
    public string? AfterOutput { get; set; }
    /// <summary>Changed blocks only: blocks already on the server that weren't sent.</summary>
    public int ReusedBlocks { get; set; }
}

/// <summary>One finished job. Receipts are generated from this; tokens are never stored.</summary>
public sealed class TransferRecord
{
    public Guid Id { get; set; }
    public string Source { get; set; } = "";
    public string FileName { get; set; } = "";
    public string? LocalPath { get; set; }
    public long Size { get; set; }
    /// <summary>Bytes actually received, when the transfer did not finish (null when it did).</summary>
    public long? Received { get; set; }
    public DateTime Started { get; set; }
    public DateTime Finished { get; set; }
    public string State { get; set; } = "";
    public string Verification { get; set; } = "";
    public string? HashSource { get; set; }
    public string? Sha256 { get; set; }
    public string? Doctor { get; set; }
    public string? TimeSaved { get; set; }
    public List<string> LinksUsed { get; set; } = new();
    public List<DeliveryRecord> Deliveries { get; set; } = new();
    public string? Error { get; set; }
    public string? Recipe { get; set; }
    /// <summary>What the hash check proves, in words (who the expected hash came from).</summary>
    public string? Proof { get; set; }
    /// <summary>How the file travelled, e.g. "HTTPS → SFTP".</summary>
    public string? Transport { get; set; }
    /// <summary>The file's code signature when it finished, for comparing the next version's signer.</summary>
    public SignatureInfo? Signature { get; set; }
    /// <summary>Time Machine: what happened, in order (kept for the newest records only).</summary>
    public List<TimelineEvent>? Timeline { get; set; }
    /// <summary>Time Machine: speed over time (kept for the newest records only).</summary>
    public List<SpeedPoint>? Speeds { get; set; }

    /// <summary>
    /// A URL safe to write to disk: no user name or password (user:password@host),
    /// no query string and no fragment (signed tokens live there).
    /// </summary>
    public static string Redact(Uri u)
    {
        if (!u.IsAbsoluteUri) return "";
        var b = new UriBuilder(u) { UserName = "", Password = "", Query = "", Fragment = "" };
        return b.Uri.GetLeftPart(UriPartial.Path);
    }
}

public sealed class HistoryStore
{
    private readonly object _lock = new();
    private readonly List<TransferRecord> _records;
    public event EventHandler? Changed;

    public HistoryStore()
    {
        _records = JsonFile.LoadOr(AppPaths.History, () => new List<TransferRecord>());
    }

    public IReadOnlyList<TransferRecord> All
    {
        get { lock (_lock) return _records.OrderByDescending(r => r.Finished).ToList(); }
    }

    /// <summary>How many of the newest records keep their timeline and speed graph.</summary>
    public const int TimelinesKept = 200;

    /// <summary>
    /// One change, applied to History as it is on disk now (inside the lock shared with veraxfer commands), then saved: what another
    /// process added, changed or deleted since this one loaded is kept, and only this change is made on top.
    /// </summary>
    private void Change(Action<List<TransferRecord>> change)
    {
        lock (_lock)
        {
            JsonFile.Exclusive(AppPaths.History, () =>
            {
                var current = JsonFile.ReadQuiet<List<TransferRecord>>(AppPaths.History) ?? _records.ToList();
                /* Records an earlier save couldn't write go in first, so removing them works too. */
                foreach (var late in _pending) Put(current, late);
                change(current);
                Trim(current);
                /* Memory never claims a write that did not happen: it changes only after the save. */
                if (!SaveWithRetry(current))
                    throw new IOException("History could not be read when VeraXfer started, so nothing is written to it until VeraXfer starts again.");
                _pending.Clear();
                _records.Clear();
                _records.AddRange(current);
                return 0;
            });
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static void Trim(List<TransferRecord> records)
    {
        if (records.Count > 5000)
        {
            /* Keep the newest 5,000 by finish time, whatever order the file was in. */
            records.Sort((a, b) => a.Finished.CompareTo(b.Finished));
            records.RemoveRange(0, records.Count - 5000);
        }
        /* Timelines are the bulky part: only the newest ones keep theirs, so History stays quick to load. */
        foreach (var old in records.Where(r => r.Timeline != null || r.Speeds != null)
                     .OrderByDescending(r => r.Finished).Skip(TimelinesKept))
        {
            old.Timeline = null;
            old.Speeds = null;
        }
    }

    /// <summary>Records not written yet because the file was held by another program: the next change writes them too.</summary>
    private readonly List<TransferRecord> _pending = new();

    private static void Put(List<TransferRecord> list, TransferRecord record)
    {
        var i = list.FindIndex(r => r.Id == record.Id);
        if (i >= 0) list[i] = record; else list.Add(record);
    }

    /// <summary>A virus scanner or a backup may hold the file for a moment: tried for about a second.</summary>
    private static bool SaveWithRetry(List<TransferRecord> records)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return JsonFile.Save(AppPaths.History, records); }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }

    public void Upsert(TransferRecord record)
    {
        lock (_lock) Put(_pending, record);
        Change(_ => { });
    }

    /// <summary>One more try for records that couldn't be written; nothing to do when there are none.</summary>
    internal void SavePending()
    {
        lock (_lock) if (_pending.Count == 0) return;
        Change(_ => { });
    }

    /// <summary>Deletes these records from History for good. Files on disk are not touched.</summary>
    public int Remove(IEnumerable<Guid> ids)
    {
        var drop = ids.ToHashSet();
        var removed = 0;
        Change(list => removed = list.RemoveAll(r => drop.Contains(r.Id)));
        return removed;
    }

    /// <summary>Empties History, including what veraxfer commands added since the window loaded. Files on disk are not touched.</summary>
    public int Clear()
    {
        var removed = 0;
        Change(list => { removed = list.Count; list.Clear(); });
        return removed;
    }

    public static string Receipt(TransferRecord r) => JsonSerializer.Serialize(new
    {
        receipt = "VeraXfer transfer receipt",
        r.FileName,
        r.Source,
        outcome = r.State,
        r.Error,
        r.Size,
        r.Received,
        r.Sha256,
        r.Verification,
        r.HashSource,
        r.Proof,
        r.Transport,
        r.Recipe,
        signature = r.Signature?.ToString(),
        started = r.Started,
        finished = r.Finished,
        durationSeconds = Math.Max(0, (int)(r.Finished - r.Started).TotalSeconds),
        /* Named one by one: the command run after a delivery and what it printed can hold secrets, and a receipt is handed to others. */
        deliveries = r.Deliveries.Select(d => new
        {
            d.Destination, d.RemotePath, d.Outcome, d.Verification, d.AtomicPublish, d.BackupPath, d.Protocol, d.HostKey, d.Attempts, d.At, d.ReusedBlocks,
        }).ToList(),
    }, JsonFile.Options);
}
