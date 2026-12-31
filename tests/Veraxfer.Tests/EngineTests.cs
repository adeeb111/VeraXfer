using System.Net;
using System.Security.Cryptography;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Doctor;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;
using Xunit;

namespace Veraxfer.Tests;

public class SegmentPlanTests
{
    [Fact]
    public void Splits_never_overlap_and_cover_the_file()
    {
        var plan = new SegmentPlan(10_000_000) { MinSplit = 64 * 1024 };
        var owned = new List<Segment>();
        for (var i = 0; i < 8; i++) owned.Add(plan.Acquire("link")!);
        var ranges = plan.Snapshot().OrderBy(s => s.start).ToList();
        for (var i = 1; i < ranges.Count; i++) Assert.Equal(ranges[i - 1].end, ranges[i].start);
        Assert.Equal(0, ranges[0].start);
        Assert.Equal(10_000_000, ranges[^1].end);
    }

    [Fact]
    public void Owner_stops_at_shrunk_end()
    {
        var plan = new SegmentPlan(4_000_000) { MinSplit = 64 * 1024 };
        var first = plan.Acquire("a")!;
        plan.Advance(first, 1_000_000);
        var second = plan.Acquire("b")!; /* splits the rest of the first range */
        Assert.True(plan.Allowance(first) > 0);
        Assert.Equal(second.Start, first.End);
        Assert.Equal(first.End - first.Next, plan.Allowance(first));
    }
}

public class CheckpointTests
{
    [Fact]
    public void Round_trips_and_strips_query()
    {
        var part = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".part");
        File.WriteAllBytes(part, new byte[10]);
        new Checkpoint { Url = "https://x/y.iso", Length = 10, StrongETag = "\"a\"", Segments = { new long[] { 0, 5, 10 } } }.Save(part);
        var loaded = Checkpoint.TryLoad(part)!;
        Assert.Equal(10, loaded.Length);
        Assert.Equal(5, loaded.Segments[0][1]);
        /* A .part cut short since the checkpoint was written is never trusted. */
        File.WriteAllBytes(part, new byte[4]);
        Assert.Null(Checkpoint.TryLoad(part));
        Assert.Equal("https://x/y", TransferRecord.Redact(new Uri("https://x/y?token=secret")));
        Assert.Equal("https://host/file.zip", TransferRecord.Redact(new Uri("https://user:S3cret@host/file.zip?t=1#f")));
        Assert.Equal("ftp://host:2121/a/b", TransferRecord.Redact(new Uri("ftp://u:p@host:2121/a/b")));
        Checkpoint.Delete(part);
        File.Delete(part);
    }
}

public class DoctorTests
{
    private static List<RampSample> Ramp(params (int conns, double mbps)[] points) =>
        points.Select(p => new RampSample(DateTime.UtcNow, p.conns, 1, p.mbps * 1_048_576)).ToList();

    [Fact] public void Quiet_when_healthy() => Assert.Null(TransferDoctor.Evaluate(Ramp((1, 10), (1, 10), (1, 10)), null, 0, 0));

    [Fact]
    public void More_connections_helped_is_tested()
    {
        var v = TransferDoctor.Evaluate(Ramp((1, 10), (2, 18), (4, 30)), null, 0, 0)!;
        Assert.Equal(Confidence.Tested, v.Confidence);
        Assert.Contains("now using 4", v.Text);
    }

    [Fact]
    public void Flat_total_is_only_suspected()
    {
        var v = TransferDoctor.Evaluate(Ramp((1, 10), (2, 10.2), (4, 10.4)), null, 0, 0)!;
        Assert.Equal(Confidence.Suspected, v.Confidence);
        Assert.EndsWith("(suspected)", v.ToString());
    }

    [Fact]
    public void Disk_bottleneck_is_inferred_not_tested()
    {
        var v = TransferDoctor.Evaluate(Ramp((1, 10), (2, 10)), null, 0.9, 0)!;
        Assert.Contains("Disk", v.Text);
        Assert.Equal(Confidence.Inferred, v.Confidence);
    }

