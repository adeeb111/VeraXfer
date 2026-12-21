using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App.Controls;

/// <summary>
/// Every speed on the Transfers screen is read here, from one sample taken once a second, so the header,
/// a row, its details and its links show the same figure at the same time. Used on the window's thread only.
/// </summary>
internal static class ShownSpeed
{
    private static Dictionary<Guid, double> _jobs = new();
    private static Dictionary<Guid, (string Id, double Speed)[]> _links = new();

    /// <summary>All downloads together, as last sampled.</summary>
    public static double Down { get; private set; }

    public static void Take(IEnumerable<TransferJob> jobs, Func<TransferJob, double> upload)
    {
        var speeds = new Dictionary<Guid, double>();
        var links = new Dictionary<Guid, (string, double)[]>();
        double down = 0;
        foreach (var job in jobs)
        {
            var d = job.Downloader;
            var downloading = Downloading(job);
            if (downloading) { speeds[job.Id] = d!.Speed.Current; down += speeds[job.Id]; }
            else if (job.State == JobState.Delivering) speeds[job.Id] = upload(job);
            if (d != null)
                lock (d.PerLinkSpeed) links[job.Id] = d.PerLinkSpeed.Select(kv => (kv.Key, downloading ? kv.Value.Current : 0)).ToArray();
        }
        _jobs = speeds;
        _links = links;
        Down = down;
    }

    /// <summary>0 once it stops, even before the next sample.</summary>
    public static double Of(TransferJob job) =>
        Downloading(job) || job.State == JobState.Delivering ? _jobs.GetValueOrDefault(job.Id) : 0;

    public static (string Id, double Speed)[] LinksOf(TransferJob job) =>
        _links.TryGetValue(job.Id, out var l) ? (Downloading(job) ? l : l.Select(x => (x.Id, 0d)).ToArray()) : Array.Empty<(string, double)>();

    private static bool Downloading(TransferJob job) => job.State == JobState.Running && job.Downloader?.State == DownloadState.Downloading;
}
