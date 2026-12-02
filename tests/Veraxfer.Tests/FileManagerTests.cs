using Veraxfer.Engine.Delivery;
using Xunit;

namespace Veraxfer.Tests;

public class RemoteFilesTests
{
    private static RemoteEntry E(MemTarget t, string path) =>
        t.ListAsync(RemotePath.Folder(path), CancellationToken.None).Result.Single(e => e.FullPath == path);

    [Fact]
    public async Task Rename_never_overwrites_and_rejects_a_path()
    {
        var t = new MemTarget().File("/w/a.txt").File("/w/b.txt");
        await Assert.ThrowsAsync<IOException>(() => RemoteFiles.RenameAsync(t, E(t, "/w/a.txt"), "b.txt", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => RemoteFiles.RenameAsync(t, E(t, "/w/a.txt"), "../etc/x", CancellationToken.None));
        Assert.Equal("/w/c.txt", await RemoteFiles.RenameAsync(t, E(t, "/w/a.txt"), "c.txt", CancellationToken.None));
        Assert.Contains("/w/c.txt", t.Files.Keys);
        Assert.Contains("/w/b.txt", t.Files.Keys);
    }

    [Fact]
    public async Task Delete_moves_items_aside_in_their_own_folder()
    {
        var t = new MemTarget().File("/w/a.txt").File("/w/sub/b.txt");
        var batch = await RemoteFiles.MoveAsideAsync(t, "/w", new[] { E(t, "/w/a.txt"), E(t, "/w/sub") },
            new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), CancellationToken.None);
        Assert.Equal("/w/.veraxfer-removed/20261201-100000", batch);
        Assert.Contains(batch + "/a.txt", t.Files.Keys);
        Assert.Contains(batch + "/sub/b.txt", t.Files.Keys);
        Assert.DoesNotContain("/w/a.txt", t.Files.Keys);
    }

    [Fact]
    public async Task Permissions_inside_a_folder_keep_folders_openable_and_dont_make_files_runnable()
    {
        var t = new MemTarget().File("/w/d/readme.txt").File("/w/d/run.sh");
        t.Modes["/w/d/run.sh"] = Convert.ToInt32("755", 8);
        var n = await RemoteFiles.SetModeAsync(t, E(t, "/w/d"), Convert.ToInt32("750", 8), true, CancellationToken.None);
        Assert.Equal(3, n);
        Assert.Equal("rwxr-x---", RemoteFiles.FormatMode(t.Modes["/w/d"]));
        Assert.Equal("rw-r-----", RemoteFiles.FormatMode(t.Modes["/w/d/readme.txt"]));
        Assert.Equal("rwxr-x---", RemoteFiles.FormatMode(t.Modes["/w/d/run.sh"]));
    }

    [Theory]
    [InlineData("644", "rw-r--r--")]
    [InlineData("0755", "rwxr-xr-x")]
    [InlineData("rwx------", "rwx------")]
    public void Modes_read_both_ways(string text, string shown) => Assert.Equal(shown, RemoteFiles.FormatMode(RemoteFiles.ParseMode(text)!.Value));

    [Theory]
    [InlineData("8")]
    [InlineData("rwxrwxrwz")]
    [InlineData("")]
    public void Bad_modes_are_refused(string text) => Assert.Null(RemoteFiles.ParseMode(text));

    [Fact]
    public void Sorting_puts_folders_first_and_numbers_in_order()
    {
        var names = new[] { ("file10", false), ("file2", false), ("zdir", true), ("File1", false) };
        var sorted = FileSort.Sort(names, SortColumn.Name, false, n => n.Item2, n => n.Item1, _ => 0, _ => default).Select(n => n.Item1);
        Assert.Equal(new[] { "zdir", "File1", "file2", "file10" }, sorted);
    }

    [Fact]
    public void Dot_files_are_hidden_but_not_the_folder_markers()
    {
        Assert.True(RemoteFiles.IsHidden(".ssh"));
        Assert.False(RemoteFiles.IsHidden(".."));
        Assert.False(RemoteFiles.IsHidden("a.txt"));
    }
}

public class SiteImportTests
{
    private const string FileZilla = """
        <?xml version="1.0" encoding="UTF-8"?>
        <FileZilla3><Servers>
          <Server><Host>lab.example.com</Host><Port>2222</Port><Protocol>1</Protocol><User>adeeb</User>
            <Pass encoding="base64">c2VjcmV0</Pass><Logontype>1</Logontype><Name>Lab box</Name><RemoteDir>1 0 4 home 8 my files</RemoteDir></Server>
          <Folder expanded="1">Routers
            <Server><Host>10.0.0.1</Host><Port>21</Port><Protocol>4</Protocol><User>ops</User><Logontype>5</Logontype><Keyfile>C:\keys\r.ppk</Keyfile><Name>R1</Name></Server>
          </Folder>
        </Servers></FileZilla3>
        """;

    [Fact]
    public void FileZilla_sites_come_across_without_passwords()
    {
        var sites = SiteImport.FromFileZilla(FileZilla);
        Assert.Equal(2, sites.Count);
        var lab = sites[0];
        Assert.Equal(("Lab box", DeliveryProtocol.Sftp, 2222, "adeeb", "/home/my files"), (lab.Name, lab.Protocol, lab.Port, lab.Username, lab.RemoteFolder));
        Assert.False(lab.RememberSecret);
        Assert.Equal("Routers / R1", sites[1].Name);
        Assert.Equal(DeliveryProtocol.Ftps, sites[1].Protocol);
    }

