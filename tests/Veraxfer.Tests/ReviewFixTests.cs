using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Veraxfer.Delivery;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Flows;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>What the review before 1.0 found, each with the real download queue and a real folder as the server.</summary>
[Collection(AppDataCollection.Name)]
public sealed class ReviewFixTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxreview").FullName;
    private readonly byte[] _bytes = RandomNumberGenerator.GetBytes(300_000);
    private readonly HttpListener _web = new();
    private readonly string _root;

    public ReviewFixTests()
    {
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
        QueueStore.PathOverride = Path.Combine(_dir, "queue.json");
        using (var l = new TcpListener(IPAddress.Loopback, 0))
        {
            l.Start();
            _root = $"http://localhost:{((IPEndPoint)l.LocalEndpoint).Port}/";
        }
        _web.Prefixes.Add(_root);
        _web.Start();
        _ = Task.Run(ServeAsync);
    }

    public void Dispose()
    {
        _web.Close();
        QueueStore.PathOverride = null;
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task ServeAsync()
    {
        while (_web.IsListening)
        {
            try
            {
                var c = await _web.GetContextAsync();
                var found = c.Request.Url!.AbsolutePath == "/tool.bin";
                c.Response.StatusCode = found ? 200 : 404;
                c.Response.ContentLength64 = found ? _bytes.Length : 0;
                if (found && c.Request.HttpMethod != "HEAD") await c.Response.OutputStream.WriteAsync(_bytes);
                c.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException) { }
        }
    }

    private string Sha => Convert.ToHexString(SHA256.HashData(_bytes)).ToLowerInvariant();

    private JobManager Manager(Settings settings) => new(settings)
    {
        KeepQueue = true, TargetFactory = DeliveryTargets.Factory(new MemorySecretStore(), new HostKeyStore(Path.Combine(_dir, "known_hosts.json"))),
    };

    private Settings Servers() => new()
    {
        DefaultFolder = Path.Combine(_dir, "down"), MaxConcurrentJobs = 2,
        Destinations =
        {
            new DestinationProfile { Name = "near", Protocol = DeliveryProtocol.Share, RemoteFolder = Path.Combine(_dir, "near") },
            new DestinationProfile { Name = "far", Protocol = DeliveryProtocol.Share, RemoteFolder = Path.Combine(_dir, "far") },
        },
    };

    private static async Task Until(Func<bool> done, Func<string> what)
    {
        for (var i = 0; i < 1200 && !done(); i++) await Task.Delay(50);
        Assert.True(done(), what());
    }

    private sealed class Answer(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    private async Task<FlowRun> Release(string sha)
    {
        using var manager = Manager(Servers());
        var json = JsonSerializer.Serialize(new
        {
            tag_name = "v1.2.3", html_url = "https://github.com/lab/tool/releases/tag/v1.2.3",
            assets = new[] { new { name = "tool.bin", size = _bytes.Length, digest = "sha256:" + sha, browser_download_url = "https://github.com/lab/tool/releases/download/v1.2.3/tool.bin" } },
        });
        var take = FlowFiles.Through(manager);
        var runner = new FlowRunner(new FlowStore(Path.Combine(_dir, "data")), new FlowHost
        {
            Server = _ => null, Connect = _ => throw new InvalidOperationException(), Ask = (_, _, _) => Task.FromResult(true), Web = () => new Answer(json),
            /* GitHub's file from the test's own web server; the queue and its checks are the real ones. */
            Fetch = (r, say, ct) => take(r with { Url = new Uri(_root + "tool.bin") }, say, ct),
        });
        var plan = new FlowPlan { Name = "release", Steps = { new FlowStep { Kind = FlowKind.GitHubRelease, With = { ["repo"] = "lab/tool" } } } };
        var run = runner.NewRun(plan, "");
        await runner.RunAsync(run, () => { }, CancellationToken.None);
        return run;
    }

    [Fact]
    public async Task A_GitHub_release_that_matches_its_SHA_256_is_taken()
    {
        var run = await Release(Sha);
        Assert.True(run.Done, run.Steps[0].Note);
        Assert.Contains("all match their SHA-256", run.Steps[0].Note);
    }

    [Fact]
    public async Task A_GitHub_release_that_does_not_match_is_refused()
    {
        var run = await Release(new string('0', 64));
        Assert.True(run.Failed);
        Assert.Contains("doesn't match its SHA-256", run.Steps[0].Note);
    }

    [Fact]
    public async Task After_a_restart_History_goes_on_with_the_same_record()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "near"));
        Directory.CreateDirectory(Path.Combine(_dir, "down"));
        Guid id;
        using (var first = Manager(Servers()))
        {
            var job = first.AddDownload(new DownloadRequest
            {
                Url = new Uri(_root + "tool.bin?key=secret"), OutputFolder = Path.Combine(_dir, "down"), ExpectedSha256 = Sha, ExpectedSha256Source = Veraxfer.Engine.Verify.HashSource.UserPasted,
                DeliverTo = new[] { "near", "far" }, KeepBackup = true, AsAsked = true,
            });
            id = job.Id;
            await Until(() => job.State is JobState.PartlyDelivered or JobState.Failed or JobState.Completed && job.Running == null, () => $"{job.State} {job.Error}");
            Assert.Equal((true, false), (job.Deliveries[0].Succeeded, job.Deliveries[1].Succeeded));
            first.SaveQueue();
        }
        Assert.DoesNotContain("key=secret", await File.ReadAllTextAsync(QueueStore.PathOverride!));

        Directory.CreateDirectory(Path.Combine(_dir, "far"));
        using var second = Manager(Servers());
        Assert.Equal(1, second.RestoreQueue());
        var back = Assert.Single(second.Jobs);
        Assert.Equal((id, true), (back.Id, back.Deliveries[1].KeepBackup));
        second.Resume(back);
        await Until(() => back.State == JobState.Completed && back.Running == null, () => $"{back.State} {back.Error} {string.Join("; ", back.Deliveries.Select(d => d.Message))}");

        var record = Assert.Single(second.History.All);
        Assert.Equal((_root + "tool.bin", "UserPasted", Sha), (record.Source, record.HashSource, record.Sha256));
        Assert.All(record.Deliveries, d =>
        {
            Assert.Equal(("Delivered", "Verified"), (d.Outcome, d.Verification));
            Assert.EndsWith("tool.bin", d.RemotePath);
        });
    }

    private static async Task<JsonElement> Ask(JobManager manager, string tool, object? args = null)
    {
        var desk = new Veraxfer.Engine.Agents.AgentDesk(manager, f => Task.FromResult(f()), (_, _) => Task.FromResult(true),
            new Veraxfer.Engine.Agents.AgentAccess { Level = Veraxfer.Engine.Agents.AgentLevel.Act, AskFirst = true });
        var r = await desk.CallAsync(tool, args == null ? default : JsonSerializer.SerializeToElement(args), CancellationToken.None);
        Assert.True(r.Ok, r.Text);
        return JsonDocument.Parse(r.Text).RootElement;
    }

    private string Model()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "near"));
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "down")).FullName, "model.bin");
        File.WriteAllBytes(file, _bytes);
        return file;
    }

    /// <summary>One agent starts it, the PC restarts, another agent asks what happened and finishes the rest.</summary>
    [Fact]
    public async Task Another_agent_finishes_what_is_left_after_a_restart()
    {
        var file = Model();
        string id;
        using (var first = Manager(Servers()))
        {
            id = (await Ask(first, "send", new { file, servers = new[] { "near", "far" } })).GetProperty("id").GetString()!;
            var job = first.Jobs.Single();
            await Until(() => job.State == JobState.PartlyDelivered && job.Running == null, () => $"{job.State} {job.Error}");
            first.SaveQueue();
        }
        var sentAt = File.GetLastWriteTimeUtc(Path.Combine(_dir, "near", "model.bin"));

        using var second = Manager(Servers());
        second.RestoreQueue();
        var left = Assert.Single((await Ask(second, "unfinished")).EnumerateArray());
        Assert.Equal((id, "there", "PartlyDelivered"), (left.GetProperty("id").GetString(), left.GetProperty("file_here").GetString(), left.GetProperty("state").GetString()));
        var (near, far) = (left.GetProperty("servers")[0], left.GetProperty("servers")[1]);
        Assert.Equal((true, "Verified", 0L), (near.GetProperty("done").GetBoolean(), near.GetProperty("checked").GetString(), near.GetProperty("bytes_left").GetInt64()));
        Assert.Equal((false, (long)_bytes.Length), (far.GetProperty("done").GetBoolean(), far.GetProperty("bytes_left").GetInt64()));
        Assert.False(string.IsNullOrEmpty(far.GetProperty("message").GetString()));
        Assert.False(string.IsNullOrEmpty(far.GetProperty("needs").GetString()));

        Directory.CreateDirectory(Path.Combine(_dir, "far"));
        Assert.Single((await Ask(second, "retry_failed")).EnumerateArray());
        var back = second.Jobs.Single();
        await Until(() => back.State == JobState.Completed && back.Running == null, () => $"{back.State} {back.Error} {back.Deliveries[1].Message}");
        Assert.Empty((await Ask(second, "unfinished")).EnumerateArray());
        Assert.Equal(_bytes, await File.ReadAllBytesAsync(Path.Combine(_dir, "far", "model.bin")));
        Assert.Equal(sentAt, File.GetLastWriteTimeUtc(Path.Combine(_dir, "near", "model.bin")));

        /* The proof can be asked for again, and says so when somebody changed the file there. */
        Assert.True((await Ask(second, "check_again", new { id })).GetProperty("all_same").GetBoolean());
        await File.WriteAllTextAsync(Path.Combine(_dir, "far", "model.bin"), "changed");
        File.Delete(Path.Combine(_dir, "near", "model.bin"));
        var again = await Ask(second, "check_again", new { id });
        Assert.False(again.GetProperty("all_same").GetBoolean());
        Assert.Equal(new[] { "Missing", "Different" }, again.GetProperty("servers").EnumerateArray().Select(s => s.GetProperty("now").GetString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_rest_of_the_servers_never_get_a_different_file(bool restart)
    {
        var file = Model();
        var manager = Manager(Servers());
        try
        {
            var job = manager.AddUpload(file, manager.Settings.Destinations);
            await Until(() => job.State == JobState.PartlyDelivered && job.Running == null, () => $"{job.State} {job.Error}");
            await File.WriteAllTextAsync(file, "another file by now");
            Directory.CreateDirectory(Path.Combine(_dir, "far"));
            if (restart)
            {
                manager.SaveQueue();
                manager.Dispose();
                manager = Manager(Servers());
                manager.RestoreQueue();
                job = manager.Jobs.Single();
            }
            manager.Resume(job);
            await Until(() => job.State is JobState.VerificationFailed or JobState.Completed && job.Running == null, () => $"{job.State} {job.Error}");
            Assert.Equal(JobState.VerificationFailed, job.State);
            Assert.Contains("changed on this PC", job.Error);
            Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "far")));
            Assert.Equal(_bytes, await File.ReadAllBytesAsync(Path.Combine(_dir, "near", "model.bin")));
        }
        finally { manager.Dispose(); }
    }

    [Fact]
    public void Why_it_stopped_goes_by_the_kind_of_error()
    {
        Assert.Equal(DeliveryNeed.Network, DeliveryCoordinator.NeedOf(new IOException("x", new SocketException(10060))));
        Assert.Equal(DeliveryNeed.ServerApproval, DeliveryCoordinator.NeedOf(new HostKeyRejectedException("h")));
        Assert.Equal(DeliveryNeed.Space, DeliveryCoordinator.NeedOf(new NotEnoughSpaceException("x")));
        Assert.Equal(DeliveryNeed.YouToLook, DeliveryCoordinator.NeedOf(new IOException("network timeout")));
    }

    [Fact]
    public void A_renamed_server_keeps_its_recipes_groups_and_flows()
    {
        var settings = Servers();
        settings.Recipes.Add(new Recipe { Name = "images", Destinations = { "far", "NEAR" } });
        settings.DeviceGroups.Add(new DeviceGroup { Name = "all", Servers = { "near", "far" } });
        using var manager = Manager(settings);
        var plan = new FlowPlan { Steps = { new FlowStep { Kind = FlowKind.Deliver, With = { ["servers"] = "far; near" } }, new FlowStep { Kind = FlowKind.Website, With = { ["server"] = "far" } } } };
        manager.ServerRenamed += (from, to) => plan.ServerRenamed(from, to);
        manager.ServerWasRenamed("near", "edge");
        Assert.Equal(new[] { "far", "edge" }, settings.Recipes[0].Destinations);
        Assert.Equal(new[] { "edge", "far" }, settings.DeviceGroups[0].Servers);
        Assert.Equal(("far; edge", "far"), (plan.Steps[0].Get("servers"), plan.Steps[1].Get("server")));
        Assert.False(plan.ServerRenamed("nobody", "x"));
    }
}
