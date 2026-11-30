using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Verify;
using Xunit;

namespace Veraxfer.Tests;

public class ReceiptTests
{
    private static TransferRecord Record() => new()
    {
        Id = Guid.NewGuid(), FileName = "router-fw-9.1.bin", Source = "https://example.com/router-fw-9.1.bin", Size = 1234,
        State = "Completed", Verification = "Verified", Sha256 = new string('a', 64), Recipe = "Router images",
        Started = new DateTime(2026, 11, 30, 10, 0, 0), Finished = new DateTime(2026, 11, 30, 10, 1, 0),
        Deliveries = { new DeliveryRecord { Destination = "lab-sftp", RemotePath = "/fw/router-fw-9.1.bin", Outcome = "Delivered", Verification = "Verified" } },
    };

    [Fact]
    public void A_signed_receipt_checks_and_reports_its_key()
    {
        using var key = Receipts.NewKey();
        var check = Receipts.Verify(Receipts.Sign(Record(), key));
        Assert.True(check.Valid, check.Message);
        Assert.Equal(Receipts.KeyId(key), check.KeyId);
        Assert.Equal("router-fw-9.1.bin", check.FileName);
    }

    [Fact]
    public void Spacing_and_line_endings_do_not_break_it()
    {
        using var key = Receipts.NewKey();
        var json = Receipts.Sign(Record(), key).Replace("\n", "\r\n").Replace(": ", ":    ");
        Assert.True(Receipts.Verify(json).Valid);
    }

    [Fact]
    public void Any_changed_value_is_caught()
    {
        using var key = Receipts.NewKey();
        var node = JsonNode.Parse(Receipts.Sign(Record(), key))!;
        node["receipt"]!["Sha256"] = new string('b', 64);
        var check = Receipts.Verify(node.ToJsonString());
        Assert.False(check.Valid);
        Assert.Contains("Changed after signing", check.Message);
    }

    [Fact]
    public void A_swapped_key_does_not_pass_as_the_trusted_one()
    {
        using var mine = Receipts.NewKey();
        using var other = Receipts.NewKey();
        /* Someone re-signs a changed receipt with their own key: the signature is fine, the signer is not. */
        var forged = Receipts.Sign(Record(), other);
        Assert.True(Receipts.Verify(forged).Valid);
        Assert.False(Receipts.Verify(forged, Receipts.PublicKeyText(mine)).Valid);
        Assert.False(Receipts.Verify(forged, Receipts.KeyId(mine)).Valid);
        Assert.True(Receipts.Verify(Receipts.Sign(Record(), mine), Receipts.KeyId(mine).ToLowerInvariant().Replace("-", " ")).Valid);
    }

    [Fact]
    public void A_key_id_too_short_to_mean_anything_is_refused()
    {
        using var key = Receipts.NewKey();
        Assert.False(Receipts.Verify(Receipts.Sign(Record(), key), Receipts.KeyId(key)[..4]).Valid);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"receipt\":{}}")]
    [InlineData("{\"receipt\":{},\"signature\":{\"algorithm\":\"none\"}}")]
    [InlineData("{\"receipt\":{},\"signature\":{\"algorithm\":\"ES256\",\"publicKey\":\"vxpub1:!!\",\"value\":\"AA==\"}}")]
    public void Junk_is_never_valid(string json) => Assert.False(Receipts.Verify(json).Valid);

    [Fact]
    public void An_exported_key_signs_as_the_same_identity_and_needs_its_password()
    {
        using var key = Receipts.NewKey();
        var pem = Receipts.Export(key, "correct horse battery");
        Assert.Contains("ENCRYPTED PRIVATE KEY", pem);
        using var imported = Receipts.Import(pem, "correct horse battery");
        Assert.Equal(Receipts.KeyId(key), Receipts.KeyId(imported));
        Assert.True(Receipts.Verify(Receipts.Sign(Record(), imported), Receipts.PublicKeyText(key)).Valid);
        Assert.ThrowsAny<CryptographicException>(() => Receipts.Import(pem, "wrong password"));
    }
}

