namespace Veraxfer.Engine.Download;

/// <summary>Names typed by the person for a file or folder on this PC (rename, new folder), and where they land.</summary>
public static class LocalNames
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly char[] Invalid = Path.GetInvalidFileNameChars().Concat(new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' }).Distinct().ToArray();

    /// <summary>
    /// Why this can't be a name in a Windows folder, or null when it can. One name only: no folders, no drive ("D:x" is
    /// relative to drive D, not to the folder), no stream (':'), no device name, nothing Windows would quietly change.
    /// </summary>
    public static string? Problem(string name)
    {
        if (name.Length == 0) return "Type a name.";
        if (name.Length > 255) return "That name is too long.";
        if (name is "." or "..") return "Use a name, not . or ..";
        if (name.IndexOfAny(Invalid) >= 0 || name.Any(char.IsControl)) return "A name can't have \\ / : * ? \" < > | or control characters.";
        if (name != name.TrimEnd('.', ' ')) return "A name can't end with a dot or a space.";
        if (Reserved.Contains(name.Split('.')[0].TrimEnd(' '))) return $"{name.Split('.')[0]} is a name Windows keeps for itself.";
        return null;
    }

    /// <summary>The full path of <paramref name="name"/> directly inside <paramref name="folder"/>; throws if it would land anywhere else or is a link.</summary>
    public static string Inside(string folder, string name)
    {
        if (Problem(name) is { } problem) throw new ArgumentException(problem, nameof(name));
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, name));
        if (!string.Equals(Path.GetDirectoryName(full) + Path.DirectorySeparatorChar, root, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("That name points outside this folder.");
        if (LocalFiles.IsLink(full)) throw new UnauthorizedAccessException("A link with that name is in the folder; VeraXfer will not write through it.");
        return full;
    }

    private static readonly HashSet<string> TextLike = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".md", ".csv", ".tsv", ".ini", ".cfg", ".conf", ".config", ".cnf", ".properties", ".env", ".toml",
        ".yaml", ".yml", ".json", ".xml", ".sh", ".bash", ".zsh", ".py", ".pl", ".rb", ".php", ".js", ".ts", ".css", ".sql",
        ".c", ".h", ".cpp", ".hpp", ".cs", ".java", ".go", ".rs", ".lua", ".tf", ".service", ".rules", ".list", ".repo",
    };

    /// <summary>A plain-text kind of file, whose Windows "edit" action opens an editor. Anything else (and no extension) is not.</summary>
    public static bool IsTextLike(string name) => TextLike.Contains(Path.GetExtension(name));
}
