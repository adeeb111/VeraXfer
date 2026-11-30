using Veraxfer.Engine.Store;

namespace Veraxfer.Engine.Download;

public sealed record ReleaseNews(TransferRecord Record, UpdateResult Result, string Key);

/// <summary>
/// Opt-in: every few days, the update check for downloaded software (GitHub releases, and program files
/// from web addresses). It only says what is new; it never downloads. Each new version is mentioned once.
/// </summary>
public static class ReleaseWatch
{
    public const int MaxSources = 30;
    private static readonly string[] ProgramEndings = { ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".zip", ".7z" };

    public static bool Due(DateTime? last, DateTime now, int days) =>
        last is not { } l || now - l >= TimeSpan.FromDays(Math.Clamp(days, 1, 90));

    /// <summary>The newest finished download per source, software only, newest first, at most <see cref="MaxSources"/>.</summary>
    public static List<TransferRecord> Candidates(IEnumerable<TransferRecord> history) => history
        .Where(r => r.State == "Completed" && IsSoftware(r))
        .GroupBy(r => SourceKey(r), StringComparer.OrdinalIgnoreCase)
        .Select(g => g.OrderByDescending(r => r.Finished).First())
        .OrderByDescending(r => r.Finished)
        .Take(MaxSources)
        .ToList();

    /// <summary>GitHub releases are matched by owner/repo, so two versions of one program count once.</summary>
    public static string SourceKey(TransferRecord r) =>
        GitHubReleases.TryParse(r.Source, out var owner, out var repo, out _, out _) ? $"github:{owner}/{repo}" : r.Source;

    private static bool IsSoftware(TransferRecord r)
    {
        if (GitHubReleases.TryParse(r.Source, out _, out _, out var tag, out var asset) && tag != null && asset != null) return true;
        return Uri.TryCreate(r.Source, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
            && ProgramEndings.Any(e => r.FileName.EndsWith(e, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Checks each candidate, one at a time; returns what is new and not shown before. Errors skip that source.</summary>
    public static async Task<List<ReleaseNews>> RunAsync(HttpClient http, IEnumerable<TransferRecord> history, ICollection<string> shown, CancellationToken ct)
    {
        var news = new List<ReleaseNews>();
        foreach (var r in Candidates(history))
        {
            ct.ThrowIfCancellationRequested();
            UpdateResult result;
            try { result = await SoftwareCheck.CheckUpdateAsync(http, r, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException) { continue; }
            if (result.Kind is not (UpdateKind.Newer or UpdateKind.Changed)) continue;
            var key = $"{SourceKey(r)}|{result.NewTag ?? result.Text}";
            if (shown.Contains(key)) continue;
            news.Add(new ReleaseNews(r, result, key));
        }
        return news;
    }
}
