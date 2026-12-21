using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>Names typed for files on this PC: one name in the folder it was typed for, never a path anywhere else.</summary>
[Trait("Category", "Security")]
public class LocalNameTests
{
    [Theory]
    [InlineData("D:evil")]
    [InlineData("a:b")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:\\Windows")]
    [InlineData("what?")]
    [InlineData("star*")]
    [InlineData("pipe|")]
    [InlineData("quote\"")]
    [InlineData("<x>")]
    [InlineData("tab\there")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("COM1.log")]
    [InlineData("")]
    public void Refuses_names_that_are_not_one_plain_name(string name) => Assert.NotNull(LocalNames.Problem(name));

    [Theory]
    [InlineData("report.txt")]
    [InlineData("New folder")]
    [InlineData(".gitignore")]
    [InlineData("console.log")]
    [InlineData("a b (1).tar.gz")]
    [InlineData("Résumé 2026")]
    public void Takes_plain_names(string name) => Assert.Null(LocalNames.Problem(name));

    [Fact]
    public void A_drive_relative_name_never_leaves_the_folder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "vx-names-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Assert.ThrowsAny<Exception>(() => LocalNames.Inside(folder, "D:evil"));
            Assert.ThrowsAny<Exception>(() => LocalNames.Inside(folder, ".."));
            var ok = LocalNames.Inside(folder, "inside.txt");
            Assert.Equal(Path.Combine(Path.GetFullPath(folder), "inside.txt"), ok);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void A_link_with_that_name_is_refused()
    {
        var folder = Path.Combine(Path.GetTempPath(), "vx-names-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var link = Path.Combine(folder, "linked");
        try
        {
            try { Directory.CreateSymbolicLink(link, Path.GetTempPath()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            Assert.Throws<UnauthorizedAccessException>(() => LocalNames.Inside(folder, "linked"));
        }
        finally
        {
            /* The link itself first, never what it points to. */
            if (new DirectoryInfo(link).LinkTarget != null) Directory.Delete(link);
            Directory.Delete(folder, true);
        }
    }

    [Theory]
    [InlineData("nginx.conf", true)]
    [InlineData("config.yaml", true)]
    [InlineData("README.MD", true)]
    [InlineData("setup.exe", false)]
    [InlineData("page.hta", false)]
    [InlineData("script.vbs", false)]
    [InlineData("Makefile", false)]
    [InlineData("doc.lnk", false)]
    public void Only_text_kinds_go_to_the_edit_action(string name, bool text) => Assert.Equal(text, LocalNames.IsTextLike(name));
}

/// <summary>"Is it saved?" never unlocks anything: a list of servers can ask it while the master password is locked.</summary>
[Trait("Category", "Security")]
public class SavedCheckTests
{
    /// <summary>A store that is locked: reading a value would ask for the master password.</summary>
    private sealed class LockedStore(params string[] names) : ISecretStore
    {
        public int Reads { get; private set; }
        public string? Get(string key) { Reads++; return null; }
        public void Set(string key, string? value) { }
        public bool Contains(string key) => names.Contains(key);
    }

    [Fact]
    public void IsSaved_answers_from_the_names_without_reading_a_value()
    {
        var store = new LockedStore("dest:a");
        var broker = new SecretBroker(store);
        Assert.True(broker.IsSaved("dest:a"));
        Assert.False(broker.IsSaved("dest:b"));
        Assert.Equal(0, store.Reads);
    }

    [Fact]
    public void A_store_without_names_still_answers_by_reading()
    {
        var memory = new MemorySecretStore();
        var broker = new SecretBroker(memory);
        broker.Keep("dest:a", "pw", remember: true);
        Assert.True(broker.IsSaved("dest:a"));
        Assert.False(broker.IsSaved("dest:b"));
    }
}
