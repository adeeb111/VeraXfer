using System.Globalization;
using System.Text.Json;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

namespace Veraxfer.Engine.Flows;

/// <summary>
/// What a flow delivered, in History: a file it downloaded says so on its own line, everything else is on one line for the run.
/// Written again after each go and after a roll back, so there is always one line, and it says how things are now.
/// </summary>
public static class FlowHistory
{
    /// <param name="folder">The run's own folder: only downloads in it are the flow's own.</param>
    public static void Write(FlowRun run, string folder, HistoryStore history, Func<string, DestinationProfile?> server)
    {
        string Protocol(string name) => server(name)?.Protocol.ToString().ToUpperInvariant() ?? "";
        List<(FlowStep Step, FlowDelivery D, DateTime At)> sent;
        List<FlowFile> files;
        string name;
        lock (run)
        {
            /* The latest word on each file and server; a try of an earlier go that never arrived no longer matters. */
            sent = run.Plan.Steps.SelectMany(p =>
            {
                var r = run.For(p);
                return r.Deliveries.GroupBy(d => (d.Server, d.File)).Select(g => g.Last()).Where(d => d.Ok || d.Round == r.Round).Select(d => (p, d, r.Finished ?? DateTime.Now));
            }).ToList();
            files = run.Files.ToList();
            name = (run.Plan.Name + " " + run.Tag).Trim();
        }
        if (sent.Count == 0) return;
        static string Outcome(FlowDelivery d) => d.RolledBack ? "Rolled back" : d.MovedAway ? "Moved away" : d.AlreadyThere ? "Skipped (already there)" : d.Ok ? "Delivered" : "Failed: " + (d.MaybePlaced ? "not confirmed" : d.Note);

        var known = history.All.Where(r => r.LocalPath != null).ToLookup(r => r.LocalPath!, StringComparer.OrdinalIgnoreCase);
        var own = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in files.Where(f => f.Path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        {
            if (known[f.Path].FirstOrDefault(r => r.Sha256 == f.Sha256) is not { } was) continue;
            var here = sent.Where(x => x.D.File == f.Name && x.D.Sha256 == f.Sha256).ToList();
            if (here.Count == 0) continue;
            /* A copy: a window may be showing the one in the list. */
            var record = JsonSerializer.Deserialize<TransferRecord>(JsonSerializer.Serialize(was, JsonFile.Options), JsonFile.Options)!;
            record.Deliveries = here.Select(x => new DeliveryRecord
            {
                Destination = x.D.Server, RemotePath = x.D.RemotePath, Outcome = Outcome(x.D), Verification = x.D.Check, BackupPath = x.D.RolledBack ? null : x.D.Previous,
                Protocol = Protocol(x.D.Server), At = x.At,
            }).ToList();
            record.Transport = record.Transport?.Replace("→ This PC", "→ " + string.Join(", ", record.Deliveries.Select(d => d.Protocol).Distinct()), StringComparison.Ordinal);
            history.Upsert(record);
            own.Add(f.Name + "\n" + f.Sha256);
        }

        var rest = sent.Where(x => !own.Contains(x.D.File + "\n" + x.D.Sha256)).ToList();
        if (rest.Count == 0) return;
        var good = rest.Count(x => x.D.Ok);
        /* One line per server and outcome: a website has thousands of pages. */
        var places = rest.GroupBy(x => (x.Step.Id, x.D.Server, What: Outcome(x.D))).Select(g => new DeliveryRecord
        {
            Destination = g.Key.Server, RemotePath = g.Count() == 1 ? g.First().D.RemotePath : RemotePath.Folder(g.OrderBy(x => x.D.RemotePath.Length).First().D.RemotePath),
            Outcome = g.Count() == 1 || g.Key.What.Contains(':', StringComparison.Ordinal) ? g.Key.What : $"{g.Key.What}: {g.Count().ToString("N0", CultureInfo.CurrentCulture)} files",
            /* Mixed: only as good as the weakest. */
            Verification = g.Select(x => x.D.Check).Distinct().Count() == 1 ? g.First().D.Check : nameof(RemoteCheckLevel.SizeOnly),
            Protocol = Protocol(g.Key.Server), At = g.Max(x => x.At),
        }).ToList();
        var one = rest.Select(x => x.D.Sha256).Distinct().Count() == 1 ? files.FirstOrDefault(f => f.Sha256 == rest[0].D.Sha256) : null;
        var shas = rest.Select(x => x.D.Sha256).ToHashSet(StringComparer.Ordinal);
        history.Upsert(new TransferRecord
        {
            Id = run.Id, Source = "VeraXfer flow", FileName = one?.Leaf ?? name, Sha256 = one?.Sha256, Size = one?.Size ?? files.Where(f => shas.Contains(f.Sha256)).Sum(f => f.Size),
            Started = run.Started, Finished = run.Finished ?? DateTime.Now, Recipe = "Flow: " + run.Plan.Name,
            State = (good == rest.Count ? JobState.Completed : good > 0 ? JobState.PartlyDelivered : JobState.Failed).ToString(),
            Verification = rest.Any(x => x.D.RolledBack) ? "Rolled back" : places.All(p => p.Verification is "" or nameof(RemoteCheckLevel.Verified)) ? "Verified at every destination" : "Not checked",
            Proof = "The files' SHA-256, calculated here. The flow's passport names each file.",
            Transport = "This PC → " + string.Join(", ", places.Select(p => p.Protocol).Distinct()), Deliveries = places,
        });
    }
}