public class RecipeTests
{
    private static DownloadRequest Request() => new() { Url = new Uri("https://example.com/a.bin"), OutputFolder = @"C:\Downloads", DeliverTo = new[] { "lab" } };

    [Fact]
    public void A_recipe_adds_its_rules_and_servers()
    {
        var recipe = new Recipe { Name = "Images", Folder = @"D:\Images", RequireSha256 = true, Destinations = { "LAB", "backup" }, KeepBackup = false };
        var r = recipe.ApplyTo(Request());
        Assert.Equal(@"D:\Images", r.OutputFolder);
        Assert.True(r.RequireSha256);
        Assert.False(r.KeepBackup);
        Assert.Equal("Images", r.Recipe);
        Assert.Equal(new[] { "lab", "backup" }, r.DeliverTo!.ToArray());
    }

    [Fact]
    public void An_empty_folder_keeps_the_chosen_one_and_a_hash_rule_is_never_dropped()
    {
        var r = new Recipe { Name = "Loose" }.ApplyTo(Request() with { RequireSha256 = true });
        Assert.Equal(@"C:\Downloads", r.OutputFolder);
        Assert.True(r.RequireSha256);
        Assert.Null(r.KeepBackup);
    }

    [Fact]
    public void A_request_never_prints_its_cookies()
    {
        var r = Request() with { CookieHeader = "session=secret" };
        Assert.DoesNotContain("secret", r.ToString());
    }

    [Fact]
    public void Lists_can_name_a_recipe()
    {
        var csv = ManifestParser.ParseCsv(new[] { "https://example.com/a.bin,,lab;backup,Images", "https://example.com/b.bin" });
        Assert.Equal("Images", csv[0].Recipe);
        Assert.Null(csv[1].Recipe);
        var json = ManifestParser.ParseJson("[{\"url\":\"https://example.com/a.bin\",\"recipe\":\" Images \"}]");
        Assert.Equal("Images", json[0].Recipe);
    }
}

public class PassportTests
{
    [Fact]
    public void The_readable_page_still_checks_and_escapes_what_it_shows()
    {
        using var key = Receipts.NewKey();
        var record = new TransferRecord { FileName = "<script>alert(1)</script>.bin", Sha256 = new string('c', 64), State = "Completed", Proof = "Matched a SHA-256 you supplied." };
        var html = Receipts.PassportHtml(Receipts.Sign(record, key));
        Assert.DoesNotContain("<script>alert", html);
        Assert.Contains("File Passport", html);
        Assert.True(Receipts.Verify(html, Receipts.KeyId(key)).Valid);
    }
}

public class ChecksumListTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxsums").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Reads_both_common_formats_and_refuses_names_outside_the_folder()
    {
        var a = new string('a', 64);
        var problems = new List<string>();
        var list = ChecksumList.Parse($"{a}  one.bin\n{a} *sub/two.bin\nSHA256 (three.bin) = {a}\n{a}  ../evil\n{a}  /etc/passwd\n{a}  C:/x\n# note\n", problems);
        Assert.Equal(new[] { "one.bin", "sub/two.bin", "three.bin" }, list.Select(e => e.Path).ToArray());
        Assert.Equal(3, problems.Count);
    }

    [Fact]
    public async Task A_made_list_checks_and_catches_a_changed_and_a_missing_file()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(_dir, "sub", "b.txt"), "beta");
        File.WriteAllText(Path.Combine(_dir, "c.txt"), "gamma");
        var listPath = Path.Combine(_dir, ChecksumList.DefaultName);
        File.WriteAllText(listPath, await ChecksumList.MakeAsync(_dir, null, CancellationToken.None, listPath));
        Assert.All(await ChecksumList.CheckAsync(listPath, null, CancellationToken.None), r => Assert.Equal(SumState.Match, r.State));

        File.WriteAllText(Path.Combine(_dir, "a.txt"), "changed");
        File.Delete(Path.Combine(_dir, "c.txt"));
        var results = (await ChecksumList.CheckAsync(listPath, null, CancellationToken.None)).ToDictionary(r => r.Path, r => r.State);
        Assert.Equal(SumState.Mismatch, results["a.txt"]);
        Assert.Equal(SumState.Match, results["sub/b.txt"]);
        Assert.Equal(SumState.Missing, results["c.txt"]);
        Assert.False(results.ContainsKey(ChecksumList.DefaultName));
    }
}

