using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

public class FolderSyncTests
{
    private static SyncFile L(string rel, long size) => new(rel, size, @"C:\src\" + rel.Replace('/', '\\'));
    private static SyncFile R(string rel, long size) => new(rel, size, "/srv/site/" + rel);

    [Fact]
    public void New_changed_and_same_files_are_told_apart()
    {
        var plan = FolderSync.Plan(new[] { "img" }, new[] { L("a.txt", 1), L("b.txt", 2), L("img/c.png", 3) },
            new[] { "img" }, new[] { R("a.txt", 1), R("b.txt", 5) }, "/srv/site", removeExtras: false);
        Assert.Equal(SyncAction.Same, plan.Steps.Single(s => s.Relative == "a.txt").Action);
        Assert.Equal(SyncAction.Replace, plan.Steps.Single(s => s.Relative == "b.txt").Action);
        var c = plan.Steps.Single(s => s.Relative == "img/c.png");
        Assert.Equal(SyncAction.Upload, c.Action);
        Assert.Equal("/srv/site/img", c.RemoteDir);
        Assert.Equal(0, plan.Count(SyncAction.CreateFolder));
    }

    [Fact]
    public void Missing_folders_are_made_parents_first()
    {
        var plan = FolderSync.Plan(new[] { "a/b/c", "a", "a/b" }, Array.Empty<SyncFile>(), Array.Empty<string>(), Array.Empty<SyncFile>(), "/r", false);
        Assert.Equal(new[] { "/r/a", "/r/a/b", "/r/a/b/c" }, plan.Steps.Where(s => s.Action == SyncAction.CreateFolder).Select(s => s.RemotePath));
    }

    [Fact]
    public void Server_extras_are_only_removed_when_asked_and_never_for_a_case_only_difference()
    {
        var local = new[] { L("Readme.md", 1) };
        var remote = new[] { R("README.md", 1), R("old.txt", 4) };
        Assert.Equal(0, FolderSync.Plan(Array.Empty<string>(), local, Array.Empty<string>(), remote, "/r", false).Count(SyncAction.Remove));
        var plan = FolderSync.Plan(Array.Empty<string>(), local, Array.Empty<string>(), remote, "/r", true);
        Assert.Equal("old.txt", plan.Steps.Single(s => s.Action == SyncAction.Remove).Relative);
    }

    [Fact]
    public void Remote_paths_are_built_one_checked_segment_at_a_time()
    {
        Assert.Equal("/r/a/b.txt", FolderSync.RemoteOf("/r", "a/b.txt"));
        Assert.Throws<ArgumentException>(() => FolderSync.RemoteOf("/r", "a/../b"));
        Assert.Throws<ArgumentException>(() => FolderSync.RemoteOf("/r", "a/b\r\nDELE x"));
    }
}

public class TerminalCommandTests
{
    [Fact]
    public void Arguments_are_separate_and_option_like_names_are_refused()
    {
        var p = new DestinationProfile { Protocol = DeliveryProtocol.Sftp, Host = "lab.example.com", Port = 2222, Username = "adeeb", JumpHost = "bastion", JumpUser = "ops", JumpPort = 22 };
        Assert.Equal(new[] { "-p", "2222", "-J", "ops@bastion:22", "adeeb@lab.example.com" }, TerminalCommand.SshArguments(p));
        p.Host = "-oProxyCommand=calc";
        Assert.Throws<ArgumentException>(() => TerminalCommand.SshArguments(p));
        p.Host = "lab";
        p.Username = "a b";
        Assert.Throws<ArgumentException>(() => TerminalCommand.SshArguments(p));
        Assert.False(TerminalCommand.Supports(new DestinationProfile { Protocol = DeliveryProtocol.Ftps }));
    }
}

public class FolderWatchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxwatch").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Theory]
    [InlineData("report.pdf", false)]
    [InlineData("setup.exe.crdownload", true)]
    [InlineData("~$draft.docx", true)]
    [InlineData(".vx-1234.part", true)]
    [InlineData("a.passport.json", true)]
    public void Temporary_names_are_ignored(string name, bool ignored) => Assert.Equal(ignored, FolderWatch.Ignore(name));

    [Fact]
    public void A_file_is_handed_on_once_after_it_settles()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var ready = new List<string>();
        using var w = new FolderWatch(_dir, ready.Add, () => now, start: false);
        var f = Path.Combine(_dir, "x.bin");
        File.WriteAllText(f, "hello");
        w.Saw(f);
        w.Poll();
        now += TimeSpan.FromSeconds(1);
        w.Poll();
        Assert.Empty(ready);
        now += FolderWatch.SettleTime;
        w.Poll();
        w.Poll();
        Assert.Equal(new[] { Path.GetFullPath(f) }, ready);
    }

    [Fact]
    public void Files_in_subfolders_are_not_watched()
    {
        var ready = new List<string>();
        using var w = new FolderWatch(_dir, ready.Add, start: false);
        w.Saw(Path.Combine(_dir, "sub", "x.bin"));
        w.Poll();
        Assert.Empty(ready);
    }
}

public class ReleaseWatchTests
{
    [Fact]
    public void Only_finished_software_counts_once_per_project_newest_first()
    {
        var old = new DateTime(2026, 1, 1);
        var history = new[]
        {
            new TransferRecord { Source = "https://github.com/o/r/releases/download/v1.0/tool.zip", FileName = "tool.zip", State = "Completed", Finished = old },
            new TransferRecord { Source = "https://github.com/o/r/releases/download/v1.1/tool.zip", FileName = "tool.zip", State = "Completed", Finished = old.AddDays(5) },
            new TransferRecord { Source = "https://example.com/report.pdf", FileName = "report.pdf", State = "Completed", Finished = old },
            new TransferRecord { Source = "https://example.com/setup.exe", FileName = "setup.exe", State = "Failed", Finished = old },
        };
        var c = ReleaseWatch.Candidates(history);
        Assert.Single(c);
        Assert.Contains("v1.1", c[0].Source);
    }

    [Fact]
    public void Due_after_the_interval_and_on_first_run()
    {
        var now = new DateTime(2026, 11, 30);
        Assert.True(ReleaseWatch.Due(null, now, 7));
        Assert.False(ReleaseWatch.Due(now.AddDays(-3), now, 7));
        Assert.True(ReleaseWatch.Due(now.AddDays(-7), now, 7));
    }
}
