using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Agents;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>AI apps and agents: what they may do at each level, and that everything goes through the engine with your yes.</summary>
[Collection(AppDataCollection.Name)]
public sealed class AgentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vx-agents-" + Guid.NewGuid().ToString("N"));
    private readonly string _downloads;
    private readonly Server _server = new();
    private readonly JobManager _manager;
    private readonly List<AgentAction> _asked = new();
    private bool _say = true;

    public AgentTests()
    {
        _downloads = Path.Combine(_dir, "Downloads");
        Directory.CreateDirectory(_downloads);
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
        var settings = new Settings { DefaultFolder = _downloads, AutoFindHashes = false };
        settings.Destinations.Add(new DestinationProfile { Name = "box", Host = "box.example", RemoteFolder = "/up" });
        _manager = new JobManager(settings) { TargetFactory = _ => _server, ApplyCategoryRecipes = false };
    }

    /// <summary>A server that checks its files by SHA-256, as an SFTP server with a shell does.</summary>
    private sealed class Server : MemTarget, IDeliveryTarget
    {
        Task<DestinationCapabilities> IDeliveryTarget.PreflightAsync(long neededBytes, CancellationToken ct) =>
            Task.FromResult(new DestinationCapabilities(true, RemoteHashMethod.SshExecSha256, true, 1L << 40, "SHA256:test"));

        Task<string?> IDeliveryTarget.RemoteSha256Async(string p, CancellationToken ct) =>
            Task.FromResult(Files.TryGetValue(p, out var b) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b)).ToLowerInvariant() : null);
    }

    public void Dispose()
    {
        /* Its transfers end before the next test starts: a late one would write into that test's History. */
        var running = _manager.Jobs.Select(j => j.Running).OfType<Task>().ToArray();
        foreach (var j in _manager.Jobs.ToList()) _manager.Pause(j);
        _manager.Dispose();
        Task.WhenAll(running).ContinueWith(t => t.Exception, TaskScheduler.Default).Wait(TimeSpan.FromSeconds(10));
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private AgentDesk Desk(AgentLevel level, bool askFirst = true)
    {
        _manager.Settings.Agents = new AgentAccess { Level = level, AskFirst = askFirst };
        return new AgentDesk(_manager, step => Task.FromResult(step()), (a, _) => { _asked.Add(a); return Task.FromResult(_say); });
    }

    private static JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);
    private static readonly JsonElement None = JsonSerializer.SerializeToElement(new { });

    [Fact]
    public async Task Off_by_default_and_nothing_answers()
    {
        Assert.Equal(AgentLevel.Off, new Settings().Agents.Level);
        Assert.True(new Settings().Agents.AskFirst);
        var desk = Desk(AgentLevel.Off);
        Assert.Empty(desk.Allowed());
        var r = await desk.CallAsync("list_transfers", None, default);
        Assert.False(r.Ok);
        Assert.Contains("turned off", r.Text);
    }

    [Fact]
    public async Task Look_only_lists_but_cannot_act()
    {
        var desk = Desk(AgentLevel.Look);
        Assert.DoesNotContain(desk.Allowed(), t => t.Needs == AgentLevel.Act);
        var servers = await desk.CallAsync("list_servers", None, default);
        Assert.True(servers.Ok);
        Assert.Contains("box.example", servers.Text);
        Assert.DoesNotContain("assword", servers.Text);
        var r = await desk.CallAsync("download", Args(new { url = "https://example.com/a.zip" }), default);
        Assert.False(r.Ok);
        Assert.Contains("look only", r.Text);
        Assert.Empty(_manager.Jobs);
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task A_download_asks_first_and_goes_into_the_download_folder()
    {
        var desk = Desk(AgentLevel.Act);
        _say = false;
        var no = await desk.CallAsync("download", Args(new { url = "https://example.com/files/a.zip" }), default);
        Assert.False(no.Ok);
        Assert.Contains("didn't allow", no.Text);
        Assert.Empty(_manager.Jobs);
        _say = true;
        var sha = new string('a', 64);
        var yes = await desk.CallAsync("download", Args(new { url = "https://example.com/files/a.zip", sha256 = sha }), default);
        Assert.True(yes.Ok, yes.Text);
        Assert.Equal(2, _asked.Count);
        Assert.Contains("example.com/files/a.zip", _asked[1].What);
        var job = Assert.Single(_manager.Jobs);
        _manager.Pause(job);
        Assert.Equal(_downloads, job.Request!.OutputFolder);
        Assert.Equal(sha, job.Request.ExpectedSha256);
        Assert.True(job.Request.RequireSha256);
        Assert.Contains(job.Id.ToString(), yes.Text);
    }

    [Theory]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("ftp://example.com/a")]
    [InlineData("https://user:pass@example.com/a")]
    [InlineData("not a link")]
    public async Task Only_plain_web_addresses_are_downloaded(string url)
    {
        var desk = Desk(AgentLevel.Act);
        var r = await desk.CallAsync("download", Args(new { url }), default);
        Assert.False(r.Ok);
        Assert.Empty(_manager.Jobs);
        Assert.Empty(_asked);
    }

    [Theory]
    [InlineData("..\\evil.exe")]
    [InlineData("sub/evil.exe")]
    [InlineData("C:\\Windows\\evil.exe")]
    [InlineData("con?.txt")]
    public async Task A_download_name_is_a_plain_name(string name)
    {
        var desk = Desk(AgentLevel.Act);
        var r = await desk.CallAsync("download", Args(new { url = "https://example.com/a.zip", name }), default);
        Assert.False(r.Ok);
        Assert.Empty(_manager.Jobs);
    }

    [Fact]
    public async Task Files_are_sent_only_from_the_download_folder()
    {
        var desk = Desk(AgentLevel.Act, askFirst: false);
        var outside = Path.Combine(_dir, "secret.txt");
        File.WriteAllText(outside, "x");
        foreach (var file in new[] { outside, Path.Combine(_downloads, "..", "secret.txt"), "secret.txt", Path.Combine(_downloads, "missing.txt") })
        {
            var r = await desk.CallAsync("send", Args(new { file, servers = new[] { "box" } }), default);
            Assert.False(r.Ok, file);
        }
        Assert.Empty(_manager.Jobs);
    }

    [Fact]
    public async Task Files_go_only_to_servers_you_added()
    {
        var desk = Desk(AgentLevel.Act, askFirst: false);
        var file = Path.Combine(_downloads, "report.txt");
        File.WriteAllText(file, "hello");
        var r = await desk.CallAsync("send", Args(new { file, servers = new[] { "attacker.example" } }), default);
        Assert.False(r.Ok);
        Assert.Contains("no server", r.Text);
        Assert.Empty(_manager.Jobs);
    }

    [Fact]
    public async Task A_file_is_sent_through_the_engine_and_wait_follows_it()
    {
        var desk = Desk(AgentLevel.Act);
        var file = Path.Combine(_downloads, "report.txt");
        File.WriteAllText(file, "hello");
        var r = await desk.CallAsync("send", Args(new { file, servers = new[] { "box" } }), default);
        Assert.True(r.Ok, r.Text);
        Assert.Contains("box", Assert.Single(_asked).What);
        var id = JsonNode.Parse(r.Text)!["id"]!.GetValue<string>();
        var done = await desk.CallAsync("wait", Args(new { id, seconds = 30 }), default);
        Assert.True(done.Ok, done.Text);
        Assert.True("Completed" == JsonNode.Parse(done.Text)!["state"]!.GetValue<string>(), done.Text);
        Assert.Equal("hello", Encoding.UTF8.GetString(_server.Files["/up/report.txt"]));
    }

    [Fact]
    public async Task A_download_can_be_delivered_to_your_servers_only()
    {
        var desk = Desk(AgentLevel.Act);
        var sha = new string('c', 64);
        var unchecked_ = await desk.CallAsync("download", Args(new { url = "https://example.com/files/c.zip", servers = new[] { "box" } }), default);
        Assert.False(unchecked_.Ok);
        Assert.Contains("sha256", unchecked_.Text);
        var no = await desk.CallAsync("download", Args(new { url = "https://example.com/files/c.zip", sha256 = sha, servers = new[] { "elsewhere" } }), default);
        Assert.False(no.Ok);
        Assert.Contains("no server 'elsewhere'", no.Text);
        Assert.Empty(_manager.Jobs);
        Assert.False((await desk.CallAsync("download", Args(new { url = "https://example.com/files/c.zip", sha256 = sha, servers = "box" }), default)).Ok);
        var yes = await desk.CallAsync("download", Args(new { url = "https://example.com/files/c.zip", sha256 = sha, servers = new[] { "BOX" } }), default);
        Assert.True(yes.Ok, yes.Text);
        Assert.Contains("then deliver it to box", _asked[^1].What);
        var job = Assert.Single(_manager.Jobs);
        _manager.Pause(job);
        Assert.Equal(new[] { "box" }, job.Request!.DeliverTo);
        Assert.True(job.Request.AsAsked);
    }

    [Fact]
    public async Task A_category_recipe_never_changes_what_an_agent_asked_for()
    {
        _manager.ApplyCategoryRecipes = true;
        _manager.Settings.Recipes.Add(new Recipe { Name = "Elsewhere", Folder = Path.Combine(_dir, "other"), Destinations = { "box" } });
        _manager.Settings.CategoryRecipes["Archives"] = "Elsewhere";
        var desk = Desk(AgentLevel.Act, askFirst: false);
        var r = await desk.CallAsync("download", Args(new { url = "https://example.com/files/d.zip" }), default);
        Assert.True(r.Ok, r.Text);
        var job = Assert.Single(_manager.Jobs);
        _manager.Pause(job);
        Assert.Equal(_downloads, job.Request!.OutputFolder);
        Assert.Empty(job.Deliveries);
    }

    /// <summary>Serves one file over plain http on this PC, for a download that really runs.</summary>
    private static (System.Net.HttpListener Listener, string Url) Serve(byte[] body)
    {
        var (listener, prefix) = TestHttp.Start(44000, 45000);
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                System.Net.HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch (Exception) { return; }
                ctx.Response.ContentLength64 = body.Length;
                try { await ctx.Response.OutputStream.WriteAsync(body); } catch (Exception) { }
                ctx.Response.Close();
            }
        });
        return (listener, prefix + "fw/c.bin");
    }

    private static string Sha(byte[] b) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b)).ToLowerInvariant();

    [Fact]
    public async Task Deliver_downloads_checks_delivers_and_keeps_the_old_copy()
    {
        var body = Encoding.UTF8.GetBytes("new firmware");
        var (listener, url) = Serve(body);
        using var _ = listener;
        _server.Files["/up/c.bin"] = Encoding.UTF8.GetBytes("old firmware");
        var desk = Desk(AgentLevel.Act, askFirst: false);
        var r = await desk.CallAsync("download", Args(new { url, sha256 = Sha(body), servers = new[] { "box" } }), default);
        Assert.True(r.Ok, r.Text);
        var id = JsonNode.Parse(r.Text)!["id"]!.GetValue<string>();
        var done = await desk.CallAsync("wait", Args(new { id, seconds = 60 }), default);
        Assert.True("Completed" == JsonNode.Parse(done.Text)!["state"]!.GetValue<string>(), done.Text);
        Assert.Equal("new firmware", Encoding.UTF8.GetString(_server.Files["/up/c.bin"]));
        var backup = Assert.Single(_server.Files.Keys, k => k.StartsWith("/up/c.bin.bak-", StringComparison.Ordinal));
        Assert.Equal("old firmware", Encoding.UTF8.GetString(_server.Files[backup]));
        Assert.Equal(RemoteCheckLevel.Verified, Assert.Single(_manager.Jobs).Deliveries.Single().Check);
    }

    [Fact]
    public async Task Deliver_sends_nothing_when_the_download_does_not_match()
    {
        var (listener, url) = Serve(Encoding.UTF8.GetBytes("tampered"));
        using var _ = listener;
        _server.Files["/up/c.bin"] = Encoding.UTF8.GetBytes("old firmware");
        var desk = Desk(AgentLevel.Act, askFirst: false);
        var r = await desk.CallAsync("download", Args(new { url, sha256 = Sha(Encoding.UTF8.GetBytes("genuine")), servers = new[] { "box" } }), default);
        Assert.True(r.Ok, r.Text);
        var id = JsonNode.Parse(r.Text)!["id"]!.GetValue<string>();
        var done = await desk.CallAsync("wait", Args(new { id, seconds = 60 }), default);
        Assert.NotEqual("Completed", JsonNode.Parse(done.Text)!["state"]!.GetValue<string>());
        Assert.Equal(new[] { "/up/c.bin" }, _server.Files.Keys.ToArray());
        Assert.Equal("old firmware", Encoding.UTF8.GetString(_server.Files["/up/c.bin"]));
    }

    [Fact]
    public async Task Verify_reads_only_the_download_folder_and_compares()
    {
        var desk = Desk(AgentLevel.Look);
        var file = Path.Combine(_downloads, "a.bin");
        File.WriteAllBytes(file, Encoding.UTF8.GetBytes("hello"));
        const string Hello = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";
        var r = await desk.CallAsync("verify", Args(new { file, sha256 = Hello.ToUpperInvariant() }), default);
        Assert.True(r.Ok, r.Text);
        var o = JsonNode.Parse(r.Text)!;
        Assert.Equal(Hello, o["sha256"]!.GetValue<string>());
        Assert.True(o["matches"]!.GetValue<bool>());
        Assert.False(JsonNode.Parse((await desk.CallAsync("verify", Args(new { file, sha256 = new string('0', 64) }), default)).Text)!["matches"]!.GetValue<bool>());
        var outside = Path.Combine(_dir, "secret.txt");
        File.WriteAllText(outside, "x");
        var no = await desk.CallAsync("verify", Args(new { file = outside }), default);
        Assert.False(no.Ok);
        Assert.Contains("download folder", no.Text);
    }

    [Fact]
    public async Task Cancel_and_retry_ask_first_and_limit_does_not()
    {
        var desk = Desk(AgentLevel.Act);
        Assert.True((await desk.CallAsync("download", Args(new { url = "https://example.com/files/b.zip" }), default)).Ok);
        var job = Assert.Single(_manager.Jobs);
        _manager.Pause(job);
        _asked.Clear();
        _say = false;
        var no = await desk.CallAsync("cancel", Args(new { id = job.Id.ToString() }), default);
        Assert.False(no.Ok);
        Assert.Single(_manager.Jobs);
        _say = true;
        var yes = await desk.CallAsync("cancel", Args(new { id = job.Id.ToString() }), default);
        Assert.True(yes.Ok, yes.Text);
        Assert.Empty(_manager.Jobs);
        Assert.Equal(2, _asked.Count);
        Assert.Contains("b.zip", _asked[1].What);
        _asked.Clear();
        var none = await desk.CallAsync("retry_failed", None, default);
        Assert.True(none.Ok);
        Assert.Empty(_asked);
        var lim = await desk.CallAsync("speed_limit", Args(new { mbps = 12.5 }), default);
        Assert.True(lim.Ok, lim.Text);
        Assert.Equal(12.5, _manager.Limiter.LimitMbps);
        Assert.Equal(12.5 * 1_000_000 / 8, JsonNode.Parse((await desk.CallAsync("diagnose", None, default)).Text)!["limit"]!.GetValue<double>());
        Assert.True((await desk.CallAsync("speed_limit", Args(new { mbps = 0 }), default)).Ok);
        Assert.Null(_manager.Limiter.LimitMbps);
        Assert.Empty(_asked);
        Assert.False((await desk.CallAsync("speed_limit", Args(new { mbps = -1 }), default)).Ok);
        Assert.False((await desk.CallAsync("speed_limit", Args(new { mbps = "fast" }), default)).Ok);
    }

    [Fact]
    public async Task Look_can_diagnose_but_not_cancel_retry_or_limit()
    {
        var desk = Desk(AgentLevel.Look);
        var d = await desk.CallAsync("diagnose", None, default);
        Assert.True(d.Ok, d.Text);
        Assert.NotNull(JsonNode.Parse(d.Text)!["running"]);
        foreach (var t in new[] { "cancel", "retry_failed", "speed_limit" })
            Assert.False((await desk.CallAsync(t, Args(new { id = "x", mbps = 1 }), default)).Ok);
    }

    [Fact]
    public async Task Bad_arguments_are_answered_not_thrown()
    {
        var desk = Desk(AgentLevel.Act);
        foreach (var (tool, args) in new (string, JsonElement)[]
                 {
                     ("transfer", Args(new { id = "x" })), ("transfer", Args(new { id = Guid.NewGuid().ToString() })), ("transfer", None),
                     ("download", Args(new { url = 5 })), ("send", Args(new { file = "C:\\a", servers = "box" })), ("list_transfers", Args(new { limit = "lots" })),
                     ("nope", None), ("list_servers", Args(new[] { 1 })),
                 })
            Assert.False((await desk.CallAsync(tool, args, default)).Ok, tool);
    }

    // ---- MCP -------------------------------------------------------------------------------------------------------------

    private static Task<List<JsonObject>> Mcp(string input, Func<JsonObject, CancellationToken, Task<JsonObject?>> ask) =>
        Mcp(input, async (r, ct) => await ask(r, ct) is { } a ? new PipeReply(PipeOutcome.Answered, a) : new PipeReply(PipeOutcome.NotRunning), null);

    private static async Task<List<JsonObject>> Mcp(string input, Func<JsonObject, CancellationToken, Task<PipeReply>> ask, Func<CancellationToken, Task<bool>>? open)
    {
        var output = new StringWriter();
        await new McpServer(ask, "test", open).RunAsync(new MemoryStream(Encoding.UTF8.GetBytes(input)), output, default);
        return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();
    }

    [Fact]
    public async Task Speaks_mcp_and_a_bad_message_does_not_end_it()
    {
        var huge = "{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"ping\",\"pad\":\"" + new string('x', McpServer.MaxMessage + 10) + "\"}";
        var input = string.Join("\n",
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\"}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
            "not json",
            huge,
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"list_servers\",\"arguments\":{}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"list_servers\",\"arguments\":[1]}}",
            "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"what\"}") + "\n";
        var replies = await Mcp(input, (req, _) => Task.FromResult<JsonObject?>(req["list"] != null
            ? new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["name"] = "list_servers", ["description"] = "d", ["acts"] = false, ["inputSchema"] = new JsonObject { ["type"] = "object" } }) }
            : new JsonObject { ["ok"] = true, ["text"] = "[]" }));
        JsonObject Id(int n) => replies.Single(r => r["id"]?.GetValue<int>() == n);
        Assert.Equal("2025-03-26", Id(1)["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal(-32700, replies.Single(r => r["error"]?["code"]?.GetValue<int>() == -32700)["error"]!["code"]!.GetValue<int>());
        Assert.Contains(replies, r => r["error"]?["code"]?.GetValue<int>() == -32600);
        Assert.Equal("list_servers", Id(2)["result"]!["tools"]![0]!["name"]!.GetValue<string>());
        Assert.True(Id(2)["result"]!["tools"]![0]!["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.False(Id(3)["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(-32602, Id(4)["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32601, Id(5)["error"]!["code"]!.GetValue<int>());
        Assert.DoesNotContain(replies, r => r["id"]?.GetValue<int>() == 9);
        Assert.Equal(7, replies.Count);
    }

    [Fact]
    public async Task When_VeraXfer_is_not_open_the_agent_is_told()
    {
        var replies = await Mcp("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"list_servers\"}}\n",
            (_, _) => Task.FromResult<JsonObject?>(null));
        var result = replies.Single()["result"]!;
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("isn't open", result["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_pipe_carries_a_call_to_the_desk_and_back()
    {
        var desk = Desk(AgentLevel.Look);
        var name = "VeraXfer.Agents.test." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var serving = AgentPipe.ServeAsync(name, desk, stop.Token);
        var tools = (await AgentPipe.SendAsync(name, new JsonObject { ["list"] = true }, TimeSpan.FromSeconds(10), default)).Answer;
        Assert.Equal(desk.Allowed().Count, tools!["tools"]!.AsArray().Count);
        var call = (await AgentPipe.SendAsync(name, new JsonObject { ["call"] = "list_servers", ["args"] = new JsonObject() }, TimeSpan.FromSeconds(10), default)).Answer;
        Assert.True(call!["ok"]!.GetValue<bool>());
        Assert.Contains("box", call["text"]!.GetValue<string>());
        var bad = await AgentPipe.AnswerAsync("[1,2", desk, default);
        Assert.False(bad["ok"]!.GetValue<bool>());
        stop.Cancel();
        await serving;
        Assert.Equal(PipeOutcome.NotRunning, (await AgentPipe.SendAsync(name, new JsonObject { ["list"] = true }, TimeSpan.FromSeconds(2), default)).Outcome);
    }

    [Fact]
    public async Task A_call_that_was_sent_is_never_sent_again_and_busy_opens_nothing()
    {
        const string call = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"download\",\"arguments\":{}}}\n";
        foreach (var (outcome, says) in new[] { (PipeOutcome.NoAnswer, "may still have done it"), (PipeOutcome.Busy, "busy") })
        {
            var sent = 0;
            var opened = 0;
            var replies = await Mcp(call, (_, _) => { sent++; return Task.FromResult(new PipeReply(outcome)); }, _ => { opened++; return Task.FromResult(true); });
            Assert.Equal(1, sent);
            Assert.Equal(0, opened);
            Assert.Contains(says, replies.Single()["result"]!["content"]![0]!["text"]!.GetValue<string>());
        }
        /* not running: opened, then sent (it never got there the first time) */
        var tries = 0;
        var opens = 0;
        var ok = await Mcp(call, (_, _) => Task.FromResult(++tries == 1 ? new PipeReply(PipeOutcome.NotRunning) : new PipeReply(PipeOutcome.Answered, new JsonObject { ["ok"] = true, ["text"] = "done" })),
            _ => { opens++; return Task.FromResult(true); });
        Assert.Equal((2, 1), (tries, opens));
        Assert.False(ok.Single()["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_caller_that_goes_away_closes_its_question()
    {
        _manager.Settings.Agents = new AgentAccess { Level = AgentLevel.Act, AskFirst = true };
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desk = new AgentDesk(_manager, step => Task.FromResult(step()), async (_, ct) =>
        {
            asked.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { closed.TrySetResult(); }
            return false;
        });
        var name = "VeraXfer.Agents.test." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var serving = AgentPipe.ServeAsync(name, desk, stop.Token);
        using var gone = new CancellationTokenSource();
        var calling = AgentPipe.SendAsync(name, new JsonObject { ["call"] = "download", ["args"] = new JsonObject { ["url"] = "https://example.com/files/c.zip" } }, TimeSpan.FromMinutes(1), gone.Token);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => calling);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(_manager.Jobs);
        stop.Cancel();
        await serving;
    }

    [WindowsFact]
    public async Task A_window_that_closed_is_not_running_rather_than_silent()
    {
        var name = "VeraXfer.Agents.test." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var serving = AgentPipe.ServeAsync(name, Desk(AgentLevel.Look), stop.Token);
        Assert.Equal(PipeOutcome.Answered, (await AgentPipe.SendAsync(name, new JsonObject { ["list"] = true }, TimeSpan.FromSeconds(5), default)).Outcome);
        stop.Cancel();
        await serving;
        Assert.Equal(PipeOutcome.NotRunning, (await AgentPipe.SendAsync(name, new JsonObject { ["list"] = true }, TimeSpan.FromSeconds(2), default)).Outcome);
    }

    [Fact]
    public async Task An_error_from_the_window_is_an_answer_not_a_throw()
    {
        _manager.Settings.Agents = new AgentAccess { Level = AgentLevel.Look };
        var refused = new AgentDesk(_manager, _ => throw new InvalidOperationException("the list changed"), (_, _) => Task.FromResult(true));
        var r = await refused.CallAsync("list_servers", None, default);
        Assert.False(r.Ok);
        Assert.Contains("the list changed", r.Text);
        /* even an error the desk doesn't expect is answered on the pipe */
        var odd = new AgentDesk(_manager, _ => throw new NullReferenceException("odd"), (_, _) => Task.FromResult(true));
        var a = await AgentPipe.AnswerAsync("{\"call\":\"list_servers\",\"args\":{}}", odd, default);
        Assert.False(a["ok"]!.GetValue<bool>());
        Assert.Contains("odd", a["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Ask_uses_only_its_calls_and_every_change_asks()
    {
        var desk = AgentDesk.ForAsk(_manager, step => Task.FromResult(step()), (a, _) => { _asked.Add(a); return Task.FromResult(_say); });
        Assert.Equal(AgentDesk.AskCalls.OrderBy(n => n), desk.Allowed().Select(t => t.Name).OrderBy(n => n));
        foreach (var t in new[] { "speed_limit", "cancel", "retry_failed", "list_transfers", "history", "verify" })
        {
            var r = await desk.CallAsync(t, Args(new { mbps = 1, id = Guid.NewGuid().ToString(), file = "C:\\a" }), default);
            Assert.False(r.Ok, t);
            Assert.Contains("Ask doesn't use", r.Text);
        }
        Assert.Empty(_asked);
        Assert.True((await desk.CallAsync("download", Args(new { url = "https://example.com/files/d.zip" }), default)).Ok);
        var job = Assert.Single(_manager.Jobs);
        _manager.Pause(job);
        _asked.Clear();
        _say = false;
        var no = await desk.CallAsync("pause", Args(new { id = job.Id.ToString() }), default);
        Assert.False(no.Ok);
        Assert.Equal("pause", Assert.Single(_asked).Tool);
        _say = true;
        Assert.True((await desk.CallAsync("pause", Args(new { id = job.Id.ToString() }), default)).Ok);
        Assert.Equal(2, _asked.Count);
    }

    [Fact]
    public async Task History_goes_back_by_time_and_never_shows_what_a_servers_command_printed()
    {
        var now = DateTime.Now;
        for (var i = 0; i < 30; i++)
            _manager.History.Upsert(new TransferRecord
            {
                Id = Guid.NewGuid(), FileName = $"f{i}.zip", Finished = now.AddHours(-i), State = "Completed",
                Deliveries = { new DeliveryRecord { Destination = "box", RemotePath = "/up/f.zip", Outcome = "Delivered", AfterCommand = "systemctl restart web", AfterOutput = "token=hunter2" } },
            });
        var desk = Desk(AgentLevel.Look);
        var r = await desk.CallAsync("history", Args(new { limit = 100, since = now.AddHours(-10.5).ToString("o") }), default);
        Assert.True(r.Ok, r.Text);
        var list = JsonNode.Parse(r.Text)!.AsArray();
        Assert.Equal(11, list.Count);
        Assert.Equal("f0.zip", list[0]!["file"]!.GetValue<string>());
        Assert.Equal("box", list[0]!["delivered_to"]![0]!["server"]!.GetValue<string>());
        Assert.DoesNotContain("hunter2", r.Text);
        Assert.DoesNotContain("systemctl", r.Text);
        Assert.Equal(20, JsonNode.Parse((await desk.CallAsync("history", None, default)).Text)!.AsArray().Count);
        Assert.False((await desk.CallAsync("history", Args(new { since = "yesterday" }), default)).Ok);
    }

    [WindowsFact]
    public async Task Every_place_taken_is_busy_not_closed()
    {
        var desk = Desk(AgentLevel.Look);
        var name = "VeraXfer.Agents.test." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var serving = AgentPipe.ServeAsync(name, desk, stop.Token);
        var held = new List<System.IO.Pipes.NamedPipeClientStream>();
        try
        {
            for (var i = 0; i < AgentPipe.AtOnce; i++)
            {
                var c = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
                await c.ConnectAsync(5000);
                held.Add(c);
            }
            var r = await AgentPipe.SendAsync(name, new JsonObject { ["list"] = true }, TimeSpan.FromSeconds(5), default);
            Assert.Equal(PipeOutcome.Busy, r.Outcome);
            Assert.False(r.Sent);
        }
        finally
        {
            foreach (var c in held) await c.DisposeAsync();
            stop.Cancel();
            await serving;
        }
    }
}
