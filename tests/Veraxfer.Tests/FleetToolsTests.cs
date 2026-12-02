using System.Net;
using System.Security.Cryptography;
using Veraxfer.Engine.Delivery;
using Xunit;

namespace Veraxfer.Tests;

public class FleetCheckTests
{
    private sealed class HashTarget(string name, Dictionary<string, byte[]> files, bool fail = false) : MemTarget, IDeviceCheck
    {
        public string Name { get; } = name;
        public Task<string?> RunCheckAsync(string command, CancellationToken ct)
        {
            if (fail) throw new IOException("connection refused");
            var path = command.Split(' ')[^1];
            return Task.FromResult(files.TryGetValue(path, out var b) ? $"SHA256 ({path}) = {Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant()}" : "error: no such file");
        }
    }

    [Fact]
    public async Task Same_different_missing_and_errors_each_get_their_own_result()
    {
        var good = new byte[] { 1, 2, 3 };
        var sha = Convert.ToHexString(SHA256.HashData(good)).ToLowerInvariant();
        const string check = "file checksum sha-256 {path}";
        var devices = new[]
        {
            new DestinationProfile { Name = "r1", RemoteFolder = "/var/tmp", DeviceCheckCommand = check },
            new DestinationProfile { Name = "r2", RemoteFolder = "/var/tmp", DeviceCheckCommand = check },
            new DestinationProfile { Name = "r3", RemoteFolder = "/var/tmp", DeviceCheckCommand = check },
            new DestinationProfile { Name = "r4", RemoteFolder = "/var/tmp", DeviceCheckCommand = check },
        };
        var targets = new Dictionary<string, IDeliveryTarget>
        {
            ["r1"] = new HashTarget("r1", new() { ["/var/tmp/img.tgz"] = good }),
            ["r2"] = new HashTarget("r2", new() { ["/var/tmp/img.tgz"] = new byte[] { 9 } }),
            ["r3"] = new HashTarget("r3", new()),
            ["r4"] = new HashTarget("r4", new(), fail: true),
        };
        var results = await FleetCheck.RunAsync(devices, d => targets[d.Name], "img.tgz", sha, null, 2, null, CancellationToken.None);
        Assert.Equal(new[] { FleetState.Same, FleetState.Different, FleetState.Missing, FleetState.Error }, results.Select(r => r.State));
        Assert.Contains("device,path,result", FleetCheck.Csv(results, "img.tgz", sha));
    }

    [Fact]
    public void Full_paths_are_used_as_typed()
    {
        var d = new DestinationProfile { RemoteFolder = "/var/tmp" };
        Assert.Equal("/var/tmp/a.bin", FleetCheck.PathOn(d, "a.bin"));
        Assert.Equal("bootflash:a.bin", FleetCheck.PathOn(d, "bootflash:a.bin"));
        Assert.Throws<ArgumentException>(() => FleetCheck.PathOn(d, ".."));
    }
}

[Collection(AppDataCollection.Name)]
public class ConfigBackupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxbackup").FullName;
    public ConfigBackupTests() => Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Keeps_a_copy_only_when_the_config_changed_and_prunes_old_ones()
    {
        var t = new DateTime(2026, 12, 1, 10, 0, 0);
        Assert.Equal(BackupOutcome.Saved, ConfigBackup.Store("r1", "# Generated Mon 10:00\nsystem name r1\n", 2, t).Outcome);
        /* Only a timestamp line differs: unchanged. */
        Assert.Equal(BackupOutcome.Unchanged, ConfigBackup.Store("r1", "# Generated Mon 11:00\nsystem name r1\n", 2, t.AddHours(1)).Outcome);
        Assert.Equal(BackupOutcome.Saved, ConfigBackup.Store("r1", "system name r1-new\n", 2, t.AddHours(2)).Outcome);
        Assert.Equal(BackupOutcome.Saved, ConfigBackup.Store("r1", "system name r1-newer\n", 2, t.AddHours(3)).Outcome);
        var copies = ConfigBackup.List("r1");
        Assert.Equal(2, copies.Count);
        Assert.Contains("newer", File.ReadAllText(copies[0].Path));
        Assert.Equal(BackupOutcome.Failed, ConfigBackup.Store("r1", "  \n", 2, t.AddHours(4)).Outcome);
    }

    [Fact]
    public void Device_names_become_safe_folder_names()
    {
        Assert.Equal("a_b_c", ConfigBackup.SafeName("a/b\\c"));
        Assert.Equal("_.._x", ConfigBackup.SafeName("/../x"));
        Assert.Equal(Path.Combine(_dir, "data", "backups", "_.._evil"), ConfigBackup.Folder("../../evil"));
        Assert.Throws<ArgumentException>(() => ConfigBackup.CheckCommand("show run\nreload"));
    }
}