    [Fact] public void Dropped_link_is_reported() => Assert.Contains("added nothing", TransferDoctor.Evaluate(Ramp((1, 10)), null, 0, 0, droppedLinks: 1)!.Text);
    [Fact] public void Slow_disk_is_reported() => Assert.Contains("Disk", TransferDoctor.Evaluate(Ramp((1, 10)), null, 0.7, 0)!.Text);
}

public class ParsingTests
{
    [Fact]
    public void Manifest_csv_and_json()
    {
        var sha = new string('a', 64);
        var csv = ManifestParser.ParseCsv(new[] { "url,sha256,destinations", $"https://h/f.bin,{sha},lab1;lab2", "# comment", "not a url" });
        Assert.Single(csv);
        Assert.Equal(new[] { "lab1", "lab2" }, csv[0].Destinations);
        var json = ManifestParser.ParseJson($"[{{\"url\":\"https://h/f.bin\",\"sha256\":\"{sha}\",\"destinations\":[\"lab1\"]}}]");
        Assert.Equal(sha, json[0].Sha256);
    }

    [Fact]
    public void Manifest_reports_every_line_it_skips_and_reads_quoted_commas()
    {
        var skipped = new List<string>();
        var csv = ManifestParser.ParseCsv(new[]
        {
            "\"https://h/f.bin?a=1,2\",,lab1",
            "ftp://h/f.bin",
            "https://h/g.bin,not-a-hash",
            "nonsense",
        }, skipped);
        Assert.Single(csv);
        Assert.Equal("https://h/f.bin?a=1,2", csv[0].Url.ToString());
        Assert.Equal(3, skipped.Count);
        Assert.Contains(skipped, s => s.StartsWith("Line 3", StringComparison.Ordinal) && s.Contains("SHA-256", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("simple.bin", "'simple.bin'")]
    [InlineData("it's; rm -rf ~.bin", "'it'\\''s; rm -rf ~.bin'")]
    [InlineData("$(reboot)", "'$(reboot)'")]
    public void Shell_quote_never_lets_a_name_escape(string input, string expected) => Assert.Equal(expected, RemotePath.ShellQuote(input));

    [Fact] public void Shell_quote_rejects_newlines() => Assert.Throws<ArgumentException>(() => RemotePath.ShellQuote("a\nb"));
}

/// <summary>End to end against an in-process HTTP server with ranges, ETags and If-Range.</summary>
[Collection(AppDataCollection.Name)]
public sealed class DownloadTests : IDisposable
{
    private readonly HttpListener _listener;
    private readonly string _prefix;
    private readonly byte[] _file = RandomNumberGenerator.GetBytes(12_000_000);
    private string _etag = "\"v1\"";
    private int _requests;
    private readonly string _out = Path.Combine(Path.GetTempPath(), "vxtest-" + Guid.NewGuid().ToString("N"));

    public DownloadTests()
    {
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_out, "data"));
        (_listener, _prefix) = TestHttp.Start(20000, 40000);
        _ = Task.Run(Serve);
    }

