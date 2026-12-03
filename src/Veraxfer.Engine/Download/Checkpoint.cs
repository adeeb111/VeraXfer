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
    /// <summary>
    /// Which file the address's query picked (?id=A vs ?id=B), as a short hash that reveals nothing. Signing
    /// parameters are left out, so a fresh signed link to the same file still resumes. Null in older checkpoints.
    /// </summary>
    public string? QueryKey { get; set; }

    private static readonly string[] SigningPrefixes = { "x-amz-", "x-goog-", "awsaccesskeyid", "signature", "sig", "expires", "token", "policy", "key-pair-id", "se", "sp", "sv", "sr", "st", "skoid", "sktid", "skt", "ske", "sks", "skv", "spr" };

    public static string QueryKeyOf(Uri uri)
    {
        var kept = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p =>
            {
                var name = Uri.UnescapeDataString(p.Split('=')[0]).ToLowerInvariant();
                return !SigningPrefixes.Any(s => s.EndsWith('-') ? name.StartsWith(s, StringComparison.Ordinal) : name == s);
            })
            .OrderBy(p => p, StringComparer.Ordinal);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("&", kept))))[..16];
    }
    public long Length { get; set; }
    public string? StrongETag { get; set; }
    public DateTimeOffset? SafeLastModified { get; set; }
    public List<long[]> Segments { get; set; } = new(); /* [start, next, end] */

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public static string PathFor(string partFile) => partFile + ".vxstate";

    public static Checkpoint? TryLoad(string partFile)
    {
        var path = PathFor(partFile);
        if (!File.Exists(path) || !File.Exists(partFile)) return null;
        if (new FileInfo(path).Length > 4_000_000) return null;   /* a real checkpoint is a few KB */
        try
        {
            var cp = JsonSerializer.Deserialize<Checkpoint>(File.ReadAllText(path), Options);
            /* A damaged or forged checkpoint, or a .part that is not the size it was reserved at
               (cut short or grown since), is ignored: start clean. */
            return cp != null && cp.IsConsistent() && new FileInfo(partFile).Length == cp.Length ? cp : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The ranges tile the whole file: the first starts at 0, each starts where the previous one
    /// ends, the last ends at Length, and each is ordered (start ≤ next ≤ end). No gap, no overlap.
    /// </summary>
    public bool IsConsistent()
    {
        if (Length <= 0 || Segments.Count == 0 || Segments.Count > 100_000) return false;
        if (Segments.Any(s => s.Length != 3)) return false;
        long expectedStart = 0;
        foreach (var s in Segments.OrderBy(s => s[0]))
        {
            if (s[0] != expectedStart || s[0] > s[1] || s[1] > s[2]) return false;
            expectedStart = s[2];
        }
        return expectedStart == Length;
    }

    public void Save(string partFile) =>
        Store.SafeFile.WriteAtomic(PathFor(partFile), fs => JsonSerializer.Serialize(fs, this, Options));

    public static void Delete(string partFile)
    {
        try { File.Delete(PathFor(partFile)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