public class LineDiffTests
{
    [Fact]
    public void Shows_added_and_removed_lines_in_order()
    {
        var d = LineDiff.Compare("a\nb\nc\nd", "a\nc\nx\nd");
        Assert.Equal(new[] { "  a", "- b", "  c", "+ x", "  d" },
            d.Select(x => (x.Kind switch { LineDiff.Kind.Added => "+ ", LineDiff.Kind.Removed => "- ", _ => "  " }) + x.Text));
        Assert.All(LineDiff.Compare("same\nlines", "same\nlines"), x => Assert.Equal(LineDiff.Kind.Same, x.Kind));
    }
}

public class ZtpAndImportTests
{
    [Fact]
    public void Dhcp_options_for_tftp_and_http()
    {
        var ip = IPAddress.Parse("192.168.10.5");
        Assert.Equal("img.bin", ZtpHints.Option67(ip, "img.bin", false, 8080));
        Assert.Equal("http://192.168.10.5:8080/my%20img.bin", ZtpHints.Option67(ip, "my img.bin", true, 8080));
        Assert.Contains("tftp-server-name \"192.168.10.5\"", ZtpHints.DhcpdLines(ip, "img.bin", false, 69));
    }

    [Fact]
    public void Containerlab_yaml_with_fixed_addresses()
    {
        const string yaml = """
            name: lab1
            topology:
              defaults:
                kind: nokia_srlinux
              kinds:
                nokia_srlinux:
                  image: ghcr.io/nokia/srlinux
              nodes:
                srl1:
                  mgmt-ipv4: 172.20.20.11   # leaf
                pe1:
                  kind: vr-sros
                  mgmt-ipv4: 172.20.20.21
                  binds:
                    - a:b
                host1:
                  kind: linux
              links:
                - endpoints: ["srl1:e1-1", "pe1:eth1"]
            """;
        var list = DeviceImport.FromClabYaml(yaml);
        Assert.Equal(new[] { "srl1", "pe1" }, list.Select(d => d.Name));
        Assert.Equal("172.20.20.11", list[0].Host);
        Assert.Equal("/tmp", list[0].RemoteFolder);
        Assert.Equal("cf3:/", list[1].RemoteFolder);
    }

    [Fact]
    public void Containerlab_topology_data_and_csv()
    {
        const string json = """{"name":"lab1","nodes":{"vjunos1":{"shortname":"vjunos1","kind":"juniper_vjunosrouter","mgmt-ipv4-address":"172.20.20.3"},"x":{"kind":"linux"}}}""";
        var j = DeviceImport.FromTopologyData(json);
        var d = Assert.Single(j);
        Assert.Equal("file checksum sha-256 {path}", d.DeviceCheckCommand);
        var csv = DeviceImport.FromCsv("name,host,port,user,kind\nr1,10.0.0.1,2222,lab,cisco_iol\n,10.0.0.2,,,\nbad\n");
        Assert.Equal(2, csv.Count);
        Assert.Equal(2222, csv[0].Port);
        Assert.Equal(DeviceHash.Sha512, csv[0].DeviceCheckHash);
        Assert.Equal("10.0.0.2", csv[1].Name);
    }
}