public class RecipeBundleTests
{
    [Fact]
    public void Export_carries_no_secrets_and_import_never_turns_on_risky_options()
    {
        var here = new Settings();
        here.Destinations.Add(new DestinationProfile { Name = "lab", Host = "10.0.0.5", Username = "adeeb", RemoteFolder = "/fw", KeyPath = @"C:\keys\id", RememberSecret = true, LinkId = "eth0" });
        here.Recipes.Add(new Recipe { Name = "Images", RequireSha256 = true, Destinations = { "lab" } });
        var json = RecipeBundle.Export(here, here.Recipes);
        Assert.DoesNotContain("KeyPath", json);
        Assert.DoesNotContain("eth0", json);
        Assert.DoesNotContain("\"RememberSecret\": true", json);

        var tampered = json.Replace("\"PlainFtpAccepted\": false", "\"PlainFtpAccepted\": true").Replace("\"AllowLegacySsh\": false", "\"AllowLegacySsh\": true");
        var there = new Settings();
        var notes = new List<string>();
        var (recipes, servers) = RecipeBundle.Import(there, tampered, notes);
        Assert.Equal((1, 1), (recipes, servers));
        var lab = Assert.Single(there.Destinations);
        Assert.False(lab.PlainFtpAccepted);
        Assert.False(lab.AllowLegacySsh);
        Assert.False(lab.RememberSecret);
        Assert.True(there.Recipes[0].RequireSha256);

        /* Importing again adds nothing and changes nothing. */
        Assert.Equal((0, 0), RecipeBundle.Import(there, json, notes));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    public void Other_files_are_refused(string text) =>
        Assert.Throws<InvalidDataException>(() => RecipeBundle.Import(new Settings(), text, new List<string>()));
}

public class LinkExpiryTests
{
    [Fact]
    public void Reads_when_a_signed_link_runs_out()
    {
        var s3 = new Uri("https://bucket.s3.amazonaws.com/fw.bin?X-Amz-Date=20261130T150000Z&X-Amz-Expires=3600&X-Amz-Signature=abc");
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 16, 0, 0, TimeSpan.Zero), LinkExpiry.ExpiresAt(s3));
        Assert.True(LinkExpiry.LooksTimeLimited(s3));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), LinkExpiry.ExpiresAt(new Uri("https://cdn.example.com/a?Expires=1800000000&Signature=x")));
        Assert.Null(LinkExpiry.ExpiresAt(new Uri("https://example.com/a.bin")));
    }

    [Fact]
    public void A_refusal_means_expired_only_when_it_could_be()
    {
        var plain = new Uri("https://example.com/a.bin");
        var signed = new Uri("https://example.com/a.bin?token=abc");
        Assert.False(LinkExpiry.MeansExpired(System.Net.HttpStatusCode.Forbidden, plain, hadData: false));
        Assert.True(LinkExpiry.MeansExpired(System.Net.HttpStatusCode.Forbidden, plain, hadData: true));
        Assert.True(LinkExpiry.MeansExpired(System.Net.HttpStatusCode.Forbidden, signed, hadData: false));
        Assert.False(LinkExpiry.MeansExpired(System.Net.HttpStatusCode.NotFound, signed, hadData: true));
    }
}
