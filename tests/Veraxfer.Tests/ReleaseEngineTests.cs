using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Veraxfer.Delivery;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Links;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>What the last review of the transfer engine before 1.0 found: nothing lost, sent twice or called better than it is.</summary>
[Collection(AppDataCollection.Name)]
public sealed class ReleaseEngineTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxrelease").FullName;
    private readonly byte[] _bytes = RandomNumberGenerator.GetBytes(200_000);
    private readonly HttpListener _web;
    private readonly string _root;
    /// <summary>How many times the file itself was asked for.</summary>
    private int _sent;

    public ReleaseEngineTests()
    {
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
        QueueStore.PathOverride = Path.Combine(_dir, "queue.json");
        (_web, _root) = TestHttp.Start(43000, 44000);
        _ = Task.Run(ServeAsync);
        Directory.CreateDirectory(Path.Combine(_dir, "near"));
        Directory.CreateDirectory(Down);
    }

    public void Dispose()
    {
        _web.Close();
        QueueStore.PathOverride = null;
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task ServeAsync()
    {
        while (_web.IsListening)
        {
            try
            {
                var c = await _web.GetContextAsync();
                var found = c.Request.Url!.AbsolutePath == "/tool.bin";
                if (found) Interlocked.Increment(ref _sent);
                c.Response.StatusCode = found ? 200 : 404;
                c.Response.ContentLength64 = found ? _bytes.Length : 0;
                if (found) await c.Response.OutputStream.WriteAsync(_bytes);
                c.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException) { }
        }
    }

    private string Down => Path.Combine(_dir, "down");
    private string Sha => Convert.ToHexString(SHA256.HashData(_bytes)).ToLowerInvariant();

    private Settings Servers() => new()
    {
        DefaultFolder = Down, MaxConcurrentJobs = 2,
        Destinations =
        {
            new DestinationProfile { Name = "near", Protocol = DeliveryProtocol.Share, RemoteFolder = Path.Combine(_dir, "near") },
            new DestinationProfile { Name = "far", Protocol = DeliveryProtocol.Share, RemoteFolder = Path.Combine(_dir, "far") },
        },
    };

    private JobManager Manager(Settings settings) => new(settings)
    {
        KeepQueue = true, TargetFactory = DeliveryTargets.Factory(new MemorySecretStore(), new HostKeyStore(Path.Combine(_dir, "known_hosts.json"))),
    };

    /// <summary>Starts nothing by itself, as right after a restart.</summary>
    private JobManager Held(Settings settings)
    {
        var m = Manager(settings);
        m.Hold(true);
        return m;
    }

    private DownloadRequest Tool(string? sha = null, params string[] to) => new()
    {
        Url = new Uri(_root + "tool.bin"), OutputFolder = Down, ExpectedSha256 = sha, ExpectedSha256Source = HashSource.UserPasted, AutoFindHash = false, DeliverTo = to, AsAsked = true,
    };

    private static async Task Ended(TransferJob job)
    {
        for (var i = 0; i < 1200 && (job.Running != null || job.State is JobState.Queued or JobState.Running or JobState.Delivering); i++) await Task.Delay(50);
        Assert.True(job.Running == null, $"{job.State} {job.Error}");
    }

    private string Local(string name, int size = 1000)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(size));
        return path;
    }

    // ---- the queue -----------------------------------------------------------------------------

    [Fact]
    public async Task Retrying_a_delivery_sends_the_file_already_downloaded()
    {
        using var m = Manager(Servers());
        var job = m.AddDownload(Tool(Sha, "far"));
        await Ended(job);
        Assert.Equal(JobState.Failed, job.State);
        var (file, asked) = (job.LocalPath, _sent);

        Directory.CreateDirectory(Path.Combine(_dir, "far"));
        m.Resume(job);
        await Ended(job);
        Assert.True(job.State == JobState.Completed, job.Error);
        Assert.Equal((file, asked), (job.LocalPath, _sent));
        Assert.Single(Directory.GetFiles(Down));
        Assert.Equal(_bytes, await File.ReadAllBytesAsync(Path.Combine(_dir, "far", "tool.bin")));
        Assert.Equal(DeliveryNeed.Nothing, job.Deliveries.Single().Needs);
    }

    [Fact]
    public async Task A_downloaded_file_changed_before_the_retry_is_held_back()
    {
        using var m = Manager(Servers());
        var job = m.AddDownload(Tool(Sha, "far"));
        await Ended(job);
        await File.WriteAllTextAsync(job.LocalPath!, "another file by now");
        Directory.CreateDirectory(Path.Combine(_dir, "far"));
        m.Resume(job);
        await Ended(job);
        Assert.Equal(JobState.VerificationFailed, job.State);
        Assert.Contains("changed on this PC", job.Error);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "far")));
    }

    [Fact]
    public void Every_saved_transfer_comes_back_however_many_there_are()
    {
        QueueStore.Save(Enumerable.Range(0, 1200).Select(i => new SavedJob
        {
            Id = Guid.NewGuid(), Kind = "Download", State = "Paused", Url = $"http://127.0.0.1:9/{i}.bin", OutputFolder = Down,
        }).ToList());
        using var m = Held(new Settings());
        Assert.Equal(1200, m.RestoreQueue());
    }

    [Fact]
    public async Task An_upload_whose_file_is_out_of_reach_comes_back_stopped_and_can_be_retried()
    {
        var file = Path.Combine(_dir, "stick", "image.bin");
        QueueStore.Save(new List<SavedJob>
        {
            new() { Id = Guid.NewGuid(), Kind = "Upload", State = "Running", LocalPath = file, DeliverTo = { "near" }, RunAfterKept = true },
        });
        using var m = Manager(Servers());
        Assert.Equal(1, m.RestoreQueue());
        var job = m.Jobs.Single();
        Assert.Equal((JobState.Failed, "The file can't be reached: " + file), (job.State, job.Error));

        m.Resume(job);
        await Ended(job);
        Assert.Equal((JobState.Failed, "The file can't be reached: " + file), (job.State, job.Error));

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllBytesAsync(file, _bytes);
        m.Resume(job);
        await Ended(job);
        Assert.True(job.State == JobState.Completed, job.Error);
    }

    [Fact]
    public void A_transfer_to_a_server_missing_at_the_start_is_kept_and_comes_back_paused()
    {
        var file = Local("up.bin");
        QueueStore.Save(new List<SavedJob>
        {
            new() { Id = Guid.NewGuid(), Kind = "Upload", State = "Running", Added = DateTime.Now, LocalPath = file, DeliverTo = { "near" }, RunAfterKept = true },
        });
        StoreNotices.Take();
        using (var m = Held(new Settings()))
        {
            Assert.Equal(0, m.RestoreQueue());
            Assert.Contains(StoreNotices.Take(), n => n.Contains("near", StringComparison.Ordinal));
            m.SaveQueue();
        }
        using var back = Held(Servers());
        Assert.Equal(1, back.RestoreQueue());
        Assert.Equal(JobState.Paused, back.Jobs.Single().State);
    }

    [Fact]
    public void A_transfer_that_goes_on_after_a_restart_starts_its_deliveries_clean()
    {
        QueueStore.Save(new List<SavedJob>
        {
            new()
            {
                Id = Guid.NewGuid(), Kind = "Upload", State = "Running", LocalPath = Local("up.bin"), DeliverTo = { "near" }, RunAfterKept = true,
                Stopped = new() { new SavedStop { Server = "near", Message = "No answer", Needs = "SignIn", Attempts = 3 } },
            },
        });
        using var m = Held(Servers());
        Assert.Equal(1, m.RestoreQueue());
        var d = m.Jobs.Single().Deliveries.Single();
        Assert.Equal((JobState.Queued, DeliveryStep.Waiting, 0, "", DeliveryNeed.Nothing), (m.Jobs.Single().State, d.Step, d.Attempts, d.Message, d.Needs));
    }

    [Fact]
    public void A_renamed_server_is_renamed_in_transfers_to_another_folder_too()
    {
        var settings = Servers();
        using (var m = Held(settings))
        {
            m.AddUpload(Local("up.bin"), new[] { JobManager.WithFolder(settings.Destinations[0], Path.Combine(_dir, "other")) });
            settings.Destinations[0].Name = "edge";
            m.ServerWasRenamed("near", "edge");
            m.SaveQueue();
        }
        using var after = Held(settings);
        Assert.Equal(1, after.RestoreQueue());
        var to = after.Jobs.Single().Deliveries.Single().Destination;
        Assert.Equal(("edge", Path.Combine(_dir, "other")), (to.Name, to.RemoteFolder));
    }

    [Fact]
    public void Elapsed_of_a_stopped_transfer_stands_still_after_a_restart()
    {
        var took = TimeSpan.FromSeconds(247);
        QueueStore.Save(new List<SavedJob>
        {
            new() { Id = Guid.NewGuid(), Kind = "Download", State = "Failed", Url = "http://127.0.0.1:9/a.bin", OutputFolder = Down, Took = took },
        });
        /* Twice: what the first start saves is still the same time. */
        for (var start = 0; start < 2; start++)
        {
            using var m = Held(new Settings());
            m.RestoreQueue();
            var job = m.Jobs.Single();
            Assert.Equal((took, (DateTime?)null), (job.EarlierRuns, job.FinishedAt));
            m.SaveQueue();
        }
    }

    [Fact]
    public async Task History_keeps_what_it_knew_when_the_rest_is_delivered_after_a_restart()
    {
        TransferRecord before;
        using (var first = Manager(Servers()))
        {
            var job = first.AddDownload(Tool(Sha, "near", "far"));
            await Ended(job);
            Assert.Equal(JobState.PartlyDelivered, job.State);
            before = first.History.All.Single();
            Assert.NotEmpty(before.Timeline!);
            first.SaveQueue();
        }
        Directory.CreateDirectory(Path.Combine(_dir, "far"));
        using var second = Manager(Servers());
        second.RestoreQueue();
        var back = second.Jobs.Single();
        second.Resume(back);
        await Ended(back);
        Assert.True(back.State == JobState.Completed, back.Error);
        var now = second.History.All.Single();
        Assert.Equal((before.Started, before.Transport, before.Doctor), (now.Started, now.Transport, now.Doctor));
        Assert.Equal(before.LinksUsed, now.LinksUsed);
        Assert.All(before.Timeline!, e => Assert.Contains(e, now.Timeline!));
        Assert.Single(now.Timeline!, e => e.Text.StartsWith("Delivered to near", StringComparison.Ordinal));
        Assert.Single(now.Timeline!, e => e.Text.StartsWith("Delivered to far", StringComparison.Ordinal));
    }

    // ---- partial files --------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_download_never_takes_the_partial_file_of_a_stopped_one(bool restart)
    {
        var m = Manager(Servers());
        try
        {
            var stopped = m.AddDownload(Tool(new string('0', 64)));
            await Ended(stopped);
            Assert.Equal(JobState.VerificationFailed, stopped.State);
            var part = stopped.LocalPath!;
            Assert.True(File.Exists(part));
            if (restart)
            {
                m.SaveQueue();
                m.Dispose();
                m = Manager(Servers());
                Assert.Equal(1, m.RestoreQueue());
                stopped = m.Jobs.Single();
            }
            var again = m.AddDownload(Tool());
            await Ended(again);
            Assert.True(again.State == JobState.Completed, again.Error);
            Assert.Equal(Path.Combine(Down, "tool (1).bin"), again.LocalPath);
            Assert.True(File.Exists(part), "the stopped download's file was taken");

            /* Retried, it goes on in its own file. */
            m.Resume(stopped);
            await Ended(stopped);
            Assert.Equal(part, stopped.LocalPath);
        }
        finally { m.Dispose(); }
    }

    [Fact]
    public void A_partial_file_of_another_query_is_another_file()
    {
        var final = Path.Combine(Down, "get.bin");
        File.WriteAllBytes(final + ".part", new byte[10]);
        var (a, b) = (Checkpoint.QueryKeyOf(new Uri("https://a.example/get?id=A")), Checkpoint.QueryKeyOf(new Uri("https://a.example/get?id=B")));
        new Checkpoint { Url = "https://a.example/get", QueryKey = a, Length = 10, Segments = { new long[] { 0, 4, 10 } } }.Save(final + ".part");
        Assert.Equal(final, SegmentedDownloader.UniquePath(final, ownerUrl: "https://a.example/get", ownerQuery: a));
        Assert.Equal(Path.Combine(Down, "get (1).bin"), SegmentedDownloader.UniquePath(final, ownerUrl: "https://a.example/get", ownerQuery: b));
    }

    [Fact]
    public async Task Pieces_with_another_date_are_another_version()
    {
        var file = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        var (web, root) = TestHttp.Start(44000, 45000);
        using var closing = web;
        var asked = 0;
        _ = Task.Run(async () =>
        {
            while (web.IsListening)
            {
                try
                {
                    var c = await web.GetContextAsync();
                    long from = 0, to = file.Length - 1;
                    /* No ETag, and If-Range ignored: only the date shows that the file was replaced after the first answer. */
                    c.Response.Headers["Last-Modified"] = (Interlocked.Increment(ref asked) == 1 ? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) : new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc)).ToString("R");
                    c.Response.Headers["Accept-Ranges"] = "bytes";
                    if (c.Request.Headers["Range"] is { } range)
                    {
                        var spec = range["bytes=".Length..].Split('-');
                        from = long.Parse(spec[0]);
                        if (spec[1].Length > 0) to = long.Parse(spec[1]);
                        c.Response.StatusCode = 206;
                        c.Response.Headers["Content-Range"] = $"bytes {from}-{to}/{file.Length}";
                    }
                    c.Response.ContentLength64 = to - from + 1;
                    await c.Response.OutputStream.WriteAsync(file.AsMemory((int)from, (int)(to - from + 1)));
                    c.Response.Close();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException) { }
            }
        });
        var d = new SegmentedDownloader(new DownloadRequest { Url = new Uri(root + "v.bin"), OutputFolder = Down, AutoFindHash = false }, new LinkManager(), new RateLimiter());
        await d.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(DownloadState.Failed, d.State);
        Assert.Contains("changed on the server", d.Error);
    }

    // ---- what is kept on this PC ------------------------------------------------------------------

    [Fact]
    public void A_missing_file_comes_back_from_its_last_good_copy()
    {
        var path = Path.Combine(_dir, "list.json");
        JsonFile.Save(path, new List<string> { "one" });
        JsonFile.Save(path, new List<string> { "one", "two" });
        File.Delete(path);
        StoreNotices.Take();
        Assert.Equal(new[] { "one" }, JsonFile.LoadOr(path, () => new List<string>()));
        Assert.Contains(StoreNotices.Take(), n => n.Contains("list.json", StringComparison.Ordinal));
        Assert.Empty(JsonFile.LoadOr(Path.Combine(_dir, "never.json"), () => new List<string>()));
    }

    [Fact]
    public void A_finished_uploads_record_does_not_come_back()
    {
        var record = UploadRecord.LoadOrNew("rel1", 5000, 1000);
        record.Done[0] = "x";
        record.Save();
        record.Save();
        record.Delete();
        Assert.Empty(UploadRecord.LoadOrNew("rel1", 5000, 1000).Done);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "data", "uploads"), "rel1*"));
    }

    [WindowsFact]
    public void A_record_History_could_not_write_goes_in_with_the_next_one()
    {
        var history = new HistoryStore();
        history.Upsert(new TransferRecord { Id = Guid.NewGuid(), FileName = "first.bin", Finished = DateTime.Now });
        using (new FileStream(AppPaths.History, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<Exception>(() => history.Upsert(new TransferRecord { Id = Guid.NewGuid(), FileName = "locked out.bin", Finished = DateTime.Now }));
        history.Upsert(new TransferRecord { Id = Guid.NewGuid(), FileName = "last.bin", Finished = DateTime.Now });
        Assert.Equal(new[] { "first.bin", "last.bin", "locked out.bin" }, new HistoryStore().All.Select(r => r.FileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_receipt_names_the_delivery_but_not_the_command_run_after_it()
    {
        var record = new TransferRecord
        {
            Id = Guid.NewGuid(), FileName = "a.bin", State = "Completed", Sha256 = new string('a', 64),
            Deliveries = { new DeliveryRecord { Destination = "lab", RemotePath = "/fw/a.bin", Outcome = "Delivered", Verification = "Verified", AfterCommand = "login --key hunter2", AfterOutput = "token=abc" } },
        };
        using var key = Receipts.NewKey();
        var signed = Receipts.Sign(record, key);
        Assert.DoesNotContain("hunter2", signed);
        Assert.DoesNotContain("token=abc", signed);
        Assert.Contains("/fw/a.bin", Receipts.PassportHtml(signed));
        Assert.True(Receipts.Verify(signed).Valid);
        /* A receipt from before, with those fields in it, still checks. */
        var older = Receipts.SignPayload("""{"FileName":"a.bin","deliveries":[{"Destination":"lab","AfterCommand":"x","AfterOutput":"y"}]}""", key);
        Assert.True(Receipts.Verify(older).Valid);
    }

    // ---- delivery -------------------------------------------------------------------------------

    /// <summary>A server in memory that several deliveries can use at once.</summary>
    private sealed class Shelf(RemoteHashMethod method = RemoteHashMethod.ReadBackCompare) : IDeliveryTarget, IRemotePermissions
    {
        public readonly ConcurrentDictionary<string, byte[]> Files = new(StringComparer.Ordinal);
        public readonly ConcurrentDictionary<string, int> Modes = new(StringComparer.Ordinal);
        public bool RefusesModes { get; init; }
        public DestinationProfile Profile { get; } = new() { Name = "shelf" };
        public bool Encrypted => true;
        public Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct) => Task.FromResult(new DestinationCapabilities(false, method, true, null, ""));
        public Task<bool> ExistsAsync(string p, CancellationToken ct) => Task.FromResult(Files.ContainsKey(p));
        public Task<string?> RemoteSha256Async(string p, CancellationToken ct) => Task.FromResult(Files.TryGetValue(p, out var b) ? Convert.ToHexString(SHA256.HashData(b)) : null);
        public Task<long?> RemoteSizeAsync(string p, CancellationToken ct) => Task.FromResult(Files.TryGetValue(p, out var b) ? (long?)b.Length : null);
        public async Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct)
        {
            Files[remotePath] = await File.ReadAllBytesAsync(localPath, ct);
            Modes[remotePath] = 0x1A4;
        }
        public async Task CopyAsync(string from, string to, CancellationToken ct)
        {
            Files[to] = Files[from];
            /* Slow enough that a second delivery would back up the same old file. */
            await Task.Delay(300, ct);
        }
        public Task<bool> PublishAsync(string staged, string final, CancellationToken ct)
        {
            Files.TryRemove(staged, out var b);
            Files[final] = b!;
            if (Modes.TryRemove(staged, out var m)) Modes[final] = m;
            return Task.FromResult(true);
        }
        public Task DeleteAsync(string p, CancellationToken ct) { Files.TryRemove(p, out _); return Task.CompletedTask; }
        public Task CreateFolderAsync(string p, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct) => Task.FromResult<IReadOnlyList<RemoteEntry>>(Array.Empty<RemoteEntry>());
        public Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0) => throw new NotSupportedException();
        public Task<DateTime?> RemoteModifiedAsync(string p, CancellationToken ct) => Task.FromResult<DateTime?>(null);
        public Task SetModeAsync(string p, int mode, CancellationToken ct)
        {
            if (RefusesModes) throw new IOException("not here");
            Modes[p] = mode;
            return Task.CompletedTask;
        }
        public Task<int?> GetModeAsync(string p, CancellationToken ct) => Task.FromResult(Modes.TryGetValue(p, out var m) ? (int?)m : null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<DeliveryRun> Send(Shelf shelf, string path, RemoteCheckLevel minimum = RemoteCheckLevel.Verified)
    {
        var run = new DeliveryRun { Destination = new DestinationProfile { Name = "shelf", Host = "release-engine-tests", MinimumCheck = minimum }, RemoteName = "f.bin", KeepBackup = true };
        await new DeliveryCoordinator(_ => shelf) { MaxAttempts = 1 }.DeliverAsync(run, path, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))), null, CancellationToken.None);
        Assert.True(run.Succeeded, run.Message);
        return run;
    }

    [Fact]
    public async Task Two_transfers_to_one_name_lose_no_version()
    {
        var shelf = new Shelf();
        var old = Encoding.UTF8.GetBytes("the old file");
        shelf.Files["/f.bin"] = old;
        var (a, b) = (Local("a.bin"), Local("b.bin"));
        await Task.WhenAll(Task.Run(() => Send(shelf, a)), Task.Run(() => Send(shelf, b)));
        foreach (var version in new[] { old, await File.ReadAllBytesAsync(a), await File.ReadAllBytesAsync(b) })
            Assert.Contains(shelf.Files.Values, kept => kept.AsSpan().SequenceEqual(version));
    }

    [Fact]
    public async Task The_new_file_gets_the_old_files_permissions()
    {
        var shelf = new Shelf();
        shelf.Files["/f.bin"] = new byte[1];
        shelf.Modes["/f.bin"] = 0x1ED;
        var run = await Send(shelf, Local("a.bin"));
        Assert.Equal(0x1ED, shelf.Modes["/f.bin"]);
        Assert.Equal("Delivered and verified", run.Message);

        var stubborn = new Shelf { RefusesModes = true };
        stubborn.Files["/f.bin"] = new byte[1];
        stubborn.Modes["/f.bin"] = 0x1ED;
        Assert.Contains("permissions couldn't be kept", (await Send(stubborn, Local("a.bin"))).Message);
    }

    [Fact]
    public async Task A_size_check_is_never_called_verified()
    {
        var run = await Send(new Shelf(RemoteHashMethod.None), Local("a.bin"), RemoteCheckLevel.SizeOnly);
        Assert.Equal(RemoteCheckLevel.SizeOnly, run.Check);
        Assert.DoesNotContain("verified", run.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_S3_copy_counts_only_when_the_store_says_so()
    {
        var s3 = new S3Target(new DestinationProfile { Name = "bucket", Protocol = DeliveryProtocol.S3 }, new MemorySecretStore());
        s3.CheckCopied("""<?xml version="1.0"?><CopyObjectResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><ETag>"x"</ETag></CopyObjectResult>""");
        Assert.Contains("InternalError", Assert.Throws<IOException>(() => s3.CheckCopied("<Error><Code>InternalError</Code></Error>")).Message);
        Assert.Throws<IOException>(() => s3.CheckCopied(""));
    }

    [Theory]
    [InlineData("600", 600)]
    [InlineData("644", 644)]
    [InlineData("755", 755)]
    [InlineData("777", 777)]
    [InlineData("000", 0)]
    [InlineData("007", 7)]
    [InlineData("rwxr-xr-x", 755)]
    public void A_mode_goes_to_the_server_as_the_digits_people_type(string typed, int digits) =>
        Assert.Equal(digits, RemoteFiles.OctalDigits(RemoteFiles.ParseMode(typed)!.Value));

    [Fact]
    public void The_setuid_bit_is_the_fourth_digit() => Assert.Equal(4755, RemoteFiles.OctalDigits(0x800 | 0x1ED));

    [Fact]
    public async Task Backup_folders_on_a_share_are_found()
    {
        var share = Path.Combine(_dir, "near");
        foreach (var batch in new[] { "20261201-101010", "20261202-101010" })
            File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(share, FolderSync.RemovedFolder, batch)).FullName, "old.txt"), new byte[3]);
        await using var target = new FolderTarget(new DestinationProfile { Name = "near", Protocol = DeliveryProtocol.Share, RemoteFolder = share });
        var found = await FolderSync.ListRemovedAsync(target, share, CancellationToken.None);
        Assert.Equal(new[] { (1, 3L), (1, 3L) }, found.Select(b => (b.Files, b.Bytes)));
        /* A folder is still not a file. */
        Assert.False(await target.ExistsAsync(RemotePath.Combine(share, FolderSync.RemovedFolder), CancellationToken.None));
        Assert.Empty(await FolderSync.ListRemovedAsync(target, Directory.CreateDirectory(Path.Combine(share, "empty")).FullName, CancellationToken.None));
    }

    /// <summary>Against the SSH server CI starts (VX_SFTP_*): rights set there are the rights asked for, and a new version keeps them.</summary>
    [ServerFact("VX_SFTP_HOST")]
    public async Task Permissions_set_on_a_real_server_read_back_the_same()
    {
        string? Var(string name) => Environment.GetEnvironmentVariable("VX_SFTP_" + name);
        var secrets = new MemorySecretStore();
        var p = new DestinationProfile
        {
            Name = "ci-modes", Protocol = DeliveryProtocol.Sftp, Host = Var("HOST")!, Port = int.Parse(Var("PORT") ?? "22"), Username = Var("USER")!, RemoteFolder = Var("FOLDER") ?? "/config",
            Auth = Var("KEY") is { Length: > 0 } ? AuthMethod.PrivateKey : AuthMethod.Password, KeyPath = Var("KEY"), KeepBackup = false,
        };
        secrets.Set(p.SecretKey, Var("PASSWORD"));
        var connect = DeliveryTargets.Factory(secrets, new HostKeyStore(Path.Combine(_dir, "known_hosts.json")) { ApproveNewHost = (_, _) => true });
        var name = $"mode-{Guid.NewGuid():N}.bin";
        var path = RemotePath.Combine(p.RemoteFolder, name);

        async Task Deliver()
        {
            var file = Local(name);
            var run = new DeliveryRun { Destination = p };
            await new DeliveryCoordinator(connect) { MaxAttempts = 1 }.DeliverAsync(run, file, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file))), null, CancellationToken.None);
            Assert.True(run.Succeeded, run.Message);
        }

        await Deliver();
        await using var target = connect(p);
        await target.PreflightAsync(0, CancellationToken.None);
        var perms = (IRemotePermissions)target;
        try
        {
            var modes = new[] { 0x1ED, 0x1A4, 0x180 };
            var read = new List<int>();
            foreach (var mode in modes)
            {
                await perms.SetModeAsync(path, mode, CancellationToken.None);
                read.Add(await perms.GetModeAsync(path, CancellationToken.None) ?? 0);
            }
            /* An SSH server on Windows keeps no such bits: whatever is set, 0644 is read. Its own log shows what was sent. */
            if (OperatingSystem.IsWindows() && read.All(m => m == 0x1A4)) return;
            Assert.Equal(modes, read);
            await Deliver();
            Assert.Equal(0x180, await perms.GetModeAsync(path, CancellationToken.None));
        }
        finally { await target.DeleteAsync(path, CancellationToken.None); }
    }
}