    private async Task Serve()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); } catch (Exception) { return; }
            _ = Task.Run(async () =>
            {
                Interlocked.Increment(ref _requests);
                var res = ctx.Response;
                var path = ctx.Request.Url!.AbsolutePath;
                if (path.EndsWith(".sha256"))
                {
                    var hash = Convert.ToHexString(SHA256.HashData(_file)).ToLowerInvariant();
                    var bytes = System.Text.Encoding.ASCII.GetBytes($"{hash}  file.bin\n");
                    res.ContentLength64 = bytes.Length;
                    await res.OutputStream.WriteAsync(bytes);
                    res.Close();
                    return;
                }
                res.Headers["ETag"] = _etag;
                res.Headers["Accept-Ranges"] = "bytes";
                var range = ctx.Request.Headers["Range"];
                var ifRange = ctx.Request.Headers["If-Range"];
                long from = 0, to = _file.Length - 1;
                if (range != null && (ifRange == null || ifRange == _etag))
                {
                    var spec = range["bytes=".Length..].Split('-');
                    from = long.Parse(spec[0]);
                    if (spec[1].Length > 0) to = long.Parse(spec[1]);
                    res.StatusCode = 206;
                    res.Headers["Content-Range"] = $"bytes {from}-{to}/{_file.Length}";
                }
                res.ContentLength64 = to - from + 1;
                try
                {
                    for (var p = from; p <= to; p += 65536)
                    {
                        /* The change test: halfway through, the file on the server changes and the connection drops,
                           so the downloader must come back for the rest and meet the new version. Not timing-based. */
                        if (_slow && p >= _file.Length / 2 && Interlocked.Exchange(ref _changed, 1) == 0)
                        {
                            _etag = "\"v2\"";
                            res.Abort();
                            return;
                        }
                        await res.OutputStream.WriteAsync(_file.AsMemory((int)p, (int)Math.Min(65536, to - p + 1)));
                        if (_slow || _crawl) await Task.Delay(20);
                    }
                    res.Close();
                }
                catch (Exception) { }
            });
        }
    }

    private bool _slow;
    private bool _crawl;
    private int _changed;

    [Fact]
    public async Task Elapsed_keeps_the_time_of_runs_before_a_pause()
    {
        _crawl = true;
        using var manager = new JobManager(new Settings());
        var job = manager.AddDownload(new DownloadRequest { Url = new Uri(_prefix + "file.bin"), OutputFolder = _out });
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (job.Downloader is not { BytesDone: > 0 } && DateTime.UtcNow < deadline) await Task.Delay(20);
        await Task.Delay(700);
        manager.Pause(job);
        while ((job.Active || job.State == JobState.Running) && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Equal(JobState.Paused, job.State);
        Assert.Equal(TimeSpan.Zero, job.EarlierRuns);
        manager.Resume(job);
        while (job.Downloader is not { Started.Ticks: > 0, State: DownloadState.Downloading } && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(job.EarlierRuns >= TimeSpan.FromMilliseconds(600), $"the first run's time was kept ({job.EarlierRuns})");
        manager.Pause(job);
        while (job.Active && DateTime.UtcNow < deadline) await Task.Delay(20);
    }

    private async Task<TransferJob> Run(string? sha = null, bool autoFind = false)
    {
        using var manager = new JobManager(new Settings());
        var job = manager.AddDownload(new DownloadRequest
        {
            Url = new Uri(_prefix + "file.bin"), OutputFolder = _out, ExpectedSha256 = sha, AutoFindHash = autoFind,
        });
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (job.State is JobState.Queued or JobState.Running && DateTime.UtcNow < deadline) await Task.Delay(100);
        return job;
    }

    [Fact]
    public async Task Downloads_and_verifies_with_given_hash()
    {
        var job = await Run(Convert.ToHexString(SHA256.HashData(_file)));
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(VerificationState.Verified, job.Verification!.State);
        Assert.Equal(_file, File.ReadAllBytes(job.LocalPath!));
        Assert.False(File.Exists(job.LocalPath + ".part"));
    }

    [Fact]
    public async Task Finds_sidecar_hash_on_its_own()
    {
        var job = await Run(autoFind: true);
        Assert.Equal(VerificationState.Verified, job.Verification!.State);
        Assert.Equal(HashSource.Sidecar, job.Verification.Source);
        /* The same server supplied the hash: intact, but never presented as "Verified". */
        Assert.Equal("Matches server's hash", job.Verification.Label);
    }

    [Fact]
    public async Task Pasted_sha1_is_a_weaker_match_not_a_failure()
    {
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha1.AppendData(_file);
        var job = await Run(Convert.ToHexString(sha1.GetHashAndReset()));
        Assert.Equal(VerificationState.WeakMatch, job.Verification!.State);
        Assert.Equal(JobState.Completed, job.State);
    }

    [Fact]
    public async Task Wrong_hash_keeps_part_file()
    {
        var job = await Run(new string('0', 64));
        Assert.Equal(JobState.VerificationFailed, job.State);
        Assert.EndsWith(".part", job.LocalPath);
        Assert.True(File.Exists(job.LocalPath));
        /* The untrusted bytes lose their checkpoint, so Download again fetches the whole file. */
        Assert.False(File.Exists(job.LocalPath + ".vxstate"));
    }

    [Fact]
    public async Task Source_change_mid_download_never_mixes_versions()
    {
        _slow = true;
        _requests = 0;
        var job = await Run();
        Assert.Equal(JobState.Failed, job.State);
        Assert.Contains("changed on the server", job.Error);
    }

    [Fact]
    public void Never_overwrites_a_finished_file()
    {
        Directory.CreateDirectory(_out);
        var path = Path.Combine(_out, "same.bin");
        File.WriteAllText(path, "x");
        Assert.EndsWith("same (1).bin", SegmentedDownloader.UniquePath(path));
    }

    public void Dispose()
    {
        _listener.Stop();
        try { Directory.Delete(_out, true); } catch (Exception) { }
    }
}

/// <summary>Names from servers are untrusted: they must never escape the chosen folder or hit a device name.</summary>
[Trait("Category", "Security")]
public class HostileNameTests
{
    [Theory]
    [InlineData("..", "download")]
    [InlineData("../../Startup/evil.exe", "evil.exe")]
    [InlineData("..\\..\\evil.bat", "evil.bat")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("com1.log", "_com1.log")]
    [InlineData("report.pdf:hidden", "report.pdf_hidden")]
    [InlineData("name.  ", "name")]
    [InlineData("a\u202Etxt.exe", "a_txt.exe")]
    [InlineData("bell\u0007.txt", "bell_.txt")]
    [InlineData("", "download")]
    public void SafeName_cleans_hostile_names(string input, string expected)
        => Assert.Equal(expected, SegmentedDownloader.SafeName(input));

    [Fact]
    public void PathInside_never_leaves_the_folder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "vx-inside");
        foreach (var name in new[] { "..", "../x", "/etc/passwd", "C:\\Windows\\win.ini", "ok.bin" })
        {
            var p = SegmentedDownloader.PathInside(folder, name);
            Assert.StartsWith(Path.GetFullPath(folder), p);
            Assert.NotEqual(Path.GetFullPath(folder), p.TrimEnd(Path.DirectorySeparatorChar));
        }
    }
}

