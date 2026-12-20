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

    [Fact]
    public void Unpacks_once_and_reuses_the_copy()
    {
        var dir = PageCopy.Unpack(Zip(("index.html", "hi"), ("mindbot/c/a.js", "x")), _root);
        Assert.NotNull(dir);
        Assert.Equal("hi", File.ReadAllText(Path.Combine(dir!, "index.html")));
        Assert.Equal("x", File.ReadAllText(Path.Combine(dir!, "mindbot", "c", "a.js")));
        File.WriteAllText(Path.Combine(dir!, "index.html"), "kept");
        Assert.Equal(dir, PageCopy.Unpack(Zip(("index.html", "hi"), ("mindbot/c/a.js", "x")), _root));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(dir!, "index.html")));
    }

    [Fact]
    public void An_entry_that_climbs_out_is_left_out()
    {
        var dir = PageCopy.Unpack(Zip(("index.html", "hi"), ("../escaped.txt", "no"), ("a/../../../escaped2.txt", "no")), _root);
        Assert.NotNull(dir);
        Assert.False(File.Exists(Path.Combine(_root, "escaped.txt")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_root)!, "escaped.txt")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_root)!, "escaped2.txt")));
    }

    [Fact]
    public void A_new_build_takes_the_old_copy_away_but_only_its_own_files()
    {
        var old = PageCopy.Unpack(Zip(("index.html", "v1"), ("sub/a.js", "1")), _root)!;
        var stranger = Path.Combine(old, "sub", "not-ours.txt");
        File.WriteAllText(stranger, "someone else's");
        var now = PageCopy.Unpack(Zip(("index.html", "v2")), _root)!;
        Assert.NotEqual(old, now);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(now, "index.html")));
        Assert.False(File.Exists(Path.Combine(old, "index.html")));
        Assert.False(File.Exists(Path.Combine(old, "sub", "a.js")));
        Assert.True(File.Exists(stranger));
    }

    [Fact]
    public void A_cleared_copy_leaves_no_empty_folders()
    {
        var old = PageCopy.Unpack(Zip(("index.html", "v1"), ("a/b/c.js", "1")), _root)!;
        PageCopy.RemoveOwn(old);
        Assert.False(Directory.Exists(old));
    }

    [Fact]
    public void A_list_that_names_a_file_outside_is_not_followed()
    {
        var copy = PageCopy.Unpack(Zip(("index.html", "v1")), _root)!;
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "keep me");
        File.AppendAllText(Path.Combine(copy, ".files"), "..\\outside.txt\n../outside.txt\n" + outside + "\n");
        PageCopy.RemoveOwn(copy);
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
        var copy = PageCopy.Unpack(Zip(("index.html", "v1"), ("sub/a.js", "1")), _root)!;
        File.Delete(Path.Combine(copy, "sub", "a.js"));
        Directory.Delete(Path.Combine(copy, "sub"));
        try { Directory.CreateSymbolicLink(Path.Combine(copy, "sub"), target); }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        PageCopy.RemoveOwn(copy);
        Assert.True(File.Exists(victim));
        Directory.Delete(Path.Combine(copy, "sub"));
    }
}
