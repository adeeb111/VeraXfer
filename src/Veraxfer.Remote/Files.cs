using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Veraxfer.Remote;

/// <summary>What is wrong, for the other side to show, and whether trying again can help.</summary>
internal sealed class FileException(int code, string message) : Exception(message) { public int Code => code; }

/// <summary>
/// This PC's files for VeraXfer on your other PC. New data only ever goes into VeraXfer's own unfinished files
/// (.vx-….part); it gets its real name when it is whole and this PC has checked it itself. Nothing is written through a
/// link. A PC that may only use the downloads folder gets nothing outside it, also not through a link inside it.
/// </summary>
internal sealed class Files(string home)
{
    private const int MostListed = 10_000;

    // ---- names -----------------------------------------------------------------------------------

    /// <summary>"/C:/Users/me" is C:\Users\me. "/" is null: the list of drives.</summary>
    internal static string? Local(string? wire)
    {
        if (wire is not { Length: > 0 and < 4000 } || wire[0] != '/' || wire.Any(char.IsControl)) throw new FileException(400, "That isn't a path.");
        var parts = wire.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return OperatingSystem.IsWindows() ? null : "/";
        var names = parts.AsEnumerable();
        if (OperatingSystem.IsWindows())
        {
            /* A drive first, always: no network paths, no device paths. */
            if (parts[0].Length != 2 || !char.IsAsciiLetter(parts[0][0]) || parts[0][1] != ':') throw new FileException(400, "That isn't a path.");
            names = parts.Skip(1);
        }
        foreach (var n in names) if (!IsName(n)) throw new FileException(400, $"\"{n}\" can't be a file name on that PC.");
        return OperatingSystem.IsWindows() ? parts[0] + "\\" + string.Join('\\', names) : "/" + string.Join('/', names);
    }

    internal static string Wire(string local) => (local.StartsWith('/') ? "" : "/") + local.Replace('\\', '/').TrimEnd('/');