/// <summary>Passwords: asked when unknown, kept in memory only, written to disk only when Remember was chosen.</summary>
[Trait("Category", "Security")]
public class SecretBrokerTests
{
    [Fact]
    public void Asks_once_then_keeps_it_in_memory_only()
    {
        var disk = new MemorySecretStore();
        var asked = 0;
        var broker = new SecretBroker(disk) { Ask = (_, _) => { asked++; return "pw"; } };
        Assert.Equal("pw", broker.Obtain("dest:a", "Password"));
        Assert.Equal("pw", broker.Obtain("dest:a", "Password"));
        Assert.Equal(1, asked);
        Assert.Null(disk.Get("dest:a"));
    }

    [Fact]
    public void Remember_writes_to_disk_and_forget_removes_everywhere()
    {
        var disk = new MemorySecretStore();
        var broker = new SecretBroker(disk);
        broker.Keep("dest:a", "pw", remember: true);
        Assert.Equal("pw", disk.Get("dest:a"));
        broker.Forget("dest:a");
        Assert.Null(disk.Get("dest:a"));
        Assert.Null(broker.Get("dest:a"));
    }

    [Fact]
    public void Rejected_secret_is_asked_again_and_nobody_present_means_null()
    {
        var broker = new SecretBroker(new MemorySecretStore()) { Ask = (_, _) => "wrong" };
        broker.Obtain("dest:a", "Password");
        broker.Reject("dest:a");
        broker.Ask = (_, _) => "right";
        Assert.Equal("right", broker.Obtain("dest:a", "Password"));
        var unattended = new SecretBroker(new MemorySecretStore());
        Assert.Null(unattended.Obtain("dest:b", "Password"));
    }

