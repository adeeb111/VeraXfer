using System.Net;
using System.Security.Cryptography;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>The transfer list across restarts, pauses that must hold, polite mode's own traffic, a fetch's .part.</summary>
[Collection(AppDataCollection.Name)]
public sealed class EngineFixTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("vxfix").FullName;

    public EngineFixTests()
    {
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_data, "data"));
        QueueStore.PathOverride = Path.Combine(_data, "queue.json");
    }

    public void Dispose()
    {
        QueueStore.PathOverride = null;
        try { Directory.Delete(_data, true); } catch (IOException) { }
    }

    private static Settings Servers() => new()
    {
        Destinations =
        {
            new DestinationProfile { Name = "r1", Host = "10.0.0.1", AfterCommand = "install {path}", AfterCommandNoAsk = true },
            new DestinationProfile { Name = "r2", Host = "10.0.0.2", AfterCommand = "install {path}", AfterCommandNoAsk = true },
            new DestinationProfile { Name = "src", Host = "10.0.0.3" },
        },
    };

    /// <summary>A manager that keeps the list and starts nothing, as after a restart before the queue is let go.</summary>
    private static JobManager Held(Settings settings)
    {
        var m = new JobManager(settings) { KeepQueue = true };
        m.Hold(true);
        return m;
    }

    private string File(string name, byte fill = 1)
    {
        var path = Path.Combine(_data, name);
        System.IO.File.WriteAllBytes(path, Enumerable.Repeat(fill, 1000).ToArray());
        return path;
    }

    [Fact]
    public void A_queue_saved_and_restored_twice_keeps_every_job_and_decision()
    {
        var upload = File("up.bin");
        var sha = new string('b', 64);
        var fetchPath = Path.Combine(_data, "fetched.bin");
        QueueStore.Save(new List<SavedJob>
        {
            new() { Id = Guid.NewGuid(), Kind = "Download", State = "Paused", Url = "http://127.0.0.1:9/d.bin", OutputFolder = _data, FileName = "d.bin",
                    ExpectedSha256 = new string('a', 64), ExpectedSha256Source = "UserPasted", DeliverTo = { "r1" }, RunAfter = new() { "r1" }, RunAfterKept = true },
            /* Came from a download with no SHA-256 from you: the command was turned off for it. */
            new() { Id = Guid.NewGuid(), Kind = "Upload", State = "Paused", LocalPath = upload, ExpectedSha256 = sha, DeliverTo = { "r1", "r2" }, RunAfterKept = true },
            new() { Id = Guid.NewGuid(), Kind = "RemoteFetch", State = "Paused", RemoteServer = "src", RemoteSource = "/f.bin", LocalPath = fetchPath },
        });
        for (var restart = 0; restart < 2; restart++)
        {
            using var m = Held(Servers());
            Assert.Equal(3, m.RestoreQueue());
            m.SaveQueue();
            /* Closed: what it holds (the fetch's name) is let go, and nothing more is saved. */
            m.KeepQueue = false;
            foreach (var j in m.Jobs) m.Remove(j);
        }
        using var last = Held(Servers());
        Assert.Equal(3, last.RestoreQueue());
        var d = last.Jobs.Single(j => j.Kind == JobKind.Download);
        Assert.Equal((JobState.Paused, HashSource.UserPasted), (d.State, d.Request!.ExpectedSha256Source));
        Assert.True(d.Deliveries.Single().RunAfterCommand);
        var u = last.Jobs.Single(j => j.Kind == JobKind.Upload);
        Assert.Equal(sha, u.ExpectedLocalSha256);
        Assert.All(u.Deliveries, r => Assert.False(r.RunAfterCommand));
        Assert.Equal(fetchPath, last.Jobs.Single(j => j.Kind == JobKind.RemoteFetch).LocalPath);
        last.KeepQueue = false;
        foreach (var j in last.Jobs) last.Remove(j);
    }

    [Fact]
    public void A_restart_never_turns_the_after_command_back_on()
    {
        var upload = File("img.bin");
        var settings = Servers();
        using (var first = Held(settings))
        {
            var job = first.AddUpload(upload, settings.Destinations.Take(1));
            Assert.True(job.Deliveries.Single().RunAfterCommand);
            /* What RunDownloadAsync decides for a download nobody vouched for. */
            job.Deliveries.Single().RunAfterCommand = false;
            first.SaveQueue();
        }
        using var second = Held(Servers());
        Assert.Equal(1, second.RestoreQueue());
        Assert.False(second.Jobs.Single().Deliveries.Single().RunAfterCommand);
    }

    [Fact]
    public void An_older_save_of_a_finished_download_does_not_get_run_without_asking()
    {
        QueueStore.Save(new List<SavedJob>
        {
            new() { Id = Guid.NewGuid(), Kind = "Upload", State = "Paused", LocalPath = File("dl.bin"), ExpectedSha256 = new string('c', 64), DeliverTo = { "r1" } },
            new() { Id = Guid.NewGuid(), Kind = "Upload", State = "Paused", LocalPath = File("mine.bin"), DeliverTo = { "r1" } },
        });
        using var m = Held(Servers());
        Assert.Equal(2, m.RestoreQueue());
        Assert.False(m.Jobs.Single(j => j.ExpectedLocalSha256 != null).Deliveries.Single().RunAfterCommand);
        Assert.True(m.Jobs.Single(j => j.ExpectedLocalSha256 == null).Deliveries.Single().RunAfterCommand);
    }

    [Fact]
    public async Task An_upload_whose_file_changed_is_never_resumable_after_a_restart()
    {
        var path = File("changed.bin");
        QueueStore.Save(new List<SavedJob>
        {
            new() { Id = Guid.NewGuid(), Kind = "Upload", State = "Running", LocalPath = path, ExpectedSha256 = new string('d', 64), DeliverTo = { "r1" }, RunAfterKept = true },
            new() { Id = Guid.NewGuid(), Kind = "Upload", State = "VerificationFailed", LocalPath = path, DeliverTo = { "r1" }, RunAfterKept = true },
        });
        using var m = new JobManager(Servers()) { KeepQueue = true };
        Assert.Equal(1, m.RestoreQueue());
        var job = m.Jobs.Single();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (job.State is JobState.Queued or JobState.Running && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal(JobState.VerificationFailed, job.State);
        m.SaveQueue();
        Assert.Empty(QueueStore.Load());
    }

    [Fact]
    public void Why_a_download_stopped_is_still_known_after_a_restart()
    {
        QueueStore.Save(new List<SavedJob>
        {
            new() { Id = Guid.NewGuid(), Kind = "Download", State = "VerificationFailed", Why = "The downloaded file does not match the expected hash.", Url = "http://127.0.0.1:9/a.bin", OutputFolder = _data },
            new() { Id = Guid.NewGuid(), Kind = "Download", State = "Failed", Why = "The disk is full.", Url = "http://127.0.0.1:9/b.bin", OutputFolder = _data },
            new() { Id = Guid.NewGuid(), Kind = "Download", State = "Failed", Url = "http://127.0.0.1:9/c.bin", OutputFolder = _data },
        });
        /* Twice, so what the first start wrote back is right as well. */
        for (var start = 0; start < 2; start++)
        {
            using var m = Held(new Settings());
            Assert.Equal(3, m.RestoreQueue());
            (JobState, string?) Of(string name) => m.Jobs.Where(j => j.Request!.Url.AbsolutePath == "/" + name).Select(j => (j.State, j.Error)).Single();
            Assert.Equal((JobState.VerificationFailed, "The downloaded file does not match the expected hash."), Of("a.bin"));
            Assert.Equal((JobState.Failed, "The disk is full."), Of("b.bin"));
            Assert.Equal((JobState.Failed, "Stopped before VeraXfer closed"), Of("c.bin"));
            m.SaveQueue();
        }
    }

    [Fact]
    public void A_restored_hash_of_unknown_origin_is_not_taken_for_yours()
    {
        QueueStore.Save(new List<SavedJob>
        {
            new() { Id = Guid.NewGuid(), Kind = "Download", State = "Paused", Url = "http://127.0.0.1:9/a.bin", OutputFolder = _data, ExpectedSha256 = new string('a', 64) },
            new() { Id = Guid.NewGuid(), Kind = "Download", State = "Paused", Url = "http://127.0.0.1:9/b.bin", OutputFolder = _data, ExpectedSha256 = new string('a', 64), ExpectedSha256Source = "PageSuggestion" },
        });
        using var m = Held(new Settings());
        Assert.Equal(2, m.RestoreQueue());
        Assert.All(m.Jobs, j => Assert.Equal(HashSource.Sidecar, j.Request!.ExpectedSha256Source));
    }

    [Fact]
    public void A_restored_fetch_holds_its_name_and_a_new_fetch_gets_its_own_part()
    {
        var local = Path.Combine(_data, "same.bin");
        System.IO.File.WriteAllBytes(local + ".part", new byte[10]);
        QueueStore.Save(new List<SavedJob>
        {
            new() { Id = Guid.NewGuid(), Kind = "RemoteFetch", State = "Paused", RemoteServer = "src", RemoteSource = "/same.bin", LocalPath = local },
        });
        var settings = Servers();
        using var m = Held(settings);
        Assert.Equal(1, m.RestoreQueue());
        Assert.Equal(local, m.Jobs.Single().LocalPath);
        var second = m.AddRemoteFetch(settings.Destinations[2], "/same.bin", _data);
        Assert.NotEqual(local, second.LocalPath);
        foreach (var j in m.Jobs) m.Remove(j);
    }

    [Fact]
    public void A_fetch_marker_makes_the_name_taken()
    {
        var path = Path.Combine(_data, "marked.bin");
        System.IO.File.WriteAllText(path + ".part.vxfetch", "x");
        Assert.NotEqual(path, SegmentedDownloader.UniquePath(path));
        var other = Path.Combine(_data, "plain.bin");
        System.IO.File.WriteAllBytes(other + ".part", new byte[1]);
        Assert.Equal(other, SegmentedDownloader.UniquePath(other));
        Assert.NotEqual(other, SegmentedDownloader.UniquePath(other, partsTaken: true));
    }

    [Fact]
    public void Pause_holds_a_queued_job_whose_last_run_is_still_ending()
    {
        using var m = Held(Servers());
        var job = m.AddUpload(File("p.bin"), m.Settings.Destinations.Take(1));
        job.Active = true;
        m.Pause(job);
        Assert.Equal(JobState.Paused, job.State);
        job.Active = false;
        m.Hold(false);
        Assert.Equal(JobState.Paused, job.State);
    }

    [Fact]
    public void Battery_pauses_a_queued_job_whose_last_run_is_still_ending()
    {
        var settings = Servers();
        settings.PauseOnBattery = true;
        using var m = Held(settings);
        var job = m.AddUpload(File("b.bin"), settings.Destinations.Take(1));
        job.Active = true;
        m.PowerChanged(onBattery: true);
        Assert.Equal(JobState.Paused, job.State);
        Assert.NotNull(job.PausedFor);
        job.Active = false;
        m.PowerChanged(onBattery: false);
        Assert.Equal(JobState.Queued, job.State);
        Assert.Null(job.PausedFor);
    }

    [Fact]
    public void Schedule_pauses_outside_its_hours_and_continues_inside()
    {
        var settings = new Settings();
        var now = DateTime.Now.TimeOfDay;
        TimeSpan At(double hours) => TimeSpan.FromMinutes(Math.Floor(((now.TotalHours + hours + 24) % 24) * 60));
        settings.ScheduleFrom = At(2);
        settings.ScheduleTo = At(3);
        using var m = Held(settings);
        var job = m.AddDownload(new DownloadRequest { Url = new Uri("http://127.0.0.1:9/s.bin"), OutputFolder = _data, WaitForSchedule = true });
        /* Running, as if it had started inside its hours. */
        job.State = JobState.Running;
        job.Cts = new CancellationTokenSource();
        m.ScheduleTick();
        Assert.True(job.Cts.IsCancellationRequested);
        Assert.NotNull(job.PausedFor);

        job.State = JobState.Paused;
        settings.ScheduleFrom = At(-1);
        settings.ScheduleTo = At(1);
        m.ScheduleTick();
        Assert.Equal(JobState.Queued, job.State);
        Assert.Null(job.PausedFor);
    }

    [Fact]
    public void A_listener_that_throws_never_stops_the_others_or_the_job()
    {
        using var m = Held(Servers());
        var heard = 0;
        m.JobChanged += (_, _) => throw new InvalidOperationException("window closed");
        m.JobChanged += (_, _) => heard++;
        var job = m.AddUpload(File("l.bin"), m.Settings.Destinations.Take(1));
        m.Pause(job);
        Assert.Equal(JobState.Paused, job.State);
        Assert.Equal(1, heard);
        Assert.Contains(EngineLog.Errors, e => e.Contains("window closed", StringComparison.Ordinal));
    }

    [Fact]
    public void Polite_mode_counts_downloads_deliveries_and_fetches_as_ours()
    {
        var settings = Servers();
        settings.PoliteNetwork = true;
        using var m = Held(settings);
        var upload = m.AddUpload(File("o.bin"), settings.Destinations.Take(2));
        var fetch = m.AddRemoteFetch(settings.Destinations[2], "/o.bin", _data);
        upload.State = JobState.Delivering;
        fetch.State = JobState.Running;
        m.PoliteTick(100_000, 1);
        Assert.Equal(100_000d, m.Polite.Others);

        upload.Deliveries[0].BytesSent = 30_000;
        upload.Deliveries[1].BytesSent = 20_000;
        fetch.ProgressBytes = 40_000;
        m.PoliteTick(100_000, 1);
        Assert.Equal(10_000d, m.Polite.Others);

        /* A job that ends takes its bytes with it: nothing is counted twice or negative. */
        fetch.State = JobState.Completed;
        upload.Deliveries[0].BytesSent = 40_000;
        m.PoliteTick(10_000, 1);
        Assert.Equal(0d, m.Polite.Others);
        foreach (var j in m.Jobs) m.Remove(j);
    }

    [Fact]
    public async Task A_dry_run_leaves_the_list_when_it_has_its_answer()
    {
        using var m = new JobManager(new Settings()) { TargetFactory = _ => new CheckedTarget() };
        var job = m.AddUpload(File("dry.bin"), new[] { new DestinationProfile { Name = "t" } }, dryRun: true);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((job.Active || job.State is JobState.Queued or JobState.Running or JobState.Delivering) && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal(JobState.Completed, job.State);
        Assert.DoesNotContain(job, m.Jobs);
    }

    [Fact]
    public async Task One_server_that_cannot_take_the_name_leaves_the_others_delivered()
    {
        using var m = new JobManager(new Settings()) { TargetFactory = _ => new CheckedTarget() };
        var job = m.AddUpload(File("two.bin"), new[]
        {
            new DestinationProfile { Name = "good" },
            new DestinationProfile { Name = "bad", RemoteFolder = "/bad\nfolder" },
        });
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((job.Active || job.State is JobState.Queued or JobState.Running or JobState.Delivering) && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal(JobState.PartlyDelivered, job.State);
        var bad = job.Deliveries.Single(d => d.Destination.Name == "bad");
        Assert.Equal(DeliveryStep.Failed, bad.Step);
        Assert.NotEmpty(bad.Message);
    }

    private static async Task Settle(TransferJob job)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while ((job.Active || job.State is JobState.Queued or JobState.Running or JobState.Delivering) && DateTime.UtcNow < deadline) await Task.Delay(50);
    }

    [Fact]
    public async Task A_fetch_whose_marker_does_not_match_starts_over()
    {
        var target = new FakeFetchTarget(reportedSize: 1_000_000, sentBytes: 1_000_000, failAfter: 400_000);
        using var m = new JobManager(new Settings()) { TargetFactory = _ => target };
        var job = m.AddRemoteFetch(new DestinationProfile { Name = "fake", Host = "h" }, "marker.bin", _data);
        await Settle(job);
        Assert.Equal(JobState.Failed, job.State);
        var marker = job.LocalPath + ".part.vxfetch";
        Assert.True(System.IO.File.Exists(marker));
        /* The server's file is not provably the one the .part was started from. */
        System.IO.File.WriteAllText(marker, "h|marker.bin|1000000|0");
        m.Resume(job);
        await Settle(job);
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(0, target.LastResumeFrom);
        Assert.Equal(1_000_000, new FileInfo(job.LocalPath!).Length);
    }

    [Fact]
    public async Task A_fetch_tells_the_window_a_few_times_a_second_not_every_chunk()
    {
        const long size = 16L * 1024 * 1024;
        using var m = new JobManager(new Settings()) { TargetFactory = _ => new FakeFetchTarget(size, size) };
        var changes = 0;
        m.JobChanged += (_, _) => Interlocked.Increment(ref changes);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var job = m.AddRemoteFetch(new DestinationProfile { Name = "fake", Host = "h" }, "many.bin", _data);
        await Settle(job);
        Assert.Equal(JobState.Completed, job.State);
        /* 256 chunks; a handful of other changes (started, finished) on top of four a second. */
        Assert.InRange(changes, 1, 12 + (int)(sw.Elapsed.TotalSeconds * 1000 / JobManager.ProgressEveryMs));
    }

    [Fact]
    public async Task A_mirror_that_failed_the_check_is_retried_from_the_main_source_alone()
    {
        var good = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);
        var bad = good.Select(b => (byte)~b).ToArray();
        var servers = new List<HttpListener>();
        string Serve(byte[] body)
        {
            var (listener, prefix) = TestHttp.Start(46000 + servers.Count * 1000, 46999 + servers.Count * 1000);
            servers.Add(listener);
            _ = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync(); } catch (Exception) { return; }
                    var res = ctx.Response;
                    try
                    {
                        res.Headers["ETag"] = "\"same\"";
                        res.Headers["Accept-Ranges"] = "bytes";
                        long from = 0, to = body.Length - 1;
                        if (ctx.Request.Headers["Range"] is { } range)
                        {
                            var spec = range["bytes=".Length..].Split('-');
                            from = long.Parse(spec[0]);
                            if (spec[1].Length > 0) to = long.Parse(spec[1]);
                            res.StatusCode = 206;
                            res.Headers["Content-Range"] = $"bytes {from}-{to}/{body.Length}";
                        }
                        res.ContentLength64 = to - from + 1;
                        await res.OutputStream.WriteAsync(body.AsMemory((int)from, (int)(to - from + 1)));
                        res.Close();
                    }
                    catch (Exception) { try { res.Abort(); } catch (Exception) { } }
                }
            });
            return prefix + "file.bin";
        }
        try
        {
            /* Both servers send the same wrong bytes: the main-only retry fails too, and says the mirror was tried first. */
            var main = Serve(bad);
            var mirror = Serve(bad);
            using var m = new JobManager(new Settings()) { ApplyCategoryRecipes = false };
            var job = m.AddDownload(new DownloadRequest
            {
                Url = new Uri(main), OutputFolder = _data, FileName = "mirrored.bin", AutoFindHash = false,
                ExpectedSha256 = Convert.ToHexString(SHA256.HashData(good)), Mirrors = new List<Uri> { new(mirror) },
            });
            await Settle(job);
            Assert.Equal(JobState.VerificationFailed, job.State);
            Assert.Null(job.Request!.Mirrors);
            Assert.Contains("were also tried first", job.Error, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var s in servers) s.Close();
        }
    }

    [Fact]
    public async Task A_staged_gate_is_let_go_once_no_delivery_uses_it()
    {
        var path = Path.Combine(_data, "big.bin");
        var bytes = RandomNumberGenerator.GetBytes(8000);
        System.IO.File.WriteAllBytes(path, bytes);
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        var dest = new DestinationProfile { Name = "pieces" };
        var key = UploadRecord.KeyFor(sha, dest.Name, "/big.bin");
        var coordinator = new DeliveryCoordinator(_ => new PiecesTarget(bytes.Length));
        var runs = Enumerable.Range(0, 3).Select(_ => new DeliveryRun { Destination = dest }).ToList();
        await Task.WhenAll(runs.Select(r => coordinator.DeliverAsync(r, path, sha, null, CancellationToken.None)));
        Assert.All(runs, r => Assert.Equal(DeliveryStep.Done, r.Step));
        Assert.False(DeliveryCoordinator.HasStagedGate(key));
    }

    [Fact]
    public void History_that_could_not_be_read_is_never_claimed_as_saved()
    {
        var history = new HistoryStore();
        JsonFile.HoldBack(AppPaths.History);
        var record = new TransferRecord { Id = Guid.NewGuid(), FileName = "x", Source = "s", State = "Completed", Finished = DateTime.Now };
        Assert.Throws<IOException>(() => history.Upsert(record));
        Assert.DoesNotContain(history.All, r => r.Id == record.Id);
    }
}

