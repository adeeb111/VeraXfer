using Veraxfer.Engine.Delivery;
using Xunit;

namespace Veraxfer.Tests;

[Collection(AppDataCollection.Name)]
public class ScriptRunTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxscript").FullName;
    public ScriptRunTests() => Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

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
        Assert.Equal("sh /tmp/.vx-run-check.sh", ScriptRun.DeviceCommand(d, new ScriptPlan { ScriptFile = script, Command = "sh {path}" }));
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
        Assert.Contains("ok from sh /tmp/.vx-run-go.sh", File.ReadAllText(Path.Combine(folder, "r2.txt")));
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
        Assert.Contains("s3cret", r.Output);
        Assert.DoesNotContain("s3cret", r.Command);
        Assert.Null(Environment.GetEnvironmentVariable("VX_TEST_PASSWORD"));
    }
}
