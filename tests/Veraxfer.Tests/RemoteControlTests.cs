using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Remote;
using Veraxfer.Engine.Store;
using Veraxfer.Remote;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>A screen made here: grey, with a square that can move.</summary>
internal sealed class TestScreen(int w, int h) : IScreen
{
    public int SquareX { get; set; } = 10;
    public bool Hidden { get; set; }
    public (double X, double Y) Pointer { get; set; }
    public IReadOnlyList<Area> Monitors { get; set; } = Array.Empty<Area>();
    public int Showing { get; set; }

    public bool Grab(ref byte[] pixels, out int width, out int height)
    {
        (width, height) = (w, h);
        if (Hidden) return false;
        if (pixels.Length != w * h * 4) pixels = new byte[w * h * 4];
        Array.Fill(pixels, (byte)200);
        for (var y = 10; y < Math.Min(40, h); y++)
            for (var x = SquareX; x < Math.Min(SquareX + 30, w); x++) { pixels[(y * w + x) * 4] = 0; pixels[(y * w + x) * 4 + 1] = 30; }
        return true;
    }
}

internal sealed class TestInput : IInput
{
    public System.Collections.Concurrent.ConcurrentQueue<string> Did { get; } = new();
    public void Move(double x, double y) => Did.Enqueue(FormattableString.Invariant($"move {x:0.00} {y:0.00}"));
    public void Button(int button, bool down) => Did.Enqueue($"button {button} {(down ? "down" : "up")}");
    public void Wheel(int across, int down) => Did.Enqueue($"wheel {across} {down}");
    public void Key(string code, bool down) => Did.Enqueue($"key {code} {(down ? "down" : "up")}");
    public void Type(string text) => Did.Enqueue("type " + text);
}

internal sealed class TestClipboard : IClipboard
{
    public uint Version { get; private set; } = 1;
    public string? Text { get; private set; }
    public IReadOnlyList<string> Files { get; private set; } = Array.Empty<string>();
    public (string? Text, IReadOnlyList<string> Files) Read() => (Text, Files);
    public void SetText(string text) { Text = text; Version++; }
    public void CopyFiles(params string[] files) { Text = null; Files = files; Version++; }
}

/// <summary>Something that only writes down what it was started with.</summary>
internal sealed class TestTerminal : ITerminal
{
    public int? ExitCode => 0;
    public ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct) => ValueTask.FromResult(0);
    public Task WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct) => Task.CompletedTask;
    public void Resize(int columns, int rows) { }
    public void Dispose() { }
}

/// <summary>Sits between two PCs with a certificate of its own, as somebody on the same network could.</summary>
internal sealed class InTheMiddle(Identity own, int to)
{
    public Task RunAsync(TcpListener l, CancellationToken ct) => Web.ServeAsync(l, async (s, c) =>
    {
        await using var near = await Secure.AcceptAsync(s, own, c);
        var (far, _) = await Secure.ConnectAsync("127.0.0.1", to, null, c);
        await using var _2 = far;
        await Task.WhenAny(near.CopyToAsync(far, c), far.CopyToAsync(near, c));
    }, ct);
}

[Collection(AppDataCollection.Name)]
public sealed class RemoteControlTests : IDisposable
{
    /* How long an answer may take: a busy PC was measured holding threads up for 6 seconds and more. It fails when none comes. */
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private readonly string _dir = Directory.CreateTempSubdirectory("vx-remote-").FullName;
    private readonly CancellationTokenSource _off = new();
    private readonly TcpListener _listener = Web.Listen();
    private readonly TestScreen _screen = new(300, 200);
    private readonly TestInput _input = new();
    private readonly TestClipboard _clipboard = new();
    private readonly List<List<string>> _started = new();
    private readonly Devices _devices;
    private readonly Identity _me;
    private readonly Terminals _terminals;
    private readonly Host _host;

    private static byte[] Turn(byte[] b, bool on) => b.Select(x => (byte)(x ^ 0x5a)).ToArray();

    public RemoteControlTests()
    {
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
        _devices = new Devices(Path.Combine(_dir, "devices.json"));
        _me = Identity.Load(Path.Combine(_dir, "me.bin"), Turn);
        _terminals = new Terminals((a, _, _) => { _started.Add(a); return new TestTerminal(); }, _ => throw new TerminalException("COM9 isn't there."), () => new[] { "COM3" });
        _host = new Host("lab", _me, _devices, _screen, _input, _clipboard, Files, _terminals, new Reach(ownToo: true));
        _ = _host.RunAsync(_listener, _off.Token);
    }

    public void Dispose()
    {
        _off.Cancel();
        _listener.Stop();
        _off.Dispose();
        _me.Dispose();
        /* VeraXfer may still be writing its history down; Windows doesn't let that file go until it is done. */
        foreach (var f in Directory.GetFiles(_dir, "*", SearchOption.AllDirectories))
            for (var i = 0; ; i++)
                try { File.Delete(f); break; }
                catch (IOException) when (i < 50) { Thread.Sleep(100); }
        foreach (var d in Directory.GetDirectories(_dir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length)) Directory.Delete(d);
        Directory.Delete(_dir);
    }

    private string Files => Path.Combine(_dir, "files");

    private int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task<System.Net.Security.SslStream> LineAsync() => (await Secure.ConnectAsync("127.0.0.1", Port, _me.Id, CancellationToken.None)).Line;

    private async Task<(int Code, string Text)> SendAsync(string request, string body = "")
    {
        using var ms = new MemoryStream();
        try
        {
            await using var s = await LineAsync();
            await s.WriteAsync(Encoding.Latin1.GetBytes(request.ReplaceLineEndings("\r\n") + (body.Length > 0 ? $"Content-Length: {body.Length}\r\n" : "") + "\r\n" + body));
            await s.CopyToAsync(ms).WaitAsync(Patience);
        }
        catch (IOException) { }
        var text = Encoding.UTF8.GetString(ms.ToArray());
        return (text.Length == 0 ? 0 : int.Parse(text.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture), text);
    }

    private static string Ask(string method, string path, string? key = null, string more = "") => $"{method} {path} HTTP/1.1\nHost: veraxfer\n" + (key != null ? $"X-Key: {key}\n" : "") + more;