/// <summary>A server for delivery tests: keeps files in memory, answers SHA-256 or (as a device) SHA-512 of what it holds.</summary>
public sealed class CheckedTarget(RemoteHashMethod method = RemoteHashMethod.SshExecSha256) : IDeliveryTarget, IDeviceCheck
{
    public readonly Dictionary<string, byte[]> Files = new(StringComparer.Ordinal);
    public DestinationProfile Profile { get; } = new() { Name = "checked" };
    public bool Encrypted => true;
    public Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct) =>
        Task.FromResult(new DestinationCapabilities(false, method, true, null, ""));
    public Task<bool> ExistsAsync(string p, CancellationToken ct) => Task.FromResult(Files.ContainsKey(p));
    public Task<string?> RemoteSha256Async(string p, CancellationToken ct) =>
        Task.FromResult(Files.TryGetValue(p, out var b) ? Convert.ToHexString(SHA256.HashData(b)) : null);
    public Task<long?> RemoteSizeAsync(string p, CancellationToken ct) => Task.FromResult(Files.TryGetValue(p, out var b) ? (long?)b.Length : null);
    public Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct)
    {
        Files[remotePath] = System.IO.File.ReadAllBytes(localPath);
        return Task.CompletedTask;
    }
    public Task CopyAsync(string from, string to, CancellationToken ct) { Files[to] = Files[from]; return Task.CompletedTask; }
    public Task<bool> PublishAsync(string staged, string final, CancellationToken ct) { Files[final] = Files[staged]; Files.Remove(staged); return Task.FromResult(true); }
    public Task DeleteAsync(string p, CancellationToken ct) { Files.Remove(p); return Task.CompletedTask; }
    public Task CreateFolderAsync(string p, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct) => Task.FromResult<IReadOnlyList<RemoteEntry>>(Array.Empty<RemoteEntry>());
    public Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0) => throw new NotSupportedException();
    public Task<DateTime?> RemoteModifiedAsync(string p, CancellationToken ct) => Task.FromResult<DateTime?>(null);
    public Task<string?> RunCheckAsync(string command, CancellationToken ct)
    {
        var path = command[(command.LastIndexOf(' ') + 1)..];
        return Task.FromResult(Files.TryGetValue(path, out var b) ? (string?)Convert.ToHexString(SHA512.HashData(b)).ToLowerInvariant() : null);
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>What is published is what was checked, and a bad name fails only its own delivery.</summary>
public sealed class DeliveryCheckTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxdeliver").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>A file checked as "1" bytes and then changed to "2" bytes of the same size before it is sent.</summary>
    private (string Path, string CheckedSha) ChangedAfterCheck()
    {
        var path = Path.Combine(_dir, "f.bin");
        var before = Enumerable.Repeat((byte)1, 5000).ToArray();
        File.WriteAllBytes(path, Enumerable.Repeat((byte)2, 5000).ToArray());
        return (path, Convert.ToHexString(SHA256.HashData(before)));
    }

    [Fact]
    public async Task A_device_hash_of_another_kind_never_verifies_a_file_changed_since_its_check()
    {
        var (path, sha) = ChangedAfterCheck();
        var target = new CheckedTarget();
        var run = new DeliveryRun { Destination = new DestinationProfile { Name = "cisco", DeviceCheckCommand = "verify /sha512 {path}", DeviceCheckHash = DeviceHash.Sha512 } };
        await new DeliveryCoordinator(_ => target).DeliverAsync(run, path, sha, null, CancellationToken.None);
        Assert.Equal(DeliveryStep.Failed, run.Step);
        Assert.Contains("changed", run.Message, StringComparison.Ordinal);
        Assert.False(target.Files.ContainsKey("/f.bin"));
    }

    [Fact]
    public async Task A_device_hash_of_another_kind_verifies_the_unchanged_file()
    {
        var path = Path.Combine(_dir, "ok.bin");
        File.WriteAllBytes(path, new byte[5000]);
        var target = new CheckedTarget();
        var run = new DeliveryRun { Destination = new DestinationProfile { Name = "cisco", DeviceCheckCommand = "verify /sha512 {path}", DeviceCheckHash = DeviceHash.Sha512 } };
        await new DeliveryCoordinator(_ => target).DeliverAsync(run, path, Convert.ToHexString(SHA256.HashData(new byte[5000])), null, CancellationToken.None);
        Assert.Equal(DeliveryStep.Done, run.Step);
        Assert.Equal(RemoteCheckLevel.Verified, run.Check);
    }

    [Fact]
    public async Task A_size_only_server_never_gets_a_file_changed_since_its_check()
    {
        var (path, sha) = ChangedAfterCheck();
        var target = new CheckedTarget(RemoteHashMethod.None);
        var run = new DeliveryRun { Destination = new DestinationProfile { Name = "old", MinimumCheck = RemoteCheckLevel.SizeOnly } };
        await new DeliveryCoordinator(_ => target).DeliverAsync(run, path, sha, null, CancellationToken.None);
        Assert.Equal(DeliveryStep.Failed, run.Step);
        Assert.False(target.Files.ContainsKey("/f.bin"));
    }

    [Fact]
    public async Task A_name_no_server_may_take_fails_that_delivery_without_throwing()
    {
        var path = Path.Combine(_dir, "n.bin");
        File.WriteAllBytes(path, new byte[10]);
        var run = new DeliveryRun { Destination = new DestinationProfile { Name = "t" }, RemoteName = "a/b" };
        await new DeliveryCoordinator(_ => new CheckedTarget()).DeliverAsync(run, path, new string('0', 64), null, CancellationToken.None);
        Assert.Equal(DeliveryStep.Failed, run.Step);

        var gone = new DeliveryRun { Destination = new DestinationProfile { Name = "t" } };
        await new DeliveryCoordinator(_ => new CheckedTarget()).DeliverAsync(gone, Path.Combine(_dir, "missing.bin"), new string('0', 64), null, CancellationToken.None);
        Assert.Equal(DeliveryStep.Failed, gone.Step);
    }
}

