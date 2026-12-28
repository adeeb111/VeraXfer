using System.Globalization;

namespace Veraxfer.Engine.Delivery;

/// <summary>
/// File-manager actions on a server: rename, delete (moved aside, never erased), new folder and
/// permissions. Every name goes through <see cref="RemotePath.Combine"/>; nothing is overwritten.
/// </summary>
public static class RemoteFiles
{
    /// <summary>Renames in the same folder. Refused when the new name is taken, so nothing is overwritten.</summary>
    public static async Task<string> RenameAsync(IDeliveryTarget target, RemoteEntry entry, string newName, CancellationToken ct)
    {
        var to = RemotePath.Combine(RemotePath.Folder(entry.FullPath), newName.Trim());
        if (to == entry.FullPath) return to;
        if (await target.ExistsAsync(to, ct).ConfigureAwait(false)) throw new IOException($"{newName} already exists there.");
        await target.PublishAsync(entry.FullPath, to, ct).ConfigureAwait(false);
        return to;
    }

    /// <summary>A new, empty folder. Refused when the name is taken.</summary>
    public static async Task<string> NewFolderAsync(IDeliveryTarget target, string folder, string name, CancellationToken ct)
    {
        var path = RemotePath.Combine(folder, name.Trim());
        if (await target.ExistsAsync(path, ct).ConfigureAwait(false)) throw new IOException($"{name} already exists there.");
        await target.CreateFolderAsync(path, ct).ConfigureAwait(false);
        return path;
    }

    /// <summary>
    /// "Delete" in the file manager: the items are moved into <c>.veraxfer-removed/&lt;time&gt;/</c> in their own
    /// folder, the same place sync uses, so they can be moved back. Sync's Clean up empties it for good.
    /// </summary>
    public static async Task<string> MoveAsideAsync(IDeliveryTarget target, string folder, IReadOnlyList<RemoteEntry> items, DateTime nowUtc, CancellationToken ct)
    {
        var top = RemotePath.Combine(folder, FolderSync.RemovedFolder);
        var batch = RemotePath.Combine(top, nowUtc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        if (items.Any(i => i.Name == FolderSync.RemovedFolder)) throw new IOException("The backup folder itself can't be deleted here; use Sync › Clean up backups.");
        await target.CreateFolderAsync(top, ct).ConfigureAwait(false);
        await target.CreateFolderAsync(batch, ct).ConfigureAwait(false);
        foreach (var i in items)
        {
            ct.ThrowIfCancellationRequested();
            if (RemotePath.Folder(i.FullPath).TrimEnd('/') != folder.TrimEnd('/')) throw new ArgumentException($"{i.Name} isn't in {folder}.");
            var aside = RemotePath.Combine(batch, i.Name);
            /* Two deletes of the same name within one second would share a batch folder: never overwrite the first. */
            if (await target.ExistsAsync(aside, ct).ConfigureAwait(false)) throw new IOException($"{i.Name} was just moved aside; try again in a second.");
            await target.PublishAsync(i.FullPath, aside, ct).ConfigureAwait(false);
        }
        return batch;
    }

    /// <summary>
    /// Sets permissions. With <paramref name="intoFolder"/>, the folder's contents get them too: files get
    /// <paramref name="mode"/> without execute unless they already had it, folders keep execute so they stay openable.
    /// Links are never followed.
    /// </summary>
    public static async Task<int> SetModeAsync(IDeliveryTarget target, RemoteEntry entry, int mode, bool intoFolder, CancellationToken ct, int depth = 0)
    {
        if (target is not IRemotePermissions perms) throw new NotSupportedException("This server type has no Unix permissions.");
        if (depth > FolderSync.MaxDepth) throw new IOException($"{entry.FullPath} is nested too deeply.");
        var changed = 0;
        await perms.SetModeAsync(entry.FullPath, entry.IsDirectory ? FolderMode(mode) : mode, ct).ConfigureAwait(false);
        changed++;
        if (!intoFolder || !entry.IsDirectory || entry.IsLink) return changed;
        foreach (var child in await target.ListAsync(entry.FullPath, ct).ConfigureAwait(false))
        {
            if (child.Name is "." or ".." || child.IsLink) continue;
            var childMode = child.IsDirectory ? mode : FileMode(mode, child.Mode);
            changed += await SetModeAsync(target, child, childMode, true, ct, depth + 1).ConfigureAwait(false);
        }
        return changed;
    }

    /// <summary>A folder needs execute wherever it has read, or nobody can open it.</summary>
    public static int FolderMode(int mode) => (mode & 0x1FF) | ((mode & 0x124) >> 2);

    /// <summary>Files keep execute only where they already had it (a script stays runnable; a text file isn't made runnable).</summary>
    public static int FileMode(int mode, int? current) => (mode & 0x1B6) | (mode & (current ?? 0) & 0x49);

    /// <summary>The mode bits as the number people type: 0x1ED (0755) becomes 755, which is how SSH.NET and FluentFTP want it.</summary>
    public static int OctalDigits(int mode) => int.Parse(Convert.ToString(mode & 0xFFF, 8), CultureInfo.InvariantCulture);

    /// <summary>"rwxr-xr-x" for 0755.</summary>
    public static string FormatMode(int mode)
    {
        var c = new char[9];
        for (var i = 0; i < 9; i++) c[i] = (mode & (0x100 >> i)) != 0 ? "rwx"[i % 3] : '-';
        return new string(c);
    }

    /// <summary>Reads "755", "0755" or "rwxr-xr-x"; null when it is neither.</summary>
    public static int? ParseMode(string text)
    {
        var t = text.Trim();
        if (t.Length is 3 or 4 && t.All(ch => ch is >= '0' and <= '7'))
            return Convert.ToInt32(t, 8) & 0x1FF;
        if (t.Length == 9)
        {
            var mode = 0;
            for (var i = 0; i < 9; i++)
            {
                if (t[i] == "rwx"[i % 3]) mode |= 0x100 >> i;
                else if (t[i] != '-') return null;
            }
            return mode;
        }
        return null;
    }

    /// <summary>Dot-files: hidden by default, like Linux shells and most servers show them.</summary>
    public static bool IsHidden(string name) => name.StartsWith('.') && name is not "." and not "..";
}

/// <summary>Sort order for file lists: folders first, then the chosen column, then name.</summary>
public enum SortColumn { Name, Size, Modified, Type }

public static class FileSort
{
    public static IEnumerable<T> Sort<T>(IEnumerable<T> items, SortColumn by, bool descending,
        Func<T, bool> isFolder, Func<T, string> name, Func<T, long> size, Func<T, DateTime> modified)
    {
        string Type(T x) => isFolder(x) ? "" : Path.GetExtension(name(x)).ToLowerInvariant();
        var folders = items.OrderByDescending(isFolder);
        IOrderedEnumerable<T> ordered = by switch
        {
            SortColumn.Size => descending ? folders.ThenByDescending(size) : folders.ThenBy(size),
            SortColumn.Modified => descending ? folders.ThenByDescending(modified) : folders.ThenBy(modified),
            SortColumn.Type => descending ? folders.ThenByDescending(Type, StringComparer.OrdinalIgnoreCase) : folders.ThenBy(Type, StringComparer.OrdinalIgnoreCase),
            _ => descending ? folders.ThenByDescending(name, NaturalComparer.Instance) : folders.ThenBy(name, NaturalComparer.Instance),
        };
        return by == SortColumn.Name ? ordered : ordered.ThenBy(name, NaturalComparer.Instance);
    }
}

/// <summary>"file2" before "file10", ignoring case, like Explorer.</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        if (a == null || b == null) return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                int si = i, sj = j;
                while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                var na = a[si..i].TrimStart('0');
                var nb = b[sj..j].TrimStart('0');
                if (na.Length != nb.Length) return na.Length.CompareTo(nb.Length);
                var c = string.CompareOrdinal(na, nb);
                if (c != 0) return c;
            }
            else
            {
                var c = char.ToLowerInvariant(a[i]).CompareTo(char.ToLowerInvariant(b[j]));
                if (c != 0) return c;
                i++;
                j++;
            }
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }
}

