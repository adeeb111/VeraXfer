using System.Text.Json;

namespace Veraxfer.Engine.Download;

/// <summary>
/// Resume state for one download. Saved only after the data it describes has been
/// flushed to disk, and written atomically (temp file + rename), so a crash can never
/// leave a checkpoint that claims bytes which never reached the disk.
/// TODO: move to the SQLite state store when packages are wired in.
/// </summary>
public sealed class Checkpoint
{
    public string Url { get; set; } = "";
    public long Length { get; set; }
    public string? StrongETag { get; set; }
    public DateTimeOffset? SafeLastModified { get; set; }
    public List<long[]> Segments { get; set; } = new(); // [start, next, end]

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public static string PathFor(string partFile) => partFile + ".vxstate";

    public static Checkpoint? TryLoad(string partFile)
    {
        var path = PathFor(partFile);
        if (!File.Exists(path) || !File.Exists(partFile)) return null;
        try { return JsonSerializer.Deserialize<Checkpoint>(File.ReadAllText(path), Options); }
        catch (JsonException) { return null; }
    }

    public void Save(string partFile)
    {
        var path = PathFor(partFile);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, this, Options);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public static void Delete(string partFile)
    {
        try { File.Delete(PathFor(partFile)); } catch (IOException) { }
    }
}
