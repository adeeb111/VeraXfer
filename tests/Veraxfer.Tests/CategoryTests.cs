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

public class UpdateSpoofingTests
{
    [Theory]
    [InlineData("v1.2.9", "v1.3.0", -1)]
    [InlineData("v1.10.0", "v1.9.0", 1)]
    [InlineData("1.2", "v1.2.0", 0)]
    [InlineData("release-2024_05", "release-2024_06", -1)]
    public void Versions_compare_by_number(string a, string b, int sign) => Assert.Equal(sign, Math.Sign(SoftwareCheck.CompareVersions(a, b)!.Value));

    [Fact]
    public void A_tag_without_a_number_cant_be_ordered() => Assert.Null(SoftwareCheck.CompareVersions("stable", "v1.0"));

    [Fact]
    public void Only_this_repositorys_files_are_accepted()
    {
        var json = """
        {"tag_name":"v2.0","html_url":"https://github.com/o/r/releases/tag/v2.0","assets":[
          {"name":"good.zip","size":1,"browser_download_url":"https://github.com/o/r/releases/download/v2.0/good.zip"},
          {"name":"other.zip","size":1,"browser_download_url":"https://github.com/attacker/r/releases/download/v2.0/other.zip"}]}
        """;
        Assert.Equal(new[] { "good.zip" }, GitHubReleases.ParseRelease("o", "r", json).Assets.Select(a => a.Name).ToArray());
        var moved = json.Replace("https://github.com/o/r/releases/tag", "https://github.com/attacker/r/releases/tag");
        Assert.Throws<InvalidOperationException>(() => GitHubReleases.ParseRelease("o", "r", moved));
    }
}

public class OnlineCheckTests
{
    private static System.Text.Json.JsonElement J(string json) => System.Text.Json.JsonDocument.Parse(json).RootElement;
    private static readonly string Sha = new('a', 64);

    [Fact]
    public void Answers_are_read_and_never_turned_into_safe()
    {
        Assert.Equal(Veraxfer.Engine.Verify.CheckVerdict.KnownBad,
            Veraxfer.Engine.Verify.OnlineChecks.ParseMalwareBazaar("x.exe", Sha, J("""{"query_status":"ok","data":[{"signature":"AgentTesla"}]}""")).Verdict);
        var notFound = Veraxfer.Engine.Verify.OnlineChecks.ParseMalwareBazaar("x.exe", Sha, J("""{"query_status":"hash_not_found"}"""));
        Assert.Equal(Veraxfer.Engine.Verify.CheckVerdict.NotFound, notFound.Verdict);
        Assert.Contains("Not a guarantee", notFound.Text);

        var vt = Veraxfer.Engine.Verify.OnlineChecks.ParseVirusTotal("x.exe", Sha,
            J("""{"data":{"attributes":{"last_analysis_stats":{"malicious":3,"suspicious":1,"harmless":0,"undetected":60}}}}"""));
        Assert.Equal(Veraxfer.Engine.Verify.CheckVerdict.KnownBad, vt.Verdict);
        Assert.Contains("3 of 64", vt.Text);

        var cve = Veraxfer.Engine.Verify.OnlineChecks.ParseNvd("7z.exe", "7-Zip 23.01",
            J("""{"totalResults":2,"vulnerabilities":[{"cve":{"id":"CVE-2024-11477"}},{"cve":{"id":"CVE-2023-31102"}}]}"""));
        Assert.Equal(Veraxfer.Engine.Verify.CheckVerdict.Possible, cve.Verdict);
        Assert.Contains("CVE-2024-11477", cve.Text);

        Assert.Equal(Veraxfer.Engine.Verify.CheckVerdict.KnownGood,
            Veraxfer.Engine.Verify.OnlineChecks.ParseCircl("x.exe", J("""{"ProductName":"Windows 11","hashlookup:trust":90}""")).Verdict);
    }

