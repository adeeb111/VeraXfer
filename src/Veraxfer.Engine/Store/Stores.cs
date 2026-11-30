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
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VeraXfer");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string Settings => Path.Combine(Root, "settings.json");
    public static string History => Path.Combine(Root, "history.json");
    public static string KnownHosts => Path.Combine(Root, "known_hosts.json");
    public static string Secrets => Path.Combine(Root, "secrets.bin");
    public static string CrashLog => Path.Combine(Root, "crash.log");

    public static string DefaultDownloads =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
}

internal static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static T LoadOr<T>(string path, Func<T> fallback)
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? fallback();
        }
        catch (JsonException) { }
        catch (IOException) { }
        return fallback();
    }

    /// <summary>Atomic write: temp file, flush to disk, rename over.</summary>
    public static void Save<T>(string path, T value)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, value, Options);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class Settings
{
    public HashSet<string> MeteredAllowed { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>"Leave X Mbps free": total download speed cap in megabits per second; null = no cap.</summary>
    public double? SpeedLimitMbps { get; set; }
    /// <summary>Show speeds in megabits (Mbps, how internet plans are sold) instead of megabytes (MB/s, how files are sized).</summary>
    public bool SpeedInBits { get; set; }
    public bool WatchClipboard { get; set; } = true;
    public bool AutoFindHashes { get; set; } = true;
    public int MaxConcurrentJobs { get; set; } = 3;
    public string DefaultFolder { get; set; } = AppPaths.DefaultDownloads;
    public List<DestinationProfile> Destinations { get; set; } = new();

    public static Settings Load() => JsonFile.LoadOr(AppPaths.Settings, () => new Settings());
    public void Save() => JsonFile.Save(AppPaths.Settings, this);
}

public sealed class DeliveryRecord
{
    public string Destination { get; set; } = "";
    public string RemotePath { get; set; } = "";
    public string Outcome { get; set; } = "";
    public string Verification { get; set; } = "";
    public bool AtomicPublish { get; set; }
    public string? BackupPath { get; set; }
    public DateTime At { get; set; } = DateTime.Now;
}

/// <summary>One finished job. Receipts are generated from this; tokens are never stored.</summary>
public sealed class TransferRecord
{
    public Guid Id { get; set; }
    public string Source { get; set; } = "";
    public string FileName { get; set; } = "";
    public string? LocalPath { get; set; }
    public long Size { get; set; }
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

    public void Upsert(TransferRecord record)
    {
        lock (_lock)
        {
            var i = _records.FindIndex(r => r.Id == record.Id);
            if (i >= 0) _records[i] = record; else _records.Add(record);
            if (_records.Count > 5000) _records.RemoveRange(0, _records.Count - 5000);
            JsonFile.Save(AppPaths.History, _records);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public static string Receipt(TransferRecord r) => JsonSerializer.Serialize(new
    {
        receipt = "VeraXfer transfer receipt",
        r.FileName,
        r.Source,
        r.Size,
        r.Sha256,
        r.Verification,
        r.HashSource,
        started = r.Started,
        finished = r.Finished,
        deliveries = r.Deliveries,
    }, JsonFile.Options);
}
