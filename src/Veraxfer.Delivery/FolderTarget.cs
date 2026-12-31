using System.Security.Cryptography;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;

namespace Veraxfer.Delivery;

/// <summary>
/// A Windows network share (\\server\share\folder) or any folder, as a destination: the same staged,
/// verified, backed-up delivery as a server. Windows signs in to the share with your account (or the
/// one you connected it with). Nothing is ever written through a link, and replacing is a rename.
/// </summary>
public sealed class FolderTarget : IDeliveryTarget
{
    public FolderTarget(DestinationProfile profile) { Profile = profile; }

    public DestinationProfile Profile { get; }
    /// <summary>SMB 3 encrypts when the share asks for it; VeraXfer can't tell, so it doesn't claim to.</summary>
    public bool Encrypted => false;
    public RateLimiter? UploadLimiter { get; init; }
    public RateLimiter? DownloadLimiter { get; init; }

    /// <summary>Paths use forward slashes like every other destination; Windows accepts them (//server/share/…).</summary>
    public static string Normal(string path) => path.Replace('\\', '/');
    private static string Os(string path) => path.Replace('/', Path.DirectorySeparatorChar);

    /// <summary>Neither the file nor any folder between it and the destination folder is a link or junction.</summary>
    private void NotALink(string path)
    {
        if (LocalFiles.IsLink(Os(path))) throw new UnauthorizedAccessException($"{path} is a link; VeraXfer never writes through one.");
        LocalFiles.EnsureNotLink(Os(path), Os(Profile.RemoteFolder));
    }

    private static bool IsLinked(FileSystemInfo i) => i.LinkTarget != null || i.Attributes.HasFlag(FileAttributes.ReparsePoint);

    public bool Browsing { get; set; }

    public Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct) => Task.Run(() =>
    {
        var folder = Os(Profile.RemoteFolder);
        if (!Directory.Exists(folder)) throw new InvalidOperationException($"{Profile.RemoteFolder} can't be reached or doesn't exist. Open it once in Windows Explorer to sign in to the share.");
        NotALink(Profile.RemoteFolder);
        var probe = Path.Combine(folder, $".vx-probe-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
        }
        catch (UnauthorizedAccessException) when (Browsing) { }
        catch (UnauthorizedAccessException) { throw new UnauthorizedAccessException($"No write permission in {Profile.RemoteFolder}."); }
        long? free = null;
        try { if (!folder.StartsWith(@"\\", StringComparison.Ordinal)) free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        return new DestinationCapabilities(Resume: false, RemoteHashMethod.ReadBackCompare, AtomicReplace: true, free, "",
            folder.StartsWith(@"\\", StringComparison.Ordinal) ? "Windows file sharing (SMB) with your Windows sign-in" : "A folder on this PC");
    }, ct);

    public Task<bool> ExistsAsync(string remotePath, CancellationToken ct) => Task.FromResult(File.Exists(Os(remotePath)));

    public async Task<string?> RemoteSha256Async(string remotePath, CancellationToken ct)
    {
        if (!File.Exists(Os(remotePath))) return null;
        await using var s = ThrottledStream.Wrap(new FileStream(Os(remotePath), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true), DownloadLimiter, ct);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct).ConfigureAwait(false)).ToLowerInvariant();
    }

    public Task<long?> RemoteSizeAsync(string remotePath, CancellationToken ct) =>
        Task.FromResult(File.Exists(Os(remotePath)) ? new FileInfo(Os(remotePath)).Length : (long?)null);

    public async Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct)
    {
        NotALink(remotePath);
        await using var source = ThrottledStream.Wrap(File.OpenRead(localPath), UploadLimiter, ct);
        /* Write-through: on a share, each write is on the server before it counts, so the read-back check that
           follows is not just answered from this PC's cache of what was sent. */
        await using var target = new FileStream(Os(remotePath), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await Copy(source, target, progress, 0, ct).ConfigureAwait(false);
        /* On the disk before the rename that publishes it: after a power cut the name never points at missing data. */
        target.Flush(flushToDisk: true);
    }

    public Task CopyAsync(string from, string to, CancellationToken ct) => Task.Run(() =>
    {
        NotALink(to);
        File.Copy(Os(from), Os(to), overwrite: false);
    }, ct);

    public Task<bool> PublishAsync(string stagedPath, string finalPath, CancellationToken ct) => Task.Run(() =>
    {
        NotALink(finalPath);
        /* A rename in the same folder: anyone opening the file sees the old one or the new one, never half. */
        File.Move(Os(stagedPath), Os(finalPath), overwrite: true);
        return true;
    }, ct);

    public Task DeleteAsync(string remotePath, CancellationToken ct) => Task.Run(() =>
    {
        if (!File.Exists(Os(remotePath)) || LocalFiles.IsLink(Os(remotePath))) return;
        /* Never through a linked folder: that would delete a file somewhere else. */
        LocalFiles.EnsureNotLink(Os(remotePath), Os(Profile.RemoteFolder));
        File.Delete(Os(remotePath));
    }, ct);

    /// <summary>Not recursive: Windows refuses a folder that still has anything in it. Links are never followed or removed.</summary>
    public Task DeleteEmptyFolderAsync(string remotePath, CancellationToken ct) => Task.Run(() =>
    {
        var dir = new DirectoryInfo(Os(remotePath));
        if (!dir.Exists || IsLinked(dir)) return;
        LocalFiles.EnsureNotLink(Os(remotePath), Os(Profile.RemoteFolder));
        dir.Delete();
    }, ct);

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct) => Task.Run<IReadOnlyList<RemoteEntry>>(() =>
    {
        var dir = new DirectoryInfo(Os(folder));
        return dir.EnumerateFileSystemInfos().Take(RemoteLimits.MaxListing)
            /* Links and junctions are marked, so folder walks (sync, clean-up) never go through them. */
            .Select(i => new RemoteEntry(i.Name, Normal(i.FullName), i is DirectoryInfo, i is FileInfo f ? f.Length : 0, i.LastWriteTime, IsLink: IsLinked(i)))
            .ToList();
    }, ct);

    public Task CreateFolderAsync(string remotePath, CancellationToken ct) => Task.Run(() =>
    {
        NotALink(remotePath);
        Directory.CreateDirectory(Os(remotePath));
    }, ct);

    public async Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0)
    {
        await using var source = new FileStream(Os(remotePath), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
        source.Seek(resumeFrom, SeekOrigin.Begin);
        await using var throttled = ThrottledStream.Wrap(source, DownloadLimiter, ct);
        await using var target = new FileStream(localPath, resumeFrom > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true);
        await Copy(throttled, target, progress, resumeFrom, ct).ConfigureAwait(false);
    }

    public Task<DateTime?> RemoteModifiedAsync(string remotePath, CancellationToken ct) =>
        Task.FromResult(File.Exists(Os(remotePath)) ? File.GetLastWriteTimeUtc(Os(remotePath)) : (DateTime?)null);

    internal static async Task Copy(Stream from, Stream to, IProgress<long>? progress, long start, CancellationToken ct)
    {
        var buffer = new byte[1 << 20];
        var total = start;
        int n;
        while ((n = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            total += n;
            progress?.Report(total);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
