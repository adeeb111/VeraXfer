using Veraxfer.Engine.Download;
using Xunit;

namespace Veraxfer.Tests;

public class CategoryTests
{
    [Theory]
    [InlineData("report.pdf", FileCategory.Documents)]
    [InlineData("setup.EXE", FileCategory.Software)]
    [InlineData("TiMOS-SR-24.10.R1.bin", FileCategory.Software)]
    [InlineData("data.tar.gz", FileCategory.Archives)]
    [InlineData("photo.HEIC", FileCategory.Media)]
    [InlineData("notes", FileCategory.Other)]
    [InlineData(null, FileCategory.Other)]
    public void Names_pick_the_tab(string? name, FileCategory expected) => Assert.Equal(expected, FileTypes.FromName(name));

    [Fact]
    public void Content_wins_when_it_is_certain()
    {
        Assert.Equal(FileCategory.Software, FileTypes.FromContent("MZ\u0090\0"u8, "holiday.jpg"));
        Assert.Equal(FileCategory.Documents, FileTypes.FromContent("%PDF-1.7"u8, "download"));
        /* A ZIP container: an Office file stays a document, a plain ZIP is an archive. */
        Assert.Equal(FileCategory.Documents, FileTypes.FromContent("PK\u0003\u0004xx"u8, "budget.xlsx"));
        Assert.Equal(FileCategory.Archives, FileTypes.FromContent("PK\u0003\u0004xx"u8, "bundle.dat"));
        Assert.Null(FileTypes.FromContent("hello"u8, "x.txt"));
    }

    [Fact]
    public void A_renamed_program_lands_in_software()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vx-{Guid.NewGuid():N}.jpg");
        File.WriteAllBytes(path, "MZ\u0090\0\u0003\0\0\0"u8.ToArray());
        try { Assert.Equal(FileCategory.Software, FileTypes.FromFile(path)); }
        finally { File.Delete(path); }
    }
}

public class SoftwareCheckTests
{
    private static Release Latest(params string[] names) =>
        new("o", "r", "v1.3.0", "1.3", null, names.Select(n => new ReleaseAsset(n, 1, new Uri("https://github.com/o/r/releases/download/v1.3.0/" + n), null, null)).ToList());

    [Fact]
    public void The_matching_file_in_the_new_release_is_found()
    {
        var latest = Latest("tool-1.3.0-win-x64.zip", "tool-1.3.0-linux-x64.tar.gz", "SHA256SUMS");
        Assert.Equal("tool-1.3.0-win-x64.zip", SoftwareCheck.MatchingAsset("tool-1.2.9-win-x64.zip", "v1.2.9", latest)!.Name);
        Assert.Equal("setup.exe", SoftwareCheck.MatchingAsset("setup.exe", "v1.2.9", Latest("setup.exe", "setup.msi"))!.Name);
        /* Two candidates of the same shape: no guess. */
        Assert.Null(SoftwareCheck.MatchingAsset("tool-1.2.zip", "v1.2", Latest("tool-1.3.zip", "tool-2.0.zip")));
    }

    [Fact]
    public void Only_github_release_files_count_as_github()
    {
        Assert.True(SoftwareCheck.FromGitHub(new Veraxfer.Engine.Store.TransferRecord { Source = "https://github.com/o/r/releases/download/v1.2/tool.zip" }, out var o, out _, out var t, out var a));
        Assert.Equal(("o", "v1.2", "tool.zip"), (o, t, a));
        Assert.False(SoftwareCheck.FromGitHub(new Veraxfer.Engine.Store.TransferRecord { Source = "https://example.com/tool.zip" }, out _, out _, out _, out _));
    }
}

public class StoreAndSignInTests
{
    [Theory]
    [InlineData("https://apps.microsoft.com/detail/9nblggh4nns1?hl=en-us", "9NBLGGH4NNS1", true)]
    [InlineData("https://apps.microsoft.com/store/detail/windows-terminal/9N0DX20HK701", "9N0DX20HK701", true)]
    [InlineData("ms-windows-store://pdp/?productid=9WZDNCRFJ3PZ", "9WZDNCRFJ3PZ", true)]
    [InlineData("9NBLGGH4NNS1", "9NBLGGH4NNS1", true)]
    [InlineData("7zip.7zip", "7zip.7zip", false)]
    [InlineData("Microsoft.PowerToys", "Microsoft.PowerToys", false)]
    public void Store_links_and_ids_are_read(string text, string id, bool store)
    {
        Assert.True(StorePackages.TryParse(text, out var got, out var fromStore));
        Assert.Equal((id, store), (got, fromStore));
    }

    [Theory]
    [InlineData("7zip.7zip --source evil")]
    [InlineData("\"; calc")]
    [InlineData("https://example.com/detail/9NBLGGH4NNS1")]
    [InlineData("notepad")]
    public void Anything_else_never_reaches_winget(string text) => Assert.False(StorePackages.TryParse(text, out _, out _));

    [Fact]
    public void Store_downloads_skip_the_licence_unless_asked()
    {
        Assert.Contains("--skip-license", StorePackages.DownloadArguments("9NBLGGH4NNS1", true, @"C:\t", withLicense: false));
        Assert.DoesNotContain("--skip-license", StorePackages.DownloadArguments("9NBLGGH4NNS1", true, @"C:\t", withLicense: true));
        Assert.Contains("winget", StorePackages.DownloadArguments("7zip.7zip", false, @"C:\t", false));
    }

    [Fact]
    public void A_password_never_goes_unencrypted_or_to_another_site()
    {
        var https = new Uri("https://files.example.com/");
        var creds = WebSignIn.Password(https, new[] { "Basic" }, "adeeb", "pw");
        Assert.NotNull(creds.GetCredential(new Uri("https://files.example.com/a/b.bin"), "Basic"));
        Assert.Null(creds.GetCredential(new Uri("https://mirror.example.com/b.bin"), "Basic"));
        var http = new Uri("http://files.example.com/");
        Assert.Null(WebSignIn.Password(http, new[] { "Basic" }, "adeeb", "pw").GetCredential(new Uri("http://files.example.com/x"), "Basic"));
        Assert.True(new SignInRequiredException(http, new[] { "Basic" }, null, false).OnlyUnencryptedPassword);
        Assert.False(new SignInRequiredException(http, new[] { "Basic", "NTLM" }, null, false).OnlyUnencryptedPassword);
    }
}
