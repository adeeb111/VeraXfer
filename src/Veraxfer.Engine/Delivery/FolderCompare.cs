namespace Veraxfer.Engine.Delivery;

public enum CompareState { Same, SameSize, Different, OnlyHere, OnlyThere }

public sealed record CompareRow(string Name, CompareState State, long? LocalSize, long? RemoteSize, string? LocalPath, string? RemotePath);

/// <summary>
/// One local folder against one server folder, files only (not subfolders). By size first; with
/// "check contents" a same-size pair is confirmed by SHA-256 on both sides. It never deletes anything:
/// the actions it offers are uploading what is missing or different, and fetching what is only on the server.
/// </summary>
public static class FolderCompare
{
    public static List<CompareRow> BySize(IEnumerable<FileInfo> local, IEnumerable<RemoteEntry> remote)
    {
        var here = local.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var there = remote.Where(e => !e.IsDirectory).GroupBy(e => e.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var rows = new List<CompareRow>();
        foreach (var (name, f) in here)
        {
            if (!there.TryGetValue(name, out var r)) rows.Add(new CompareRow(name, CompareState.OnlyHere, f.Length, null, f.FullName, null));
            else rows.Add(new CompareRow(name, f.Length == r.Size ? CompareState.SameSize : CompareState.Different, f.Length, r.Size, f.FullName, r.FullPath));
        }
        foreach (var (name, r) in there.Where(kv => !here.ContainsKey(kv.Key)))
            rows.Add(new CompareRow(name, CompareState.OnlyThere, null, r.Size, null, r.FullPath));
        return rows.OrderBy(r => r.State == CompareState.SameSize).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Confirms same-size pairs by SHA-256: Same, Different, or still SameSize when the server can't say.</summary>
    public static async Task<List<CompareRow>> CheckContentsAsync(IReadOnlyList<CompareRow> rows, IDeliveryTarget target, IProgress<string>? progress, CancellationToken ct)
    {
        var result = new List<CompareRow>(rows.Count);
        foreach (var row in rows)
        {
            if (row.State != CompareState.SameSize) { result.Add(row); continue; }
            ct.ThrowIfCancellationRequested();
            progress?.Report(row.Name);
            var local = (await Verify.HashVerifier.VerifyAsync(row.LocalPath!, null, ct).ConfigureAwait(false)).ActualSha256;
            var remote = await target.RemoteSha256Async(row.RemotePath!, ct).ConfigureAwait(false);
            result.Add(row with
            {
                State = remote == null ? CompareState.SameSize
                    : string.Equals(local, remote, StringComparison.OrdinalIgnoreCase) ? CompareState.Same : CompareState.Different,
            });
        }
        return result;
    }
}
