using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Veraxfer.Engine.Store;

namespace Veraxfer.Pi;

/// <summary>What has to be remembered between jobs, in a folder only this user can open. No secrets are in it.</summary>
internal static class State
{
    public static string Folder { get; private set; } = "";

    public static void Open()
    {
        var home = Environment.GetEnvironmentVariable("VERAXFER_PI_STATE") ?? Environment.GetEnvironmentVariable("STATE_DIRECTORY")?.Split(':')[0];
        if (string.IsNullOrEmpty(home))
        {
            var root = Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } x ? x
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
            home = Path.Combine(root, "veraxfer-pi");
        }
        if (!Path.IsPathFullyQualified(home)) throw new Fail("bad-job", "There is no folder to remember things in. Set VERAXFER_PI_STATE to a full path.");
        try
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(home);
            else
            {
                Directory.CreateDirectory(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new Fail("no-permission", $"The folder {home} can't be used. Set VERAXFER_PI_STATE to one that can.", ex); }
        Folder = home;
        /* The engine keeps its unfinished uploads and the servers' keys there too. */
        Environment.SetEnvironmentVariable("VERAXFER_DATA", home);
    }

    public static string Key(params string[] of) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', of))))[..24].ToLowerInvariant();

    public static string File_(string kind, string name)
    {
        Directory.CreateDirectory(Path.Combine(Folder, kind));
        return Path.Combine(Folder, kind, name);
    }

    /// <summary>One job at a time for one place or one file. Ends with the program, however that ends.</summary>
    public static FileStream Lock(string key)
    {
        try { return new FileStream(File_("locks", key), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1); }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) != 28) { throw new Fail("busy", "The same job, or another one for the same place, is still running."); }
    }

    public static T? Read<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) : null; }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; }
    }

    /// <summary>For a note whose loss does no harm: it isn't forced onto the card.</summary>
    public static void Jot<T>(string path, T what) => File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(what));

    public static void Write<T>(string path, T what) => SafeFile.WriteAllBytesAtomic(path, JsonSerializer.SerializeToUtf8Bytes(what));
}

/// <summary>One file this program put somewhere, as it was right after: only that may ever be deleted by it.</summary>
/// <param name="Made">When the file here was made: a copy of Monday sent on Thursday is still Monday's.</param>
internal sealed record Sent(string Path, string Name, string Set, long Size, string Sha256, DateTime Made, DateTime? Modified, bool Gone = false);

/// <summary>The files sent to one place: a line is added for each, so a big folder doesn't rewrite the list every time.</summary>
internal sealed class SentLog
{
    private readonly string _path;
    private readonly Dictionary<string, Sent> _all = new(StringComparer.Ordinal);

    public SentLog(string place)
    {
        _path = State.File_("sent", place + ".jsonl");
        if (!File.Exists(_path)) return;
        var lines = 0;
        foreach (var line in File.ReadLines(_path))
        {
            lines++;
            /* The last line can be half there after a power cut. */
            Sent? s = null;
            try { s = JsonSerializer.Deserialize<Sent>(line); } catch (JsonException) { }
            if (s is not { Path: not null, Name: not null, Set: not null, Sha256: not null }) continue;
            if (s.Gone) _all.Remove(s.Path); else _all[s.Path] = s;
        }
        if (lines > 200 && lines > _all.Count * 2) SafeFile.WriteAllBytesAtomic(_path, System.Text.Encoding.UTF8.GetBytes(string.Concat(_all.Values.Select(s => JsonSerializer.Serialize(s) + "\n"))));
    }

    public IReadOnlyCollection<Sent> All => _all.Values;
    public Sent? Of(string path) => _all.GetValueOrDefault(path);

    /// <summary>For a folder of many files: written down each time, but only at the end forced onto the card.</summary>
    public bool Many { get; init; }

    public void Settle()
    {
        if (!Many || !File.Exists(_path)) return;
        using var f = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        f.Flush(true);
    }

    public void Add(Sent s)
    {
        if (s.Gone) _all.Remove(s.Path); else _all[s.Path] = s;
        /* The first \n closes a line a power cut left open. */
        using var f = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var open = false;
        if (f.Length > 0) { f.Position = f.Length - 1; open = f.ReadByte() != '\n'; }
        f.Position = f.Length;
        f.Write(System.Text.Encoding.UTF8.GetBytes((open ? "\n" : "") + JsonSerializer.Serialize(s) + "\n"));
        f.Flush(!Many);
    }
}

/// <summary>Which copies stay: the newest of each of the last days that have one, and the newest ones of each month.</summary>
internal static class OldCopies
{
    /// <param name="now">The copy this job is about. It stays, whatever the clock said when the others were made.</param>
    public static List<Sent> ToDelete(IEnumerable<Sent> copies, Keep keep, string? now = null)
    {
        var all = copies.OrderByDescending(c => c.Made).ToList();
        var stay = all.GroupBy(c => c.Made.ToLocalTime().Date).Take(keep.Daily).Select(g => g.First()).ToHashSet();
        if (keep.PerMonth > 0)
            foreach (var month in all.GroupBy(c => (c.Made.ToLocalTime().Year, c.Made.ToLocalTime().Month)).Take(keep.Months ?? int.MaxValue))
                stay.UnionWith(month.Take(keep.PerMonth));
        /* The newest is never up for it. */
        if (all.Count > 0) stay.Add(all[0]);
        return all.Where(c => !stay.Contains(c) && c.Path != now).ToList();
    }
}
