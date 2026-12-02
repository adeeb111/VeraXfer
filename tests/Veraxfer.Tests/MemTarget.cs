using Veraxfer.Engine.Delivery;

namespace Veraxfer.Tests;

/// <summary>An in-memory server for tests: folders and files keyed by full '/' path.</summary>
public sealed class MemTarget : IDeliveryTarget, IRemotePermissions
{
    public readonly SortedDictionary<string, byte[]> Files = new(StringComparer.Ordinal);
    public readonly SortedSet<string> Folders = new(StringComparer.Ordinal) { "/" };
    public readonly Dictionary<string, int> Modes = new(StringComparer.Ordinal);

    public MemTarget Dir(string path)
    {
        var parts = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var at = "";
        foreach (var p in parts) { at += "/" + p; Folders.Add(at); }
        return this;
    }

    public MemTarget File(string path, int size = 1)
    {
        Dir(Parent(path));
        Files[path] = new byte[size];
        return this;
    }

    private static string Parent(string p) { var i = p.LastIndexOf('/'); return i <= 0 ? "/" : p[..i]; }

    public DestinationProfile Profile { get; } = new() { Name = "mem" };
    public bool Encrypted => true;
    public Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct) => Task.FromResult<DestinationCapabilities>(null!);
    public Task<bool> ExistsAsync(string p, CancellationToken ct) => Task.FromResult(Files.ContainsKey(p) || Folders.Contains(p.TrimEnd('/') is "" ? "/" : p.TrimEnd('/')));
    public Task<string?> RemoteSha256Async(string p, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<long?> RemoteSizeAsync(string p, CancellationToken ct) => Task.FromResult(Files.TryGetValue(p, out var b) ? (long?)b.Length : null);
    public Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct)
    {
        Files[remotePath] = System.IO.File.ReadAllBytes(localPath);
        return Task.CompletedTask;
    }
    public Task CopyAsync(string from, string to, CancellationToken ct) { Files[to] = Files[from]; return Task.CompletedTask; }
    public Task<bool> PublishAsync(string staged, string final, CancellationToken ct)
    {
        if (Folders.Contains(staged))
        {
            foreach (var f in Folders.Where(f => f == staged || f.StartsWith(staged + "/")).ToList()) { Folders.Remove(f); Folders.Add(final + f[staged.Length..]); }
            foreach (var k in Files.Keys.Where(k => k.StartsWith(staged + "/")).ToList()) { Files[final + k[staged.Length..]] = Files[k]; Files.Remove(k); }
        }
        else { Files[final] = Files[staged]; Files.Remove(staged); }
        return Task.FromResult(false);
    }
    public Task DeleteAsync(string p, CancellationToken ct) { Files.Remove(p); return Task.CompletedTask; }
    public Task CreateFolderAsync(string p, CancellationToken ct) { Folders.Add(p); return Task.CompletedTask; }
    public Task DeleteEmptyFolderAsync(string p, CancellationToken ct)
    {
        if (Files.Keys.Any(k => k.StartsWith(p + "/")) || Folders.Any(f => f.StartsWith(p + "/"))) throw new IOException($"{p} isn't empty.");
        Folders.Remove(p);
        return Task.CompletedTask;
    }
    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct)
    {
        var f = folder == "/" ? "" : folder.TrimEnd('/');
        bool Child(string path) => path.StartsWith(f + "/") && path.IndexOf('/', f.Length + 1) < 0 && path != f;
        var list = Folders.Where(Child).Select(d => new RemoteEntry(d[(f.Length + 1)..], d, true, 0, default, Modes.GetValueOrDefault(d, 0x1ED)))
            .Concat(Files.Where(kv => Child(kv.Key)).Select(kv => new RemoteEntry(kv.Key[(f.Length + 1)..], kv.Key, false, kv.Value.Length, default, Modes.GetValueOrDefault(kv.Key, 0x1A4))))
            .ToList();
        return Task.FromResult<IReadOnlyList<RemoteEntry>>(list);
    }
    public Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0)
    {
        System.IO.File.WriteAllBytes(localPath, Files[remotePath]);
        return Task.CompletedTask;
    }
    public Task<DateTime?> RemoteModifiedAsync(string p, CancellationToken ct) => Task.FromResult<DateTime?>(null);
    public Task SetModeAsync(string p, int mode, CancellationToken ct) { Modes[p] = mode; return Task.CompletedTask; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