    private async Task<WebSocket?> OpenAsync(string path, string? key, string more = "")
    {
        var s = await LineAsync();
        await s.WriteAsync(Encoding.Latin1.GetBytes((Ask("GET", path, key, more) + "Upgrade: websocket\nConnection: Upgrade\nSec-WebSocket-Version: 13\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\n\n").ReplaceLineEndings("\r\n")));
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)) { if (await s.ReadAsync(one) == 0) break; head.Append((char)one[0]); }
        if (!head.ToString().StartsWith("HTTP/1.1 101", StringComparison.Ordinal)) { await s.DisposeAsync(); return null; }
        Assert.Contains("s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", head.ToString());
        return WebSocket.CreateFromStream(s, new WebSocketCreationOptions());
    }

    private Task<WebSocket?> LiveAsync(string? key, string more = "") => OpenAsync("/live", key, more);

    private static Task SayAsync(WebSocket ws, object o) => ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(o), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<(WebSocketMessageType Type, byte[] Data)> HearAsync(WebSocket ws, bool shown = true)
    {
        using var ms = new MemoryStream();
        var b = new byte[65536];
        while (true)
        {
            ValueWebSocketReceiveResult m;
            try { m = await ws.ReceiveAsync(b.AsMemory(), CancellationToken.None).AsTask().WaitAsync(Patience); }
            /* Ended from the PC: the line is cut at once, without a goodbye. */
            catch (WebSocketException) { return (WebSocketMessageType.Close, Array.Empty<byte>()); }
            ms.Write(b, 0, m.Count);
            if (!m.EndOfMessage) continue;
            /* As the page does: the next update only comes once this one is on screen. */
            if (shown && m.MessageType == WebSocketMessageType.Binary && ws.State == WebSocketState.Open)
                try { await SayAsync(ws, new { t = "shown", n = BinaryPrimitives.ReadUInt32LittleEndian(ms.ToArray()) }); } catch (WebSocketException) { }
            return (m.MessageType, ms.ToArray());
        }
    }

    private static async Task<byte[]> PictureAsync(WebSocket ws, bool shown = true)
    {
        while (true) if (await StillAsync(ws, shown) is { Type: WebSocketMessageType.Binary } m) return m.Data;
    }

    /// <summary>The next message on a line that should still be open. A closed one fails here at once: waiting on it would never end.</summary>
    private static async Task<(WebSocketMessageType Type, byte[] Data)> StillAsync(WebSocket ws, bool shown = true)
    {
        var m = await HearAsync(ws, shown);
        Assert.True(m.Type != WebSocketMessageType.Close, $"The line closed: {ws.State}, {ws.CloseStatus}, \"{ws.CloseStatusDescription}\"");
        return m;
    }

    private async Task UntilAsync(Func<bool> done)
    {
        /* Ends as soon as it is done; the limit is for a PC busy with the other tests. */
        var since = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && since.Elapsed < Patience) await Task.Delay(20);
        Assert.True(done(), "Waited too long. Input so far: " + string.Join(", ", _input.Did));
    }

    // ---- who gets in -----------------------------------------------------------------------------

    /// <summary>Asks to be let in, as the other PC does. Gives what the PC said last.</summary>
    private async Task<(string Code, JsonElement? Said)> PairAsync(string name = "Desk", bool honest = true)
    {
        using var ws = (await OpenAsync("/pair", null))!;
        var mine = Secure.Number();
        await SayAsync(ws, new { name, seal = Secure.Seal(mine) });
        var first = await Wire.HearAsync(ws, CancellationToken.None);
        if (Wire.Text(first, "error").Length > 0) return ("", first);
        await SayAsync(ws, new { number = Convert.ToHexString(honest ? mine : Secure.Number()) });
        return (Secure.Code(_me.Id, mine, Convert.FromHexString(Wire.Text(first, "number"))), await Wire.HearAsync(ws, CancellationToken.None));
    }

    [Fact]
    public async Task Without_a_key_there_is_nothing_to_see()
    {
        var (_, key) = _devices.Add("Desk", Rights.Everything);
        foreach (var path in new[] { "/", "/live", "/ports", "/term?kind=ssh&host=a&user=b", "/file/x", "/../devices.json" })
        {
            Assert.Equal(401, (await SendAsync(Ask("GET", path))).Code);
            Assert.Equal(401, (await SendAsync(Ask("GET", path, new string('A', 64)))).Code);
        }
        Assert.Equal(404, (await SendAsync(Ask("GET", "/", key))).Code);
        /* A web page that got hold of everything still says that it is a web page. */
        Assert.Null(await LiveAsync(key, "Origin: https://evil.example\n"));
        Assert.Null(await LiveAsync(key, "Sec-Fetch-Site: cross-site\n"));
        /* Not encrypted: not a word comes back. */
        using var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, Port);
        await c.GetStream().WriteAsync("GET / HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray());
        using var ms = new MemoryStream();
        try { await c.GetStream().CopyToAsync(ms).WaitAsync(Patience); } catch (IOException) { }
        Assert.DoesNotContain("HTTP", Encoding.Latin1.GetString(ms.ToArray()));
    }

    [Theory]
    [InlineData("GET / HTTP/1.1\nHost: a\nHost: b\n")]
    [InlineData("GET / HTTP/1.1\nX-Key: a\nX-Key : x\n")]
    [InlineData("POST /file HTTP/1.1\nTransfer-Encoding: chunked\n")]
    [InlineData("POST /file HTTP/1.1\nContent-Length: -1\n")]
    [InlineData("nonsense\n")]
    public async Task Requests_two_programs_could_read_differently_get_no_answer(string request) => Assert.Equal(0, (await SendAsync(request)).Code);

    [Fact]
    public async Task A_PC_gets_in_only_after_you_allow_it_and_until_you_forget_it()
    {
        Ask? asked = null;
        var yes = false;
        _host.Asked += a => { asked = a; _host.Answer(a.Id, yes ? Rights.Look : null); };
        var (code, said) = await PairAsync("<b>My PC</b>\u202e");
        Assert.Equal("no", Wire.Text(said, "error"));
        Assert.Equal(code, asked!.Code);
        Assert.Equal("bMy PCb", asked.Name);
        Assert.Equal("127.0.0.1", asked.From);
        Assert.Empty(_devices.All);

        yes = true;
        var key = Wire.Text((await PairAsync()).Said, "key");
        Assert.Equal(64, key.Length);
        Assert.DoesNotContain(key, await File.ReadAllTextAsync(Path.Combine(_dir, "devices.json")));
        using var ws = await LiveAsync(key);
        Assert.NotNull(ws);
        _host.Forget(_devices.All[0].Id);
        while ((await HearAsync(ws!)).Type != WebSocketMessageType.Close) { }
        Assert.Null(await LiveAsync(key));
    }

    [Fact]
    public async Task Nobody_connects_while_a_question_is_on_screen()
    {
        var (_, key) = _devices.Add("Desk", Rights.Everything);
        var shown = new TaskCompletionSource<Ask>(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.Asked += a => shown.TrySetResult(a);
        using var ws = (await OpenAsync("/pair", null))!;
        var mine = Secure.Number();
        await SayAsync(ws, new { name = "Stranger", seal = Secure.Seal(mine) });
        await Wire.HearAsync(ws, CancellationToken.None);
        await SayAsync(ws, new { number = Convert.ToHexString(mine) });
        var ask = await shown.Task.WaitAsync(Patience);
        /* Whoever had control could press Allow on that question. */
        using (var live = (await LiveAsync(key))!)
        {
            Assert.Equal(WebSocketMessageType.Close, (await HearAsync(live)).Type);
            Assert.Equal("busy", live.CloseStatusDescription);
        }
        _host.Answer(ask.Id, null);
        Assert.Equal("no", Wire.Text(await Wire.HearAsync(ws, CancellationToken.None), "error"));
        using var after = (await LiveAsync(key))!;
        await PictureAsync(after);
        _host.Disconnect();
    }

    [Fact]
    public void The_list_of_PCs_is_written_seldom_and_a_damaged_entry_locks_nobody_out()
    {
        var file = Path.Combine(_dir, "devices.json");
        var (_, key) = _devices.Add("Desk", Rights.Everything);
        var written = File.GetLastWriteTimeUtc(file);
        var text = File.ReadAllText(file);
        Assert.NotNull(_devices.Find(key));
        Assert.NotNull(_devices.Find(key));
        Assert.Equal(text, File.ReadAllText(file));
        Assert.Equal(written, File.GetLastWriteTimeUtc(file));
        /* A hash that isn't hex is dropped when the list is read, and everybody else still gets in. */
        var all = JsonSerializer.Deserialize<List<Device>>(text)!;
        all.Add(all[0] with { Id = "BAD", KeyHash = new string('x', 64) });
        File.WriteAllText(file, JsonSerializer.Serialize(all));
        var again = new Devices(file);
        Assert.DoesNotContain(again.All, d => d.Id == "BAD");
        Assert.NotNull(again.Find(key));
        Assert.Null(again.Find(new string('x', 64)));
    }

    [Fact]
    public async Task Changing_the_number_after_the_seal_is_never_even_asked_about()
    {
        var asked = 0;
        _host.Asked += _ => asked++;
        Assert.Null((await PairAsync(honest: false)).Said);
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task Asking_again_and_again_is_stopped()
    {
        _host.Asked += a => _host.Answer(a.Id, null);
        for (var i = 0; i < 5; i++) Assert.Equal("no", Wire.Text((await PairAsync()).Said, "error"));
        Assert.Equal("wait", Wire.Text((await PairAsync()).Said, "error"));
    }

    [Fact]
    public async Task Somebody_in_between_makes_the_codes_differ_and_later_gets_no_line_at_all()
    {
        using var theirs = Identity.Load(Path.Combine(_dir, "them.bin"), Turn);
        using var l = Web.Listen();
        _ = new InTheMiddle(theirs, Port).RunAsync(l, _off.Token);
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        string? there = null;
        _host.Asked += a => { there = a.Code; _host.Answer(a.Id, null); };
        var desk = new DeskUnderTest(this);
        var lines = await desk.AddAsync("127.0.0.1:" + port);
        Assert.NotNull(there);
        Assert.DoesNotContain(there!, lines);
        Assert.Contains("\"code\"", lines);
        /* Once known, only the very same certificate will do. */
        await Assert.ThrowsAsync<System.Security.Authentication.AuthenticationException>(() => Secure.ConnectAsync("127.0.0.1", port, _me.Id, CancellationToken.None));
    }

    [Fact]
    public void A_PC_keeps_its_certificate_and_its_key_is_never_on_disk_in_the_open()
    {
        var file = Path.Combine(_dir, "me.bin");
        using (var again = Identity.Load(file, Turn)) Assert.Equal(_me.Id, again.Id);
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => new System.Security.Cryptography.X509Certificates.X509Certificate2(File.ReadAllBytes(file)).Dispose());
        File.WriteAllText(file, "damaged");
        using var fresh = Identity.Load(file, Turn);
        Assert.NotEqual(_me.Id, fresh.Id);
    }

    [Theory]
    [InlineData("office-pc", "office-pc", 7444)]
    [InlineData(" 192.168.1.20 ", "192.168.1.20", 7444)]
    [InlineData("192.168.1.20:8000", "192.168.1.20", 8000)]
    [InlineData("fe80::1", "fe80::1", 7444)]
    [InlineData("[fe80::1]:8000", "fe80::1", 8000)]
    [InlineData("a b", null, 0)]
    [InlineData("user@pc", null, 0)]
    [InlineData("pc/path", null, 0)]
    [InlineData("", null, 0)]
    public void Reads_the_address_you_type(string typed, string? host, int port)
    {
        var a = Secure.ReadAddress(typed);
        Assert.Equal(host, a?.Host);
        Assert.Equal(port, a?.Port ?? 0);
    }

    [Fact]
    public async Task PCs_find_each_other_and_nonsense_is_ignored()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        _ = Nearby.AnswerAsync(u, _me.Id, "lab <pc>", 7444, _off.Token);
        var to = (IPEndPoint)u.Client.LocalEndPoint!;
        var found = await Nearby.FindAsync(new[] { (IPAddress.Loopback, to) }, new HashSet<IPAddress>(), CancellationToken.None);
        Assert.Equal(new Found(_me.Id, "lab pc", "127.0.0.1"), Assert.Single(found));
        using var other = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await other.SendAsync("hello"u8.ToArray(), to);
        await Assert.ThrowsAsync<TimeoutException>(() => other.ReceiveAsync().WaitAsync(TimeSpan.FromMilliseconds(200)));
        foreach (var bad in new[] { "", "[]", "{\"id\":5}", "{\"id\":\"x\",\"name\":\"a\",\"port\":1}" }) Assert.Null(Nearby.Read(Encoding.UTF8.GetBytes(bad), IPAddress.Loopback));
    }

    [Fact]
    public void A_device_unused_for_a_month_is_asked_for_again()
    {
        var (_, key) = _devices.Add("Old", Rights.Everything);
        var file = Path.Combine(_dir, "devices.json");
        var old = JsonSerializer.Deserialize<List<Device>>(File.ReadAllText(file))!.Select(d => d with { LastSeen = DateTime.UtcNow.AddDays(-31) });
        File.WriteAllText(file, JsonSerializer.Serialize(old));
        Assert.Null(new Devices(file).Find(key));
        File.WriteAllText(file, "{ damaged");
        Assert.Empty(new Devices(file).All);
    }

    // ---- what a session can do -------------------------------------------------------------------

    [Fact]
    public async Task View_only_means_no_touching_at_all()
    {
        var (_, key) = _devices.Add("Phone", Rights.Look);
        using var ws = (await LiveAsync(key))!;
        await SayAsync(ws, new { t = "move", x = 0.5, y = 0.5 });
        await SayAsync(ws, new { t = "button", b = 0, down = true });
        await SayAsync(ws, new { t = "key", code = "KeyA", down = true });
        await SayAsync(ws, new { t = "text", s = "hello" });
        await PictureAsync(ws);
        await Task.Delay(200);
        Assert.Empty(_input.Did);
    }

    [Fact]
    public async Task Control_works_stops_when_you_say_and_lets_go_of_everything()
    {
        var (_, key) = _devices.Add("Phone", Rights.Everything);
        using var ws = (await LiveAsync(key))!;
        await SayAsync(ws, new { t = "move", x = 0.25, y = 2.0 });
        await SayAsync(ws, new { t = "key", code = "ShiftLeft", down = true });
        await SayAsync(ws, new { t = "key", code = "NoSuchKey", down = true });
        await UntilAsync(() => _input.Did.Contains("key ShiftLeft down"));
        Assert.DoesNotContain(_input.Did, d => d.Contains("NoSuchKey", StringComparison.Ordinal));
        /* Turned to view only on the PC in the middle of it: let go of at once, whatever the other side says next. */
        _host.ControlAllowed = false;
        Assert.Contains("key ShiftLeft up", _input.Did);
        await SayAsync(ws, new { t = "key", code = "KeyA", down = true });
        Assert.DoesNotContain("key KeyA down", _input.Did);
        _host.ControlAllowed = true;
        await SayAsync(ws, new { t = "button", b = 0, down = true });
        await UntilAsync(() => _input.Did.Contains("button 0 down"));
        /* The line drops with the button still down. */
        ws.Abort();
        await UntilAsync(() => _input.Did.Contains("button 0 up"));
    }

    [Fact]
    public async Task One_viewer_at_a_time()
    {
        var (_, key) = _devices.Add("Phone", Rights.Everything);
        using var first = (await LiveAsync(key))!;
        await PictureAsync(first);
        using var second = (await LiveAsync(key))!;
        Assert.Equal(WebSocketMessageType.Close, (await HearAsync(second)).Type);
        Assert.Equal("busy", second.CloseStatusDescription);
        Assert.Equal(WebSocketState.Open, first.State);
        _host.Disconnect();
        while ((await HearAsync(first)).Type != WebSocketMessageType.Close) { }
    }

    private static async Task<string> EndOfAsync(WebSocket ws)
    {
        while ((await HearAsync(ws)).Type != WebSocketMessageType.Close) { }
        return ws.CloseStatusDescription ?? "";
    }

    [Fact]
    public async Task Stop_keeps_that_PC_out_until_it_is_let_back_in_here()
    {
        var (_, key) = _devices.Add("Desk", Rights.Everything);
        using var first = (await LiveAsync(key))!;
        await SayAsync(first, new { t = "key", code = "KeyA", down = true });
        await UntilAsync(() => _input.Did.Contains("key KeyA down"));
        _host.Disconnect();
        /* Typed after Stop: never reaches the PC, though the line is still saying goodbye. */
        await SayAsync(first, new { t = "key", code = "KeyB", down = true });
        Assert.Equal("stopped", await EndOfAsync(first));
        await UntilAsync(() => _input.Did.Contains("key KeyA up"));
        Assert.DoesNotContain("key KeyB down", _input.Did);
        /* However it asks, and also after VeraXfer was started again: only this PC decides. */
        foreach (var how in new[] { "/live", "/live?again=1", "/live?again=0" })
            using (var again = (await OpenAsync(how, key))!) Assert.Equal("stopped", await EndOfAsync(again));
        Assert.True(new Devices(Path.Combine(_dir, "devices.json")).Find(key)!.Stopped);
        /* Another PC isn't kept out with it. */
        var (_, other) = _devices.Add("Other", Rights.Look);
        string? here = "";
        _host.ViewerChanged += (v, _) => here = v?.Name;
        using (var ws = (await LiveAsync(other))!) await PictureAsync(ws);
        _host.LetBack(_devices.All[0].Id);
        await UntilAsync(() => here == null);
        using var asked = (await LiveAsync(key))!;
        await PictureAsync(asked);
        /* Other rights: it may come back by itself, with those. */
        _host.Change(_devices.All[0].Id, Rights.Look);
        Assert.Equal("changed", await EndOfAsync(asked));
        using var back = (await OpenAsync("/live", key))!;
        await PictureAsync(back);
    }

    [Fact]
    public async Task A_line_that_went_silent_lets_go_of_the_keys_and_of_its_place()
    {
        var was = Host.Alive;
        Host.Alive = TimeSpan.FromMilliseconds(300);
        try
        {
            var (_, key) = _devices.Add("Desk", Rights.Everything);
            using var ws = (await LiveAsync(key))!;
            await SayAsync(ws, new { t = "key", code = "ControlLeft", down = true });
            await UntilAsync(() => _input.Did.Contains("key ControlLeft down"));
            /* The network is gone: nothing more is read or answered here, and nobody says goodbye. */
            await UntilAsync(() => _input.Did.Contains("key ControlLeft up"));
            /* The place is free once a picture still on its way has had its time; the window tries again until then. */
            for (var i = 0; ; i++)
            {
                using var back = (await OpenAsync("/live", key))!;
                if ((await HearAsync(back)).Type != WebSocketMessageType.Close) break;
                Assert.True(i < 50, "still busy");
                await Task.Delay(100);
            }
        }
        finally { Host.Alive = was; }
    }

    [Fact]
    public async Task A_line_too_slow_for_a_whole_picture_in_time_is_kept_while_the_window_answers()
    {
        var was = Host.Alive;
        Host.Alive = TimeSpan.FromMilliseconds(200);
        try
        {
            var (_, key) = _devices.Add("Desk", Rights.Everything);
            using var ws = (await LiveAsync(key))!;
            /* Nothing is read here for five times as long as a silent line lasts, but the window is there. */
            for (var i = 0; i < 20; i++) { await SayAsync(ws, new { t = "here" }); await Task.Delay(100); }
            await PictureAsync(ws);
            Assert.Equal(WebSocketState.Open, ws.State);
        }
        finally { Host.Alive = was; }
    }

    [Fact]
    public async Task Other_screens_are_shown_only_to_a_PC_that_may_see_them()
    {
        _screen.Monitors = new[] { new Area(0, 0, 300, 200), new Area(300, 0, 300, 200) };
        var (_, some) = _devices.Add("Some", Rights.Everything with { Screens = false });
        using (var ws = (await LiveAsync(some))!)
        {
            await SayAsync(ws, new { t = "screen", n = 1 });
            await SayAsync(ws, new { t = "key", code = "KeyA", down = true });
            await UntilAsync(() => _input.Did.Contains("key KeyA down"));
            Assert.Equal(0, _screen.Showing);
        }
        await UntilAsync(() => _input.Did.Contains("key KeyA up"));
        var (_, all) = _devices.Add("All", Rights.Everything);
        using (var ws = (await LiveAsync(all))!)
        {
            await PictureAsync(ws);
            await SayAsync(ws, new { t = "screen", n = 7 });
            await SayAsync(ws, new { t = "screen", n = 1 });
            await UntilAsync(() => _screen.Showing == 1);
            _host.Disconnect();
            await EndOfAsync(ws);
        }
        /* A list from before this right existed doesn't give it. */
        Assert.False(JsonSerializer.Deserialize<Rights>("{\"Control\":true,\"Paste\":true,\"Copy\":true,\"Files\":\"all\",\"Unwatched\":true,\"Network\":\"any\"}")!.Screens);
        /* The next one starts at the main screen. */
        using var next = (await LiveAsync(some))!;
        await PictureAsync(next);
        Assert.Equal(0, _screen.Showing);
    }

    [Fact]
    public async Task A_slow_viewer_is_never_sent_more_than_two_updates_ahead()
    {
        var (_, key) = _devices.Add("Phone", Rights.Look);
        using var ws = (await LiveAsync(key))!;
        var got = 0;
        var hear = Task.Run(async () => { while (true) { await PictureAsync(ws, shown: false); Interlocked.Increment(ref got); } });
        var x = 10;
        /* Two do come, however long this PC takes, and then no more while neither is answered. */
        for (var since = System.Diagnostics.Stopwatch.StartNew(); Volatile.Read(ref got) < 2 && since.Elapsed < Patience;) { _screen.SquareX = x++ % 100; await Task.Delay(25); }
        for (var i = 0; i < 40; i++) { _screen.SquareX = x++ % 100; await Task.Delay(25); }
        Assert.Equal(2, Volatile.Read(ref got));
        _ = hear.ContinueWith(t => t.Exception, TaskScheduler.Default);
    }

    // ---- several PCs, paste and files ------------------------------------------------------------

    [Fact]
    public async Task A_paste_is_there_before_the_keys_that_paste_it()
    {
        var (_, key) = _devices.Add("Desk", Rights.Everything);
        using var ws = (await LiveAsync(key))!;
        var text = string.Concat(Enumerable.Repeat("আমার config line\r\n", 20_000));
        await SayAsync(ws, new { t = "paste", s = text });
        await SayAsync(ws, new { t = "key", code = "KeyV", down = true });
        await UntilAsync(() => _input.Did.Contains("key KeyV down"));
        Assert.Equal(text, _clipboard.Text);
    }

    [Fact]
    public async Task Only_what_you_copy_there_yourself_comes_back()
    {
        var (_, key) = _devices.Add("Desk", Rights.Everything);
        using var ws = (await LiveAsync(key))!;
        await PictureAsync(ws);
        /* Somebody at that PC copies something: none of the viewer's business. */
        _clipboard.SetText("their secret");
        await Task.Delay(300);
        await SayAsync(ws, new { t = "key", code = "KeyC", down = true });
        await UntilAsync(() => _input.Did.Contains("key KeyC down"));
        _clipboard.SetText("yours");
        while (true)
        {
            var m = await StillAsync(ws);
            var s = Encoding.UTF8.GetString(m.Data);
            if (m.Type != WebSocketMessageType.Text || !s.Contains("copied", StringComparison.Ordinal)) continue;
            Assert.Contains("yours", s);
            break;
        }
    }

    /// <summary>Copied by somebody there while nobody was looking (a busy PC looks late): the viewer's next key doesn't make it theirs.</summary>
    [Fact]
    public async Task What_was_copied_there_before_your_key_stays_there()
    {
        var (_, key) = _devices.Add("Desk", Rights.Everything);
        using var ws = (await LiveAsync(key))!;
        await PictureAsync(ws);
        await SayAsync(ws, new { t = "pace", ms = 2000 });
        await Task.Delay(500);
        _clipboard.SetText("their secret");
        await SayAsync(ws, new { t = "key", code = "KeyA", down = true });
        await UntilAsync(() => _input.Did.Contains("key KeyA down"));
        await Task.Delay(3000);
        await SayAsync(ws, new { t = "key", code = "KeyC", down = true });
        await UntilAsync(() => _input.Did.Contains("key KeyC down"));
        _clipboard.SetText("yours");
        string s;
        do s = Encoding.UTF8.GetString((await StillAsync(ws)).Data); while (!s.Contains("\"copied\"", StringComparison.Ordinal));
        Assert.Contains("yours", s);
    }

    private static string W(string local) => Veraxfer.Remote.Files.Wire(local);
    private static string Q(string s) => Uri.EscapeDataString(s);

    [Fact]
    public async Task Files_need_control_and_go_on_without_the_screen_until_stopped_there()
    {
        Directory.CreateDirectory(Files);
        var (_, look) = _devices.Add("Looker", Rights.Look);
        var (_, key) = _devices.Add("Desk", Rights.Everything);
        var there = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        _host.ViewerChanged += (v, _) => there.Enqueue(v?.Name);
        var list = "/fs/list?path=" + Q(W(Files));
        Assert.Equal(403, (await SendAsync(Ask("GET", list, look))).Code);
        Assert.Equal(200, (await SendAsync(Ask("GET", list, key))).Code);
        /* Nobody is watching the screen, and still the bar on that PC says who is at work. */
        Assert.Contains("Desk", there.Select(x => x ?? ""));
        _host.ControlAllowed = false;
        Assert.Equal(403, (await SendAsync(Ask("GET", list, key))).Code);
        _host.ControlAllowed = true;

        /* Half of a file, then Stop on that PC: it ends there, and doesn't start again by itself. */
        var staged = W(Files) + "/.vx-test.part";
        Assert.Equal(200, (await SendAsync(Ask("POST", $"/fs/new?path={Q(staged)}&size=1000", key))).Code);
        await using (var c = await LineAsync())
        {
            await c.WriteAsync(Encoding.Latin1.GetBytes((Ask("POST", $"/fs/write?path={Q(staged)}&at=0", key) + "Content-Length: 1000\n\nhalf").ReplaceLineEndings("\r\n")));
            await Task.Delay(200);
            _host.Disconnect();
            Assert.Equal(0, await c.ReadAsync(new byte[1]).AsTask().WaitAsync(Patience));
        }
        Assert.Equal(403, (await SendAsync(Ask("GET", list, key))).Code);
        /* Until it is let back in on that PC. */
        _host.LetBack(_devices.All.Single(d => d.Name == "Desk").Id);
        Assert.Equal(200, (await SendAsync(Ask("GET", list, key))).Code);
    }

    [Fact]
    public async Task Stop_between_two_pieces_of_a_file_keeps_that_PC_out()
    {
        Directory.CreateDirectory(Files);
        var (_, key) = _devices.Add("Desk", Rights.Everything);
        string? shown = null;
        _host.ViewerChanged += (v, _) => shown = v?.Name;
        var list = "/fs/list?path=" + Q(W(Files));
        /* The bar stays for 3 seconds after a piece; on a very busy PC the answer can take that long to get here. */
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(200, (await SendAsync(Ask("GET", list, key))).Code);
            if (shown == "Desk") break;
        }
        Assert.Equal("Desk", shown);
        _host.Disconnect();
        Assert.Equal(403, (await SendAsync(Ask("GET", list, key))).Code);
    }

    [Fact]
    public async Task Only_unfinished_files_are_written_and_never_through_a_link()
    {
        Directory.CreateDirectory(Files);
        var (_, key) = _devices.Add("Desk", Rights.Everything);
        var mine = Path.Combine(Files, "mine.txt");
        await File.WriteAllTextAsync(mine, "mine");
        async Task<int> Do(string what) => (await SendAsync(Ask("POST", "/fs/" + what, key), "x")).Code;
        Assert.Equal(400, await Do($"new?path={Q(W(mine))}&size=1"));
        Assert.Equal(400, await Do($"write?path={Q(W(mine))}&at=0"));
        Assert.Equal(400, await Do($"publish?path={Q(W(mine))}&to={Q(W(mine) + "2")}"));
        Assert.Equal(400, await Do($"delete?path={Q(W(Files) + "/../me.bin")}"));
        Assert.Equal(400, await Do("delete?path=C:/x"));
        Assert.Equal(400, (await SendAsync(Ask("GET", "/fs/stat?path=" + Q("//server/share/x:y"), key))).Code);
        Assert.Equal("mine", await File.ReadAllTextAsync(mine));
        /* Into place only as what it was said to be, and only through there. */
        var part = Path.Combine(Files, ".vx-a.part");
        await File.WriteAllTextAsync(part, "real");
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("real"u8));
        Assert.Equal(400, await Do($"publish?path={Q(W(part))}&to={Q(W(mine))}"));
        Assert.Equal(422, await Do($"publish?path={Q(W(part))}&to={Q(W(mine))}&sha256={new string('0', 64)}"));
        Assert.Equal(400, await Do($"move?path={Q(W(part))}&to={Q(W(mine))}"));
        Assert.Equal("mine", await File.ReadAllTextAsync(mine));
        Assert.Contains(sha.ToLowerInvariant(), (await SendAsync(Ask("GET", "/fs/hash?path=" + Q(W(part)), key))).Text);
        /* Written only after it was started, and never beyond the size it was started with. */
        Assert.Equal(400, (await SendAsync(Ask("POST", $"/fs/write?path={Q(W(part))}&at=0", key), "fake")).Code);
        Assert.Equal(200, await Do($"new?path={Q(W(part))}&size=4&keep=1"));
        Assert.Equal(400, await Do($"new?path={Q(W(Files) + "/.vx-b.part")}&size={long.MaxValue}"));
        Assert.Equal(400, (await SendAsync(Ask("POST", $"/fs/write?path={Q(W(part))}&at=1", key), "fake")).Code);
        Assert.Equal(400, (await SendAsync(Ask("POST", $"/fs/write?path={Q(W(part))}&at={long.MaxValue}", key), "fake")).Code);
        Assert.Equal("real", await File.ReadAllTextAsync(part));
        Assert.Equal(200, (await SendAsync(Ask("POST", $"/fs/write?path={Q(W(part))}&at=0", key), "fake")).Code);
        Assert.Equal(422, await Do($"publish?path={Q(W(part))}&to={Q(W(mine))}&sha256={sha}"));
        Assert.Equal(200, (await SendAsync(Ask("POST", $"/fs/write?path={Q(W(part))}&at=0", key), "real")).Code);
        Assert.Equal(200, await Do($"publish?path={Q(W(part))}&to={Q(W(mine))}&sha256={sha}"));
        Assert.Equal("real", await File.ReadAllTextAsync(mine));
        if (OperatingSystem.IsWindows()) return;
        var elsewhere = Directory.CreateDirectory(Path.Combine(_dir, "elsewhere")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(Files, "link"), elsewhere);
        Assert.Equal(403, await Do($"new?path={Q(W(Files) + "/link/.vx-a.part")}&size=1"));
        Assert.Equal(403, await Do($"mkdir?path={Q(W(Files) + "/link/a")}"));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
        Directory.Delete(Path.Combine(Files, "link"));
    }

    // ---- what a PC may do ------------------------------------------------------------------------

    [Theory]
    [InlineData("copy", ".vx-a.part")]
    [InlineData("copy", ".VX-a.PART")]
    [InlineData("move", ".vx-a.part")]
    [InlineData("move", ".VX-a.PART")]
    public async Task An_unfinished_file_gets_no_name_around_its_check(string how, string name)
    {
        Directory.CreateDirectory(Files);
        await File.WriteAllTextAsync(Path.Combine(Files, name), "unchecked");
        var (_, key) = _devices.Add("Desk", Rights.Look with { Files = "folder", Unwatched = true });
        Assert.Equal(400, (await SendAsync(Ask("POST", $"/fs/{how}?path={Q(W(Files) + "/" + name)}&to={Q(W(Files) + "/setup.exe")}", key), "x")).Code);
        Assert.False(File.Exists(Path.Combine(Files, "setup.exe")));
    }

    [Fact]
    public async Task The_downloads_folder_means_nothing_outside_it()
    {
        Directory.CreateDirectory(Path.Combine(Files, "in"));
        await File.WriteAllTextAsync(Path.Combine(Files, "in", "a.txt"), "a");
        var secret = Path.Combine(_dir, "secret.txt");
        await File.WriteAllTextAsync(secret, "secret");
        Directory.CreateDirectory(Files + "2");
        var (d, key) = _devices.Add("Desk", Rights.Everything with { Files = "folder" });
        async Task<int> Get(string what, string path) => (await SendAsync(Ask("GET", $"/fs/{what}?at=0&path={Q(path)}", key))).Code;
        Assert.Equal(200, await Get("list", W(Files)));
        Assert.Equal(200, await Get("read", W(Files) + "/in/a.txt"));
        foreach (var path in new[] { "/", W(_dir), W(secret), W(Files) + "2" })
            foreach (var what in new[] { "list", "stat", "read", "hash" }) Assert.Equal(403, await Get(what, path));
        Assert.Equal(403, (await SendAsync(Ask("POST", $"/fs/copy?path={Q(W(secret))}&to={Q(W(Files) + "/s.txt")}", key), "x")).Code);
        Assert.Equal(403, (await SendAsync(Ask("POST", $"/fs/move?path={Q(W(Files) + "/in/a.txt")}&to={Q(W(_dir) + "/a.txt")}", key), "x")).Code);
        if (!OperatingSystem.IsWindows())
        {
            /* A link inside the folder is no way out of it, also for reading. */
            File.CreateSymbolicLink(Path.Combine(Files, "way-out.txt"), secret);
            Directory.CreateSymbolicLink(Path.Combine(Files, "way-out"), _dir);
            Assert.Equal(403, await Get("read", W(Files) + "/way-out.txt"));
            Assert.Equal(403, await Get("read", W(Files) + "/way-out/secret.txt"));
            File.Delete(Path.Combine(Files, "way-out.txt"));
            Directory.Delete(Path.Combine(Files, "way-out"));
        }
        /* Copied there, but outside the folder: not even its name goes over. */
        using var ws = (await LiveAsync(key))!;
        await SayAsync(ws, new { t = "key", code = "KeyC", down = true });
        await UntilAsync(() => _input.Did.Contains("key KeyC down"));
        _clipboard.CopyFiles(secret, Path.Combine(Files, "in", "a.txt"));
        string offer;
        do offer = Encoding.UTF8.GetString((await HearAsync(ws)).Data); while (!offer.Contains("\"t\":\"files\"", StringComparison.Ordinal));
        Assert.Contains("a.txt", offer);
        Assert.DoesNotContain("secret", offer);
        Assert.Equal("folder", d.May.Files);
    }

    [Fact]
    public async Task Each_right_is_its_own()
    {
        Directory.CreateDirectory(Files);
        var none = Rights.Everything with { Files = "none", Network = "none", Paste = false, Copy = false };
        var (d, key) = _devices.Add("Desk", none);
        using (var ws = (await LiveAsync(key))!)
        {
            await SayAsync(ws, new { t = "paste", s = "not wanted" });
            await SayAsync(ws, new { t = "key", code = "KeyC", down = true });
            await UntilAsync(() => _input.Did.Contains("key KeyC down"));
            Assert.Null(_clipboard.Text);
            _clipboard.SetText("stays here");
            for (var i = 0; i < 12; i++)
            {
                _screen.SquareX = 20 + i;
                if (await HearAsync(ws) is { Type: WebSocketMessageType.Text } m) Assert.DoesNotContain("stays here", Encoding.UTF8.GetString(m.Data));
            }
            Assert.Equal(403, (await SendAsync(Ask("GET", "/fs/list?path=" + Q(W(Files)), key))).Code);
            Assert.Equal(403, (await SendAsync(Ask("GET", "/tunnel?host=127.0.0.1&port=22", key))).Code);
            Assert.DoesNotContain("COM3", (await SendAsync(Ask("GET", "/ports", key))).Text);
            using var term = (await OpenAsync("/term?kind=console&host=COM3", key))!;
            Assert.Contains("Not allowed", (await HearAsync(term)).Type == WebSocketMessageType.Close ? term.CloseStatusDescription! : "");

            /* Changed on that PC in the middle of it: cut off, and the new choice holds from then on, also after a restart. */
            _host.Change(d.Id, none with { Files = "folder", Unwatched = false });
            while ((await HearAsync(ws)).Type != WebSocketMessageType.Close) { }
        }
        Assert.Equal("folder", Assert.Single(new Devices(Path.Combine(_dir, "devices.json")).All).May.Files);
        var list = Ask("GET", "/fs/list?path=" + Q(W(Files)), key);
        /* Only with the screen open here, as it was set. */
        await UntilAsync(() => SendAsync(list).GetAwaiter().GetResult().Code == 403);
        using (var ws = (await LiveAsync(key))!)
        {
            await PictureAsync(ws);
            Assert.Equal(200, (await SendAsync(list)).Code);
        }
        await UntilAsync(() => SendAsync(list).GetAwaiter().GetResult().Code == 403);
        Assert.Equal(Rights.Look with { Files = "none" }, (Rights.Look with { Files = "everything", Network = "x" }).Strict());
    }

    [Theory]
    [InlineData("devices", "10.1.2.3", 22, true)]
    [InlineData("devices", "192.168.0.9", 21, true)]
    [InlineData("devices", "100.64.0.1", 23, true)]
    [InlineData("devices", "fd00::1", 22, true)]
    [InlineData("devices", "10.1.2.3", 445, false)]
    [InlineData("devices", "10.1.2.3", 50000, false)]
    [InlineData("devices", "8.8.8.8", 22, false)]
    [InlineData("devices", "::ffff:8.8.8.8", 22, false)]
    [InlineData("any", "8.8.8.8", 443, true)]
    [InlineData("any", "127.0.0.1", 22, false)]
    [InlineData("any", "127.9.9.9", 22, false)]
    [InlineData("any", "::ffff:127.0.0.1", 22, false)]
    [InlineData("any", "::1", 22, false)]
    [InlineData("any", "localhost", 22, false)]
    [InlineData("any", "0.0.0.0", 22, false)]
    [InlineData("any", "169.254.169.254", 80, false)]
    [InlineData("any", "224.0.0.1", 22, false)]
    [InlineData("none", "10.1.2.3", 22, false)]
    public async Task Only_the_addresses_that_were_allowed_are_reached(string network, string host, int port, bool reached)
    {
        var (d, _) = _devices.Add("Desk", Rights.Look with { Network = network });
        var reach = new Reach();
        if (reached) Assert.NotNull(await reach.FindAsync(d, host, port, CancellationToken.None));
        else await Assert.ThrowsAsync<NotAllowedException>(() => reach.FindAsync(d, host, port, CancellationToken.None));
    }

    [Fact]
    public async Task FTP_opens_only_the_data_port_the_server_announces_once()
    {
        var (d, _) = _devices.Add("Desk", Rights.Look with { Network = "devices" });
        var (other, _) = _devices.Add("Other", Rights.Look with { Network = "devices" });
        var reach = new Reach();
        var server = IPAddress.Parse("10.1.2.3");
        Task Refused(Device who, string host, int port) => Assert.ThrowsAsync<NotAllowedException>(() => reach.FindAsync(who, host, port, CancellationToken.None));
        Assert.Null(reach.Ftp(d, server, 22));
        using (var ftp = reach.Ftp(d, server, 21)!)
        {
            /* Signed in to FTP is no way to the rest of that PC. */
            await Refused(d, "10.1.2.3", 3389);
            await Refused(d, "10.1.2.3", 50000);
            ftp.Heard("220 Hello\r\n227 Entering Passive Mode (10,1,2,3,195,"u8);
            ftp.Heard("80).\r\n"u8);
            foreach (var (who, host, port) in new[] { (d, "10.1.2.4", 50000), (d, "10.1.2.3", 3389), (other, "10.1.2.3", 50000) }) await Refused(who, host, port);
            Assert.NotNull(await reach.FindAsync(d, "10.1.2.3", 50000, CancellationToken.None));
            await Refused(d, "10.1.2.3", 50000);
            ftp.Heard("229 Entering Extended Passive Mode (|||50001|)\r\n"u8);
            Assert.NotNull(await reach.FindAsync(d, "10.1.2.3", 50001, CancellationToken.None));
            ftp.Heard("229 Entering Extended Passive Mode (|||50002|)\r\n"u8);
        }
        await Refused(d, "10.1.2.3", 50002);
        foreach (var bad in new[] { "227 Entering Passive Mode (10,1,2,3,0,21)", "227 (1,2,3,4,256,1)", "229 (|||99999|)", "229 (||50000|)", "200 (|||50000|)" }) Assert.Null(Reach.FtpWatch.DataPort(bad));
        /* Over FTPS the announcements can't be read: any port from 1024 on that server, only while signed in. */
        using (reach.Ftp(d, server, 990)) Assert.NotNull(await reach.FindAsync(d, "10.1.2.3", 50000, CancellationToken.None));
        await Refused(d, "10.1.2.3", 50000);
    }

    [Fact]
    public async Task A_tunnel_to_an_FTP_server_opens_nothing_else_there()
    {
        var ftp = new TcpListener(IPAddress.Loopback, 0);
        ftp.Start();
        try
        {
            var port = ((IPEndPoint)ftp.LocalEndpoint).Port;
            var reach = new Reach(ownToo: true);
            var (d, _) = _devices.Add("Desk", Rights.Look with { Network = "devices" });
            /* As the Host does it: what the server says goes past the watch. */
            using var watch = reach.Ftp(d, IPAddress.Loopback, 21)!;
            var accepted = ftp.AcceptTcpClientAsync();
            using var c = new TcpClient();
            await c.ConnectAsync(IPAddress.Loopback, port);
            using var far = await accepted;
            using var near = new MemoryStream();
            var join = Wire.JoinAsync(near, far.GetStream(), CancellationToken.None, watch.Heard);
            await c.GetStream().WriteAsync("220 FTP\r\n227 Entering Passive Mode (127,0,0,1,195,80)\r\n"u8.ToArray());
            c.Client.Shutdown(SocketShutdown.Send);
            await join.WaitAsync(TimeSpan.FromSeconds(40));
            await Assert.ThrowsAsync<NotAllowedException>(() => reach.FindAsync(d, "127.0.0.1", 3389, CancellationToken.None));
            Assert.NotNull(await reach.FindAsync(d, "127.0.0.1", 50000, CancellationToken.None));
        }
        finally { ftp.Stop(); }
    }

    [Theory]
    [InlineData("192.168.1.5", "192.168.1.2", true)]
    [InlineData("10.8.0.3", "192.168.1.2", true)]
    [InlineData("::ffff:192.168.1.5", "::ffff:192.168.1.2", true)]
    [InlineData("8.8.8.8", "192.168.1.2", false)]
    [InlineData("::ffff:8.8.8.8", "::ffff:192.168.1.2", false)]
    [InlineData("2001:db8::1", "fd00::2", false)]
    [InlineData("135.1.1.1", "135.2.2.2", true)]
    [InlineData("fd00::5", "2001:db8::2", true)]
    [InlineData("fe80::5", "2001:db8::2", true)]
    [InlineData("2001:db8::1", "2001:db8::2", false)]
    public void Nobody_from_the_internet_gets_an_answer(string from, string to, bool answered) => Assert.Equal(answered, Reach.MayKnock(IPAddress.Parse(from), IPAddress.Parse(to), Array.Empty<(IPAddress, int)>()));

    [Theory]
    [InlineData("2001:db8::1", true)]
    [InlineData("2001:db8::ffff:1", true)]
    [InlineData("2001:db8:0:1::1", false)]
    [InlineData("2a00:1450::1", false)]
    public void A_global_IPv6_address_gets_in_only_from_this_PCs_own_network(string from, bool answered) =>
        Assert.Equal(answered, Reach.MayKnock(IPAddress.Parse(from), IPAddress.Parse("2001:db8::2"), new[] { (IPAddress.Parse("2001:db8::2"), 64) }));

    [Theory]
    [InlineData("-1", false)]
    [InlineData("+1", false)]
    [InlineData(" 1 2", false)]
    [InlineData("0x10", false)]
    [InlineData("99999999999999999999", false)]
    [InlineData("1,000", false)]
    [InlineData("12", true)]
    public async Task A_length_is_a_plain_number_or_the_request_is_refused(string length, bool read)
    {
        using var wire = new MemoryStream(Encoding.ASCII.GetBytes($"POST /x HTTP/1.1\r\nContent-Length: {length}\r\n\r\n"));
        Assert.Equal(read, await Web.ReadAsync(wire, CancellationToken.None) != null);
    }

    [Fact]
    public void Remote_control_is_offered_on_one_network_first_and_on_all_only_last()
    {
        var all = RemoteLink.Networks();
        Assert.Equal("all", all[^1].Address);
        Assert.Equal(1, all.Count(n => n.Address == "all"));
        Assert.Equal("screen, control, clipboard, downloads folder", RemoteRights.Usual.InWords);
    }

    [Theory]
    [InlineData("capture.pcap", true)]
    [InlineData("বাংলা.pdf", true)]
    [InlineData(".vx-1.part", true)]
    [InlineData("com10.txt", true)]
    [InlineData("a:b", false)]
    [InlineData("a.", false)]
    [InlineData("a ", false)]
    [InlineData("..", false)]
    [InlineData("NUL.txt", false)]
    [InlineData("com1.txt", false)]
    [InlineData("a*", false)]
    public void Names_Windows_would_change_or_misread_are_refused(string name, bool fits) => Assert.Equal(fits, Veraxfer.Remote.Files.IsName(name));

    [Theory]
    [InlineData("NUL.txt", "_NUL.txt")]
    [InlineData("a<b>:c?.txt", "abc.txt")]
    [InlineData("/etc/passwd", "passwd")]
    [InlineData("...", "file")]
    [InlineData("photo\u202egpj.exe", "photogpj.exe")]
    [InlineData("বাংলা.pdf", "বাংলা.pdf")]
    public void File_names_are_only_ever_names(string sent, string kept) => Assert.Equal(kept, Arrivals.CleanName(sent));

    /// <summary>The window's program, with this test's PC as the one it controls.</summary>
    private sealed class DeskUnderTest
    {
        private static readonly HttpClient Http = new();
        private readonly Uri _at;
        public Pcs Pcs { get; }
        public string Word { get; }
        public List<string> Told { get; } = new();
        public string Address => _at.ToString();
        public Desk Desk { get; }
        public string Own => _at.GetLeftPart(UriPartial.Authority);

        public DeskUnderTest(RemoteControlTests t, params Found[] nearby)
        {
            Pcs = new Pcs(Path.Combine(t._dir, "pcs.bin"), Turn);
            Desk = new Desk(Pcs, Path.Combine(t._dir, "dropped"), t._terminals, _ => Task.FromResult<IReadOnlyList<Found>>(nearby), x => { lock (Told) Told.Add(JsonSerializer.Serialize(x)); });
            _at = new Uri(Desk.Start(Web.Listen(), t._off.Token));
            Word = _at.Fragment[1..];
        }

        public async Task<(int Code, string Text)> Api(string path, HttpContent body, string? word, string? origin = null)
        {
            using var m = new HttpRequestMessage(HttpMethod.Post, new Uri(_at, "/api/" + path)) { Content = body };
            if (word != null) m.Headers.Add("X-Desk", word);
            if (origin != "") m.Headers.Add("Origin", origin ?? Own);
            using var a = await Http.SendAsync(m);
            return ((int)a.StatusCode, await a.Content.ReadAsStringAsync());
        }

        public async Task<string> AskAsync(string path, object body) => (await Api(path, new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)), Word)).Text;
        public Task<string> AddAsync(string address) => AskAsync("add", new { address });

        public async Task<ClientWebSocket> OpenAsync(string path, string? word = null, string? origin = null)
        {
            var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Origin", origin ?? Own);
            ws.Options.AddSubProtocol("vxr");
            ws.Options.AddSubProtocol(word ?? Word);
            await ws.ConnectAsync(new Uri(Own.Replace("http", "ws", StringComparison.Ordinal) + path), CancellationToken.None);
            return ws;
        }
    }

    [Fact]
    public async Task The_window_for_several_PCs_works_with_a_real_PC_and_nobody_else_can_use_it()
    {
        var desk = new DeskUnderTest(this, new Found(_me.Id, "lab", "127.0.0.1:" + Port));
        /* Other programs and websites on this PC. */
        Assert.Equal(403, (await desk.Api("pcs", new StringContent("{}"), null)).Code);
        Assert.Equal(403, (await desk.Api("pcs", new StringContent("{}"), new string('A', desk.Word.Length))).Code);
        Assert.Equal(403, (await desk.Api("pcs", new StringContent("{}"), desk.Word, "https://evil.example")).Code);
        await Assert.ThrowsAsync<WebSocketException>(() => desk.OpenAsync("/term?pc=here&kind=ssh&host=a&user=b", new string('A', desk.Word.Length)));
        await Assert.ThrowsAsync<WebSocketException>(() => desk.OpenAsync("/term?pc=here&kind=ssh&host=a&user=b", null, "https://evil.example"));
        Assert.Empty(_started);

        string? there = null;
        _host.Asked += a => { there = a.Code; _host.Answer(a.Id, Rights.Everything); };
        Assert.Contains("lab", await desk.AskAsync("nearby", new { }));
        var added = await desk.AddAsync("127.0.0.1:" + Port);
        Assert.Contains($"{{\"code\":\"{there}\"}}", added);
        var pc = Assert.Single(desk.Pcs.All);
        Assert.Equal(_me.Id, pc.Id);
        Assert.DoesNotContain(pc.Key, added);
        Assert.DoesNotContain(pc.Key, Encoding.Latin1.GetString(await File.ReadAllBytesAsync(Path.Combine(_dir, "pcs.bin"))));
        Assert.Equal(pc, Assert.Single(new Pcs(Path.Combine(_dir, "pcs.bin"), Turn).All));

        /* It has another address today: found again by its certificate. */
        desk.Pcs.Set(pc with { Address = "127.0.0.1:1" });
        using var ws = await desk.OpenAsync("/live?pc=" + pc.Id);
        await PictureAsync(ws);
        Assert.Equal(pc.Address, desk.Pcs.Find(pc.Id)!.Address);

        /* What you copy there is offered by its place there; asking for it is passed on to VeraXfer. */
        Directory.CreateDirectory(Files);
        var capture = Path.Combine(Files, "capture.pcap");
        await File.WriteAllTextAsync(capture, "x");
        await SayAsync(ws, new { t = "key", code = "KeyC", down = true });
        await UntilAsync(() => _input.Did.Contains("key KeyC down"));
        _clipboard.CopyFiles(capture, Files);
        string offer;
        do offer = Encoding.UTF8.GetString((await HearAsync(ws)).Data); while (!offer.Contains("\"files\"", StringComparison.Ordinal));
        Assert.Contains("capture.pcap", offer);
        Assert.Contains("\"folder\":true", offer);
        await desk.AskAsync("do", new { what = "fetch", pcs = new[] { pc.Id, new string('0', 64) }, paths = new[] { W(capture) } });
        lock (desk.Told) Assert.Contains("\"what\":\"fetch\"", desk.Told[^1]);
        lock (desk.Told) Assert.DoesNotContain(new string('0', 64), desk.Told[^1]);
        /* Only what was dropped on this window can be called dropped. */
        Assert.Contains("there any more", await desk.AskAsync("do", new { what = "dropped", pcs = new[] { pc.Id }, paths = new[] { Path.Combine(_dir, "pcs.bin") } }));
        var taken = JsonDocument.Parse((await desk.Api("drop?name=" + Q("../a b.txt"), new StringContent("hello"), desk.Word)).Text).RootElement.GetProperty("path").GetString()!;
        Assert.Equal("a b.txt", Path.GetFileName(taken));
        Assert.Equal("hello", await File.ReadAllTextAsync(taken));
        Assert.Contains("ok", await desk.AskAsync("do", new { what = "dropped", pcs = new[] { pc.Id }, paths = new[] { taken } }));
        Assert.Contains("COM3", await desk.AskAsync("ports", new { pc = pc.Id }));

        /* Forgotten over there: the window says so and drops the key. */
        _host.Forget(_devices.All[0].Id);
        using var after = await desk.OpenAsync("/live?pc=" + pc.Id);
        Assert.Equal(WebSocketMessageType.Close, (await HearAsync(after)).Type);
        Assert.Equal("again", after.CloseStatusDescription);
        Assert.Empty(desk.Pcs.All);
    }

    // ---- routers and switches --------------------------------------------------------------------

    private static Target? Read(string query) => Target.Read(new Request("GET", "/term", query, new Dictionary<string, string>(), 0, Stream.Null, Array.Empty<byte>()));

    [Theory]
    [InlineData("kind=ssh&host=10.0.0.1&user=admin", true)]
    [InlineData("kind=ssh&host=2001:db8::1&user=admin", true)]
    [InlineData("kind=telnet&host=sar-1.lab&port=2001", true)]
    [InlineData("kind=console&host=COM12&speed=9600", true)]
    [InlineData("kind=ssh&host=-oProxyCommand%3Dcalc&user=admin", false)]
    [InlineData("kind=ssh&host=10.0.0.1&user=-oProxyCommand%3Dcalc", false)]
    [InlineData("kind=ssh&host=a%20b&user=admin", false)]
    [InlineData("kind=ssh&host=a%0Ab&user=admin", false)]
    [InlineData("kind=ssh&host=a&user=x%22%20-oProxyCommand%3Dcalc", false)]
    [InlineData("kind=ssh&host=a&user=admin&port=0", false)]
    [InlineData("kind=ssh&host=a&user=admin&port=-1", false)]
    [InlineData("kind=console&host=..%5Cpipe%5Cx", false)]
    [InlineData("kind=calc&host=a&user=b", false)]
    public void Only_plain_names_reach_a_command_line(string query, bool fits) => Assert.Equal(fits, Read(query) != null);

    [Fact]
    public void Old_encryption_only_when_asked_and_the_address_is_never_an_option()
    {
        var plain = Read("kind=ssh&host=10.0.0.1&user=admin")!.Arguments();
        Assert.Equal(new[] { "--", "10.0.0.1" }, plain.TakeLast(2));
        /* A checked address is what is connected to, and the name you typed is what its key is kept under. */
        Assert.Equal(new[] { "HostKeyAlias=sar-1", "-e", "none", "-t", "--", "10.0.0.9" }, (Read("kind=ssh&host=sar-1&user=admin")! with { Address = "10.0.0.9" }).Arguments().TakeLast(6));
        Assert.DoesNotContain(plain, a => a.Contains("sha1", StringComparison.Ordinal));
        Assert.Contains(Read("kind=ssh&host=10.0.0.1&user=admin&old=1")!.Arguments(), a => a.Contains("group14-sha1", StringComparison.Ordinal));
        /* Nothing of that PC's own signs in: no config file, no keys, no agent. */
        Assert.Equal(new[] { "-F", "none" }, plain.Take(2));
        foreach (var o in new[] { "IdentitiesOnly=yes", "IdentityAgent=none", "IdentityFile=none", "PubkeyAuthentication=no" }) Assert.Contains(o, plain);
        Assert.All(plain, a => Assert.DoesNotContain('"', a));
    }

    /// <summary>A router that speaks telnet: it asks what telnets ask, echoes, and doubles the byte that needs it.</summary>
    private static async Task<(int Port, System.Collections.Concurrent.ConcurrentQueue<byte> Got)> RouterAsync(CancellationToken ct)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var got = new System.Collections.Concurrent.ConcurrentQueue<byte>();
        _ = Web.ServeAsync(l, async (s, c) =>
        {
            /* WILL echo, WILL go-ahead, DO type, DO size, DO linemode, WILL status, then a prompt with byte 255 and a bare return in it. */
            await s.WriteAsync(new byte[] { 255, 251, 1, 255, 251, 3, 255, 253, 24, 255, 253, 31, 255, 253, 34, 255, 251, 5 }, c);
            await s.WriteAsync("A:sar-1# "u8.ToArray().Concat(new byte[] { 255, 255, 13, 0 }).ToArray(), c);
            var b = new byte[1000];
            while (await s.ReadAsync(b, c) is var n and > 0) foreach (var x in b[..n]) got.Enqueue(x);
        }, ct);
        await Task.Yield();
        return (((IPEndPoint)l.LocalEndpoint).Port, got);
    }

    [Fact]
    public async Task A_router_is_reached_through_the_PC_only_while_you_control_it()
    {
        var (port, got) = await RouterAsync(_off.Token);
        var (_, key) = _devices.Add("Desk", Rights.Everything);
        var path = $"/term?kind=telnet&host=127.0.0.1&port={port}&cols=100&rows=40";
        using (var early = (await OpenAsync(path, key))!)
        {
            Assert.Equal(WebSocketMessageType.Close, (await HearAsync(early)).Type);
            Assert.Contains("Connect to its screen first", early.CloseStatusDescription);
        }
        using var live = (await LiveAsync(key))!;
        await PictureAsync(live);
        var opened = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _host.TerminalOpened += (router, from) => opened.Enqueue($"{router} for {from}");
        using var term = (await OpenAsync(path, key))!;
        var shown = new List<byte>();
        while (shown.Count < 11) shown.AddRange((await HearAsync(term, false)).Data);
        Assert.Equal("A:sar-1# "u8.ToArray().Concat(new byte[] { 255, 13 }), shown);
        await term.SendAsync(new byte[] { (byte)'l', (byte)'s', 13, 255 }, WebSocketMessageType.Binary, true, CancellationToken.None);
        await UntilAsync(() => got.Contains((byte)'s') && got.TakeLast(2).All(x => x == 255));
        /* What it agreed to: echo and go-ahead yes, type and size yes (100 by 40), line mode and status no. */
        var said = Convert.ToHexString(got.ToArray());
        foreach (var part in new[] { "FFFD01", "FFFD03", "FFFB18", "FFFB1F", "FFFA1F00640028FFF0", "FFFC22", "FFFE05", "6C730D0AFFFF" }) Assert.Contains(part, said);

        /* The PC itself says what was opened through it, and for whom. */
        Assert.Equal("127.0.0.1 for Desk", Assert.Single(opened));

        /* Taken away in the middle of it: nothing more gets through, either way. */
        var before = got.Count;
        _host.ControlAllowed = false;
        while ((await HearAsync(term, false)).Type != WebSocketMessageType.Close) { }
        Assert.Equal("Ended on that PC.", term.CloseStatusDescription);
        try { await term.SendAsync("reboot\r"u8.ToArray(), WebSocketMessageType.Binary, true, CancellationToken.None); } catch (Exception ex) when (ex is WebSocketException or InvalidOperationException) { }
        await Task.Delay(200);
        Assert.Equal(before, got.Count);
        _host.ControlAllowed = true;
        _host.Disconnect();
    }

    [Fact]
    public async Task Says_why_a_router_cannot_be_opened()
    {
        var desk = new DeskUnderTest(this);
        async Task<string> Why(string query) { using var ws = await desk.OpenAsync("/term?pc=here&" + query); while ((await HearAsync(ws, false)).Type != WebSocketMessageType.Close) { } return ws.CloseStatusDescription ?? ""; }
        Assert.Contains("doesn't answer on port 1", await Why("kind=telnet&host=127.0.0.1&port=1"));
        Assert.Contains("COM9 isn't there", await Why("kind=console&host=COM9"));
        Assert.Contains("Check the address", await Why("kind=ssh&host=-x&user=a"));
        Assert.Equal("", await Why("kind=ssh&host=a&user=a"));
        Assert.Equal("a", Assert.Single(_started)[^1]);
    }

    [Fact]
    public void Routers_are_remembered_without_passwords()
    {
        var file = Path.Combine(_dir, "pcs.bin");
        var r = new Router("here", "ssh", "10.0.0.1", 22, "admin", false, 115200);
        var pcs = new Pcs(file, Turn);
        pcs.Set(r, true);
        pcs.Set(r with { Host = "10.0.0.2" }, true);
        pcs.Set(r with { Old = true }, true);
        Assert.Equal(new[] { "10.0.0.1", "10.0.0.2" }, new Pcs(file, Turn).Routers.Select(x => x.Host));
        pcs.Set(r, false);
        Assert.Equal("10.0.0.2", Assert.Single(new Pcs(file, Turn).Routers).Host);
    }

    [Fact]
    public async Task A_real_Windows_console_program_runs_in_a_terminal()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var t = new ProgramTerminal(Path.Combine(Environment.SystemDirectory, "cmd.exe"), new[] { "/q" }, 80, 24);
        var seen = new StringBuilder();
        var b = new byte[4096];
        async Task Until(string words) { while (!seen.ToString().Contains(words, StringComparison.Ordinal)) { var n = await t.ReadAsync(b, CancellationToken.None).AsTask().WaitAsync(Patience); Assert.True(n > 0, seen.ToString()); seen.Append(Encoding.UTF8.GetString(b, 0, n)); } }
        await Until(">");
        await t.WriteAsync("set /a 6*7000\r"u8.ToArray(), CancellationToken.None);
        await Until("42000");
        t.Resize(120, 40);
        await t.WriteAsync("exit 3\r"u8.ToArray(), CancellationToken.None);
        while (await t.ReadAsync(b, CancellationToken.None).AsTask().WaitAsync(Patience) > 0) { }
        Assert.Equal(3, t.ExitCode);
    }

    [Fact]
    public void Windows_keeps_secrets_for_this_user()
    {
        if (!OperatingSystem.IsWindows()) return;
        var kept = ForThisUser.Change("secret"u8.ToArray(), true);
        Assert.DoesNotContain("secret", Encoding.Latin1.GetString(kept));
        Assert.Equal("secret"u8.ToArray(), ForThisUser.Change(kept, false));
        Assert.NotNull(SerialTerminal.Ports());
    }

    // ---- one transfer engine ----------------------------------------------------------------------

    /// <summary>VeraXfer itself on one side, a real PC program on the other, and everything in between.</summary>
    private sealed class Both : IDisposable
    {
        public JobManager Manager { get; }
        public RemoteLink Link { get; } = new();
        public RemoteGateway Gateway { get; }
        public RemoteTransfers Transfers { get; }
        public DeskUnderTest Desk { get; }
        public string Pc { get; }
        public string Here { get; }

        public Both(RemoteControlTests t)
        {
            Desk = new DeskUnderTest(t, new Found(t._me.Id, "lab", "127.0.0.1:" + t.Port));
            var (_, key) = t._devices.Add("Desk", Rights.Everything);
            Pc = t._me.Id;
            Desk.Pcs.Set(new Pc(Pc, "lab", "127.0.0.1:" + t.Port, key, W(t.Files)));
            Here = Directory.CreateDirectory(Path.Combine(t._dir, "here")).FullName;
            Directory.CreateDirectory(t.Files);
            Gateway = new RemoteGateway(Link, () => Link.Take(JsonSerializer.Serialize(new { t = "desk", address = Desk.Address })));
            Manager = new JobManager(new Settings { DefaultFolder = Here });
            Manager.TargetFactory = p => new RemotePcTarget(p, Gateway) { UploadLimiter = Manager.UploadLimiter };
            Transfers = new RemoteTransfers(Manager, Link, Path.Combine(t._dir, "dropped"));
            Link.Take(JsonSerializer.Serialize(new { t = "pcs", pcs = new[] { new { id = Pc, name = "lab", home = W(t.Files) } } }));
        }

        public RemoteWant Want(string what, params string[] paths) => new(what, "", new[] { Pc }, Array.Empty<RemoteRouter>(), paths);
        public void Dispose()
        {
            Transfers.Dispose();
            Manager.Dispose();
            Link.Dispose();
            /* A job says it is done just before it writes that down: wait for the job itself, not for the word. */
            Assert.True(Task.WaitAll(Manager.Jobs.Select(j => j.Running).OfType<Task>().ToArray(), TimeSpan.FromSeconds(30)));
        }
    }

    private static byte[] Noise(int size) => System.Security.Cryptography.RandomNumberGenerator.GetBytes(size);

    private static async Task EndAsync(TransferJob j)
    {
        for (var i = 0; i < 1500 && j.State is JobState.Queued or JobState.Running or JobState.Delivering; i++) await Task.Delay(20);
        Assert.True(j.State == JobState.Completed, $"{j.State}: {j.Error} {string.Join("; ", j.Deliveries.Select(d => d.Message))}");
    }

    [Fact]
    public async Task A_PC_is_a_server_and_a_large_file_pauses_and_goes_on_where_it_was()
    {
        using var v = new Both(this);
        var server = Assert.Single(v.Manager.Settings.Destinations);
        Assert.Equal(("lab", DeliveryProtocol.RemotePc), (server.Name, server.Protocol));

        var big = Noise(80_000_000);
        var file = Path.Combine(v.Here, "capture.pcap");
        await File.WriteAllBytesAsync(file, big);
        v.Manager.UploadLimiter.LimitMbps = 400;
        await v.Transfers.DoAsync(v.Want("dropped", file));
        var job = Assert.Single(v.Manager.Jobs);
        await UntilAsync(() => job.Deliveries[0].BytesSent >= 16 << 20);
        v.Manager.Pause(job);
        await UntilAsync(() => job.State == JobState.Paused);
        var sent = UploadRecordOf(job);
        Assert.True(sent > 0);
        Assert.False(File.Exists(Path.Combine(Files, "capture.pcap")));
        Assert.Contains("paused", JsonSerializer.Serialize(RemoteTransfers.Rows(v.Manager.Jobs)));
        v.Manager.UploadLimiter.LimitMbps = null;
        v.Manager.Resume(job);
        await EndAsync(job);
        Assert.Contains("Sent and checked", JsonSerializer.Serialize(RemoteTransfers.Rows(v.Manager.Jobs)));
        Assert.Equal(RemoteCheckLevel.Verified, job.Deliveries[0].Check);
        Assert.Equal(big, await File.ReadAllBytesAsync(Path.Combine(Files, "capture.pcap")));
        Assert.Empty(Directory.GetFiles(Files, ".vx-*"));

        /* The same again: nothing to send. Another one of that name: the old one is kept beside it. */
        await v.Transfers.DoAsync(v.Want("dropped", file));
        await EndAsync(v.Manager.Jobs[^1]);
        Assert.True(v.Manager.Jobs[^1].Deliveries[0].Skipped);
        await File.WriteAllTextAsync(file, "new");
        await v.Transfers.DoAsync(v.Want("dropped", file));
        await EndAsync(v.Manager.Jobs[^1]);
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(Files, "capture.pcap")));
        Assert.Single(Directory.GetFiles(Files, "capture.pcap.bak-*"));
    }

    private static int UploadRecordOf(TransferJob j) =>
        UploadRecord.LoadOrNew(UploadRecord.KeyFor(j.LocalSha256!, j.Deliveries[0].Destination.Name, j.Deliveries[0].RemotePath!), 80_000_000, 16 << 20).Done.Count;

    [Fact]
    public async Task Folders_go_there_and_come_back_whole()
    {
        using var v = new Both(this);
        var logs = Directory.CreateDirectory(Path.Combine(v.Here, "logs", "deep", "empty")).Parent!.Parent!.FullName;
        await File.WriteAllTextAsync(Path.Combine(logs, "a.txt"), "a");
        await File.WriteAllBytesAsync(Path.Combine(logs, "deep", "nothing.bin"), Array.Empty<byte>());
        await v.Transfers.DoAsync(v.Want("dropped", logs));
        foreach (var j in v.Manager.Jobs) await EndAsync(j);
        Assert.Equal("a", await File.ReadAllTextAsync(Path.Combine(Files, "logs", "a.txt")));
        Assert.Equal(0, new FileInfo(Path.Combine(Files, "logs", "deep", "nothing.bin")).Length);
        Assert.True(Directory.Exists(Path.Combine(Files, "logs", "deep", "empty")));

        var big = Noise(5_000_000);
        await File.WriteAllBytesAsync(Path.Combine(Files, "logs", "big.bin"), big);
        var before = v.Manager.Jobs.Count;
        await v.Transfers.DoAsync(v.Want("fetch", W(Path.Combine(Files, "logs")), W(Path.Combine(Files, "logs", "big.bin"))));
        Assert.Equal(before + 4, v.Manager.Jobs.Count);
        foreach (var j in v.Manager.Jobs) await EndAsync(j);
        Assert.Equal(big, await File.ReadAllBytesAsync(Path.Combine(v.Here, "big.bin")));
        Assert.Equal(big, await File.ReadAllBytesAsync(Path.Combine(v.Here, "logs (1)", "big.bin")));
    }

    /// <summary>
    /// Closing a connection with something still unread makes the system throw away what is on its way to the other side.
    /// That once cost downloads their last bytes, now and then. So: many, at once, and one that is refused half-way.
    /// </summary>
    [Fact]
    public async Task The_last_bytes_always_arrive()
    {
        using var v = new Both(this);
        var bytes = Noise(700_001);
        await File.WriteAllBytesAsync(Path.Combine(Files, "a.bin"), bytes);
        var pc = v.Manager.Settings.Destinations[0];
        await Parallel.ForEachAsync(Enumerable.Range(0, 400), new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (i, _) =>
        {
            await using var t = v.Manager.TargetFactory!(pc);
            var to = Path.Combine(v.Here, $"{i}.bin");
            await t.DownloadAsync(W(Files) + "/a.bin", to, null, CancellationToken.None);
            Assert.Equal(bytes.Length, new FileInfo(to).Length);
            File.Delete(to);
        });
        /* The reason for a refusal arrives too, although most of the file was never read there. */
        for (var i = 0; i < 20; i++)
        {
            var (code, text) = await v.Desk.Api($"../pc/{v.Pc}/fs/write?path={Q(W(Files) + "/a.bin")}&at=0", new ByteArrayContent(new byte[3_000_000]), v.Desk.Word, "");
            Assert.Equal(400, code);
            Assert.Contains("unfinished files", text);
        }
    }

    [Fact]
    public async Task A_dropped_file_is_deleted_here_once_it_is_there()
    {
        using var v = new Both(this);
        var copy = JsonDocument.Parse((await v.Desk.Api("drop?name=photo.jpg", new StringContent("picture"), v.Desk.Word)).Text).RootElement.GetProperty("path").GetString()!;
        await v.Transfers.DoAsync(v.Want("dropped", copy));
        await EndAsync(v.Manager.Jobs[0]);
        Assert.Equal("picture", await File.ReadAllTextAsync(Path.Combine(Files, "photo.jpg")));
        await UntilAsync(() => !Directory.Exists(Path.GetDirectoryName(copy)));
    }

    [Fact]
    public async Task Explorer_can_walk_a_PC_and_a_removed_PC_takes_its_servers_along()
    {
        using var v = new Both(this);
        var pc = v.Manager.Settings.Destinations[0];
        await using (var t = v.Manager.TargetFactory!(pc))
        {
            Assert.True((await t.PreflightAsync(0, CancellationToken.None)).FreeBytes > 0);
            await t.CreateFolderAsync(W(Files) + "/new", CancellationToken.None);
            var e = Assert.Single(await t.ListAsync(W(Files), CancellationToken.None));
            Assert.Equal(("new", true, W(Files) + "/new"), (e.Name, e.IsDirectory, e.FullPath));
            /* Explorer's rename and delete, for files and folders that are there already. */
            Assert.Equal(W(Files) + "/newer", await RemoteFiles.RenameAsync(t, e, "newer", CancellationToken.None));
            await File.WriteAllTextAsync(Path.Combine(Files, "old.txt"), "old");
            await RemoteFiles.RenameAsync(t, (await t.ListAsync(W(Files), CancellationToken.None)).Single(x => x.Name == "old.txt"), "kept.txt", CancellationToken.None);
            Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(Files, "kept.txt")));
            await RemoteFiles.MoveAsideAsync(t, W(Files), (await t.ListAsync(W(Files), CancellationToken.None)).Where(x => x.Name == "kept.txt").ToList(), DateTime.UtcNow, CancellationToken.None);
            Assert.False(File.Exists(Path.Combine(Files, "kept.txt")));
            await t.DeleteEmptyFolderAsync(W(Files) + "/newer", CancellationToken.None);
            Assert.NotNull(await t.ListAsync("/", CancellationToken.None));
            await Assert.ThrowsAsync<FileNotFoundException>(() => t.ListAsync(W(Files) + "/gone", CancellationToken.None));
        }
        var router = v.Transfers.RouterServer(new RemoteRouter(v.Pc, "lab", "10.0.0.1", 22, "admin", "sftp", false, "cf3:/"));
        Assert.Equal(("10.0.0.1 via lab", v.Pc, "cf3:/"), (router.Name, router.ViaPc, router.RemoteFolder));
        Assert.Contains("behind lab", router.KeyHost);
        Assert.Equal(router, v.Transfers.RouterServer(new RemoteRouter(v.Pc, "lab", "10.0.0.1", 22, "admin", "sftp", false, "cf3:/")));
        Assert.Equal(v.Pc, JobManager.WithFolder(router, "/x").ViaPc);
        v.Transfers.KeepServers(Array.Empty<RemotePc>());
        Assert.Empty(v.Manager.Settings.Destinations);
    }

    [Fact]
    public async Task The_way_to_a_router_needs_the_word_and_comes_out_at_that_PC()
    {
        using var v = new Both(this);
        var route = v.Gateway.RouteFor(new DestinationProfile { ViaPc = v.Pc, ViaPcName = "lab", Host = "x" })!;
        Assert.Null(v.Gateway.RouteFor(new DestinationProfile { Host = "x" }));
        var (port, got) = await RouterAsync(_off.Token);
        async Task<(string Answer, NetworkStream Line)> Connect(string user, string word, string to)
        {
            var c = new TcpClient();
            await c.ConnectAsync(route.Host, route.Port);
            /* As SSH.NET asks; FluentFTP says HTTP/1.1 and adds two more lines. */
            await c.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {to} HTTP/1.0\r\nProxy-Authorization: Basic {Convert.ToBase64String(Encoding.ASCII.GetBytes(user + ":" + word))}\r\n\r\n"));
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await c.GetStream().ReadAsync(one) > 0) head.Append((char)one[0]);
            return (head.ToString(), c.GetStream());
        }
        Assert.StartsWith("HTTP/1.1 407", (await Connect(route.User, new string('A', route.Password.Length), "127.0.0.1:" + port)).Answer);
        Assert.StartsWith("HTTP/1.1 403", (await Connect(new string('0', 64), route.Password, "127.0.0.1:" + port)).Answer);
        Assert.StartsWith("HTTP/1.1 502", (await Connect(route.User, route.Password, "127.0.0.1:1")).Answer);
        var (answer, line) = await Connect(route.User, route.Password, "127.0.0.1:" + port);
        Assert.StartsWith("HTTP/1.1 200", answer);
        var first = new byte[18];
        await line.ReadExactlyAsync(first);
        Assert.Equal(255, first[0]);
        await line.WriteAsync("hello"u8.ToArray());
        await UntilAsync(() => got.Contains((byte)'o'));
    }

