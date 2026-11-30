namespace Veraxfer.Engine.Download;

public enum FileCategory { Documents, Software, Archives, Media, Other }

/// <summary>
/// Which tab a file belongs in. The name decides first; once the file is on disk its first bytes
/// are read too, so a program renamed to look like a picture or a PDF still lands in Software.
/// Firmware images (.bin, .img) count as software.
/// </summary>
public static class FileTypes
{
    private static readonly Dictionary<string, FileCategory> ByExtension = new(StringComparer.OrdinalIgnoreCase);

    static FileTypes()
    {
        void Add(FileCategory c, params string[] exts) { foreach (var e in exts) ByExtension["." + e] = c; }
        Add(FileCategory.Documents, "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "odp", "rtf", "txt", "csv", "md", "epub", "vsdx", "xps");
        Add(FileCategory.Software, "exe", "msi", "msix", "msixbundle", "appx", "appxbundle", "iso", "img", "bin", "dmg", "pkg", "deb", "rpm", "apk",
            "ova", "ovf", "qcow2", "vmdk", "vhd", "vhdx", "tim", "swu", "fw", "hex", "jar", "ps1", "bat", "cmd", "sh");
        Add(FileCategory.Archives, "zip", "7z", "rar", "tar", "gz", "tgz", "bz2", "tbz2", "xz", "txz", "zst", "cab", "lz", "lzma");
        Add(FileCategory.Media, "jpg", "jpeg", "png", "gif", "webp", "bmp", "tif", "tiff", "heic", "svg", "ico", "raw", "cr2", "nef", "arw", "dng",
            "mp4", "mkv", "mov", "avi", "webm", "wmv", "m4v", "mp3", "wav", "flac", "aac", "m4a", "ogg", "opus");
    }

    public static FileCategory FromName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return FileCategory.Other;
        var ext = Path.GetExtension(name);
        /* .tar.gz and friends: the outer extension already says archive. */
        return ByExtension.TryGetValue(ext, out var c) ? c : FileCategory.Other;
    }

    /// <summary>What the first bytes say, when they say something certain; null otherwise.</summary>
    public static FileCategory? FromContent(ReadOnlySpan<byte> head, string? name)
    {
        if (Starts(head, "MZ"u8)) return FileCategory.Software;
        if (Starts(head, "%PDF"u8)) return FileCategory.Documents;
        if (Starts(head, [0x7F, (byte)'E', (byte)'L', (byte)'F'])) return FileCategory.Software;
        /* ZIP is also the container of Office files and app packages: the name decides between them. */
        if (Starts(head, "PK\u0003\u0004"u8))
            return FromName(name) is FileCategory.Documents or FileCategory.Software ? FromName(name) : FileCategory.Archives;
        if (Starts(head, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]) || Starts(head, "Rar!"u8) || Starts(head, [0x1F, 0x8B]) || Starts(head, [0xFD, (byte)'7', (byte)'z', (byte)'X', (byte)'Z', 0x00])
            || Starts(head, [0x28, 0xB5, 0x2F, 0xFD]) || Starts(head, "BZh"u8)) return FileCategory.Archives;
        if (Starts(head, [0x89, (byte)'P', (byte)'N', (byte)'G']) || Starts(head, [0xFF, 0xD8, 0xFF]) || Starts(head, "GIF8"u8)
            || (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && (head[8..12].SequenceEqual("WEBP"u8) || head[8..12].SequenceEqual("WAVE"u8) || head[8..12].SequenceEqual("AVI "u8)))
            || (head.Length >= 8 && head[4..8].SequenceEqual("ftyp"u8)) || Starts(head, "ID3"u8) || Starts(head, "fLaC"u8) || Starts(head, "OggS"u8)
            || Starts(head, [0x1A, 0x45, 0xDF, 0xA3])) return FileCategory.Media;
        return null;
    }

    private static bool Starts(ReadOnlySpan<byte> head, ReadOnlySpan<byte> magic) => head.Length >= magic.Length && head[..magic.Length].SequenceEqual(magic);

    /// <summary>The tab for a finished file: its content wins over its name when the content is certain.</summary>
    public static FileCategory FromFile(string path)
    {
        var byName = FromName(path);
        try
        {
            Span<byte> head = stackalloc byte[16];
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var n = f.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return FromContent(head[..n], path) ?? byName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return byName; }
    }
}