/// <summary>
/// The filter box over a file list: words separated by spaces; a file shows when its name contains any word,
/// or matches a pattern like *.iso or log?.txt. Empty shows everything. Folders always show, so you can still move around.
/// </summary>
public static class NameFilter
{
    public static bool Shows(string name, bool isFolder, string? filter)
    {
        if (isFolder || string.IsNullOrWhiteSpace(filter)) return true;
        foreach (var word in filter.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.IndexOfAny(new[] { '*', '?' }) >= 0)
            {
                if (Wildcard(name, word)) return true;
            }
            else if (name.Contains(word, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool Wildcard(string name, string pattern)
    {
        /* Simple * and ? matching, no regex, so a typed pattern can't be slow. */
        int n = 0, p = 0, star = -1, mark = 0;
        while (n < name.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(name[n]))) { n++; p++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = n; }
            else if (star >= 0) { p = star + 1; n = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}

/// <summary>The size of a folder, counted only when asked. Links are not followed; counting stops at a limit.</summary>
public sealed record FolderTotal(long Bytes, int Files, int Folders, bool Partial);

public static class FolderSize
{
    public const int MaxItems = 200_000;

    public static async Task<FolderTotal> RemoteAsync(IDeliveryTarget target, string folder, CancellationToken ct)
    {
        long bytes = 0;
        int files = 0, folders = 0, seen = 0;
        var queue = new Queue<string>();
        queue.Enqueue(folder);
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var entries = await target.ListAsync(queue.Dequeue(), ct).ConfigureAwait(false);
            foreach (var e in entries)
            {
                if (++seen > MaxItems) return new FolderTotal(bytes, files, folders, true);
                if (e.IsLink) continue;
                if (e.IsDirectory) { folders++; queue.Enqueue(e.FullPath); }
                else { files++; bytes += Math.Max(0, e.Size); }
            }
            /* A listing cut at the server limit means the total is a lower bound. */
            if (entries.Count >= RemoteLimits.MaxListing) return new FolderTotal(bytes, files, folders, true);
        }
        return new FolderTotal(bytes, files, folders, false);
    }

    public static FolderTotal Local(string folder, CancellationToken ct)
    {
        long bytes = 0;
        int files = 0, folders = 0, seen = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var i in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
        {
            ct.ThrowIfCancellationRequested();
            if (++seen > MaxItems) return new FolderTotal(bytes, files, folders, true);
            if (i is FileInfo f) { files++; bytes += f.Length; }
            else folders++;
        }
        return new FolderTotal(bytes, files, folders, false);
    }
}