#if !NO_SSH
    /// <summary>VeraXfer's own SFTP and SCP to a real SSH server that is reached from the other PC.</summary>
    [ServerFact("VX_VIA_PORT")]
    public async Task VeraXfers_own_SFTP_and_SCP_work_through_a_PC()
    {
        using var v = new Both(this);
        var secrets = new MemorySecretStore();
        var keys = new HostKeyStore(Path.Combine(_dir, "known.json")) { ApproveNewHost = (_, _) => true };
        v.Manager.Secrets = secrets;
        v.Manager.TargetFactory = Veraxfer.Delivery.DeliveryTargets.Factory(secrets, keys, gateway: v.Gateway);
        var file = Path.Combine(v.Here, "image.bin");
        await File.WriteAllBytesAsync(file, Noise(40_000_000));
        foreach (var with in new[] { "sftp", "scp" })
        {
            var r = new RemoteRouter(v.Pc, "lab", "127.0.0.1", int.Parse(Environment.GetEnvironmentVariable("VX_VIA_PORT")!, System.Globalization.CultureInfo.InvariantCulture), Environment.GetEnvironmentVariable("VX_VIA_USER")!, with, false, Environment.GetEnvironmentVariable("VX_VIA_FOLDER")! + "/" + with);
            var server = v.Transfers.RouterServer(r);
            secrets.Set(server.SecretKey, Environment.GetEnvironmentVariable("VX_VIA_PASSWORD"));
            await v.Transfers.DoAsync(new RemoteWant("dropped", "", Array.Empty<string>(), new[] { r }, new[] { file }));
            await EndAsync(v.Manager.Jobs[^1]);
            Assert.Equal(RemoteCheckLevel.Verified, v.Manager.Jobs[^1].Deliveries[0].Check);
            Assert.NotNull(keys.Known(server.KeyHost, r.Port));
            string? said = null;
            v.Transfers.Said += (_, words) => said = words;
            await v.Transfers.DoAsync(new RemoteWant("fetch", "", Array.Empty<string>(), new[] { r }, new[] { r.Folder + "/image.bin" }));
            Assert.Null(said);
            Assert.Equal(JobKind.RemoteFetch, v.Manager.Jobs[^1].Kind);
            await EndAsync(v.Manager.Jobs[^1]);
        }
        Assert.Equal(3, Directory.GetFiles(v.Here, "image*.bin").Length);
    }
