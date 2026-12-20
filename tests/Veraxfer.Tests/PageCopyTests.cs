using System.IO.Compression;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>Ask's page, unpacked from the exe: once per build, never outside its folder, and taken away file by file.</summary>
public sealed class PageCopyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vx-page-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        foreach (var f in Directory.Exists(_root) ? Directory.GetFiles(_root, "*", SearchOption.AllDirectories) : Array.Empty<string>()) File.Delete(f);
        foreach (var d in Directory.Exists(_root) ? Directory.GetDirectories(_root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length) : Enumerable.Empty<string>()) Directory.Delete(d);
        if (Directory.Exists(_root)) Directory.Delete(_root);
    }

    private static MemoryStream Zip(params (string Name, string Text)[] files)
    {
        var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in files)
            {
                using var w = new StreamWriter(z.CreateEntry(name).Open());
                w.Write(text);
            }
        ms.Position = 0;
        return ms;
    }

    private static string PageOf(PageSite p) => Path.Combine(p.Site, Path.GetDirectoryName(p.Start)!);

    [Fact]
    public void Unpacks_once_and_reuses_the_copy()
    {
        var p = PageCopy.Unpack(Zip(("index.html", "hi"), ("mindbot/c/a.js", "x")), _root);
        Assert.NotNull(p);
        Assert.Equal("hi", File.ReadAllText(Path.Combine(p!.Site, p.Start)));
        Assert.Equal("x", File.ReadAllText(Path.Combine(p.Site, "mindbot", "c", "a.js")));
        File.WriteAllText(Path.Combine(p.Site, p.Start), "kept");
        Assert.Equal(p, PageCopy.Unpack(Zip(("index.html", "hi"), ("mindbot/c/a.js", "x")), _root));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(p.Site, p.Start)));
    }

    [Fact]
    public void A_new_page_with_the_same_MindBot_writes_only_the_page()
    {
        var v1 = PageCopy.Unpack(Zip(("index.html", "v1"), ("mindbot/a.js", "mb")), _root)!;
        var shared = Path.Combine(v1.Site, "mindbot", "a.js");
        var stamp = File.GetLastWriteTimeUtc(shared);
        File.SetLastWriteTimeUtc(shared, stamp.AddDays(-1));
        var v2 = PageCopy.Unpack(Zip(("index.html", "v2"), ("mindbot/a.js", "mb")), _root)!;
        Assert.Equal(v1.Site, v2.Site);
        Assert.NotEqual(v1.Start, v2.Start);
        Assert.Equal(stamp.AddDays(-1), File.GetLastWriteTimeUtc(shared));
        Assert.Equal("v2", File.ReadAllText(Path.Combine(v2.Site, v2.Start)));
        Assert.False(Directory.Exists(PageOf(v1)));
    }

    [Fact]
    public void An_entry_that_climbs_out_is_left_out()
    {
        var p = PageCopy.Unpack(Zip(("index.html", "hi"), ("../escaped.txt", "no"), ("a/../../../escaped2.txt", "no"), ("mindbot/../../../escaped3.txt", "no")), _root);
        Assert.NotNull(p);
        foreach (var name in new[] { "escaped.txt", "escaped2.txt", "escaped3.txt" })
        {
            Assert.False(File.Exists(Path.Combine(_root, name)));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_root)!, name)));
            Assert.False(File.Exists(Path.Combine(p!.Site, name)));
        }
    }

    [Fact]
    public void A_new_MindBot_takes_the_old_copy_away_but_only_its_own_files()
    {
        var old = PageCopy.Unpack(Zip(("index.html", "v1"), ("mindbot/sub/a.js", "1")), _root)!;
        var stranger = Path.Combine(old.Site, "mindbot", "sub", "not-ours.txt");
        File.WriteAllText(stranger, "someone else's");
        var now = PageCopy.Unpack(Zip(("index.html", "v1"), ("mindbot/sub/a.js", "2")), _root)!;
        Assert.NotEqual(old.Site, now.Site);
        Assert.Equal("2", File.ReadAllText(Path.Combine(now.Site, "mindbot", "sub", "a.js")));
        Assert.False(File.Exists(Path.Combine(old.Site, "mindbot", "sub", "a.js")));
        Assert.False(File.Exists(Path.Combine(old.Site, old.Start)));
        Assert.True(File.Exists(stranger));
    }

    [Fact]
    public void A_cleared_copy_leaves_no_empty_folders()
    {
        var old = PageCopy.Unpack(Zip(("index.html", "v1"), ("a/b/c.js", "1"), ("mindbot/x/y.js", "2")), _root)!;
        PageCopy.RemoveOwn(old.Site);
        Assert.False(Directory.Exists(old.Site));
    }

    [Fact]
    public void A_list_that_names_a_file_outside_is_not_followed()
    {
        var p = PageCopy.Unpack(Zip(("index.html", "v1")), _root)!;
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "keep me");
        var page = PageOf(p);
        File.AppendAllText(Path.Combine(page, ".files"), "..\\..\\outside.txt\n../../outside.txt\n" + outside + "\n");
        PageCopy.RemoveOwn(p.Site);
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void Nothing_is_deleted_through_a_folder_link()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_root, "target");
        Directory.CreateDirectory(target);
        var victim = Path.Combine(target, "a.js");
        File.WriteAllText(victim, "keep me");
        var p = PageCopy.Unpack(Zip(("index.html", "v1"), ("mindbot/sub/a.js", "1")), _root)!;
        var sub = Path.Combine(p.Site, "mindbot", "sub");
        File.Delete(Path.Combine(sub, "a.js"));
        Directory.Delete(sub);
        try { Directory.CreateSymbolicLink(sub, target); }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        PageCopy.RemoveOwn(p.Site);
        Assert.True(File.Exists(victim));
        Directory.Delete(sub);
    }
}
