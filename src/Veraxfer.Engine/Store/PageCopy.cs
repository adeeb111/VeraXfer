using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Veraxfer.Engine.Store;

/// <summary>Where an unpacked page is: <see cref="Site"/> is the folder served, <see cref="Start"/> the page in it ("p-1a2b…/index.html").</summary>
public sealed record PageSite(string Site, string Start);

/// <summary>
/// A page shipped inside the exe as a zip (Ask's), unpacked into the data folder. The zip's <c>mindbot/</c> files (MindBot's
/// package, some 1,500 files that change only when MindBot's pin moves) go to <c>root/&lt;stamp of those&gt;/mindbot</c>,
/// once per pin; the page's own few files go beside it, in <c>p-&lt;stamp of them&gt;/</c>, once per page. A new build of the app
/// with the same MindBot so writes only its page: unpacking every file again takes Windows' scanner many seconds.
/// Every copy keeps a list of the files it wrote; taking a copy away deletes only those, one by one, never through a link,
/// then the folders they leave empty. No recursive delete (SecurityTests.No_recursive_delete_exists_anywhere).
/// </summary>
public static class PageCopy
{
    /// <summary>The list of files an unpacked copy wrote, one relative path a line: the only files it ever deletes.</summary>
    private const string OwnFiles = ".files";
    private const string Done = ".unpacked";
    private const string Shared = "mindbot/";

    /// <summary>Unpacks what is missing and gives where the page is; null when it couldn't. Older copies are cleared.</summary>
    public static PageSite? Unpack(Stream source, string root, Action<string>? log = null)
    {
        var zip = new MemoryStream();
        source.CopyTo(zip);
        try
        {
            zip.Position = 0;
            using var za = new ZipArchive(zip, ZipArchiveMode.Read);
            var entries = za.Entries.Where(e => !e.FullName.EndsWith('/')).ToList();
            var shared = entries.Where(e => Norm(e).StartsWith(Shared, StringComparison.Ordinal)).ToList();
            var page = entries.Except(shared).ToList();
            var site = Path.Combine(root, Stamp(shared));
            var start = "p-" + Stamp(page);
            Directory.CreateDirectory(root);
            if (!File.Exists(Path.Combine(site, Done)) && !Place(shared, site, root, log)) return null;
            var pageDir = Path.Combine(site, start);
            if (!File.Exists(Path.Combine(pageDir, Done)) && !Place(page, pageDir, site, log)) return null;
            /* older copies go, file by file from their own lists: other pins' folders, and this pin's other pages */
            foreach (var old in Directory.GetDirectories(root))
                if (!string.Equals(old, site, StringComparison.OrdinalIgnoreCase)) RemoveOwn(old, log);
            foreach (var old in Directory.GetDirectories(site, "p-*"))
                if (!string.Equals(old, pageDir, StringComparison.OrdinalIgnoreCase)) RemoveOwn(old, log);
            return new PageSite(site, start + "/index.html");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log?.Invoke("couldn't unpack: " + ex.Message);
            return null;
        }
    }

    private static string Norm(ZipArchiveEntry e) => e.FullName.Replace('\\', '/');

    /// <summary>What a set of entries holds, by name, size and checksum: the same files give the same stamp.</summary>
    private static string Stamp(IEnumerable<ZipArchiveEntry> entries)
    {
        var sb = new StringBuilder();
        foreach (var e in entries.OrderBy(Norm, StringComparer.Ordinal))
            sb.Append(Norm(e)).Append('\t').Append(e.Length.ToString(CultureInfo.InvariantCulture)).Append('\t')
              .Append(e.Crc32.ToString(CultureInfo.InvariantCulture)).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..12].ToLowerInvariant();
    }

    /// <summary>Writes entries into a new folder beside <paramref name="dir"/>, then moves it into place, so a copy is whole or absent.</summary>
    private static bool Place(List<ZipArchiveEntry> entries, string dir, string parent, Action<string>? log)
    {
        /* a copy cut short (no .unpacked) is cleaned from its own list first */
        if (Directory.Exists(dir)) RemoveOwn(dir, log);
        if (Directory.Exists(dir)) { log?.Invoke("couldn't clear an unfinished copy: " + dir); return false; }
        var tmp = Path.Combine(parent, ".tmp" + Guid.NewGuid().ToString("N")[..8]);
        var full = Path.GetFullPath(tmp) + Path.DirectorySeparatorChar;
        try
        {
            Directory.CreateDirectory(tmp);
            var places = new List<(ZipArchiveEntry Entry, string To)>();
            foreach (var en in entries)
            {
                var to = Path.GetFullPath(Path.Combine(tmp, en.FullName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
                /* never outside the folder */
                if (!to.StartsWith(full, StringComparison.OrdinalIgnoreCase)) continue;
                places.Add((en, to));
            }
            /* the list first, whole: a copy cut short can still be cleaned */
            File.WriteAllLines(Path.Combine(tmp, OwnFiles), places.Select(p => Path.GetRelativePath(tmp, p.To)));
            var made = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (en, to) in places)
            {
                var d = Path.GetDirectoryName(to)!;
                if (made.Add(d)) Directory.CreateDirectory(d);
                using var s = en.Open();
                using var f = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
                s.CopyTo(f);
            }
            File.WriteAllText(Path.Combine(tmp, Done), DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            Directory.Move(tmp, dir);
            log?.Invoke($"unpacked {places.Count} files ({Path.GetFileName(dir)})");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log?.Invoke("couldn't unpack: " + ex.Message);
            RemoveOwn(tmp, log);
            return false;
        }
    }

    /// <summary>
    /// Takes away an unpacked copy: first the copies inside it (each by its own list), then only the files its own list
    /// names, one by one, never through a link; then the folders they leave empty. Anything else in it (a file not on its
    /// list) stays, and so does its folder. No recursive delete.
    /// </summary>
    public static void RemoveOwn(string folder, Action<string>? log = null)
    {
        try
        {
            if (!Directory.Exists(folder) || IsLinkDir(folder)) return;
            foreach (var inner in Directory.GetDirectories(folder))
                if (!IsLinkDir(inner) && File.Exists(Path.Combine(inner, OwnFiles))) RemoveOwn(inner, log);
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
            foreach (var own in new[] { list, Path.Combine(folder, Done) })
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
