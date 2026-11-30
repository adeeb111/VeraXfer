using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Store;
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