    /// <summary>Windows would quietly turn these into another name, or into something that isn't a file.</summary>
    internal static bool IsName(string n)
    {
        if (n.Length is 0 or > 255 || n is "." or ".." || n[^1] is '.' or ' ' || n.Any(c => c < ' ' || "<>:\"/\\|?*".Contains(c, StringComparison.Ordinal))) return false;
        var stem = n.Split('.')[0].TrimEnd().ToUpperInvariant();
        return !(stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && (char.IsDigit(stem[3]) || stem[3] is '\u00b9' or '\u00b2' or '\u00b3')));
    }

    /// <param name="only">The one folder that may be used, or null for the whole PC.</param>
    private static string Place(string? wire, string? only)
    {
        var p = Local(wire) ?? throw new FileException(only == null ? 400 : 403, only == null ? "Choose a drive first." : Outside);
        if (only == null) return p;
        var root = Path.GetFullPath(only).TrimEnd(Path.DirectorySeparatorChar);
        if (!p.Equals(root, StringComparison.OrdinalIgnoreCase) && !p.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new FileException(403, Outside);
        NoLinks(p, root);
        return p;
    }

    private const string Outside = "That PC only shares its downloads folder with this one. Change it there, under Remote.";

    private static void NoLinks(string p, string? upTo)
    {
        for (FileSystemInfo? i = Directory.Exists(p) ? new DirectoryInfo(p) : new FileInfo(p); i != null && !(upTo != null && i.FullName.Equals(upTo, StringComparison.OrdinalIgnoreCase)); i = i is FileInfo f ? f.Directory : ((DirectoryInfo)i).Parent)
            if (i.LinkTarget != null) throw new FileException(403, $"{Wire(i.FullName)} is a link. VeraXfer never goes through one here.");
    }

    /// <summary>A place to write to: neither it nor any folder above it leads somewhere else.</summary>
    private static string Writable(string? wire, string? only)
    {
        var p = Place(wire, only);
        NoLinks(p, null);
        return p;
    }

    private static bool IsStaged(string p) => Path.GetFileName(p) is var n && n.StartsWith(".vx-", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".part", StringComparison.OrdinalIgnoreCase);

    private static string Staged(string? wire, string? only)
    {
        var p = Writable(wire, only);
        return IsStaged(p) ? p : throw new FileException(400, "Only VeraXfer's own unfinished files are written to.");
    }

    /// <summary>Whether something copied here may be fetched by a PC with these rights.</summary>
    public bool MayFetch(string local, Rights may)
    {
        if (may.Files == "all") return true;
        if (may.Files != "folder") return false;
        try { Place(Wire(local), home); return true; } catch (FileException) { return false; }
    }

    // ---- requests --------------------------------------------------------------------------------

    /// <param name="all">The whole PC, or only the downloads folder.</param>
    /// <param name="arrived">Told the name of a file that is now in place.</param>
    public async Task ServeAsync(Stream s, Request r, bool all, Action<string> arrived, CancellationToken ct)
    {
        Task Say(int code, object what) => Web.ReplyAsync(s, code, "application/json", JsonSerializer.SerializeToUtf8Bytes(what), ct);
        try
        {
            var path = r.Asked("path");
            var only = all ? null : home;
            if (!all) Directory.CreateDirectory(home);
            switch (r.Method, r.Path)
            {
                case ("GET", "/fs/stat"): await Say(200, Stat(path, only)).ConfigureAwait(false); return;
                case ("GET", "/fs/list"): await Say(200, new { items = List(path, only) }).ConfigureAwait(false); return;
                case ("GET", "/fs/hash"):
                    await Say(200, new { sha256 = await HashAsync(Place(path, only), ct).ConfigureAwait(false) }).ConfigureAwait(false);
                    return;
                case ("GET", "/fs/read"): await ReadAsync(s, r, only, ct).ConfigureAwait(false); return;
                case ("POST", "/fs/new"): New(Staged(path, only), Number(r, "size"), r.Asked("keep") == "1"); break;
                case ("POST", "/fs/write"): await WriteAsync(r, Staged(path, only), Number(r, "at"), ct).ConfigureAwait(false); break;
                case ("POST", "/fs/copy"):
                    var (original, copy) = (Place(path, only), Writable(r.Asked("to"), only));
                    /* A copy would be a way around the check, and around Windows' mark for files from another computer. */
                    if (IsStaged(original)) throw new FileException(400, "An unfinished file gets its name only with its SHA-256.");
                    File.Copy(original, copy, false);
                    break;
                case ("POST", "/fs/publish"):
                    var (from, to) = (Staged(path, only), Writable(r.Asked("to"), only));
                    if (Directory.Exists(to)) throw new FileException(400, "A folder there already has that name.");
                    /* This PC looks for itself: what was written here has to be what the other side says it sent. */
                    if (r.Asked("sha256") is not { Length: 64 } should) throw new FileException(400, "The file's SHA-256 is missing.");
                    if (!string.Equals(await HashAsync(from, ct).ConfigureAwait(false), should, StringComparison.OrdinalIgnoreCase)) throw new FileException(422, "Verification failed there: the file isn't what was sent.");
                    /* Windows then treats it as it does any file from another computer. */
                    if (OperatingSystem.IsWindows()) try { await File.WriteAllTextAsync(from + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", ct).ConfigureAwait(false); } catch (IOException) { }
                    File.Move(from, to, true);
                    Declared(from, null);
                    arrived(Path.GetFileName(to));
                    break;
                /* Renaming what is there already. Nothing is replaced this way, except by its own earlier copy when a rollout is undone. */
                case ("POST", "/fs/move"):
                    var (old, name) = (Writable(path, only), Writable(r.Asked("to"), only));
                    if (IsStaged(old)) throw new FileException(400, "An unfinished file gets its name only with its SHA-256.");
                    if (Directory.Exists(old)) Directory.Move(old, name); else File.Move(old, name, Path.GetFileName(old).StartsWith(".vx-rollback-", StringComparison.Ordinal));
                    break;
                case ("POST", "/fs/delete"):
                    var gone = Writable(path, only);
                    File.Delete(gone);
                    Declared(gone, null);
                    break;
                case ("POST", "/fs/mkdir"): Directory.CreateDirectory(Writable(path, only)); break;
                /* Windows refuses a folder that still has anything in it. */
                case ("POST", "/fs/rmdir"): new DirectoryInfo(Writable(path, only)).Delete(); break;
                default: await Say(404, new { error = "Nothing here." }).ConfigureAwait(false); return;
            }
            await Say(200, new { ok = true }).ConfigureAwait(false);
        }
        catch (FileException ex) { await Say(ex.Code, new { error = ex.Message }).ConfigureAwait(false); }
        catch (UnauthorizedAccessException) { await Say(403, new { error = "Windows doesn't allow that there." }).ConfigureAwait(false); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { await Say(404, new { error = "It isn't there." }).ConfigureAwait(false); }
        catch (IOException ex) when (!ct.IsCancellationRequested) { await Say(500, new { error = ex.Message }).ConfigureAwait(false); }
    }

    private static long Number(Request r, string k) => long.TryParse(r.Asked(k), System.Globalization.NumberStyles.None, null, out var n) ? n : throw new FileException(400, "A number is missing.");

    /// <summary>The last hashes worked out here, so a large file isn't read twice in a row. Forgotten at any write.</summary>
    private readonly Dictionary<string, (long Size, DateTime Modified, string Sha256)> _hashes = new(StringComparer.OrdinalIgnoreCase);

    private async Task<string> HashAsync(string p, CancellationToken ct)
    {
        await using var f = Open(p);
        var (size, modified) = (f.Length, File.GetLastWriteTimeUtc(p));
        lock (_hashes) if (_hashes.TryGetValue(p, out var known) && known.Size == size && known.Modified == modified) return known.Sha256;
        var sha = Convert.ToHexString(await SHA256.HashDataAsync(f, ct).ConfigureAwait(false)).ToLowerInvariant();
        lock (_hashes) { if (_hashes.Count > 200) _hashes.Clear(); if (f.Length == size && File.GetLastWriteTimeUtc(p) == modified) _hashes[p] = (size, modified, sha); }
        return sha;
    }

    private void Forget(string p) { lock (_hashes) _hashes.Remove(p); }

    private static FileStream Open(string p) => new(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static object Stat(string? path, string? only)
    {
        if (only == null && Local(path) == null) return new { exists = true, folder = true, size = 0L, modified = DateTime.UnixEpoch, free = (long?)null };
        var p = Place(path, only);
        var folder = Directory.Exists(p);
        var f = new FileInfo(p);
        long? free = null;
        try { free = new DriveInfo(Path.GetPathRoot(p)!).AvailableFreeSpace; } catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        return new { exists = folder || f.Exists, folder, size = !folder && f.Exists ? f.Length : 0L, modified = folder ? Directory.GetLastWriteTimeUtc(p) : f.Exists ? f.LastWriteTimeUtc : DateTime.UnixEpoch, free };
    }

    private static List<object> List(string? path, string? only)
    {
        if (only == null && Local(path) == null)
            return DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => (object)new { name = d.Name.TrimEnd('\\'), folder = true, size = 0L, modified = DateTime.UnixEpoch, link = false }).ToList();
        return new DirectoryInfo(Place(path, only)).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System })
            .Take(MostListed).Select(i => (object)new { name = i.Name, folder = i is DirectoryInfo, size = i is FileInfo f ? f.Length : 0L, modified = i.LastWriteTimeUtc, link = i.LinkTarget != null }).ToList();
    }

    private static async Task ReadAsync(Stream s, Request r, string? only, CancellationToken ct)
    {
        await using var f = Open(Place(r.Asked("path"), only));
        var at = Number(r, "at");
        var left = f.Length - at;
        if (left < 0) throw new FileException(400, "The file is shorter than that now.");
        f.Position = at;
        await Web.HeadAsync(s, 200, "application/octet-stream", left, ct).ConfigureAwait(false);
        var b = new byte[1 << 17];
        while (left > 0)
        {
            /* A capture that still grows is sent as long as it was when asked. One that shrank ends the line, which the other side sees. */
            var n = await f.ReadAsync(b.AsMemory(0, (int)Math.Min(b.Length, left)), ct).ConfigureAwait(false);
            if (n == 0) return;
            await s.WriteAsync(b.AsMemory(0, n), ct).ConfigureAwait(false);
            left -= n;
        }
    }

    /// <summary>The size each unfinished file was started with: nothing is written beyond it.</summary>
    private readonly Dictionary<string, (long Size, DateTime Since)> _declared = new(StringComparer.OrdinalIgnoreCase);
    private const int MostUnfinished = 1000;

    private void Declared(string p, long? size)
    {
        lock (_declared)
        {
            if (size is not { } n) { _declared.Remove(p); return; }
            /* Files that were never finished are forgotten, oldest first. */
            if (_declared.Count >= MostUnfinished && !_declared.ContainsKey(p)) _declared.Remove(_declared.MinBy(x => x.Value.Since).Key);
            _declared[p] = (n, DateTime.UtcNow);
        }
    }

    private void New(string p, long size, bool keep)
    {
        Forget(p);
        long needed;
        try { needed = checked(size + (64 << 20)); } catch (OverflowException) { throw new FileException(400, "Not enough free space there."); }
        if (keep && File.Exists(p)) { Declared(p, size); return; }
        if (new DriveInfo(Path.GetPathRoot(p)!).AvailableFreeSpace < needed) throw new FileException(400, "Not enough free space there.");
        File.Delete(p);
        using (new FileStream(p, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        Declared(p, size);
    }

    private async Task WriteAsync(Request r, string p, long at, CancellationToken ct)
    {
        long size;
        lock (_declared) size = _declared.TryGetValue(p, out var d) ? d.Size : -1;
        if (size < 0) throw new FileException(400, "Start that file first.");
        long end;
        try { end = checked(at + r.Length); } catch (OverflowException) { throw new FileException(400, "That is beyond the end of the file."); }
        if (end > size) throw new FileException(400, "That is beyond the end of the file.");
        Forget(p);
        await using var f = new FileStream(p, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 1 << 17, true);
        f.Position = at;
        if (!await r.CopyAsync(f, null, ct).ConfigureAwait(false)) throw new IOException("The connection was cut.");
        await f.FlushAsync(ct).ConfigureAwait(false);
        Forget(p);
    }
}
