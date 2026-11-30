using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Store;

// Test harness for the spike checks. Usage:
//   vxcli links
//   vxcli compare <url> [--allow-metered <id>]...
//   vxcli get <url> [--out <folder>] [--sha256 <hash>] [--link <id>]... [--allow-metered <id>]... [--limit <Mbps>]

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("vxcli links                        list network links");
    Console.WriteLine("vxcli compare <url>                fetch the same URL over each allowed link for 5 s");
    Console.WriteLine("vxcli get <url> [--out dir] [--sha256 hash] [--link id]... [--allow-metered id]... [--limit Mbps]");
    return 0;
}

using var manager = new JobManager(new Settings());

var opts = new Dictionary<string, List<string>>();
for (var i = 1; i < args.Length; i++)
{
    if (args[i].StartsWith("--") && i + 1 < args.Length)
    {
        if (!opts.TryGetValue(args[i], out var list)) opts[args[i]] = list = new List<string>();
        list.Add(args[++i]);
    }
}
foreach (var id in opts.GetValueOrDefault("--allow-metered") ?? new()) manager.Links.AllowMetered(id, true);

if (args[0] == "links")
{
    foreach (var l in manager.Links.Discover())
        Console.WriteLine($"{l.Id}  {l}  v4={l.LocalV4} v6={l.LocalV6} allowed={manager.Links.IsAllowed(l)}");
    return 0;
}

if (args[0] == "compare" && args.Length >= 2)
{
    var results = await LinkComparer.CompareAsync(new Uri(args[1]), manager.Links.AllowedLinks(), TimeSpan.FromSeconds(5), CancellationToken.None);
    foreach (var r in results)
        Console.WriteLine($"{r.Link.Name,-30} {r.BytesPerSecond / 1_048_576,8:0.00} MB/s  {(r.FirstByte is { } fb ? $"first byte {fb.TotalMilliseconds,6:0} ms" : "failed")}  {r.Error}");
    return 0;
}

if (args[0] != "get" || args.Length < 2)
{
    Console.Error.WriteLine("Unknown command. Try --help.");
    return 2;
}

if (opts.GetValueOrDefault("--limit")?.FirstOrDefault() is { } lim && double.TryParse(lim, out var mbps)) manager.Limiter.LimitMbps = mbps;
var pins = opts.GetValueOrDefault("--link");
var job = manager.AddDownload(new DownloadRequest
{
    Url = new Uri(args[1]),
    OutputFolder = opts.GetValueOrDefault("--out")?.FirstOrDefault() ?? Environment.CurrentDirectory,
    ExpectedSha256 = opts.GetValueOrDefault("--sha256")?.FirstOrDefault(),
    PinnedLinks = pins,
});

Console.CancelKeyPress += (_, e) => { e.Cancel = true; job.Pause(); };

while (job.State is JobState.Queued or JobState.Running or JobState.Delivering)
{
    await Task.Delay(500);
    var d = job.Downloader;
    if (d == null) continue;
    var pct = d.Length is > 0 ? d.BytesDone * 100.0 / d.Length.Value : 0;
    Console.Write($"\r{d.State,-12} {pct,6:0.0}%  {d.Speed.Current / 1_048_576,8:0.00} MB/s  conns={d.Segments.Count(s => s.active),2}  {job.CurrentVerdict()}".PadRight(110));
}
Console.WriteLine();

var dl = job.Downloader!;
Console.WriteLine($"State: {job.State}");
if (job.Error != null) Console.WriteLine($"Error: {job.Error}");
if (dl.Verification != null) Console.WriteLine($"Verification: {dl.Verification.Label} ({dl.Verification.Source})  sha256={dl.Verification.ActualSha256}");
foreach (var (link, meter) in dl.PerLinkSpeed) Console.WriteLine($"Link {dl.LinkNames.GetValueOrDefault(link, link)}: last {meter.Current / 1_048_576:0.00} MB/s");
foreach (var dropped in dl.DroppedLinks) Console.WriteLine($"Dropped link: {dl.LinkNames.GetValueOrDefault(dropped, dropped)}");
Console.WriteLine($"File: {job.LocalPath}");
return job.State == JobState.Completed ? 0 : 1;
