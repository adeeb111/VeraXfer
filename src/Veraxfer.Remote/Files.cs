using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Veraxfer.Remote;

/// <summary>What is wrong, for the other side to show, and whether trying again can help.</summary>
internal sealed class FileException(int code, string message) : Exception(message) { public int Code => code; }

/// <summary>
/// This PC's files for VeraXfer on your other PC. New data only ever goes into VeraXfer's own unfinished files
/// (.vx-….part); it gets its real name when it is whole and checked. Nothing is written through a link.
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

    private static string Place(string? wire) => Local(wire) ?? throw new FileException(400, "Choose a drive first.");

    /// <summary>A place to write to: neither it nor any folder above it leads somewhere else.</summary>
    private static string Writable(string? wire)
    {
        var p = Place(wire);
        for (FileSystemInfo? i = Directory.Exists(p) ? new DirectoryInfo(p) : new FileInfo(p); i != null; i = i is FileInfo f ? f.Directory : ((DirectoryInfo)i).Parent)
            if (i.LinkTarget != null) throw new FileException(403, $"{Wire(i.FullName)} is a link. VeraXfer never writes through one.");
        return p;
    }

    private static string Staged(string? wire)
    {
        var p = Writable(wire);
        var n = Path.GetFileName(p);
        return n.StartsWith(".vx-", StringComparison.Ordinal) && n.EndsWith(".part", StringComparison.Ordinal) ? p : throw new FileException(400, "Only VeraXfer's own unfinished files are written to.");
    }

    // ---- requests --------------------------------------------------------------------------------

    /// <param name="arrived">Told the name of a file that is now in place.</param>
    public async Task ServeAsync(Stream s, Request r, Action<string> arrived, CancellationToken ct)
    {
        Task Say(int code, object what) => Web.ReplyAsync(s, code, "application/json", JsonSerializer.SerializeToUtf8Bytes(what), ct);
        try
        {
            var path = r.Asked("path");
            switch (r.Method, r.Path)
            {
                case ("GET", "/fs/home"): await Say(200, new { home = Wire(home) }).ConfigureAwait(false); return;
                case ("GET", "/fs/stat"): await Say(200, Stat(path)).ConfigureAwait(false); return;
                case ("GET", "/fs/list"): await Say(200, new { items = List(path) }).ConfigureAwait(false); return;
                case ("GET", "/fs/hash"):
                    await using (var f = Open(path)) await Say(200, new { sha256 = Convert.ToHexString(await SHA256.HashDataAsync(f, ct).ConfigureAwait(false)).ToLowerInvariant() }).ConfigureAwait(false);
                    return;
                case ("GET", "/fs/read"): await ReadAsync(s, r, ct).ConfigureAwait(false); return;
                case ("POST", "/fs/new"): New(Staged(path), Number(r, "size"), r.Asked("keep") == "1"); break;
                case ("POST", "/fs/write"): await WriteAsync(r, Staged(path), Number(r, "at"), ct).ConfigureAwait(false); break;
                case ("POST", "/fs/copy"): File.Copy(Place(path), Writable(r.Asked("to")), false); break;
                case ("POST", "/fs/publish"):
                    var (from, to) = (Staged(path), Writable(r.Asked("to")));
                    if (Directory.Exists(to)) throw new FileException(400, "A folder there already has that name.");
                    /* Windows then treats it as it does any file from another computer. */
                    if (OperatingSystem.IsWindows()) try { await File.WriteAllTextAsync(from + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", ct).ConfigureAwait(false); } catch (IOException) { }
                    File.Move(from, to, true);
                    arrived(Path.GetFileName(to));
                    break;
                case ("POST", "/fs/delete"): File.Delete(Writable(path)); break;
                case ("POST", "/fs/mkdir"): Directory.CreateDirectory(Writable(path)); break;
                /* Windows refuses a folder that still has anything in it. */
                case ("POST", "/fs/rmdir"): new DirectoryInfo(Writable(path)).Delete(); break;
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

    private static FileStream Open(string? path) => new(Place(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static object Stat(string? path)
    {
        if (Local(path) is not { } p) return new { exists = true, folder = true, size = 0L, modified = DateTime.UnixEpoch, free = (long?)null };
        var folder = Directory.Exists(p);
        var f = new FileInfo(p);
        long? free = null;
        try { free = new DriveInfo(Path.GetPathRoot(p)!).AvailableFreeSpace; } catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        return new { exists = folder || f.Exists, folder, size = !folder && f.Exists ? f.Length : 0L, modified = folder ? Directory.GetLastWriteTimeUtc(p) : f.Exists ? f.LastWriteTimeUtc : DateTime.UnixEpoch, free };
    }

    private static List<object> List(string? path)
    {
        if (Local(path) is not { } p)
            return DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => (object)new { name = d.Name.TrimEnd('\\'), folder = true, size = 0L, modified = DateTime.UnixEpoch, link = false }).ToList();
        return new DirectoryInfo(p).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System })
            .Take(MostListed).Select(i => (object)new { name = i.Name, folder = i is DirectoryInfo, size = i is FileInfo f ? f.Length : 0L, modified = i.LastWriteTimeUtc, link = i.LinkTarget != null }).ToList();
    }

    private static async Task ReadAsync(Stream s, Request r, CancellationToken ct)
    {
        await using var f = Open(r.Asked("path"));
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

    private static void New(string p, long size, bool keep)
    {
        if (keep && File.Exists(p)) return;
        if (new DriveInfo(Path.GetPathRoot(p)!).AvailableFreeSpace < size + (64 << 20)) throw new FileException(400, "Not enough free space there.");
        File.Delete(p);
        using var f = new FileStream(p, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    private static async Task WriteAsync(Request r, string p, long at, CancellationToken ct)
    {
        await using var f = new FileStream(p, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 1 << 17, true);
        f.Position = at;
        if (!await r.CopyAsync(f, null, ct).ConfigureAwait(false)) throw new IOException("The connection was cut.");
        await f.FlushAsync(ct).ConfigureAwait(false);
    }
}
