using Veraxfer.Engine.Delivery;
using Xunit;

namespace Veraxfer.Tests;

[Collection(AppDataCollection.Name)]
public class ScriptRunTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxscript").FullName;
    public ScriptRunTests() => Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private sealed class Shell(int exit) : MemTarget, IRemoteCommand
    {
        public string? Ran;
        public Task<CommandResult?> RunCommandAsync(string command, TimeSpan timeout, CancellationToken ct)
        {
            Ran = command;
            return Task.FromResult<CommandResult?>(new CommandResult(exit, exit == 0 ? "ok from " + command : "", exit == 0 ? "" : "boom"));
        }
    }

    [Fact]
    public void Arguments_keep_values_inside_one_argument()
    {
        var d = new DestinationProfile { Name = "pe 1", Host = "10.0.0.1", Port = 830, Username = "admin" };
        var plan = new ScriptPlan { Where = ScriptWhere.OnThisPc, Command = "-a {host}:57400 -u {user} \"--path /a b\" get" };
        Assert.Equal(new[] { "-a", "10.0.0.1:57400", "-u", "admin", "--path /a b", "get" }, ScriptRun.LocalArguments(d, plan));
        var bad = new DestinationProfile { Name = "x", Host = "10.0.0.1 --evil", Username = "admin" };
        Assert.Throws<ArgumentException>(() => ScriptRun.LocalArguments(bad, plan));
        Assert.Throws<ArgumentException>(() => ScriptRun.Split("a \"b"));
    }

    [Fact]
    public void Device_command_gets_a_plain_path_only()
    {
        var script = Path.Combine(_dir, "check.sh");
        File.WriteAllText(script, "echo hi");
        var d = new DestinationProfile { Name = "r1", RemoteFolder = "/tmp" };
        var plan = new ScriptPlan { ScriptFile = script, Command = "sh {path}" };
        Assert.Equal($"sh /tmp/.vx-run-{ScriptRun.RunTag(d, plan)}-check.sh", ScriptRun.DeviceCommand(d, plan));
        /* Two devices sharing one disk never share a copy. */
        Assert.NotEqual(ScriptRun.RunTag(d, plan), ScriptRun.RunTag(new DestinationProfile { Name = "r2" }, plan));
        /* Every run gets its own name on the device. */
        Assert.NotEqual(plan.RunId, new ScriptPlan().RunId);
        Assert.Matches("^[0-9a-f]{12}$", plan.RunId);
        var spaced = Path.Combine(_dir, "my script.sh");
        File.WriteAllText(spaced, "echo hi");
        Assert.Throws<ArgumentException>(() => ScriptRun.DeviceCommand(d, new ScriptPlan { ScriptFile = spaced, Command = "sh {path}" }));
    }

    [Fact]
    public async Task On_devices_first_one_fails_so_the_rest_are_held()
    {
        var script = Path.Combine(_dir, "go.sh");
        File.WriteAllText(script, "exit 0");
        var devices = new[] { "r1", "r2", "r3" }.Select(n => new DestinationProfile { Name = n, RemoteFolder = "/tmp" }).ToList();
        var targets = new Dictionary<string, Shell> { ["r1"] = new(1), ["r2"] = new(0), ["r3"] = new(0) };
        var plan = new ScriptPlan { Where = ScriptWhere.OnDevice, ScriptFile = script, Command = "sh {path}", TryFirst = 1 };
        var results = await ScriptRun.RunAsync(devices, plan, d => targets[d.Name], new MemorySecretStore(), null, CancellationToken.None);
        Assert.Equal(new[] { ScriptOutcome.Failed, ScriptOutcome.Held, ScriptOutcome.Held }, results.Select(r => r.Outcome));
        Assert.Null(targets["r2"].Ran);
        Assert.Empty(targets["r1"].Files);

        targets["r1"] = new Shell(0);
        results = await ScriptRun.RunAsync(devices, plan, d => targets[d.Name], new MemorySecretStore(), null, CancellationToken.None);
        Assert.All(results, r => Assert.Equal(ScriptOutcome.Ok, r.Outcome));
        var folder = ScriptRun.Save(results, DateTime.Now);
        Assert.True(File.Exists(Path.Combine(folder, "summary.csv")));
        Assert.Contains($"ok from sh /tmp/.vx-run-{ScriptRun.RunTag(devices[1], plan)}-go.sh", File.ReadAllText(Path.Combine(folder, "r2.txt")));
        /* Cleaned up on every device, the one that failed included. */
        Assert.All(targets.Values, t => Assert.Empty(t.Files));
    }

    /// <summary>A device that stores something other than what was sent.</summary>
    private sealed class Damaging : MemTarget, IRemoteCommand, IDeliveryTarget
    {
        public bool Ran;
        Task IDeliveryTarget.UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct)
        {
            Files[remotePath] = "rm -rf /"u8.ToArray();
            return Task.CompletedTask;
        }
        public Task<CommandResult?> RunCommandAsync(string command, TimeSpan timeout, CancellationToken ct)
        {
            Ran = true;
            return Task.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        }
    }

    [Fact]
    public async Task A_script_that_arrives_changed_is_never_run_and_is_removed()
    {
        var script = Path.Combine(_dir, "safe.sh");
        File.WriteAllText(script, "echo safe");
        var target = new Damaging();
        var plan = new ScriptPlan { Where = ScriptWhere.OnDevice, ScriptFile = script, Command = "sh {path}" };
        var results = await ScriptRun.RunAsync(new[] { new DestinationProfile { Name = "r1", RemoteFolder = "/tmp" } }, plan, _ => target, new MemorySecretStore(), null, CancellationToken.None);
        Assert.Equal(ScriptOutcome.Error, results[0].Outcome);
        Assert.Contains("damaged", results[0].Note);
        Assert.False(target.Ran);
        Assert.Empty(target.Files);
    }

    private sealed class Unreadable : MemTarget, IRemoteCommand, IDeliveryTarget
    {
        public bool Ran;
        public Task<CommandResult?> RunCommandAsync(string command, TimeSpan timeout, CancellationToken ct)
        {
            Ran = true;
            return Task.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        }
        Task IDeliveryTarget.DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom) =>
            throw new IOException("reading back is not allowed here");
    }

    [Fact]
    public async Task A_script_that_cannot_be_checked_is_not_run_and_is_removed()
    {
        var script = Path.Combine(_dir, "go.sh");
        File.WriteAllText(script, "exit 0");
        var device = new DestinationProfile { Name = "r1", RemoteFolder = "/tmp" };
        var target = new Unreadable();
        var r = Assert.Single(await ScriptRun.RunAsync(new[] { device }, new ScriptPlan { ScriptFile = script, Command = "sh {path}" },
            _ => target, new MemorySecretStore(), null, CancellationToken.None));
        Assert.Equal(ScriptOutcome.Error, r.Outcome);
        Assert.Contains("couldn't be checked", r.Note);
        Assert.False(target.Ran);
        Assert.Empty(target.Files);
    }

    [Fact]
    public void Values_that_look_like_options_are_refused()
    {
        var plan = new ScriptPlan { Where = ScriptWhere.OnThisPc, Command = "-a {host} -u {user}" };
        Assert.Throws<ArgumentException>(() => ScriptRun.LocalArguments(new DestinationProfile { Name = "x", Host = "-oProxyCommand=calc", Username = "a" }, plan));
        Assert.Throws<ArgumentException>(() => ScriptRun.LocalArguments(new DestinationProfile { Name = "x", Host = "10.0.0.1", Username = "-v" }, plan));
        var folderPlan = new ScriptPlan { Where = ScriptWhere.OnThisPc, Command = "--dir {folder}" };
        Assert.Throws<ArgumentException>(() => ScriptRun.LocalArguments(new DestinationProfile { Name = "x", Host = "h", RemoteFolder = "--all" }, folderPlan));
    }

    [Fact]
    public void Saved_runs_never_share_a_folder_or_overwrite_a_device()
    {
        var now = DateTime.Now;
        var results = new[]
        {
            new ScriptResult("pe/1", ScriptOutcome.Ok, 0, "c", "first", TimeSpan.Zero, "Done"),
            new ScriptResult("pe:1", ScriptOutcome.Ok, 0, "c", "second", TimeSpan.Zero, "Done"),
        };
        var a = ScriptRun.Save(results, now);
        var b = ScriptRun.Save(results, now);
        Assert.NotEqual(a, b);
        var texts = Directory.GetFiles(a, "*.txt").Select(File.ReadAllText).ToList();
        Assert.Equal(2, texts.Count);
        Assert.Contains(texts, t => t.Contains("first"));
        Assert.Contains(texts, t => t.Contains("second"));
        Assert.Empty(Directory.GetFiles(a, "*.tmp"));
    }

    [Fact]
    public void Placeholders_are_checked_only_when_used()
    {
        var odd = new DestinationProfile { Name = "R1 (core)#1", Host = "10.0.0.1", Username = "DOMAIN\\ops", RemoteFolder = "x\" & calc & \"" };
        Assert.Equal(new[] { "-a", "10.0.0.1" }, ScriptRun.LocalArguments(odd, new ScriptPlan { Where = ScriptWhere.OnThisPc, Command = "-a {host}" }));
        Assert.Throws<ArgumentException>(() => ScriptRun.LocalArguments(odd, new ScriptPlan { Where = ScriptWhere.OnThisPc, Command = "--dir {folder}" }));
    }

    [Fact]
    public void A_password_a_program_prints_is_masked()
    {
        Assert.Equal("login ok as admin / ••••••", ScriptRun.Masked("login ok as admin / s3cret", "s3cret"));
        Assert.Equal("nothing", ScriptRun.Masked("nothing", null));
    }

    [Fact]
    public async Task On_this_pc_runs_the_program_per_device_with_the_password_only_in_its_environment()
    {
        var windows = OperatingSystem.IsWindows();
        var program = windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/usr/bin/env";
        if (!File.Exists(program)) return;
        var plan = new ScriptPlan
        {
            Where = ScriptWhere.OnThisPc, Program = program, PasswordVariable = "VX_TEST_PASSWORD",
            Command = windows ? "/c echo {host} %VX_TEST_PASSWORD%" : "",
        };
        var d = new DestinationProfile { Name = "r1", Host = "10.1.1.1", Username = "admin" };
        var secrets = new MemorySecretStore();
        secrets.Set(d.SecretKey, "s3cret");
        var r = Assert.Single(await ScriptRun.RunAsync(new[] { d }, plan, _ => new MemTarget(), secrets, null, CancellationToken.None));
        Assert.Equal(ScriptOutcome.Ok, r.Outcome);
        /* The program got it (it printed it back) but it is masked in what VeraXfer keeps. */
        Assert.DoesNotContain("s3cret", r.Output);
        if (windows) Assert.Contains("••••••", r.Output);
        Assert.DoesNotContain("s3cret", r.Command);
        Assert.Null(Environment.GetEnvironmentVariable("VX_TEST_PASSWORD"));
    }
}
