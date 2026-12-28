using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>Limits that were known before 1.0 and are gone.</summary>
public sealed class ReleaseLimitTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vx-limit-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void A_folder_that_comes_back_is_watched_again_with_what_arrived_meanwhile()
    {
        var (share, away) = (Path.Combine(_dir, "share"), Path.Combine(_dir, "away"));
        Directory.CreateDirectory(share);
        File.WriteAllText(Path.Combine(share, "before.txt"), "was there");
        File.WriteAllText(Path.Combine(share, "edited.txt"), "one");
        var ready = new List<string>();
        var now = DateTime.UtcNow;
        using var w = new FolderWatch(share, p => ready.Add(Path.GetFileName(p)), () => now, start: false);
        Directory.Move(share, away);
        w.Look();
        File.WriteAllText(Path.Combine(away, "new.txt"), "arrived");
        File.WriteAllText(Path.Combine(away, "edited.txt"), "another text");
        File.WriteAllText(Path.Combine(away, "half.part"), "not whole");
        Directory.Move(away, share);
        w.Look();
        for (var i = 0; i < 3; i++) { w.Poll(); now += TimeSpan.FromSeconds(4); }
        Assert.Equal(new[] { "edited.txt", "new.txt" }, ready.Order());
        w.Look();
        for (var i = 0; i < 3; i++) { w.Poll(); now += TimeSpan.FromSeconds(4); }
        Assert.Equal(2, ready.Count);
    }

    [Fact]
    public async Task The_time_a_question_stands_open_is_not_the_devices_time()
    {
        using var asked = new ManualResetEventSlim();
        using var answer = new ManualResetEventSlim();
        var keys = new HostKeyStore(Path.Combine(_dir, "hosts.json")) { ApproveNewHost = (_, _) => { asked.Set(); return answer.Wait(TimeSpan.FromSeconds(60)); } };
        var question = Task.Factory.StartNew(() => keys.Check("host", 22, "SHA256:x"), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(asked.Wait(TimeSpan.FromSeconds(60)));
        using var limit = HostKeyStore.Limit(TimeSpan.FromMilliseconds(300), CancellationToken.None);
        await Task.Delay(1500);
        Assert.False(limit.IsCancellationRequested);
        answer.Set();
        Assert.True(await question);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(TimeSpan.FromSeconds(60), limit.Token));
    }

    [Fact]
    public async Task Old_pages_under_a_secret_name_are_still_found_for_cleaning_up()
    {
        foreach (var name in new[] { "20261201-100000", "20261202-100000-0a1b2c3d4e5f0a1b2c3d4e5f", "20261203-100000-Notes" })
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, FolderSync.RemovedFolder, name)).FullName, "a.html"), "a");
        await using var target = new Veraxfer.Delivery.FolderTarget(new DestinationProfile { Name = "share", Protocol = DeliveryProtocol.Share, RemoteFolder = Veraxfer.Delivery.FolderTarget.Normal(_dir) });
        var found = await FolderSync.ListRemovedAsync(target, Veraxfer.Delivery.FolderTarget.Normal(_dir), CancellationToken.None);
        Assert.Equal(new[] { 1, 2 }, found.Select(b => b.TakenUtc.Day));
    }
}
