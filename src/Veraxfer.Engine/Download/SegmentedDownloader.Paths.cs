using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Adeebo.NetCore;
using Veraxfer.Engine.Doctor;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Verify;

namespace Veraxfer.Engine.Download;

/// <summary>File names and paths: safe names, staying inside the folder, never sharing a name with a running download.</summary>
public sealed partial class SegmentedDownloader
{
    private static string NameFromUrl(Uri u)
    {
        var last = Uri.UnescapeDataString(u.Segments.LastOrDefault() ?? "").Trim('/');
        return string.IsNullOrWhiteSpace(last) ? "download" : last;
    }

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>
    /// A name from a server or a URL made safe to create inside the chosen folder: no folders, no "." or "..",
    /// no Windows device names (CON, NUL, COM1...), no alternate data streams (':'), no control characters,
    /// no trailing dots or spaces. Never returns an empty name.
    /// </summary>
    public static string SafeName(string? name)
    {
        name = (name ?? "").Replace('\\', '/').Split('/').Last();
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars()) { '<', '>', ':', '"', '|', '?', '*' };
        name = new string(name.Select(c => c < 32 || c == 127 || invalid.Contains(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '_' : c).ToArray());
        name = name.Trim().TrimEnd('.', ' ');
        /* 180, not 255: " (12)", ".part.vxstate" and a temporary suffix still have to fit in Windows' 255-character name. */
        if (name.Length > 180)
        {
            /* Never cut between the two halves of a surrogate pair (an emoji, say). */
            var cut = char.IsHighSurrogate(name[139]) ? 139 : 140;
            name = name[..cut] + Path.GetExtension(name)[..Math.Min(40, Path.GetExtension(name).Length)];
        }
        var stem = name.Split('.')[0].TrimEnd(' ');
        if (ReservedNames.Contains(stem)) name = "_" + name;
        return string.IsNullOrEmpty(name) || name.All(c => c == '.') ? "download" : name;
    }

    /// <summary>Path for <paramref name="name"/> inside <paramref name="folder"/>; throws if it would land anywhere else.</summary>
    public static string PathInside(string folder, string name)
    {
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, SafeName(name)));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full.Length <= root.Length)
            throw new UnauthorizedAccessException("The server sent a file name that points outside the chosen folder.");
        if (LocalFiles.IsLink(full)) throw new UnauthorizedAccessException("A link with that name is in the folder; VeraXfer will not write through it.");
        return full;
    }

    /// <summary>Final paths held by downloads running in this app, so two never share one .part.</summary>
    private static readonly HashSet<string> PathsInUse = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Never overwrite a finished file: the path, or "name (1).ext", "name (2).ext"… when it is taken: by a file, a
    /// folder, a link (even a dangling one), another running download or a server fetch's resumable part (.part.vxfetch).
    /// A leftover download .part of the same name is not "taken": it is resumed or replaced, never a finished file.
    /// With <paramref name="partsTaken"/> (a new fetch from a server) any .part of the name is taken, so two fetches
    /// never write into one. <paramref name="partOwned"/> says whether a .part is another listed transfer's.
    /// </summary>
    public static string UniquePath(string path, bool reserve = false, string? ownerUrl = null, bool partsTaken = false, string? ownerQuery = null, Func<string, bool>? partOwned = null)
    {
        bool Taken(string p) => File.Exists(p) || Directory.Exists(p) || LocalFiles.IsLink(p) || PathsInUse.Contains(p)
                                || File.Exists(p + ".part.vxfetch") || (partsTaken && File.Exists(p + ".part"))
                                || PartOfAnother(p, ownerUrl, ownerQuery) || partOwned?.Invoke(p + ".part") == true;
        lock (PathsInUse)
        {
            var chosen = path;
            if (Taken(path))
            {
                var dir = Path.GetDirectoryName(path)!;
                var stem = Path.GetFileNameWithoutExtension(path);
                var ext = Path.GetExtension(path);
                for (var i = 1; ; i++)
                {
                    chosen = Path.Combine(dir, $"{stem} ({i}){ext}");
                    if (!Taken(chosen)) break;
                }
            }
            if (reserve) PathsInUse.Add(chosen);
            return chosen;
        }
    }

    /// <summary>
    /// A paused or stopped download of a different address left its resumable .part at this name:
    /// that name is taken, so the two never write into (or reset) the same partial file.
    /// </summary>
    private static bool PartOfAnother(string finalPath, string? ownerUrl, string? ownerQuery) =>
        ownerUrl != null && Checkpoint.TryLoad(finalPath + ".part") is { } cp
        && (!string.Equals(cp.Url, ownerUrl, StringComparison.Ordinal)
            /* ?id=A and ?id=B are two files; an older checkpoint without the key counts as the same. */
            || (ownerQuery != null && cp.QueryKey != null && cp.QueryKey != ownerQuery));

    /// <summary>The final path for this transfer's own .part, held for it; null when that .part is gone or the name is taken now.</summary>
    private static string? TakeBack(string? part)
    {
        if (part == null || !part.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || !File.Exists(part)) return null;
        var final = part[..^".part".Length];
        lock (PathsInUse)
            return File.Exists(final) || Directory.Exists(final) || LocalFiles.IsLink(final) || !PathsInUse.Add(final) ? null : final;
    }

    /// <summary>
    /// Holds this exact path for a job brought back after a restart, so its .part is resumed; if a job of this run
    /// already holds it, another free name is held instead.
    /// </summary>
    internal static string ReserveForResume(string path)
    {
        lock (PathsInUse)
            if (PathsInUse.Add(path)) return path;
        return UniquePath(path, reserve: true, partsTaken: true);
    }

    internal static void ReleasePath(string? path)
    {
        if (path == null) return;
        lock (PathsInUse) PathsInUse.Remove(path);
    }
}