    [Fact]
    public void Rejected_remembered_secret_is_removed_from_disk_and_asked_again()
    {
        var saved = new MemorySecretStore();
        var broker = new SecretBroker(saved);
        broker.Keep("dest:a", "old", remember: true);
        broker.Reject("dest:a");
        Assert.Null(saved.Get("dest:a"));
        broker.Ask = (_, _) => "new";
        Assert.Equal("new", broker.Obtain("dest:a", "Password"));
    }

    [Fact]
    public void Plain_set_never_writes_to_disk()
    {
        var saved = new MemorySecretStore();
        var broker = new SecretBroker(saved);
        broker.Set("dest:a", "session-only");
        Assert.Null(saved.Get("dest:a"));
        Assert.Equal("session-only", broker.Get("dest:a"));
        broker.Set("dest:a", null);
        Assert.Null(broker.Get("dest:a"));
    }
}

public class RateLimiterTests
{
    [Fact]
    public async Task Limit_below_one_piece_per_second_still_moves()
    {
        /* 0.5 Mbps = 62,500 bytes/s: smaller than one 128 KB piece. This used to wait forever. */
        var limiter = new Veraxfer.Engine.Download.RateLimiter { LimitMbps = 0.5 };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await limiter.WaitAsync(128 * 1024, cts.Token);
        await limiter.WaitAsync(128 * 1024, cts.Token);
        /* Two pieces at 62,500 B/s: the second has to wait for the first's debt, so roughly 2-4 s. */
        Assert.InRange(sw.Elapsed.TotalSeconds, 1.5, 9);
    }
}

/// <summary>Starts a local test web server on a free random port, trying another if one is taken.</summary>
internal static class TestHttp
{
    public static (HttpListener Listener, string Prefix) Start(int low, int high)
    {
        for (var attempt = 0; ; attempt++)
        {
            var prefix = $"http://localhost:{RandomNumberGenerator.GetInt32(low, high)}/";
            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            try { listener.Start(); return (listener, prefix); }
            catch (HttpListenerException) when (attempt < 20) { listener.Close(); }
        }
    }
}

[Collection(AppDataCollection.Name)]
public class RemoteFetchTests : IDisposable
{
    private readonly string _out = Path.Combine(Path.GetTempPath(), "vxfetch-" + Guid.NewGuid().ToString("N"));

