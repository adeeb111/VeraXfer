using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

[Collection(AppDataCollection.Name)]
public class HistoryDeleteTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxhist").FullName;
    public HistoryDeleteTests() => Environment.SetEnvironmentVariable("VERAXFER_DATA", _dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    [Fact]
    public void Records_can_be_deleted_one_by_one_or_all_at_once()
    {
        var store = new HistoryStore();
        var a = new TransferRecord { Id = Guid.NewGuid(), FileName = "a.iso", State = "Completed", Finished = DateTime.Now };
        var b = new TransferRecord { Id = Guid.NewGuid(), FileName = "b.iso", State = "Completed", Finished = DateTime.Now };
        store.Upsert(a);
        store.Upsert(b);
        Assert.Equal(1, store.Remove(new[] { a.Id }));
        Assert.Equal("b.iso", Assert.Single(store.All).FileName);
        Assert.Equal(0, store.Remove(new[] { a.Id }));
        Assert.Equal(1, store.Clear());
        Assert.Empty(store.All);
    }
}

public class LeftoverTests
{
    [Fact]
    public void A_finished_job_never_names_a_file_to_delete()
    {
        var job = new TransferJob { Kind = JobKind.RemoteFetch, LocalPath = @"C:\d\x.bin", State = JobState.Completed };
        Assert.Empty(JobManager.Leftovers(job));
    }

    [Fact]
    public void An_unfinished_server_fetch_names_its_part_and_resume_files()
    {
        var job = new TransferJob { Kind = JobKind.RemoteFetch, LocalPath = "/d/x.bin", State = JobState.Failed };
        Assert.Equal(new[] { "/d/x.bin.part", "/d/x.bin.part.vxfetch" }, JobManager.Leftovers(job));
    }
}

public class SyncBackupCleanupTests
{
    [Fact]
    public async Task Only_dated_backup_folders_are_listed_oldest_first()
    {
        var t = new MemTarget()
            .File("/site/.veraxfer-removed/20261001-120000/a.txt", 10)
            .File("/site/.veraxfer-removed/20261001-120000/img/b.png", 20)
            .File("/site/.veraxfer-removed/20261125-080000/c.txt", 5)
            .File("/site/.veraxfer-removed/notes/keep.txt");
        var batches = await FolderSync.ListRemovedAsync(t, "/site", CancellationToken.None);
        Assert.Equal(2, batches.Count);
        Assert.Equal((2, 30L), (batches[0].Files, batches[0].Bytes));
        var old = FolderSync.OlderThan(batches, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), TimeSpan.FromDays(30));
        Assert.Equal("/site/.veraxfer-removed/20261001-120000", Assert.Single(old).Path);
    }

    [Fact]
    public async Task Deleting_a_batch_removes_it_and_nothing_else()
    {
        var t = new MemTarget()
            .File("/site/.veraxfer-removed/20261001-120000/img/b.png")
            .File("/site/.veraxfer-removed/20261125-080000/c.txt")
            .File("/site/index.html");
        var batch = (await FolderSync.ListRemovedAsync(t, "/site", CancellationToken.None))[0];
        Assert.Equal(1, await FolderSync.DeleteBatchAsync(t, "/site", batch, CancellationToken.None));
        Assert.DoesNotContain("/site/.veraxfer-removed/20261001-120000", t.Folders);
        Assert.Contains("/site/.veraxfer-removed/20261125-080000/c.txt", t.Files.Keys);
        Assert.Contains("/site/index.html", t.Files.Keys);
    }

    [Fact]
    public async Task A_path_outside_the_backup_folder_is_refused()
    {
        var t = new MemTarget().File("/site/index.html");
        var fake = new FolderSync.RemovedBatch("/site", DateTime.UtcNow, 1, 1);
        await Assert.ThrowsAsync<ArgumentException>(() => FolderSync.DeleteBatchAsync(t, "/site", fake, CancellationToken.None));
        Assert.Contains("/site/index.html", t.Files.Keys);
    }
}
