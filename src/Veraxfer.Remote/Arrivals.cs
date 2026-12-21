using System.Security.Cryptography;

namespace Veraxfer.Remote;

/// <summary>
/// Files you drop on the window. A browser hands over what is in them but never where they are, so they are first put in a
/// folder of VeraXfer's own, which sends them like any other file and then deletes them there.
/// </summary>
internal static class Arrivals
{
    /// <summary>A name somebody else chose, made one that can only be a plain file in the folder.</summary>
    public static string CleanName(string? name)
    {
        name = (name ?? "").Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        var s = new string(name.Where(c => c >= ' ' && c != '\u007f' && !"<>:\"/\\|?*".Contains(c, StringComparison.Ordinal) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim(' ', '.');
        if (s.Length > 150) s = s[..100].TrimEnd(' ', '.') + (Path.GetExtension(s) is { Length: <= 20 } e ? e : "");
        var stem = s.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(stem[3]))) s = "_" + s;
        return s.Length == 0 ? "file" : s;
    }

    /// <summary>Takes one in, under a folder of its own so that its name stays as it is. Gives that path, inside <paramref name="folder"/>.</summary>
    public static async Task<string> TakeAsync(string folder, Request r, CancellationToken ct)
    {
        /* Asked before anything is made: a file too large leaves no empty folder behind. */
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
        if (r.Length > free - (64 << 20)) throw new IOException("Not enough free space on this PC. Use Send files instead of dropping: that needs none.");
        var place = Path.Combine(folder, Convert.ToHexString(RandomNumberGenerator.GetBytes(8)));
        Directory.CreateDirectory(place);
        var to = Path.Combine(place, CleanName(r.Asked("name")));
        var whole = false;
        try
        {
            await using (var f = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 17, true)) whole = await r.CopyAsync(f, null, ct).ConfigureAwait(false);
            return whole ? to : throw new IOException("Stopped.");
        }
        finally { if (!whole) { File.Delete(to); Directory.Delete(place); } }
    }
}