    public RemoteFetchTests()
    {
        Directory.CreateDirectory(_out);
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_out, "data"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_out, true); } catch (IOException) { }
    }

    private async Task<TransferJob> Fetch(FakeFetchTarget target, RemoteCheckLevel minimum = RemoteCheckLevel.Verified)
    {
        using var manager = new JobManager(new Settings()) { TargetFactory = _ => target };
        var profile = new DestinationProfile { Name = "fake", MinimumCheck = minimum };
        var job = manager.AddRemoteFetch(profile, "file.bin", _out);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (job.State is JobState.Queued or JobState.Running && DateTime.UtcNow < deadline) await Task.Delay(50);
        return job;
    }

    [Fact]
    public async Task Dry_run_gets_no_row_and_never_reaches_history()
    {
        var file = Path.Combine(_out, "probe.txt");
        File.WriteAllText(file, "x");
        using var manager = new JobManager(new Settings()) { TargetFactory = _ => new FakeFetchTarget(1, 1) };
        var rows = 0;
        manager.JobAdded += (_, _) => rows++;
        var job = manager.AddUpload(file, new[] { new DestinationProfile { Name = "fake" } }, dryRun: true);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (job.State is JobState.Queued or JobState.Running or JobState.Delivering && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal(0, rows);
        Assert.DoesNotContain(manager.History.All, r => r.Id == job.Id);
    }

    [Fact]
    public async Task Server_cannot_send_more_than_it_reported()
    {
        var job = await Fetch(new FakeFetchTarget(reportedSize: 1000, sentBytes: 5_000_000));
        Assert.Equal(JobState.Failed, job.State);
        Assert.Contains("more than", job.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_out, "file.bin")));
    }

    [Fact]
    public async Task Copy_without_a_server_hash_is_not_done_when_verified_is_required()
    {
        var job = await Fetch(new FakeFetchTarget(reportedSize: 1000, sentBytes: 1000, giveHash: false));
        Assert.Equal(JobState.VerificationFailed, job.State);
        Assert.False(File.Exists(Path.Combine(_out, "file.bin")));
    }

    [Fact]
    public async Task A_file_can_be_fetched_from_a_server_you_cannot_write_on()
    {
        var target = new FakeFetchTarget(reportedSize: 1000, sentBytes: 1000) { NoWriting = true };
        using var manager = new JobManager(new Settings()) { TargetFactory = _ => target };
        var job = manager.AddRemoteFetch(new DestinationProfile { Name = "fake", Host = "h" }, "file.bin", _out);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (job.State is JobState.Queued or JobState.Running && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal(JobState.Completed, job.State);
        /* Sending there is still refused before anything is sent. */
        target.Browsing = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => target.PreflightAsync(0, CancellationToken.None));
    }

    [Fact]
    public async Task Interrupted_copy_from_a_server_resumes_where_it_stopped()
    {
        var target = new FakeFetchTarget(reportedSize: 1_000_000, sentBytes: 1_000_000, failAfter: 400_000);
        using var manager = new JobManager(new Settings()) { TargetFactory = _ => target };
        var job = manager.AddRemoteFetch(new DestinationProfile { Name = "fake", Host = "h" }, "file.bin", _out);
        async Task Wait()
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (job.State is JobState.Queued or JobState.Running && DateTime.UtcNow < deadline) await Task.Delay(50);
        }
        await Wait();
        Assert.Equal(JobState.Failed, job.State);
        manager.Resume(job);
        await Wait();
        Assert.Equal(JobState.Completed, job.State);
        Assert.True(target.LastResumeFrom > 0, "the second attempt continued instead of starting over");
        Assert.Equal(1_000_000, new FileInfo(job.LocalPath!).Length);
    }

    [Fact]
    public void Running_downloads_hold_disk_space_for_each_other()
    {
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_out))!).AvailableFreeSpace;
        using var first = SegmentedDownloader.ReserveDiskSpace(_out, free / 2 + 1);
        Assert.Throws<IOException>(() => SegmentedDownloader.ReserveDiskSpace(_out, free / 2 + 1));
        first.Written(long.MaxValue);
        using var second = SegmentedDownloader.ReserveDiskSpace(_out, Math.Min(free / 4, 1_000_000));
    }

    [Fact]
    public void Throttled_stream_keeps_to_the_limit()
    {
        /* 0.8 Mbps = 100,000 bytes/s: 300,000 bytes take about 2-3 s (the first second's worth is free). */
        var limiter = new RateLimiter { LimitMbps = 0.8 };
        using var source = new ThrottledStream(new MemoryStream(new byte[300_000]), limiter, CancellationToken.None);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        source.CopyTo(Stream.Null);
        Assert.InRange(sw.Elapsed.TotalSeconds, 1.5, 6);
    }

    [Fact]
    public async Task Verified_copy_completes()
    {
        var job = await Fetch(new FakeFetchTarget(reportedSize: 1000, sentBytes: 1000));
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(1000, new FileInfo(job.LocalPath!).Length);
    }
}

