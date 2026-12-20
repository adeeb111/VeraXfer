using System.Globalization;

namespace Veraxfer.Engine.Store;

/// <summary>
/// A page shipped inside the exe as a zip (Ask's), unpacked once per build into the data folder. Every copy keeps a list of
/// the files it wrote; taking a copy away deletes only those, one by one, never through a link, then the folders they
/// leave empty. No recursive delete (SecurityTests.No_recursive_delete_exists_anywhere).
/// </summary>
public static class PageCopy
{
    /// <summary>The list of files an unpacked copy wrote, one relative path a line: the only files it ever deletes.</summary>
    private const string OwnFiles = ".files";

    /// <summary>Unpacks a zip once into root/&lt;stamp of its bytes&gt; and gives that folder; null when it couldn't. Older copies in root are cleared.</summary>
    public static string? Unpack(Stream source, string root, Action<string>? log = null)
    {
        var zip = new MemoryStream();
        source.CopyTo(zip);
        var stamp = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(zip.GetBuffer().AsSpan(0, (int)zip.Length)))[..12].ToLowerInvariant();
        var dir = Path.Combine(root, stamp);
        if (File.Exists(Path.Combine(dir, ".unpacked"))) return dir;
        /* A copy cut short (no .unpacked) is cleaned from its own list first. */
        if (Directory.Exists(dir)) RemoveOwn(dir, log);
        var tmp = dir + ".tmp" + Guid.NewGuid().ToString("N")[..8];
        var wrote = new List<string>();
        try
        {
            var full = Path.GetFullPath(tmp) + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(tmp);
            zip.Position = 0;
            using (var za = new System.IO.Compression.ZipArchive(zip, System.IO.Compression.ZipArchiveMode.Read))
                foreach (var en in za.Entries)
                {
                    if (en.FullName.EndsWith('/')) continue;
                    var to = Path.GetFullPath(Path.Combine(tmp, en.FullName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
                    /* never outside the folder */
                    if (!to.StartsWith(full, StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    wrote.Add(Path.GetRelativePath(tmp, to));
                    /* the list is written as it grows, so a copy cut short can still be cleaned */
                    File.AppendAllText(Path.Combine(tmp, OwnFiles), wrote[^1] + "\n");
                    using var s = en.Open();
                    using var f = new FileStream(to, FileMode.CreateNew);
                    s.CopyTo(f);
                }
            File.WriteAllText(Path.Combine(tmp, ".unpacked"), stamp);
            Directory.Move(tmp, dir);
            /* an older build's copy goes, file by file from its own list */
            foreach (var old in Directory.GetDirectories(root))
                if (!string.Equals(old, dir, StringComparison.OrdinalIgnoreCase)) RemoveOwn(old, log);
            log?.Invoke("unpacked (" + stamp + ")");
            return dir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log?.Invoke("couldn't unpack: " + ex.Message);
            RemoveOwn(tmp, log);
            return null;
        }
    }

    /// <summary>
    /// Takes away an unpacked copy: only the files its own list names, one by one, never through a link; then the folders
    /// they leave empty. Anything else in it (a file not on its list) stays, and so does its folder. No recursive delete.
    /// </summary>
    public static void RemoveOwn(string folder, Action<string>? log = null)
    {
        try
        {
            if (!Directory.Exists(folder) || IsLinkDir(folder)) return;
            var full = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
            var list = Path.Combine(folder, OwnFiles);
            var names = File.Exists(list) ? File.ReadAllLines(list) : Array.Empty<string>();
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in names.Where(n => n.Length > 0))
            {
                var path = Path.GetFullPath(Path.Combine(folder, name));
                if (!path.StartsWith(full, StringComparison.OrdinalIgnoreCase)) continue;
                for (var d = Path.GetDirectoryName(path); d != null && d.Length >= full.Length; d = Path.GetDirectoryName(d)) dirs.Add(d);
                if (File.Exists(path) && !Download.LocalFiles.IsLink(path) && !dirs.Any(IsLinkDir)) File.Delete(path);
            }
            foreach (var own in new[] { list, Path.Combine(folder, ".unpacked") })
                if (File.Exists(own)) File.Delete(own);
            foreach (var d in dirs.OrderByDescending(d => d.Length).Append(Path.GetFullPath(folder)))
                if (Directory.Exists(d) && !IsLinkDir(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log?.Invoke("couldn't clear an old copy: " + ex.Message); }
    }

    private static bool IsLinkDir(string d)
    {
        var di = new DirectoryInfo(d);
        return di.Exists && (di.LinkTarget != null || di.Attributes.HasFlag(FileAttributes.ReparsePoint));
    }
}