    [Fact]
    public void A_FileZilla_file_with_a_DTD_is_refused()
    {
        var evil = "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><FileZilla3><Servers><Server><Host>&e;</Host></Server></Servers></FileZilla3>";
        Assert.ThrowsAny<System.Xml.XmlException>(() => SiteImport.FromFileZilla(evil));
    }

    [Fact]
    public void WinScp_ini_sessions_are_read_and_url_decoded()
    {
        var ini = "[Sessions\\Web%20server]\r\nHostName=web.example.com\r\nUserName=deploy\r\nPortNumber=2200\r\nFSProtocol=2\r\nRemoteDirectory=/var/www\r\nPassword=A35C...\r\n[Sessions\\Default%20Settings]\r\nHostName=x\r\n[Configuration\\Interface]\r\nHostName=ignored\r\n";
        var p = Assert.Single(SiteImport.FromWinScpIni(ini));
        Assert.Equal(("Web server", "web.example.com", 2200, DeliveryProtocol.Sftp, "/var/www"), (p.Name, p.Host, p.Port, p.Protocol, p.RemoteFolder));
    }

    [Fact]
    public void PuTTY_ssh_sessions_become_sftp_servers_and_telnet_is_skipped()
    {
        var ssh = SiteImport.FromPutty("core%20router", new Dictionary<string, string> { ["HostName"] = "admin@192.0.2.1", ["Protocol"] = "ssh", ["PortNumber"] = "22" });
        Assert.Equal(("core router", "192.0.2.1", "admin"), (ssh!.Name, ssh.Host, ssh.Username));
        Assert.Null(SiteImport.FromPutty("old", new Dictionary<string, string> { ["HostName"] = "h", ["Protocol"] = "telnet" }));
    }

    [Fact]
    public void Merge_skips_duplicates_renames_clashes_and_drops_option_like_hosts()
    {
        var existing = new[] { new DestinationProfile { Name = "Lab box", Host = "lab.example.com", Port = 2222, Username = "adeeb" } };
        var incoming = new[]
        {
            new DestinationProfile { Name = "Lab box", Host = "lab.example.com", Port = 2222, Username = "adeeb" },
            new DestinationProfile { Name = "Lab box", Host = "other.example.com", Port = 22, Username = "adeeb" },
            new DestinationProfile { Name = "bad", Host = "-oProxyCommand=calc", Port = 22, Username = "x" },
        };
        var added = SiteImport.Merge(existing, incoming);
        Assert.Equal("Lab box (2)", Assert.Single(added).Name);
    }

    [Theory]
    [InlineData("1 0 4 home 3 bob", "/home/bob")]
    [InlineData("1 0", "/")]
    [InlineData("1 0 2 ..", null)]
    [InlineData("garbage", null)]
    public void FileZilla_folders_decode_safely(string encoded, string? path) => Assert.Equal(path, SiteImport.FileZillaPath(encoded));
}

public class FilterAndFolderSizeTests
{
    [Theory]
    [InlineData("ubuntu-24.04.iso", "*.iso", true)]
    [InlineData("ubuntu-24.04.iso", "*.zip *.iso", true)]
    [InlineData("ubuntu-24.04.iso", "UBUNTU", true)]
    [InlineData("ubuntu-24.04.iso", "debian", false)]
    [InlineData("log1.txt", "log?.txt", true)]
    [InlineData("log12.txt", "log?.txt", false)]
    [InlineData("anything", "", true)]
    [InlineData("a.b.c", "*.*.*", true)]
    public void Filter_words_and_patterns(string name, string filter, bool shows) =>
        Assert.Equal(shows, Veraxfer.Engine.Delivery.NameFilter.Shows(name, false, filter));

    [Fact]
    public void Folders_always_show() => Assert.True(Veraxfer.Engine.Delivery.NameFilter.Shows("photos", true, "*.iso"));

    [Fact]
    public void Long_patterns_stay_fast()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Veraxfer.Engine.Delivery.NameFilter.Shows(new string('a', 5000), false, "*a*a*a*a*a*a*a*a*a*a*b");
        Assert.True(sw.ElapsedMilliseconds < 2000);
    }

    [Fact]
    public void Local_folder_size_counts_files_and_skips_nothing_else()
    {
        var dir = Directory.CreateTempSubdirectory("vx-size-");
        try
        {
            File.WriteAllBytes(Path.Combine(dir.FullName, "a.bin"), new byte[1000]);
            Directory.CreateDirectory(Path.Combine(dir.FullName, "sub"));
            File.WriteAllBytes(Path.Combine(dir.FullName, "sub", "b.bin"), new byte[24]);
            var t = Veraxfer.Engine.Delivery.FolderSize.Local(dir.FullName, CancellationToken.None);
            Assert.Equal(new Veraxfer.Engine.Delivery.FolderTotal(1024, 2, 1, false), t);
        }
        finally { dir.Delete(true); }
    }
}

public class RemoteFolderSizeTests
{
    [Fact]
    public async Task Counts_every_level()
    {
        var t = new MemTarget().File("/w/a.bin", 100).File("/w/x/b.bin", 20).File("/w/x/y/c.bin", 3).File("/other/d.bin", 999);
        var total = await FolderSize.RemoteAsync(t, "/w", CancellationToken.None);
        Assert.Equal(new FolderTotal(123, 3, 2, false), total);
    }
}