/// <summary>A server for remote-fetch tests: reports one size, sends however many bytes it likes.</summary>
public sealed class FakeFetchTarget(long? reportedSize, long sentBytes, bool giveHash = true, long failAfter = 0) : IDeliveryTarget
{
    private string? _hash;
    private bool _failed;
    /// <summary>Where the last download started (0 = from the beginning).</summary>
    public long LastResumeFrom { get; private set; }
    public Task<DateTime?> RemoteModifiedAsync(string remotePath, CancellationToken ct) => Task.FromResult<DateTime?>(new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc));
    public DestinationProfile Profile { get; } = new() { Name = "fake" };
    public bool Encrypted => true;
    /// <summary>A server where this user may read but not write.</summary>
    public bool NoWriting { get; init; }
    public bool Browsing { get; set; }
    public Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct) => NoWriting && !Browsing
        ? Task.FromException<DestinationCapabilities>(new UnauthorizedAccessException("No write permission in /."))
        : Task.FromResult<DestinationCapabilities>(null!);
    public Task<long?> RemoteSizeAsync(string remotePath, CancellationToken ct) => Task.FromResult(reportedSize);
    public Task<string?> RemoteSha256Async(string remotePath, CancellationToken ct) => Task.FromResult(giveHash ? _hash : null);

    public async Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0)
    {
        LastResumeFrom = resumeFrom;
        await using (var fs = new FileStream(localPath, resumeFrom > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write))
        {
            fs.Position = resumeFrom;
            var chunk = new byte[65536];
            var done = resumeFrom;
            while (done < sentBytes)
            {
                ct.ThrowIfCancellationRequested();
                /* The same content every time (all zero), so a resumed copy hashes the same. */
                var n = (int)Math.Min(chunk.Length, sentBytes - done);
                if (failAfter > 0 && !_failed && done + n > failAfter) { _failed = true; throw new IOException("connection lost"); }
                await fs.WriteAsync(chunk.AsMemory(0, n), ct);
                done += n;
                progress?.Report(done);
            }
        }
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(new byte[sentBytes]);
        _hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    public Task<bool> ExistsAsync(string remotePath, CancellationToken ct) => throw new NotSupportedException();
    public Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct) => throw new NotSupportedException();
    public Task CopyAsync(string from, string to, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> PublishAsync(string stagedPath, string finalPath, CancellationToken ct) => throw new NotSupportedException();
    public Task DeleteAsync(string remotePath, CancellationToken ct) => throw new NotSupportedException();
    public Task CreateFolderAsync(string remotePath, CancellationToken ct) => throw new NotSupportedException();
    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct) => throw new NotSupportedException();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public class LinkPinTests
{
    [Fact]
    public async Task Pin_that_cannot_be_used_fails_instead_of_taking_the_default_route()
    {
        var d = new SegmentedDownloader(new DownloadRequest
        {
            Url = new Uri("https://example.invalid/file.bin"), OutputFolder = Path.GetTempPath(),
            PinnedLinks = new List<string> { "no-such-link" }, AutoFindHash = false,
        }, new LinkManager(), new RateLimiter());
        await d.RunAsync(CancellationToken.None);
        Assert.Equal(DownloadState.Failed, d.State);
        Assert.Contains("no-such-link", d.Error, StringComparison.Ordinal);
    }
}

public class StoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vxstore-" + Guid.NewGuid().ToString("N"));
    public StoreTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    [Fact]
    public void Damaged_file_is_kept_and_the_last_good_copy_restored()
    {
        var path = Path.Combine(_dir, "settings.json");
        JsonFile.Save(path, new Settings { MaxConcurrentJobs = 7 });
        JsonFile.Save(path, new Settings { MaxConcurrentJobs = 7 });
        File.WriteAllText(path, "{ not json");
        StoreNotices.Take();
        var loaded = JsonFile.LoadOr(path, () => new Settings());
        Assert.Equal(7, loaded.MaxConcurrentJobs);
        Assert.Single(Directory.GetFiles(_dir, "settings.json.broken-*"));
        Assert.Contains(StoreNotices.Take(), n => n.Contains("restored", StringComparison.Ordinal));
    }

    [Fact]
    public void Atomic_write_leaves_no_temp_files()
    {
        var path = Path.Combine(_dir, "x.bin");
        SafeFile.WriteAllBytesAtomic(path, new byte[] { 1, 2, 3 }, keepBackup: true);
        SafeFile.WriteAllBytesAtomic(path, new byte[] { 4 }, keepBackup: true);
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(path));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path + ".bak"));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }
}

public class ProxyTests
{
    [Theory]
    [InlineData("proxy.corp:8080", true)]
    [InlineData("http://10.0.0.1:3128", true)]
    [InlineData("http://user:pass@proxy:8080", false)]
    [InlineData("socks5://proxy:1080", false)]
    [InlineData("", false)]
    public void Proxy_addresses_are_checked(string text, bool ok) =>
        Assert.Equal(ok, NetworkProxy.TryParse(text, out _, out _));
}
