using Veraxfer.Engine.Download;

namespace Veraxfer.Engine.Delivery;

public enum SyncAction { Same, CreateFolder, Upload, Replace, Remove }

/// <summary>One line of a sync preview. Relative uses '/' between folders; RemoteDir is the server folder it lands in.</summary>
public sealed record SyncStep(SyncAction Action, string Relative, string RemoteDir, string Name, string? LocalPath, string? RemotePath, long? Size);

public sealed record SyncFile(string Relative, long Size, string Path);

public sealed record SyncPlan(List<SyncStep> Steps, bool Truncated, int SkippedNames)
{
    public int Count(SyncAction a) => Steps.Count(s => s.Action == a);
}

/// <summary>
/// One-way sync, this PC → server, whole tree. It is always previewed before anything happens.
/// Removing server files that are not on this PC is off by default; when on, they are moved into
/// <c>.veraxfer-removed/&lt;time&gt;/</c> on the server rather than deleted, and folders are never removed.
/// </summary>
public static class FolderSync
{
    public const string RemovedFolder = ".veraxfer-removed";
    public const int MaxDepth = 32, MaxFiles = 20_000;

    /// <summary>The plan from two listings. Pure: no disk or network, so it is easy to test.</summary>
    public static SyncPlan Plan(IEnumerable<string> localDirs, IEnumerable<SyncFile> localFiles,
        IEnumerable<string> remoteDirs, IEnumerable<SyncFile> remoteFiles, string remoteRoot, bool removeExtras,
        bool truncated = false, int skippedNames = 0)
    {
        var steps = new List<SyncStep>();
        var there = remoteFiles.GroupBy(f => f.Relative, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var thereDirs = remoteDirs.ToHashSet(StringComparer.Ordinal);
        var here = localFiles.GroupBy(f => f.Relative, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        /* Folders first, parents before children. */
        foreach (var d in localDirs.Distinct(StringComparer.Ordinal).Where(d => !thereDirs.Contains(d)).OrderBy(d => d.Count(c => c == '/')).ThenBy(d => d, StringComparer.Ordinal))
            steps.Add(new SyncStep(SyncAction.CreateFolder, d, RemoteOf(remoteRoot, Parent(d)), Leaf(d), null, RemoteOf(remoteRoot, d), null));

        foreach (var (rel, f) in here.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var dir = RemoteOf(remoteRoot, Parent(rel));
            if (!there.TryGetValue(rel, out var r)) steps.Add(new SyncStep(SyncAction.Upload, rel, dir, Leaf(rel), f.Path, null, f.Size));
            else steps.Add(new SyncStep(r.Size == f.Size ? SyncAction.Same : SyncAction.Replace, rel, dir, Leaf(rel), f.Path, r.Path, f.Size));
        }

        if (removeExtras)
        {
            /* Windows names ignore case; a server file that differs only in case is the same file renamed, so it stays. */
            var hereAnyCase = here.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (rel, r) in there.Where(kv => !hereAnyCase.Contains(kv.Key)).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                steps.Add(new SyncStep(SyncAction.Remove, rel, RemoteOf(remoteRoot, Parent(rel)), Leaf(rel), null, r.Path, r.Size));
        }
        return new SyncPlan(steps, truncated, skippedNames);
    }

    /// <summary>Reads both trees, then plans. Links on this PC are never followed; odd server names are skipped and counted.</summary>
    public static async Task<SyncPlan> PlanAsync(string localRoot, string remoteRoot, IDeliveryTarget target, bool removeExtras,
        IProgress<string>? progress, CancellationToken ct)
    {
        var localDirs = new List<string>();
        var localFiles = new List<SyncFile>();
        var truncated = false;
        void WalkLocal(DirectoryInfo dir, string rel, int depth)
        {
            if (depth > MaxDepth) { truncated = true; return; }
            foreach (var f in dir.EnumerateFiles().Where(f => !LocalFiles.IsLink(f.FullName)))
            {
                if (localFiles.Count >= MaxFiles) { truncated = true; return; }
                localFiles.Add(new SyncFile(Join(rel, f.Name), f.Length, f.FullName));
            }
            foreach (var d in dir.EnumerateDirectories().Where(d => d.LinkTarget == null && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                var child = Join(rel, d.Name);
                localDirs.Add(child);
                WalkLocal(d, child, depth + 1);
            }
        }
        progress?.Report("Reading this PC's folder…");
        WalkLocal(new DirectoryInfo(localRoot), "", 1);

        var remoteDirs = new List<string>();
        var remoteFiles = new List<SyncFile>();
        var skipped = 0;
        async Task WalkRemote(string path, string rel, int depth)
        {
            if (depth > MaxDepth) { truncated = true; return; }
            ct.ThrowIfCancellationRequested();
            progress?.Report("Reading the server: " + (rel.Length == 0 ? remoteRoot : rel));
            foreach (var e in await target.ListAsync(path, ct).ConfigureAwait(false))
            {
                if (e.Name is "." or "..") continue;
                if (rel.Length == 0 && e.Name == RemovedFolder) continue;
                /* Half-finished uploads of ours are not files of the user's. */
                if (e.Name.StartsWith(".vx-", StringComparison.Ordinal) && e.Name.EndsWith(".part", StringComparison.Ordinal)) continue;
                if (!IsPlainName(e.Name)) { skipped++; continue; }
                /* A link or junction is never walked into: what is behind it is not in this folder, so it is never moved or removed. */
                if (e.IsLink) { skipped++; continue; }
                var child = Join(rel, e.Name);
                if (e.IsDirectory)
                {
                    remoteDirs.Add(child);
                    await WalkRemote(RemotePath.Combine(path, e.Name), child, depth + 1).ConfigureAwait(false);
                }
                else if (remoteFiles.Count < MaxFiles * 2) remoteFiles.Add(new SyncFile(child, e.Size, RemotePath.Combine(path, e.Name)));
                else truncated = true;
            }
        }
        await WalkRemote(remoteRoot, "", 1).ConfigureAwait(false);
        /* A cut-short server listing could make present files look missing: removing is refused then. */
        return Plan(localDirs, localFiles, remoteDirs, remoteFiles, remoteRoot, removeExtras && !truncated, truncated, skipped);
    }

    /// <summary>Same-size pairs confirmed by SHA-256; a pair that differs becomes Replace. Server can't say → stays Same.</summary>
    public static async Task<SyncPlan> CheckContentsAsync(SyncPlan plan, IDeliveryTarget target, IProgress<string>? progress, CancellationToken ct)
    {
        var steps = new List<SyncStep>(plan.Steps.Count);
        foreach (var s in plan.Steps)
        {
            if (s.Action != SyncAction.Same) { steps.Add(s); continue; }
            ct.ThrowIfCancellationRequested();
            progress?.Report("Checking " + s.Relative);
            var local = (await Verify.HashVerifier.VerifyAsync(s.LocalPath!, null, ct).ConfigureAwait(false)).ActualSha256;
            var remote = await target.RemoteSha256Async(s.RemotePath!, ct).ConfigureAwait(false);
            steps.Add(remote != null && !string.Equals(local, remote, StringComparison.OrdinalIgnoreCase) ? s with { Action = SyncAction.Replace } : s);
        }
        return plan with { Steps = steps };
    }

    /// <summary>Creates the missing folders on the server, parents first.</summary>
    public static async Task CreateFoldersAsync(SyncPlan plan, IDeliveryTarget target, CancellationToken ct)
    {
        foreach (var s in plan.Steps.Where(s => s.Action == SyncAction.CreateFolder))
            await target.CreateFolderAsync(s.RemotePath!, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves the plan's Remove files into <c>.veraxfer-removed/&lt;time&gt;/</c> under the root, keeping their folders.
    /// Nothing is deleted. Returns the backup folder and how many files went into it.
    /// </summary>
    public static async Task<(string Folder, int Moved)> MoveAsideAsync(SyncPlan plan, string remoteRoot, IDeliveryTarget target, DateTime nowUtc, CancellationToken ct)
    {
        var removes = plan.Steps.Where(s => s.Action == SyncAction.Remove).ToList();
        var stamp = nowUtc.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var top = RemotePath.Combine(remoteRoot, RemovedFolder);
        var backup = RemotePath.Combine(top, stamp);
        if (removes.Count == 0) return (backup, 0);
        await target.CreateFolderAsync(top, ct).ConfigureAwait(false);
        await target.CreateFolderAsync(backup, ct).ConfigureAwait(false);
        var made = new HashSet<string>(StringComparer.Ordinal);
        var moved = 0;
        foreach (var s in removes)
        {
            ct.ThrowIfCancellationRequested();
            var dir = backup;
            foreach (var seg in Parent(s.Relative).Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                dir = RemotePath.Combine(dir, seg);
                if (made.Add(dir)) await target.CreateFolderAsync(dir, ct).ConfigureAwait(false);
            }
            await target.PublishAsync(s.RemotePath!, RemotePath.Combine(dir, s.Name), ct).ConfigureAwait(false);
            moved++;
        }
        return (backup, moved);
    }

    public sealed record RemovedBatch(string Path, DateTime TakenUtc, int Files, long Bytes);

    /// <summary>The backup folders sync made under <c>.veraxfer-removed</c>, oldest first, with what is in each.</summary>
    public static async Task<List<RemovedBatch>> ListRemovedAsync(IDeliveryTarget target, string remoteRoot, CancellationToken ct)
    {
        var top = RemotePath.Combine(remoteRoot, RemovedFolder);
        /* On a share, by FTP and on another PC "exists" means a file, so a folder is looked for in the listing. */
        if (!await target.ExistsAsync(top, ct).ConfigureAwait(false)
            && !(await target.ListAsync(remoteRoot, ct).ConfigureAwait(false)).Any(e => e.IsDirectory && !e.IsLink && e.Name == RemovedFolder)) return new();
        var batches = new List<RemovedBatch>();
        foreach (var e in await target.ListAsync(top, ct).ConfigureAwait(false))
        {
            /* Only folders this code named; anything else someone put there is left alone. */
            /* A flow adds a part nobody can guess after the time. */
            var time = e.Name.Length > 16 && e.Name[15] == '-' && e.Name.Skip(16).All(char.IsAsciiHexDigitLower) ? e.Name[..15] : e.Name;
            if (!e.IsDirectory || e.IsLink || !DateTime.TryParseExact(time, "yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var when)) continue;
            var (files, bytes) = await CountAsync(target, RemotePath.Combine(top, e.Name), 1, ct).ConfigureAwait(false);
            batches.Add(new RemovedBatch(RemotePath.Combine(top, e.Name), when, files, bytes));
        }
        return batches.OrderBy(b => b.TakenUtc).ToList();
    }

    /// <summary>Backup batches older than the given age.</summary>
    public static List<RemovedBatch> OlderThan(IEnumerable<RemovedBatch> batches, DateTime nowUtc, TimeSpan age) =>
        batches.Where(b => nowUtc - b.TakenUtc >= age).ToList();

    /// <summary>
    /// Permanently deletes one backup batch: its files, then its folders from the deepest up. Links are
    /// removed as links and never followed. Only paths inside <c>.veraxfer-removed</c> are accepted.
    /// </summary>
    public static async Task<int> DeleteBatchAsync(IDeliveryTarget target, string remoteRoot, RemovedBatch batch, CancellationToken ct)
    {
        var top = RemotePath.Combine(remoteRoot, RemovedFolder);
        if (!batch.Path.StartsWith(top + "/", StringComparison.Ordinal) || batch.Path.IndexOf('/', top.Length + 1) >= 0)
            throw new ArgumentException("Only a backup folder made by sync can be cleaned up.");
        var deleted = 0;
        async Task Walk(string folder, int depth)
        {
            if (depth > MaxDepth) throw new IOException($"{folder} is nested too deeply to clean up safely.");
            foreach (var e in await target.ListAsync(folder, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (e.Name is "." or "..") continue;
                var path = RemotePath.Combine(folder, e.Name);
                if (e.IsDirectory && !e.IsLink) await Walk(path, depth + 1).ConfigureAwait(false);
                else { await target.DeleteAsync(path, ct).ConfigureAwait(false); deleted++; }
            }
            await target.DeleteEmptyFolderAsync(folder, ct).ConfigureAwait(false);
        }
        await Walk(batch.Path, 1).ConfigureAwait(false);
        return deleted;
    }

    private static async Task<(int Files, long Bytes)> CountAsync(IDeliveryTarget target, string folder, int depth, CancellationToken ct)
    {
        if (depth > MaxDepth) return (0, 0);
        int files = 0;
        long bytes = 0;
        foreach (var e in await target.ListAsync(folder, ct).ConfigureAwait(false))
        {
            if (e.Name is "." or "..") continue;
            if (e.IsDirectory && !e.IsLink)
            {
                var (f, b) = await CountAsync(target, RemotePath.Combine(folder, e.Name), depth + 1, ct).ConfigureAwait(false);
                files += f;
                bytes += b;
            }
            else { files++; bytes += e.Size; }
        }
        return (files, bytes);
    }

    /// <summary>The server path of a relative path; every segment goes through <see cref="RemotePath.Combine"/>.</summary>
    public static string RemoteOf(string root, string relative) =>
        relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Aggregate(root, RemotePath.Combine);

    private static bool IsPlainName(string name)
    {
        if (name.Length == 0 || name is "." or ".." || name.Contains('/') || name.Contains('\\')) return false;
        return !name.Any(char.IsControl);
    }

    private static string Join(string rel, string name) => rel.Length == 0 ? name : rel + "/" + name;
    private static string Parent(string rel) { var i = rel.LastIndexOf('/'); return i < 0 ? "" : rel[..i]; }
    private static string Leaf(string rel) { var i = rel.LastIndexOf('/'); return i < 0 ? rel : rel[(i + 1)..]; }
}
