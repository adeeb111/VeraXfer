using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

// Test harness for the spike checks. Usage:
//   veraxfer links
//   veraxfer get <url> [--out <folder>] [--sha256 <hash>] [--link <id>]... [--allow-metered <id>]...

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("veraxfer links                     list network links");
    Console.WriteLine("veraxfer get <url> [--out dir] [--sha256 hash] [--link id]... [--allow-metered id]...");
    return 0;
}

using var manager = new JobManager();

if (args[0] == "links")
{
    foreach (var l in manager.Links.Discover())
        Console.WriteLine($"{l.Id}  {l}  v4={l.LocalV4} v6={l.LocalV6} allowed={manager.Links.IsAllowed(l)}");
    return 0;
}

if (args[0] != "get" || args.Length < 2)
{
    Console.Error.WriteLine("Unknown command. Try --help.");
    return 2;
}

var url = new Uri(args[1]);
string outDir = Environment.CurrentDirectory;
string? sha = null;
var pins = new List<string>();
for (var i = 2; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--out": outDir = args[++i]; break;
        case "--sha256": sha = args[++i]; break;
        case "--link": pins.Add(args[++i]); break;
        case "--allow-metered": manager.Links.AllowMetered(args[++i], true); break;
    }
}

var job = manager.Add(new DownloadRequest
{
    Url = url,
    OutputFolder = outDir,
    ExpectedSha256 = sha,
    PinnedLinks = pins.Count > 0 ? pins : null,
});

Console.CancelKeyPress += (_, e) => { e.Cancel = true; job.Pause(); };

while (job.Running == null || !job.Running.IsCompleted)
{
    await Task.Delay(500);
    var d = job.Downloader;
    var done = d.Segments.Sum(s => s.next - s.start);
    var pct = d.Length is > 0 ? done * 100.0 / d.Length.Value : 0;
    var verdict = job.CurrentVerdict();
    Console.Write($"\r{d.State,-12} {pct,6:0.0}%  {d.Speed.Current / 1_048_576,8:0.00} MB/s  conns={d.Segments.Count(s => s.active),2}  {verdict}".PadRight(110));
}
Console.WriteLine();

var dl = job.Downloader;
Console.WriteLine($"State: {dl.State}");
if (dl.Error != null) Console.WriteLine($"Error: {dl.Error}");
if (dl.Verification != null) Console.WriteLine($"Verification: {dl.Verification.Label}  sha256={dl.Verification.ActualSha256}");
foreach (var (link, meter) in dl.PerLinkSpeed) Console.WriteLine($"Link {link}: last {meter.Current / 1_048_576:0.00} MB/s");
if (dl.FinalPath != null) Console.WriteLine($"File: {(dl.State == DownloadState.Completed ? dl.FinalPath : dl.PartPath)}");
return dl.State == DownloadState.Completed ? 0 : 1;
