using System.IO.Compression;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Verify;

namespace Veraxfer.Engine.Flows;

/// <summary>Zip files, in and out, and downloads through VeraXfer's own queue.</summary>
public static class FlowFiles
{
    public const int MaxEntries = 50_000;
    public const long MaxUnpacked = 100L << 30;

    public static async Task<FlowFile> TakeAsync(string path, string name, string from, CancellationToken ct)
    {
        var sha = (await HashVerifier.VerifyAsync(path, null, ct).ConfigureAwait(false)).ActualSha256!;
        return new FlowFile { Name = name, Path = path, Sha256 = sha, Size = new FileInfo(path).Length, From = from };
    }

    /// <summary>
    /// Unpacks into <paramref name="folder"/>. Everything is checked before the first byte is written: names that leave the
    /// folder, links, names Windows can't keep, two entries with one name, and zips that unpack to far more than they are.
    /// </summary>
    public static async Task<List<FlowFile>> UnzipAsync(string zip, string folder, string from, CancellationToken ct)
    {
        await using var stream = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var label = Path.GetFileName(zip);
        if (archive.Entries.Count > MaxEntries) throw new InvalidDataException($"{label} has more than {MaxEntries:N0} files.");
        var plan = new List<(ZipArchiveEntry Entry, string Name)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var e in archive.Entries)
        {
            if (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\')) continue;
            if (!ChecksumList.SafeName(e.FullName, out var name) || name.Split('/').Any(p => LocalNames.Problem(p) != null))
                throw new InvalidDataException($"{label} holds a file name that isn't safe here. Nothing was unpacked.");
            /* The Unix file type, kept in the top bits: 0xA000 is a symbolic link. */
            if (((e.ExternalAttributes >> 16) & 0xF000) == 0xA000) throw new InvalidDataException($"{label} holds a link ({name}). Nothing was unpacked.");
            if (!seen.Add(name)) throw new InvalidDataException($"{label} holds {name} twice. Nothing was unpacked.");
            /* Compared before adding: two sizes near the largest number would add up to a negative one. */
            if (e.Length < 0 || e.Length > MaxUnpacked - total) throw new InvalidDataException($"{label} unpacks to far more than its size. Nothing was unpacked.");
            total += e.Length;
            plan.Add((e, name));
        }
        if (total > 1L << 30 && total / 200 > stream.Length)
            throw new InvalidDataException($"{label} unpacks to far more than its size. Nothing was unpacked.");
        /* A file and a folder of one name can't both exist. */
        if (plan.Any(p => Parents(p.Name).Any(seen.Contains))) throw new InvalidDataException($"{label} uses one name for a file and a folder.");

        var root = Path.GetFullPath(folder);
        var done = new List<FlowFile>();
        foreach (var (entry, name) in plan)
        {
            ct.ThrowIfCancellationRequested();
            var to = Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            LocalFiles.EnsureNotLink(to, root);
            await using (var input = entry.Open())
            await using (var output = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buffer = new byte[1 << 16];
                long left = entry.Length;
                int n;
                while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    /* The sizes above are what the zip claims; what comes out may not be more. */
                    if ((left -= n) < 0) throw new InvalidDataException($"{label} lies about the size of {name}.");
                    await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                }
            }
            done.Add(await TakeAsync(to, name, from, ct).ConfigureAwait(false));
        }
        return done;
    }

    private static IEnumerable<string> Parents(string name)
    {
        for (var i = name.IndexOf('/', StringComparison.Ordinal); i > 0; i = name.IndexOf('/', i + 1)) yield return name[..i];
    }

    /// <summary>One zip of the files, in name order, each checked against its SHA-256 while it is packed.</summary>
    public static async Task ZipAsync(IReadOnlyList<FlowFile> files, string to, CancellationToken ct)
    {
        if (files.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new InvalidDataException($"Two files are called {twice.Key}. Choose which with \"Which files\".");
        LocalFiles.EnsureNotLink(to);
        await using var stream = new FileStream(to, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16, useAsync: true);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var f in files.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            var entry = archive.CreateEntry(f.Name, CompressionLevel.Optimal);
            entry.LastWriteTime = File.GetLastWriteTime(f.Path) is { Year: >= 1980 and < 2107 } t ? t : new DateTime(1980, 1, 1);
            using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            await using var input = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
            await using var output = entry.Open();
            var buffer = new byte[1 << 16];
            int n;
            while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                sha.AppendData(buffer, 0, n);
                await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }
            if (!Convert.ToHexString(sha.GetHashAndReset()).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{f.Name} changed while the flow ran.");
        }
    }

    /// <summary>
    /// A download through VeraXfer's queue: it shows in Transfers, uses every link, and goes on where it stopped. Stopping the
    /// flow pauses it; running the step again takes the same one up.
    /// </summary>
    public static Func<DownloadRequest, Action<double?, string>, CancellationToken, Task<FlowFetched>> Through(JobManager manager) => async (request, say, ct) =>
    {
        var job = manager.Jobs.FirstOrDefault(j => j.Kind == JobKind.Download && j.Request is { } r && r.Url == request.Url
            && string.Equals(r.OutputFolder, request.OutputFolder, StringComparison.OrdinalIgnoreCase) && j.State != JobState.Completed);
        /* As asked: no category recipe may send it to a server on its own. */
        if (job == null) job = manager.AddDownload(request with { AsAsked = true, DeliverTo = null, Recipe = null });
        else manager.Resume(job);
        while (true)
        {
            if (job.Removed) throw new InvalidOperationException("The download was removed from Transfers.");
            switch (job.State)
            {
                case JobState.Completed when job.LocalPath is { } path: return new FlowFetched(path, job.Verification);
                case JobState.VerificationFailed:
                    throw new InvalidDataException(job.Verification?.State == VerificationState.VerificationFailed || job.Error == null ? "The download doesn't match its SHA-256." : job.Error);
                case JobState.Failed: throw new IOException(job.Error ?? "The download failed.");
                default:
                    say(job.TotalBytes is > 0 and var all ? Math.Min(1, job.ProgressBytes / (double)all) : null,
                        job.State == JobState.Paused ? $"{job.DisplayName} is paused in Transfers" : "Downloading " + job.DisplayName);
                    break;
            }
            try { await Task.Delay(250, ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                manager.Pause(job);
                /* Until it has let go of its files: gone on with sooner, the step would find it still stopping, and then wait for a paused download. */
                if (job.Running is { } stopping)
                {
                    try { await stopping.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception) { /* Slow to stop, or it ended badly: either way the flow stops now. */ }
                }
                throw;
            }
        }
    };
}
