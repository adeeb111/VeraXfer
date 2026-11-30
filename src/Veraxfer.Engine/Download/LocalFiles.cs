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

/// <summary>Never write through a symbolic link, junction or other reparse point VeraXfer did not create.</summary>
public static class LocalFiles
{
    public static bool IsLink(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget != null) return true;
        return info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>Throws when the path is a link, or when any folder between <paramref name="root"/> and it is one.</summary>
    public static void EnsureNotLink(string path, string? root = null)
    {
        if (IsLink(path))
            throw new UnauthorizedAccessException($"Refusing to write through a link: {path}");
        if (root == null) return;
        var stop = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        for (var dir = Path.GetDirectoryName(Path.GetFullPath(path)); dir != null && dir.Length > stop.Length; dir = Path.GetDirectoryName(dir))
        {
            var d = new DirectoryInfo(dir);
            if (d.LinkTarget != null || (d.Exists && d.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new UnauthorizedAccessException($"Refusing to write through a linked folder: {dir}");
        }
    }
}