/// <summary>A server that takes pieces (in memory) and answers the SHA-256 of what it holds.</summary>
public sealed class PiecesTarget(long size) : IDeliveryTarget, IParallelUpload
{
    private readonly CheckedTarget _files = new();
    private readonly MemParallel _pieces = new(size);
    public DestinationProfile Profile => _files.Profile;
    public bool Encrypted => true;
    public Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct) => _files.PreflightAsync(neededBytes, ct);
    public Task<bool> ExistsAsync(string p, CancellationToken ct) => _files.ExistsAsync(p, ct);
    public Task<string?> RemoteSha256Async(string p, CancellationToken ct) => _files.RemoteSha256Async(p, ct);
    public Task<long?> RemoteSizeAsync(string p, CancellationToken ct) => _files.RemoteSizeAsync(p, ct);
    public Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct) => _files.UploadAsync(localPath, remotePath, progress, ct);
    public Task CopyAsync(string from, string to, CancellationToken ct) => _files.CopyAsync(from, to, ct);
    public Task<bool> PublishAsync(string staged, string final, CancellationToken ct) => _files.PublishAsync(staged, final, ct);
    public Task DeleteAsync(string p, CancellationToken ct) => _files.DeleteAsync(p, ct);
    public Task CreateFolderAsync(string p, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct) => _files.ListAsync(folder, ct);
    public Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0) => throw new NotSupportedException();
    public Task<DateTime?> RemoteModifiedAsync(string p, CancellationToken ct) => Task.FromResult<DateTime?>(null);
    public bool WantsParallel(long s) => true;
    public long PieceSize(long s) => 1000;
    public int MaxConnections => 2;
    public RateLimiter? UploadLimiter => null;
    public Task BeginAsync(string remotePath, long s, UploadRecord record, bool resume, CancellationToken ct) => Task.CompletedTask;
    public Task<IPieceWriter> OpenWriterAsync(CancellationToken ct) => _pieces.OpenWriterAsync(ct);
    public Task FinishAsync(string remotePath, UploadRecord record, CancellationToken ct)
    {
        _files.Files[remotePath] = _pieces.Data.ToArray();
        return Task.CompletedTask;
    }
    public Task AbortAsync(string remotePath, UploadRecord record, CancellationToken ct) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