#endif

    // ---- the picture -----------------------------------------------------------------------------

    [Fact]
    public void Only_what_changed_is_sent_and_then_once_more_sharp()
    {
        var screen = new TestScreen(300, 200);
        var f = new FrameMaker();
        var t = DateTime.UtcNow;
        static uint Pieces(byte[] m) => BinaryPrimitives.ReadUInt32LittleEndian(m.AsSpan(8));
        Assert.Equal(FrameMaker.Result.Update, f.Next(screen, 1, t, out var all));
        Assert.Equal(1u, Pieces(all));
        Assert.Equal(FrameMaker.Result.Nothing, f.Next(screen, 2, t.AddMilliseconds(100), out _));
        for (var i = 0; i < 10; i++) f.Next(screen, 3, t.AddSeconds(1 + i), out _);
        Assert.Equal(FrameMaker.Result.Nothing, f.Next(screen, 4, t.AddSeconds(20), out _));
        screen.SquareX = 12;
        Assert.Equal(FrameMaker.Result.Update, f.Next(screen, 5, t.AddSeconds(21), out var part));
        Assert.Equal(64, BinaryPrimitives.ReadUInt16LittleEndian(part.AsSpan(16)));
        Assert.Equal(64, BinaryPrimitives.ReadUInt16LittleEndian(part.AsSpan(18)));
        Assert.True(part.Length < all.Length);
        Assert.Equal(FrameMaker.Result.Update, f.Next(screen, 6, t.AddSeconds(22), out var sharp));
        Assert.True(sharp.Length > part.Length);
        Assert.Equal(FrameMaker.Result.Nothing, f.Next(screen, 7, t.AddSeconds(23), out _));
        screen.Hidden = true;
        Assert.Equal(FrameMaker.Result.Hidden, f.Next(screen, 8, t.AddSeconds(24), out _));
    }

    /// <summary>A page of many different lines between a still side and a clock, at any height.</summary>
    private sealed class Page : IScreen
    {
        public const int W = 500, H = 420;
        private static readonly byte[] Lines = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4000 * 40);
        public int At { get; set; } = 1000;
        public byte Clock { get; set; }
        public byte[] Now { get; private set; } = Array.Empty<byte>();
        public (double X, double Y) Pointer => (0, 0);
        public bool Grab(ref byte[] pixels, out int width, out int height)
        {
            (width, height) = (W, H);
            if (pixels.Length != W * H * 4) pixels = new byte[W * H * 4];
            for (var y = 0; y < H; y++)
                for (var x = 0; x < W; x++)
                {
                    var v = x < 100 ? (byte)(y % 7 * 20) : x > 470 && y < 20 ? Clock : (y + At) % 12 < 4 ? (byte)255 : Lines[(y + At) * 40 + x % 40];
                    pixels.AsSpan((y * W + x) * 4, 4).Fill(v);
                }
            Now = pixels.ToArray();
            return true;
        }
    }

    [Fact]
    public void A_page_that_scrolls_is_moved_and_the_picture_stays_exactly_right()
    {
        var page = new Page();
        var f = new FrameMaker();
        var t = DateTime.UtcNow;
        f.Next(page, 0, t, out var whole);
        var seen = page.Now;
        var moves = 0;
        for (var i = 1; i < 60; i++)
        {
            page.At = Math.Clamp(page.At + System.Security.Cryptography.RandomNumberGenerator.GetInt32(-160, 161), 0, 3500);
            page.Clock++;
            Assert.Equal(FrameMaker.Result.Update, f.Next(page, (uint)i, t.AddMilliseconds(i * 33), out var m));
            /* As the window does it: the move first, then the pieces. */
            int count = BinaryPrimitives.ReadInt32LittleEndian(m.AsSpan(8)), o = 12;
            var pieces = new List<Area>();
            int U() { var v = BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(o)); o += 2; return v; }
            for (var k = 0; k < count; k++) { pieces.Add(new Area(U(), U(), U(), U())); o += 4 + BinaryPrimitives.ReadInt32LittleEndian(m.AsSpan(o)); }
            var next = seen.ToArray();
            if (o < m.Length)
            {
                Assert.Equal(10, m.Length - o);
                moves++;
                int x = U(), y = U(), w = U(), h = U(), from = U();
                for (var r = 0; r < h; r++) Buffer.BlockCopy(seen, ((from + r) * Page.W + x) * 4, next, ((y + r) * Page.W + x) * 4, w * 4);
            }
            foreach (var a in pieces) for (var r = a.Y; r < a.Y + a.H; r++) Buffer.BlockCopy(page.Now, (r * Page.W + a.X) * 4, next, (r * Page.W + a.X) * 4, a.W * 4);
            Assert.True(next.AsSpan().SequenceEqual(page.Now), $"Different after step {i}");
            seen = page.Now;
        }
        Assert.True(moves > 40, $"Only {moves} moves");
    }

    [Fact]
    public void Joined_tiles_cover_every_change_exactly_once()
    {
        for (var round = 0; round < 300; round++)
        {
            int w = System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, 700), h = System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, 700), across = (w + 63) / 64, down = (h + 63) / 64;
            var dirty = Enumerable.Range(0, across * down).Select(_ => System.Security.Cryptography.RandomNumberGenerator.GetInt32(3) > 0).ToArray();
            var seen = new int[across * down];
            foreach (var a in FrameMaker.Join(dirty, across, down, w, h))
            {
                Assert.True(a.X + a.W <= w && a.Y + a.H <= h);
                for (var y = a.Y / 64; y * 64 < a.Y + a.H; y++) for (var x = a.X / 64; x * 64 < a.X + a.W; x++) seen[y * across + x]++;
            }
            Assert.Equal(dirty.Select(d => d ? 1 : 0), seen);
        }
    }

    // ---- around it -------------------------------------------------------------------------------

    [Fact]
    public void VeraXfer_understands_the_remote_program_and_shrugs_at_nonsense()
    {
        using var link = new Veraxfer.Engine.Remote.RemoteLink();
        Veraxfer.Engine.Remote.RemoteAsk? asked = null;
        link.Asked += (_, a) => asked = a;
        link.Take("{\"t\":\"on\",\"address\":\"office-pc\",\"until\":\"2026-12-16T10:00:00Z\"}");
        Assert.True(link.On);
        link.Take("{\"t\":\"desk\",\"address\":\"http://127.0.0.1:5000/#word\"}");
        Assert.Equal("http://127.0.0.1:5000/#word", link.Address);
        link.Take("{\"t\":\"ask\",\"id\":\"1\",\"name\":\"Phone\",\"from\":\"192.168.1.5\",\"code\":\"123456\"}");
        Assert.Equal("123456", asked!.Code);
        link.Take("{\"t\":\"viewer\",\"id\":\"9\",\"name\":\"Phone\",\"control\":true}");
        Assert.Equal("Phone", link.Viewer!.Name);
        link.Take("{\"t\":\"terminal\",\"host\":\"sar-1\",\"from\":\"Phone\"}");
        Assert.Equal("sar-1", link.Viewer!.Router);
        link.Take("{\"t\":\"devices\",\"devices\":[{\"id\":\"9\",\"name\":\"Phone\",\"stopped\":true},{\"id\":\"8\",\"name\":\"Desk\"}]}");
        Assert.Equal(new[] { true, false }, link.Devices.Select(d => d.Stopped));
        foreach (var bad in new[] { "", "[]", "{\"t\":\"devices\"}", "{\"t\":5}", "not json" }) link.Take(bad);
        link.Take("{\"t\":\"viewer\",\"id\":null,\"name\":null,\"control\":false}");
        Assert.Null(link.Viewer);
    }

    [Theory]
    [InlineData("KeyA", 0x1e)]
    [InlineData("KeyZ", 0x2c)]
    [InlineData("Enter", 0x1c)]
    [InlineData("Space", 0x39)]
    [InlineData("F10", 0x44)]
    [InlineData("Numpad7", 0x47)]
    [InlineData("NumpadDecimal", 0x53)]
    [InlineData("ArrowLeft", 0x14b)]
    [InlineData("AltRight", 0x138)]
    public void Keys_have_the_scan_codes_Windows_knows(string code, int scan) => Assert.Equal(scan, Keys.Scan(code));

    [Fact]
    public void Windows_gets_input_in_the_size_it_expects()
    {
#pragma warning disable CA1416 /* Only its layout is looked at. */
        if (IntPtr.Size == 8) Assert.Equal(40, System.Runtime.InteropServices.Marshal.SizeOf<WindowsInput.Input>());
#pragma warning restore CA1416
    }

    [Fact]
    public void A_real_Windows_screen_can_be_seen()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var s = new WindowsScreen();
        var pixels = Array.Empty<byte>();
        Assert.True(s.Grab(ref pixels, out var w, out var h));
        Assert.Equal(w * h * 4, pixels.Length);
    }
}
