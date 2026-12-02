using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

public class DeviceCheckTests
{
    [Fact]
    public void The_path_goes_in_and_unsafe_paths_or_chained_commands_are_refused()
    {
        Assert.Equal("file checksum sha-256 /var/tmp/.vx-ab.part", DeviceCheck.Command("file checksum sha-256 {path}", "/var/tmp/.vx-ab.part"));
        Assert.Equal("verify /sha512 flash:/img.bin", DeviceCheck.Command("verify /sha512 {path}", "flash:/img.bin"));
        Assert.Throws<ArgumentException>(() => DeviceCheck.Command("sha256sum {path}", "/tmp/a b"));
        Assert.Throws<ArgumentException>(() => DeviceCheck.Command("sha256sum {path}", "/tmp/a;reboot"));
        Assert.Throws<ArgumentException>(() => DeviceCheck.Command("sha256sum {path}; reboot", "/tmp/a"));
        Assert.Throws<ArgumentException>(() => DeviceCheck.Command("sha256sum", "/tmp/a"));
    }

    [Fact]
    public void Only_a_hex_run_of_the_right_length_counts()
    {
        var sha256 = new string('a', 64);
        Assert.Equal(sha256, DeviceCheck.Extract($"SHA256 (/var/tmp/x) = {sha256.ToUpperInvariant()}\n", DeviceHash.Sha256));
        var sha512 = new string('b', 128);
        Assert.Equal(sha512, DeviceCheck.Extract($"verify /sha512 (flash:x) = {sha512}", DeviceHash.Sha512));
        Assert.Null(DeviceCheck.Extract("% Invalid input detected", DeviceHash.Sha256));
        Assert.Null(DeviceCheck.Extract(new string('c', 65), DeviceHash.Sha256));
    }
}

public class DeliveryReportTests
{
    [Fact]
    public void Csv_cells_never_run_as_spreadsheet_formulas()
    {
        Assert.Equal("'=HYPERLINK(1)", DeliveryReport.Cell("=HYPERLINK(1)"));
        Assert.Equal("\"a,b\"", DeliveryReport.Cell("a,b"));
    }

    [Fact]
    public void The_page_counts_and_escapes()
    {
        var r = new TransferRecord
        {
            FileName = "<img>.bin", Sha256 = new string('a', 64), Finished = DateTime.Now,
            Deliveries = new()
            {
                new DeliveryRecord { Destination = "r1", Outcome = "Delivered", Verification = "Verified" },
                new DeliveryRecord { Destination = "r2", Outcome = "Failed: refused", Verification = "NotChecked" },
            },
        };
        var html = DeliveryReport.Html(r);
        Assert.Contains("1 of 2 delivered", html);
        Assert.DoesNotContain("<img>", html);
    }
}

public class ProfileCloneTests
{
    [Fact]
    public void A_server_copied_for_another_folder_keeps_every_setting()
    {
        var p = new DestinationProfile();
        foreach (var prop in typeof(DestinationProfile).GetProperties().Where(x => x.CanWrite))
        {
            object? v = prop.PropertyType == typeof(string) ? "x-" + prop.Name
                : prop.PropertyType == typeof(bool) ? true
                : prop.PropertyType == typeof(int) ? 7
                : prop.PropertyType.IsEnum ? Enum.GetValues(prop.PropertyType).GetValue(1)
                : prop.PropertyType == typeof(List<string>) ? new List<string> { "/a" }
                : null;
            if (v != null) prop.SetValue(p, v);
        }
        var c = JobManager.WithFolder(p, "/other");
        foreach (var prop in typeof(DestinationProfile).GetProperties().Where(x => x.CanWrite && x.Name != nameof(DestinationProfile.RemoteFolder)))
            Assert.True(Equals(prop.GetValue(p), prop.GetValue(c)), $"{prop.Name} isn't copied");
        Assert.Equal("/other", c.RemoteFolder);
    }
}

public class AfterDeliveryTests
{
    private sealed class FakeShell(string? answer, TimeSpan delay = default) : IDeviceCheck
    {
        public string? Last;
        public async Task<string?> RunCheckAsync(string command, CancellationToken ct)
        {
            Last = command;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            return answer;
        }
    }

    [Fact]
    public void Path_and_name_go_in_only_when_plain()
    {
        Assert.Equal("request system software add /var/tmp/junos-24.4.tgz reboot",
            AfterDelivery.Fill("request system software add {path} reboot", "/var/tmp/junos-24.4.tgz"));
        Assert.Equal("systemctl reload app # app.conf", AfterDelivery.Fill("systemctl reload app # {name}", "/etc/app/app.conf"));
        Assert.Throws<ArgumentException>(() => AfterDelivery.Fill("install {path}", "/tmp/a b;reboot"));
        Assert.Throws<ArgumentException>(() => AfterDelivery.Fill("install {path}\nreboot", "/tmp/a"));
    }

    [Fact]
    public async Task Output_is_kept_short_and_failures_are_reported()
    {
        var shell = new FakeShell(new string('x', 10_000));
        var output = await AfterDelivery.RunAsync(shell, "cat {path}", "/tmp/f", CancellationToken.None);
        Assert.Equal("cat /tmp/f", shell.Last);
        Assert.True(output.Length <= AfterDelivery.MaxOutput + 1);
        Assert.StartsWith("The command failed", await AfterDelivery.RunAsync(new FakeShell(null), "x {path}", "/tmp/f", CancellationToken.None));
        Assert.StartsWith("Not run", await AfterDelivery.RunAsync(null, "x {path}", "/tmp/f", CancellationToken.None));
    }
}
