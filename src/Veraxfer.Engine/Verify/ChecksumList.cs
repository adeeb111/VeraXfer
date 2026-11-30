using System.Text;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.Engine.Verify;

public enum SumState { Match, Mismatch, Missing, Unreadable }

public sealed record SumEntry(string Sha256, string Path);
public sealed record SumResult(string Path, SumState State, string? Actual = null);

/// <summary>
/// SHA256SUMS lists: the "hash  name" format sha256sum writes (also "hash *name" and the BSD
/// "SHA256 (name) = hash"). Names are relative to the list's folder; a name that would reach
/// outside it (absolute, "..", a drive, control characters) is refused, and links are never followed.
/// </summary>
public static class ChecksumList
{
    public const string DefaultName = "SHA256SUMS";
    public const long MaxBytes = 10_000_000;
    public const int MaxEntries = 100_000;

    public static IReadOnlyList<SumEntry> Parse(string text, List<string>? problems = null)
    {
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes) throw new InvalidDataException("The list is larger than 10 MB.");
        var result = new List<SumEntry>();
        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.TrimEnd('\r');
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith('#')) continue;
            string? hash = null, name = null;
            if (line.StartsWith("SHA256 (", StringComparison.Ordinal) && line.LastIndexOf(") = ", StringComparison.Ordinal) is var close and > 8)
            {
                name = line[8..close];
                hash = line[(close + 4)..];
            }
            else if (line.Length > 66 && (line[64] == ' ') && (line[65] is ' ' or '*'))
            {
                hash = line[..64];
                name = line[66..];
            }
            if (!Sha256Text.TryParse(hash, out var hex)) { problems?.Add($"Line {number}: not a SHA-256 line"); continue; }
            if (!SafeName(name, out var clean)) { problems?.Add($"Line {number}: the name points outside this folder"); continue; }
            result.Add(new SumEntry(hex, clean));
            if (result.Count > MaxEntries) throw new InvalidDataException($"The list has more than {MaxEntries:N0} entries.");
        }
        return result;
    }

    /// <summary>A relative name inside the folder, with / separators; false for anything that could reach outside.</summary>
    public static bool SafeName(string? name, out string clean)
    {
        clean = (name ?? "").Replace('\\', '/');
        if (clean.StartsWith("./", StringComparison.Ordinal)) clean = clean[2..];
        if (clean.Length == 0 || clean.Length > 1000 || clean.Any(char.IsControl)) return false;
        if (clean.StartsWith('/') || clean.Contains(':')) return false;
        return clean.Split('/').All(part => part.Length > 0 && part != "." && part != "..");
    }

    /// <summary>A list for every file under <paramref name="folder"/> (links skipped), sorted, as sha256sum writes it.</summary>
    public static async Task<string> MakeAsync(string folder, IProgress<string>? progress, CancellationToken ct, string? skip = null)
    {
        var root = Path.GetFullPath(folder);
        var files = new List<string>();
        Collect(root, files);
        files.Sort(StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (var rel in files)
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            if (skip != null && string.Equals(full, Path.GetFullPath(skip), StringComparison.OrdinalIgnoreCase)) continue;
            progress?.Report(rel);
            var result = await HashVerifier.VerifyAsync(full, null, ct).ConfigureAwait(false);
            sb.Append(result.ActualSha256).Append("  ").Append(rel).Append('\n');
        }
        return sb.ToString();

        void Collect(string dir, List<string> into)
        {
            foreach (var f in Directory.EnumerateFiles(dir))
                if (!Linked(f)) into.Add(Path.GetRelativePath(root, f).Replace('\\', '/'));
            foreach (var d in Directory.EnumerateDirectories(dir))
                if (!Linked(d)) Collect(d, into);
            if (into.Count > MaxEntries) throw new InvalidDataException($"More than {MaxEntries:N0} files.");
        }
    }

    /// <summary>Checks every entry of a list against the files next to it.</summary>
    public static async Task<IReadOnlyList<SumResult>> CheckAsync(string listPath, IProgress<string>? progress, CancellationToken ct,
        List<string>? problems = null)
    {
        var info = new FileInfo(listPath);
        if (info.Length > MaxBytes) throw new InvalidDataException("The list is larger than 10 MB.");
        var root = Path.GetFullPath(info.DirectoryName!);
        var results = new List<SumResult>();
        foreach (var e in Parse(await File.ReadAllTextAsync(listPath, ct).ConfigureAwait(false), problems))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(e.Path);
            var full = Path.GetFullPath(Path.Combine(root, e.Path.Replace('/', Path.DirectorySeparatorChar)));
            /* SafeName already refused "..": this is a second fence, and links are not followed. */
            if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || LinkOnPath(root, full))
            {
                results.Add(new SumResult(e.Path, SumState.Unreadable));
                continue;
            }
            if (!File.Exists(full)) { results.Add(new SumResult(e.Path, SumState.Missing)); continue; }
            try
            {
                var actual = (await HashVerifier.VerifyAsync(full, null, ct).ConfigureAwait(false)).ActualSha256;
                results.Add(new SumResult(e.Path, string.Equals(actual, e.Sha256, StringComparison.OrdinalIgnoreCase) ? SumState.Match : SumState.Mismatch, actual));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                results.Add(new SumResult(e.Path, SumState.Unreadable));
            }
        }
        return results;
    }

    /// <summary>A symbolic link or junction, file or folder.</summary>
    private static bool Linked(string path)
    {
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        return info.LinkTarget != null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    private static bool LinkOnPath(string root, string full)
    {
        for (var p = full; p != null && p.Length > root.Length; p = Path.GetDirectoryName(p))
            if (Linked(p)) return true;
        return false;
    }
}