    [Fact]
    public void Own_sites_get_the_values_encoded_and_https_only()
    {
        var facts = new Veraxfer.Engine.Verify.FileFacts("a b&c.exe", Sha, "Tool", "1.0", null, null, null);
        var site = new Veraxfer.Engine.Verify.CheckSite { Name = "Mine", Template = "https://portal.example/check?h={sha256}&n={name}" };
        Assert.Equal($"https://portal.example/check?h={Sha}&n=a%20b%26c.exe", site.For(facts)!.AbsoluteUri);
        Assert.Null(new Veraxfer.Engine.Verify.CheckSite { Template = "http://portal.example/{sha256}" }.For(facts));
        Assert.Null(new Veraxfer.Engine.Verify.CheckSite { Template = "javascript:alert({sha256})" }.For(facts));
        Assert.False(Veraxfer.Engine.Verify.CheckSite.Valid("file:///c:/x?{sha256}"));
    }
}

/* In the shared-data collection: it uses the queue's static settings and the data folder, which other tests set too. */
[Collection(AppDataCollection.Name)]
public class QueueRestoreTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("vxqueue").FullName;
    public QueueRestoreTests()
    {
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_data, "data"));
        Veraxfer.Engine.Store.QueueStore.PathOverride = Path.Combine(_data, "queue.json");
    }
    public void Dispose()
    {
        Veraxfer.Engine.Store.QueueStore.PathOverride = null;
        try { Directory.Delete(_data, true); } catch (IOException) { }
    }

    [Fact]
    public void The_list_comes_back_without_cookies_or_sign_ins()
    {
        var settings = new Veraxfer.Engine.Store.Settings();
        using (var first = new Veraxfer.Engine.Jobs.JobManager(settings) { KeepQueue = true })
        {
            settings.MaxConcurrentJobs = 1;
            var plain = first.AddDownload(new DownloadRequest { Url = new Uri("http://127.0.0.1:9/a.bin"), OutputFolder = _data, FileName = "a.bin", ExpectedSha256 = new string('a', 64) });
            first.Pause(plain);
            first.AddDownload(new DownloadRequest { Url = new Uri("http://127.0.0.1:9/b.bin?token=x"), OutputFolder = _data, CookieHeader = "session=secret" });
            first.SaveQueue();
        }
        var text = File.ReadAllText(Veraxfer.Engine.Store.QueueStore.PathName);
        Assert.DoesNotContain("session=secret", text);

        using var second = new Veraxfer.Engine.Jobs.JobManager(new Veraxfer.Engine.Store.Settings()) { KeepQueue = true };
        Assert.Equal(2, second.RestoreQueue());
        var withSession = second.Jobs.Single(j => j.Request!.Url.Query.Contains("token"));
        Assert.Equal(Veraxfer.Engine.Jobs.JobState.Paused, withSession.State);
        Assert.Null(withSession.Request!.CookieHeader);
        Assert.Equal(new string('a', 64), second.Jobs.Single(j => j.Request!.FileName == "a.bin").Request!.ExpectedSha256);
    }

    [Fact]
    public void Upload_settings_and_approvals_come_back_after_a_restart()
    {
        var file = Path.Combine(_data, "img.bin");
        File.WriteAllBytes(file, new byte[] { 1 });
        Veraxfer.Engine.Store.Settings Make() => new()
        {
            Destinations =
            {
                new Veraxfer.Engine.Delivery.DestinationProfile { Name = "r1", Host = "10.0.0.1", AfterCommand = "install {path}" },
                new Veraxfer.Engine.Delivery.DestinationProfile { Name = "r2", Host = "10.0.0.2", AfterCommand = "install {path}" },
            },
        };
        var batch = Guid.NewGuid();
        var settings = Make();
        using (var first = new Veraxfer.Engine.Jobs.JobManager(settings) { KeepQueue = true })
        {
            var job = first.AddUpload(file, settings.Destinations, maxAtOnce: 2, tryFirst: 1, runAfterCommands: true, batch: batch, batchName: "configs");
            first.Pause(job);
            first.SaveQueue();
        }
        using var second = new Veraxfer.Engine.Jobs.JobManager(Make()) { KeepQueue = true };
        Assert.Equal(1, second.RestoreQueue());
        var back = second.Jobs.Single();
        Assert.Equal((2, 1, batch, "configs"), (back.MaxAtOnce, back.TryFirst, back.Batch, back.BatchName));
        Assert.All(back.Deliveries, d => Assert.True(d.RunAfterCommand));
    }
}
