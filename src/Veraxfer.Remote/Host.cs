using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Veraxfer.Remote;

/// <summary>Somebody asking to be let in: the same code shows on both screens.</summary>
internal sealed record Ask(string Id, string Name, string From, string Code);

/// <summary>
/// The PC that is seen and controlled. Everything comes over the encrypted line, from a PC you allowed here, which proves
/// itself with the key it got that day. One viewer at a time.
/// </summary>
internal sealed class Host(string name, Identity me, Devices devices, IScreen screen, IInput input, IClipboard clipboard, string folder, Terminals terminals)
{
    private static readonly TimeSpan AskFor = TimeSpan.FromSeconds(60);
    private readonly object _lock = new();
    private readonly Queue<DateTime> _asks = new();
    private (Ask Ask, TaskCompletionSource<(bool Allow, bool Control)> Answer)? _asking;
    private CancellationTokenSource? _session;
    private Device? _viewer;
    private readonly Files _files = new(folder);
    /// <summary>Transfers going on now, and for whom.</summary>
    private readonly Dictionary<CancellationTokenSource, Device> _lines = new();
    /// <summary>Told to stop on this PC: their transfers don't start again by themselves, only after they connect again.</summary>
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);
    private string? _told;
    private volatile bool _control = true;

    /// <summary>Off: whoever is connected can look but not touch, whatever their device is allowed.</summary>
    public bool ControlAllowed
    {
        get => _control;
        set { _control = value; if (!value) EndLines(_ => true); }
    }

    public event Action<Ask>? Asked;
    public event Action<string>? AskEnded;
    /// <summary>Who is connected now (null: nobody).</summary>
    public event Action<Device?>? ViewerChanged;
    public event Action? DevicesChanged;
    /// <summary>A router was opened from here: its address, and for whom.</summary>
    public event Action<string, string>? TerminalOpened;
    /// <summary>A file came in: its name, and who sent it.</summary>
    public event Action<string, string>? FileArrived;

    public Task RunAsync(TcpListener listener, CancellationToken ct) => Web.ServeAsync(listener, ServeAsync, ct);

    private async Task ServeAsync(NetworkStream plain, CancellationToken ct)
    {
        using var slow = CancellationTokenSource.CreateLinkedTokenSource(ct);
        slow.CancelAfter(TimeSpan.FromSeconds(10));
        var from = (plain.Socket.RemoteEndPoint as System.Net.IPEndPoint)?.Address is { } ip ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : "";
        await using var s = await Secure.AcceptAsync(plain, me, slow.Token).ConfigureAwait(false);
        if (await Web.ReadAsync(s, slow.Token).ConfigureAwait(false) is not { } r) return;
        Task Say(int code, object what) => Web.ReplyAsync(s, code, "application/json", JsonSerializer.SerializeToUtf8Bytes(what), ct);

        /* Only VeraXfer speaks to this. A browser always names the site it is on, and no site has any business here. */
        if (r["Origin"] != null || r["Sec-Fetch-Site"] != null) { await Say(403, new { error = "Not for browsers." }).ConfigureAwait(false); return; }
        if (r is { Method: "GET", Path: "/pair" })
        {
            if (!await Web.UpgradeAsync(s, r, null, ct).ConfigureAwait(false)) return;
            using var ws = Open(s);
            try { await PairAsync(ws, from, ct).ConfigureAwait(false); } finally { await Wire.CloseAsync(ws, "").ConfigureAwait(false); }
            return;
        }
        if (devices.Find(r["X-Key"]) is not { } device) { await Say(401, new { error = "Not allowed yet." }).ConfigureAwait(false); return; }
        switch (r.Method, r.Path)
        {
            case ("GET", "/live"):
                if (await Web.UpgradeAsync(s, r, "vxr", ct).ConfigureAwait(false)) await LiveAsync(s, device, ct).ConfigureAwait(false);
                return;
            case ("GET", "/tunnel"):
            case ("GET" or "POST", _) when r.Path.StartsWith("/fs/", StringComparison.Ordinal):
                if (Begin(device, ct) is not { } line) { await Say(403, new { error = "Not allowed there now: stopped on that PC, or it may only look." }).ConfigureAwait(false); return; }
                try
                {
                    if (r.Path == "/tunnel") await TunnelAsync(s, r, line.Token).ConfigureAwait(false);
                    else await _files.ServeAsync(s, r, name => FileArrived?.Invoke(name, device.Name), line.Token).ConfigureAwait(false);
                }
                finally { End(line); }
                return;
            case ("GET", "/ports"):
                await Say(200, new { ports = MayAct(device) ? terminals.Ports() : Array.Empty<string>() }).ConfigureAwait(false);
                return;
            case ("GET", "/term"):
                await TerminalAsync(s, r, device, ct).ConfigureAwait(false);
                return;
        }
        await Say(404, new { error = "Nothing here." }).ConfigureAwait(false);
    }

    private static WebSocket Open(Stream s, string? protocol = null) => WebSocket.CreateFromStream(s, new WebSocketCreationOptions { IsServer = true, SubProtocol = protocol, KeepAliveInterval = TimeSpan.FromSeconds(10) });

    /// <summary>A router or switch, reached from this PC. It lasts no longer than the session it belongs to.</summary>
    private async Task TerminalAsync(Stream s, Request r, Device device, CancellationToken ct)
    {
        if (!await Web.UpgradeAsync(s, r, "vxr", ct).ConfigureAwait(false)) return;
        using var ws = Open(s, "vxr");
        if (!MayAct(device)) { await Wire.CloseAsync(ws, "Connect to that PC first, with control.").ConfigureAwait(false); return; }
        if (Target.Read(r) is not { } t) { await Wire.CloseAsync(ws, "Check the address and the user name.").ConfigureAwait(false); return; }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, SessionToken());
        TerminalOpened?.Invoke(t.Host, device.Name);
        await terminals.RunAsync(ws, t, () => MayAct(device), stop.Token).ConfigureAwait(false);
    }

    // ---- transfers -------------------------------------------------------------------------------

    /// <summary>Terminals are only for the PC that is connected now, with control.</summary>
    private bool MayAct(Device d) { lock (_lock) return _viewer?.Id == d.Id && d.Control && ControlAllowed; }
    private CancellationToken SessionToken() { lock (_lock) return _session?.Token ?? new CancellationToken(true); }

    /// <summary>
    /// A transfer may go on without the screen open: a large file takes longer than you want to watch. It needs control,
    /// the bar on this PC shows who it is for, and Stop there ends it.
    /// </summary>
    private CancellationTokenSource? Begin(Device d, CancellationToken ct)
    {
        CancellationTokenSource line;
        lock (_lock)
        {
            if (!d.Control || !ControlAllowed || _stopped.Contains(d.Id) || devices.All.All(x => x.Id != d.Id)) return null;
            line = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _lines[line] = d;
        }
        Announce();
        return line;
    }

    private void End(CancellationTokenSource line)
    {
        lock (_lock) { _lines.Remove(line); line.Dispose(); }
        /* The pieces of one file come one after another: the bar doesn't blink in between. */
        _ = Task.Delay(3000).ContinueWith(_ => Announce(), TaskScheduler.Default);
    }

    private readonly object _announcing = new();

    private void Announce()
    {
        lock (_announcing)
        {
            Device? now;
            lock (_lock) now = _viewer ?? _lines.Values.FirstOrDefault();
            if (now?.Id == _told) return;
            _told = now?.Id;
            ViewerChanged?.Invoke(now);
        }
    }

    /// <summary>A plain line to a router or server this PC can reach, for VeraXfer's own SFTP, SCP and FTP on the other side.</summary>
    private static async Task TunnelAsync(Stream s, Request r, CancellationToken ct)
    {
        Task Say(int code, string why) => Web.ReplyAsync(s, code, "application/json", JsonSerializer.SerializeToUtf8Bytes(new { error = why }), ct);
        var host = r.Asked("host") ?? "";
        if (!Target.IsHost(host) || !int.TryParse(r.Asked("port"), System.Globalization.NumberStyles.None, null, out var port) || port is < 1 or > 65535) { await Say(400, "That isn't an address.").ConfigureAwait(false); return; }
        using var c = new TcpClient { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await c.ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !ct.IsCancellationRequested)) { await Say(502, $"{host} doesn't answer on port {port}.").ConfigureAwait(false); return; }
        await s.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
        var far = c.GetStream();
        await far.WriteAsync(r.Early, ct).ConfigureAwait(false);
        await Wire.JoinAsync(s, far, ct).ConfigureAwait(false);
    }

    // ---- being let in ----------------------------------------------------------------------------

    /// <summary>A name somebody else chose, made safe to show beside an Allow button.</summary>
    internal static string CleanName(string? name)
    {
        var s = new string((name ?? "").Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '.' or '\'' or '(' or ')').Take(40).ToArray()).Trim();
        return s.Length > 0 ? s : "A PC";
    }

    private async Task PairAsync(WebSocket ws, string from, CancellationToken ct)
    {
        Task Say(object what) => Wire.SayAsync(ws, what, ct);
        var answer = new TaskCompletionSource<(bool Allow, bool Control)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ask = new Ask(Convert.ToHexString(RandomNumberGenerator.GetBytes(6)), "", from, "");
        string? busy = null;
        lock (_lock)
        {
            while (_asks.Count > 0 && DateTime.UtcNow - _asks.Peek() > TimeSpan.FromMinutes(10)) _asks.Dequeue();
            /* While somebody is connected nobody new can ask: a device in control could press Allow itself. */
            if (_asking != null || _session != null) busy = "busy";
            else if (_asks.Count >= 5) busy = "wait";
            else
            {
                /* Counted before any number is shown, so leaving early is no way to try again for free. */
                _asks.Enqueue(DateTime.UtcNow);
                _asking = (ask, answer);
            }
        }
        if (busy != null) { await Say(new { error = busy }).ConfigureAwait(false); return; }
        var (allow, control, shown) = (false, false, false);
        try
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quick.CancelAfter(TimeSpan.FromSeconds(10));
            var hello = await Wire.HearAsync(ws, quick.Token).ConfigureAwait(false);
            var mine = Secure.Number();
            await Say(new { number = Convert.ToHexString(mine) }).ConfigureAwait(false);
            var opened = Wire.Text(await Wire.HearAsync(ws, quick.Token).ConfigureAwait(false), "number");
            if (opened.Length != 64 || !opened.All(char.IsAsciiHexDigit) || Secure.Seal(Convert.FromHexString(opened)) != Wire.Text(hello, "seal")) return;
            ask = ask with { Name = CleanName(Wire.Text(hello, "name")), Code = Secure.Code(me.Id, Convert.FromHexString(opened), mine) };
            shown = true;
            Asked?.Invoke(ask);
            /* Gone if the other PC leaves, so an old question is never answered for a new visitor. */
            var left = Wire.HearAsync(ws, ct);
            var first = await Task.WhenAny(answer.Task, left, Task.Delay(AskFor, ct)).ConfigureAwait(false);
            if (first == answer.Task) (allow, control) = await answer.Task.ConfigureAwait(false);
            _ = left.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        finally
        {
            lock (_lock) _asking = null;
            if (shown) AskEnded?.Invoke(ask.Id);
        }
        if (!allow) { await Say(new { error = "no" }).ConfigureAwait(false); return; }
        var (_, key) = devices.Add(ask.Name, control);
        DevicesChanged?.Invoke();
        await Say(new { key, name = CleanName(name), home = Files.Wire(folder) }).ConfigureAwait(false);
    }

    /// <summary>Your answer on the PC. An answer to a question that is over does nothing.</summary>
    public void Answer(string id, bool allow, bool control)
    {
        lock (_lock) if (_asking is { } a && a.Ask.Id == id) a.Answer.TrySetResult((allow, control));
    }

    /// <summary>Ends the live session now.</summary>
    public void Disconnect()
    {
        lock (_lock)
        {
            foreach (var d in _lines.Values) _stopped.Add(d.Id);
            if (_viewer != null) _stopped.Add(_viewer.Id);
            _session?.Cancel();
        }
        EndLines(_ => true);
    }

    private void EndLines(Func<Device, bool> which)
    {
        List<CancellationTokenSource> all;
        lock (_lock) all = _lines.Where(l => which(l.Value)).Select(l => l.Key).ToList();
        /* Outside the lock: ending one may take it off the list at once. */
        foreach (var l in all) try { l.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Forget(string id)
    {
        devices.Remove(id);
        lock (_lock) if (_viewer?.Id == id) _session?.Cancel();
        EndLines(d => d.Id == id);
        DevicesChanged?.Invoke();
    }

    // ---- the live session ------------------------------------------------------------------------

    private async Task LiveAsync(Stream s, Device device, CancellationToken ct)
    {
        using var ws = Open(s, "vxr");
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool mine;
        lock (_lock)
        {
            /* Asked again here: Forget takes the device off the list first and then ends its session, so a device forgotten
               while it was connecting is caught by one or the other. */
            mine = _session == null && devices.All.Any(d => d.Id == device.Id);
            if (mine) { (_session, _viewer) = (session, device); _stopped.Remove(device.Id); }
        }
        if (!mine) { await Wire.CloseAsync(ws, "busy").ConfigureAwait(false); return; }
        var held = new Held(input);
        try
        {
            Announce();
            var link = new Link { Copied = clipboard.Version };
            var listen = ListenAsync(ws, device, held, link, session.Token);
            var show = ShowAsync(ws, device, link, session.Token);
            await (await Task.WhenAny(listen, show).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            await session.CancelAsync().ConfigureAwait(false);
            /* A key or button still down when the line drops would stay down on the PC. */
            held.Release();
            lock (_lock)
            {
                (_session, _viewer) = (null, null);
            }
            Announce();
            await Wire.CloseAsync(ws, "").ConfigureAwait(false);
        }
    }

    /// <summary>Updates sent and not yet shown by the viewer.</summary>
    private sealed class Link
    {
        private readonly Dictionary<uint, long> _sent = new();
        public SemaphoreSlim Arrived { get; } = new(0);
        public double LastMs { get; private set; } = -1;
        /// <summary>The least time between updates the viewer wants: a small picture among others needs fewer.</summary>
        public int Pace { get; set; } = 33;
        /// <summary>When the viewer last typed or clicked. What is copied just after is what the viewer copied.</summary>
        public DateTime Acted { get; set; } = DateTime.MinValue;
        public uint Copied { get; set; }
        public int Waiting { get { lock (_sent) return _sent.Count; } }
        public void Sent(uint n) { lock (_sent) _sent[n] = System.Diagnostics.Stopwatch.GetTimestamp(); }

        public void Shown(uint n)
        {
            lock (_sent)
            {
                if (!_sent.Remove(n, out var at)) return;
                LastMs = System.Diagnostics.Stopwatch.GetElapsedTime(at).TotalMilliseconds;
            }
            Arrived.Release();
        }

        public double Take() { var ms = LastMs; LastMs = -1; return ms; }
    }

    private async Task ShowAsync(WebSocket ws, Device device, Link link, CancellationToken ct)
    {
        var frames = new FrameMaker();
        uint number = 0;
        string? last = null;
        var pointer = (-1d, -1d);
        var nudge = DateTime.MinValue;
        Task Tell(object what) => ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(what), WebSocketMessageType.Text, true, ct);
        while (ws.State == WebSocketState.Open)
        {
            /* Two updates on their way at most: more would only be old by the time they are shown. */
            while (link.Waiting >= 2)
                if (!await link.Arrived.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false)) return;
            if (link.Take() is var ms and >= 0) frames.Took(ms);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var now = DateTime.UtcNow;
            if (OperatingSystem.IsWindows() && now - nudge > TimeSpan.FromSeconds(30)) { nudge = now; Awake.Nudge(); }

            var result = frames.Next(screen, number + 1, now, out var message);
            var state = result == FrameMaker.Result.Hidden ? "hidden" : device.Control && ControlAllowed ? "control" : "view";
            if (state != last) { last = state; await Tell(new { t = "state", state }).ConfigureAwait(false); }
            if (result == FrameMaker.Result.Update)
            {
                link.Sent(++number);
                await ws.SendAsync(message, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
            }
            var p = screen.Pointer;
            if (Math.Abs(p.X - pointer.Item1) + Math.Abs(p.Y - pointer.Item2) > 0.0005) { pointer = p; await Tell(new { t = "pointer", x = Math.Round(p.X, 4), y = Math.Round(p.Y, 4) }).ConfigureAwait(false); }
            if (clipboard.Version is var copied && copied != link.Copied)
            {
                link.Copied = copied;
                /* Only what you copy there yourself: never what somebody at that PC, or a password manager, copies. */
                if (state == "control" && now - link.Acted < TimeSpan.FromSeconds(5))
                {
                    var (text, files) = clipboard.Read();
                    if (text is { Length: > 0 and <= 1_000_000 }) await Tell(new { t = "copied", text }).ConfigureAwait(false);
                    else if (Offer(files) is { Count: > 0 } offer) await Tell(new { t = "files", files = offer }).ConfigureAwait(false);
                }
            }
            /* 30 looks a second while things move, 15 while they don't; once a second when there is nothing to see. */
            var pace = result switch { FrameMaker.Result.Update => 33, FrameMaker.Result.Hidden => 1000, _ => 66 };
            pace = Math.Max(pace, link.Pace);
            var rest = pace - (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (rest > 0) await Task.Delay(rest, ct).ConfigureAwait(false);
        }
    }

    private static List<object> Offer(IReadOnlyList<string> copied)
    {
        var offer = new List<object>();
        foreach (var path in copied.Take(100))
        {
            var folder = Directory.Exists(path);
            if (folder || File.Exists(path)) offer.Add(new { path = Files.Wire(path), name = Path.GetFileName(path.TrimEnd('\\')), size = folder ? 0 : new FileInfo(path).Length, folder });
        }
        return offer;
    }

    /// <summary>Remembers what is held down, to let go of it all when the session ends.</summary>
    private sealed class Held(IInput input)
    {
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
        private readonly HashSet<int> _buttons = new();
        private bool _over;

        public void Key(string code, bool down)
        {
            lock (_keys)
            {
                if (_over || Keys.Scan(code) == null) return;
                if (down) _keys.Add(code); else _keys.Remove(code);
                input.Key(code, down);
            }
        }

        public void Button(int b, bool down)
        {
            lock (_keys)
            {
                if (_over) return;
                if (down) _buttons.Add(b); else _buttons.Remove(b);
                input.Button(b, down);
            }
        }

        public void Let(bool over)
        {
            lock (_keys)
            {
                foreach (var k in _keys) input.Key(k, false);
                foreach (var b in _buttons) input.Button(b, false);
                _keys.Clear();
                _buttons.Clear();
                _over |= over;
            }
        }

        public void Release() => Let(true);
    }

    private async Task ListenAsync(WebSocket ws, Device device, Held held, Link link, CancellationToken ct)
    {
        var b = new byte[4096];
        while (true)
        {
            var n = 0;
            while (true)
            {
                var m = await ws.ReceiveAsync(b.AsMemory(n), ct).ConfigureAwait(false);
                if (m.MessageType != WebSocketMessageType.Text) return;
                n += m.Count;
                if (m.EndOfMessage) break;
                /* Only pasted text is long; two megabytes is more than anybody pastes by hand. */
                if (n == b.Length) { if (n >= 2 << 20) return; Array.Resize(ref b, n * 4); }
            }
            using var d = JsonDocument.Parse(b.AsMemory(0, n));
            var o = d.RootElement;
            if (o.ValueKind != JsonValueKind.Object) return;
            double N(string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var x) && double.IsFinite(x) ? x : 0;
            string T(string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            bool B(string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
            var kind = T("t");
            if (kind == "shown") { link.Shown((uint)Math.Clamp(N("n"), 0, uint.MaxValue)); continue; }
            if (kind == "pace") { link.Pace = (int)Math.Clamp(N("ms"), 33, 2000); continue; }
            /* Checked for every single message, so "view only" takes hold the moment you choose it. */
            if (!device.Control || !ControlAllowed) { held.Let(false); continue; }
            if (kind is "button" or "key" or "text") link.Acted = DateTime.UtcNow;
            switch (kind)
            {
                case "paste":
                    if (T("s") is { Length: > 0 and <= 1_000_000 } pasted)
                    {
                        clipboard.SetText(pasted);
                        /* Our own doing: not sent back as something copied there. */
                        link.Copied = clipboard.Version;
                    }
                    break;
                case "move": input.Move(N("x"), N("y")); break;
                case "button": if (N("b") is 0 or 1 or 2) held.Button((int)N("b"), B("down")); break;
                case "wheel": input.Wheel((int)Math.Clamp(N("x"), -1200, 1200), (int)Math.Clamp(N("y"), -1200, 1200)); break;
                case "key": held.Key(T("code"), B("down")); break;
                case "text": if (T("s") is { Length: > 0 and <= 500 } s) input.Type(s); break;
                case "release": held.Let(false); break;
            }
        }
    }
}
