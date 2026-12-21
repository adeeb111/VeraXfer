using Veraxfer.Engine.Download;

namespace Veraxfer.Engine.Jobs;

/// <summary>A folder VeraXfer watches: each new file that lands there is handled with a recipe.</summary>
public sealed class WatchFolder
{
    public string Folder { get; set; } = "";
    /// <summary>The recipe whose servers each new file is delivered to.</summary>
    public string Recipe { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>Save a signed File Passport for each delivered file into a "passports" folder inside the watched one.</summary>
    public bool Passport { get; set; }

    public override string ToString() => $"{Folder} → {Recipe}";
}

/// <summary>
/// Watches one folder (not its subfolders) for new files. A file is handed on only once it has stopped
/// changing for <see cref="SettleTime"/> and can be opened without anyone else writing to it, so a file
/// still being copied in is never sent half-done. Files already there when watching starts are left alone.
/// Temporary and partial names (browsers, Office, our own) are ignored, as are links.
/// </summary>
public sealed class FolderWatch : IDisposable
{
    public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(3);
    private static readonly string[] TempEndings = { ".part", ".vxstate", ".partial", ".crdownload", ".download", ".tmp", ".temp", ".swp", ".lock", ".passport.json" };

    private readonly string _folder;
    private readonly Action<string> _ready;
    private readonly Func<DateTime> _now;
    private readonly FileSystemWatcher? _watch;
    private readonly Timer? _tick;
    private readonly Dictionary<string, (long Size, DateTime Changed, DateTime SeenAt)> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _done = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="start">False for tests: no watcher or timer; call <see cref="Saw"/> and <see cref="Poll"/> directly.</param>
    public FolderWatch(string folder, Action<string> ready, Func<DateTime>? now = null, bool start = true)
    {
        _folder = Path.GetFullPath(folder);
        _ready = ready;
        _now = now ?? (() => DateTime.UtcNow);
        if (!start) return;
        _watch = new FileSystemWatcher(_folder) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite };
        _watch.Created += (_, e) => Saw(e.FullPath);
        _watch.Changed += (_, e) => Saw(e.FullPath);
        _watch.Renamed += (_, e) => Saw(e.FullPath);
        _watch.EnableRaisingEvents = true;
        /* A timer thread: anything thrown here would end the app. */
        _tick = new Timer(_ => EngineLog.Guard("watching " + _folder, Poll), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public static bool Ignore(string name)
    {
        if (name.Length == 0 || name.StartsWith("~$", StringComparison.Ordinal) || name.StartsWith(".~", StringComparison.Ordinal)) return true;
        if (name.StartsWith(".vx-", StringComparison.Ordinal) || name.StartsWith('.')) return true;
        return TempEndings.Any(t => name.EndsWith(t, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A file was created or written: wait for it to settle.</summary>
    public void Saw(string path)
    {
        var full = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(full), _folder, StringComparison.OrdinalIgnoreCase)) return;
        if (Ignore(Path.GetFileName(full))) return;
        lock (_pending)
        {
            /* Written again after it was sent: it is a new version, so it is sent again once settled. */
            _done.Remove(full);
            _pending[full] = (-1, DateTime.MinValue, _now());
        }
    }

    /// <summary>Hands on every pending file that has stopped changing.</summary>
    public void Poll()
    {
        List<string> ready = new();
        lock (_pending)
        {
            foreach (var path in _pending.Keys.ToList())
            {
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || LocalFiles.IsLink(path)) { _pending.Remove(path); continue; }
                    var (size, changed, seenAt) = _pending[path];
                    if (info.Length != size || info.LastWriteTimeUtc != changed) { _pending[path] = (info.Length, info.LastWriteTimeUtc, _now()); continue; }
                    if (_now() - seenAt < SettleTime || !Closed(path)) continue;
                    _pending.Remove(path);
                    if (_done.Add(path)) ready.Add(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    /* Unreadable now: tried again on the next tick, and the other files still go. */
                }
            }
        }
        /* A handover that fails is dropped (the file stays) and the others still go. */
        foreach (var p in ready) EngineLog.Guard("handing on " + Path.GetFileName(p), () => _ready(p));
    }

    /// <summary>True when nobody else has the file open for writing.</summary>
    private static bool Closed(string path)
    {
        try { using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public void Dispose()
    {
        _watch?.Dispose();
        _tick?.Dispose();
    }
}
