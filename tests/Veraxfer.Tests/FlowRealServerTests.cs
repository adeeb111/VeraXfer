using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Veraxfer.Delivery;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Flows;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>
/// The whole way, nothing stood in for: VeraXfer's own download queue from a web server, the check, the question, a real SFTP
/// server (VX_SFTP_*, a password or VX_SFTP_KEY), the check there, the record and the way back.
/// </summary>
[Collection(AppDataCollection.Name)]
public sealed class FlowRealServerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxflowreal").FullName;
    private readonly string _file = $"tool-{Guid.NewGuid():N}.bin";
    private readonly byte[] _bytes = RandomNumberGenerator.GetBytes(6 * 1024 * 1024);
    private readonly HttpListener _web = new();
    private readonly string _root;
    private readonly MemorySecretStore _secrets = new();
    private readonly HostKeyStore _keys;
    private readonly JobManager _manager;
    private readonly FlowStore _store;
    private readonly DestinationProfile _server;
    private readonly Func<DestinationProfile, IDeliveryTarget> _connect;
    private string? _sums;
    private int _asked, _served;

    public FlowRealServerTests()
    {
        var data = Path.Combine(_dir, "data");
        Environment.SetEnvironmentVariable("VERAXFER_DATA", data);
        _keys = new HostKeyStore(Path.Combine(_dir, "known_hosts.json")) { ApproveNewHost = (_, _) => true };
        _connect = DeliveryTargets.Factory(_secrets, _keys);
        _manager = new JobManager(new Settings { DefaultFolder = Path.Combine(_dir, "down") }) { TargetFactory = _connect };
        _store = new FlowStore(data);
        var key = Environment.GetEnvironmentVariable("VX_SFTP_KEY");
        _server = new DestinationProfile
        {
            Name = "lab", Protocol = DeliveryProtocol.Sftp, Host = Environment.GetEnvironmentVariable("VX_SFTP_HOST") ?? "", Port = int.Parse(Environment.GetEnvironmentVariable("VX_SFTP_PORT") ?? "22"),
            Username = Environment.GetEnvironmentVariable("VX_SFTP_USER") ?? "", RemoteFolder = Environment.GetEnvironmentVariable("VX_SFTP_FOLDER") ?? "/config",
            Auth = string.IsNullOrEmpty(key) ? AuthMethod.Password : AuthMethod.PrivateKey, KeyPath = key,
        };
        _secrets.Set(_server.SecretKey, Environment.GetEnvironmentVariable("VX_SFTP_PASSWORD"));
        _root = $"http://localhost:{FreePort()}/";
        _web.Prefixes.Add(_root);
        _web.Start();
        _ = Task.Run(ServeAsync);
        _sums = $"{Sha(_bytes)}  {_file}\n";
    }

    public void Dispose()
    {
        _web.Close();
        _manager.Dispose();
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private async Task ServeAsync()
    {
        while (_web.IsListening)
        {
            try
            {
                var c = await _web.GetContextAsync();
                var path = c.Request.Url!.AbsolutePath.TrimStart('/');
                var body = path == _file ? _bytes : path == _file + ".sha256" && _sums != null ? Encoding.UTF8.GetBytes(_sums) : null;
                if (path == _file) Interlocked.Increment(ref _served);
                c.Response.StatusCode = body == null ? 404 : 200;
                c.Response.ContentLength64 = body?.Length ?? 0;
                if (body != null && c.Request.HttpMethod != "HEAD") await c.Response.OutputStream.WriteAsync(body);
                c.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException) { }
        }
    }

    private FlowRunner Runner(DestinationProfile? server = null) => new(_store, new FlowHost
    {
        Server = n => n == "lab" ? server ?? _server : null, Connect = _connect, Fetch = FlowFiles.Through(_manager),
        Ask = (_, _, _) => { Interlocked.Increment(ref _asked); return Task.FromResult(true); },
    });

    /// <summary>The ready-made flow, as a person fills it in.</summary>
    private FlowPlan Plan(bool must = true, string? sha = null)
    {
        var plan = FlowTemplates.All.First(t => t.Name == "Download, check, send").Make();
        plan.Steps[0].With["url"] = _root + _file;
        if (!must) plan.Steps[0].With.Remove("must");
        if (sha != null) plan.Steps[0].With["sha256"] = sha;
        plan.Steps[2].With["servers"] = "lab";
        return plan;
    }

    private async Task<FlowRun> Run(FlowPlan plan, FlowRunner? runner = null)
    {
        runner ??= Runner();
        var run = runner.NewRun(plan, "");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await runner.RunAsync(run, () => { }, limit.Token);
        return run;
    }

    private static string Said(FlowRun run) => string.Join(" | ", run.Steps.Select(s => $"{s.State}: {s.Note}"));

    private async Task<T> There<T>(Func<IDeliveryTarget, string, Task<T>> look)
    {
        await using var t = _connect(_server);
        await t.PreflightAsync(0, CancellationToken.None);
        return await look(t, RemotePath.Combine(_server.RemoteFolder, _file));
    }

    private Task<string?> ShaThere() => There(async (t, p) => await t.ExistsAsync(p, default) ? await t.RemoteSha256Async(p, default) : null);

    private Task<int> Leftovers() => There(async (t, _) => (await t.ListAsync(_server.RemoteFolder, default)).Count(e => e.Name.StartsWith(".vx-", StringComparison.Ordinal) && e.Name.Contains(_file, StringComparison.Ordinal)));

    [ServerFact("VX_SFTP_HOST")]
    public async Task Download_check_send_check_there_and_keep_the_record()
    {
        var old = Path.Combine(_dir, _file);
        var oldBytes = RandomNumberGenerator.GetBytes(5000);
        await File.WriteAllBytesAsync(old, oldBytes);
        await There(async (t, p) => { await t.UploadAsync(old, p, new Progress<long>(), default); return 0; });

        var run = await Run(Plan());
        Assert.True(run.Done, Said(run));
        Assert.Contains("matches the website's own SHA-256", run.Steps[0].Note);
        Assert.Contains("SHA-256 checked there", run.Steps[2].Note);
        Assert.Equal(1, _asked);
        Assert.Equal(Sha(_bytes), await ShaThere());
        Assert.Equal(0, await Leftovers());

        /* The record, as after a restart, and the signed report made from it. */
        var saved = new FlowStore(Path.Combine(_dir, "data")).Runs().Single();
        var sent = Assert.Single(saved.Steps[2].Deliveries);
        Assert.Equal(("Done", true, "Verified", Sha(_bytes)), (saved.Summary, sent.Ok, sent.Check, sent.Sha256));
        using var signer = Receipts.NewKey();
        var report = Receipts.SignPayload(FlowReport.Json(saved), signer);
        Assert.True(Receipts.Verify(report).Valid);
        Assert.Contains(Sha(_bytes), report);

        Assert.All(await Runner().RollBackAsync(saved, _ => { }, default), l => Assert.True(l.Ok, l.Note));
        Assert.Equal(Sha(oldBytes), await ShaThere());
    }

    /// <summary>The question about a new server's key stays open longer than the connection waits: the answer still counts.</summary>
    [ServerTheory("VX_SFTP_HOST")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_slow_answer_about_the_server_key_counts(bool yes)
    {
        var asked = 0;
        var keys = new HostKeyStore(Path.Combine(_dir, $"slow-{yes}.json")) { ApproveNewHost = (_, _) => { Interlocked.Increment(ref asked); Thread.Sleep(TimeSpan.FromSeconds(40)); return yes; } };
        await using var target = DeliveryTargets.Factory(_secrets, keys)(_server);
        var problem = await Record.ExceptionAsync(() => target.PreflightAsync(0, default));
        if (yes) Assert.Null(problem); else Assert.IsType<HostKeyRejectedException>(problem);
        Assert.Equal(1, asked);
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task A_wrong_SHA_256_stops_it_before_anybody_is_asked()
    {
        _sums = new string('0', 64) + "  " + _file;
        var web = await Run(Plan());
        Assert.True(web.Failed);
        Assert.Contains("doesn't match its SHA-256", web.Steps[0].Note);
        _sums = null;
        var given = await Run(Plan(sha: new string('1', 64)));
        Assert.True(given.Failed);
        Assert.Contains("doesn't match its SHA-256", given.Steps[0].Note);
        Assert.Equal(0, _asked);
        Assert.Null(await ShaThere());
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task With_no_SHA_256_it_stops_or_says_so()
    {
        _sums = null;
        var strict = await Run(Plan());
        Assert.True(strict.Failed);
        Assert.Contains("no SHA-256 to compare", strict.Steps[0].Note);
        Assert.Null(await ShaThere());

        var loose = await Run(Plan(must: false));
        Assert.True(loose.Done, Said(loose));
        Assert.Contains("no SHA-256 to compare", loose.Steps[0].Note);
        Assert.Contains("no SHA-256 to compare", FlowReport.Json(loose));

        var given = await Run(Plan(sha: Sha(_bytes)));
        Assert.True(given.Done, Said(given));
        Assert.Contains("matches the SHA-256 you gave", given.Steps[0].Note);
        Assert.Contains("already there", given.Steps[2].Note);
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task A_server_that_is_away_can_be_tried_again_without_a_new_download_or_question()
    {
        var away = new DestinationProfile { Name = "lab", Protocol = DeliveryProtocol.Sftp, Host = "127.0.0.1", Port = FreePort(), Username = "x", RemoteFolder = _server.RemoteFolder, Auth = _server.Auth, KeyPath = _server.KeyPath };
        var run = await Run(Plan(), Runner(away));
        Assert.Equal((StepState.Done, StepState.Done, StepState.Failed), (run.Steps[0].State, run.Steps[1].State, run.Steps[2].State));
        var fetched = _served;

        await Runner().RunAsync(run, () => { }, default);
        Assert.True(run.Done, Said(run));
        Assert.Equal((1, fetched), (_asked, _served));
        Assert.Equal(Sha(_bytes), await ShaThere());
    }

    [ServerFact("VX_SFTP_HOST")]
    public async Task A_line_cut_in_the_middle_of_sending_is_picked_up_and_still_checked()
    {
        using var cutter = new Cutter(_server.Host, _server.Port, after: 2 * 1024 * 1024);
        var through = new DestinationProfile { Name = "lab", Protocol = DeliveryProtocol.Sftp, Host = "127.0.0.1", Port = cutter.Port, Username = _server.Username, RemoteFolder = _server.RemoteFolder, Auth = _server.Auth, KeyPath = _server.KeyPath };
        var run = await Run(Plan(), Runner(through));
        /* By itself, or with one press of Go on: both are fine, a wrong file there is not. */
        if (!run.Done) await Runner(through).RunAsync(run, () => { }, default);
        Assert.True(cutter.Cut, "The line was never cut.");
        Assert.True(run.Done, Said(run));
        Assert.Equal(1, _asked);
        Assert.Equal(Sha(_bytes), await ShaThere());
        Assert.Equal(0, await Leftovers());
    }

    /// <summary>A line to the server that breaks once, after so many bytes were sent.</summary>
    private sealed class Cutter : IDisposable
    {
        private readonly TcpListener _in = new(IPAddress.Loopback, 0);
        private long _left;
        private int _cut;
        public bool Cut => Volatile.Read(ref _cut) == 1;
        public int Port { get; }

        public Cutter(string host, int port, long after)
        {
            _left = after;
            _in.Start();
            Port = ((IPEndPoint)_in.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var a = await _in.AcceptTcpClientAsync();
                        var b = new TcpClient();
                        await b.ConnectAsync(host, port);
                        _ = Pump(a, b, count: true);
                        _ = Pump(b, a, count: false);
                    }
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException) { }
            });
        }

        private async Task Pump(TcpClient from, TcpClient to, bool count)
        {
            var buffer = new byte[32 * 1024];
            try
            {
                int n;
                while ((n = await from.GetStream().ReadAsync(buffer)) > 0)
                {
                    if (count && Interlocked.Add(ref _left, -n) < 0 && Interlocked.Exchange(ref _cut, 1) == 0) break;
                    await to.GetStream().WriteAsync(buffer.AsMemory(0, n));
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            from.Close();
            to.Close();
        }

        public void Dispose() => _in.Stop();
    }
}
