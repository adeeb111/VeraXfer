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
internal sealed class Host(string name, Identity me, Devices devices, IScreen screen, IInput input, IClipboard clipboard, string folder, Terminals terminals, Reach reach)
{
    private static readonly TimeSpan AskFor = TimeSpan.FromSeconds(60);
    private readonly object _lock = new();
    private readonly Queue<DateTime> _asks = new();
    private (Ask Ask, TaskCompletionSource<Rights?> Answer)? _asking;
    private CancellationTokenSource? _session;
    private Device? _viewer;
    /// <summary>What the live session holds down.</summary>
    private Held? _held;
    private readonly Files _files = new(folder);
    /// <summary>Transfers going on now, and for whom.</summary>
    private readonly Dictionary<CancellationTokenSource, Device> _lines = new();
    private (string? Id, bool Screen) _told;
    /// <summary>Why the live session was ended from this PC, for the other side: only some reasons are worth trying again after.</summary>
    private string _why = "";
    private volatile bool _control = true;
    /// <summary>Terminals open now, to end them all when control is taken away.</summary>
    private readonly HashSet<CancellationTokenSource> _terminalsOpen = new();

    /// <summary>Off: whoever is connected can look but not touch, whatever their device is allowed.</summary>
    public bool ControlAllowed
    {
        get => _control;
        set
        {
            _control = value;
            if (value) return;
            /* A key held there stays down here until somebody lets go, and the other side may say nothing more. */
            lock (_lock) _held?.Let(false);
            EndLines(_ => true);
            /* A router's screen is shown only to whoever may type in it. */
            List<CancellationTokenSource> open;
            lock (_lock) open = _terminalsOpen.ToList();
            foreach (var t in open) try { t.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public event Action<Ask>? Asked;
    public event Action<string>? AskEnded;
    /// <summary>Who is connected now (null: nobody), and whether it sees the screen or only transfers files.</summary>
    public event Action<Device?, bool>? ViewerChanged;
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
        if (plain.Socket is not { RemoteEndPoint: System.Net.IPEndPoint there, LocalEndPoint: System.Net.IPEndPoint here } || !Reach.MayKnock(there.Address, here.Address)) return;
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
                var tunnel = r.Path == "/tunnel";
                if (!tunnel && device.May.Files is not ("folder" or "all")) { await Say(403, new { error = "That PC doesn't share files with this one. Change it there, under Remote." }).ConfigureAwait(false); return; }
                if (Begin(device, ct) is not { } line) { await Say(403, new { error = "Not now: stopped on that PC (somebody there lets this one back in, under Remote), or it wants the screen open here during transfers." }).ConfigureAwait(false); return; }
                try
                {
                    if (tunnel) await TunnelAsync(s, r, device, line.Token).ConfigureAwait(false);
                    else await _files.ServeAsync(s, r, device.May.Files == "all", name => FileArrived?.Invoke(name, device.Name), line.Token).ConfigureAwait(false);
                }
                finally { End(line); }
                return;
            case ("GET", "/ports"):
                await Say(200, new { ports = MayReach(device) ? terminals.Ports() : Array.Empty<string>() }).ConfigureAwait(false);
                return;
            case ("GET", "/term"):
                await TerminalAsync(s, r, device, ct).ConfigureAwait(false);
                return;
        }
        await Say(404, new { error = "Nothing here." }).ConfigureAwait(false);
    }

    private static WebSocket Open(Stream s, string? protocol = null, bool watched = false) => WebSocket.CreateFromStream(s, new WebSocketCreationOptions { IsServer = true, SubProtocol = protocol, KeepAliveInterval = Alive, KeepAliveTimeout = watched ? Timeout.InfiniteTimeSpan : Alive + Alive });

    /// <summary>
    /// How often the other side is asked whether it is still there; without an answer for twice as long the line is dead.
    /// Without this, a key held when the network went away would stay down here, and this PC would stay "busy" for whoever
    /// comes back. The screen watches its own line (<see cref="WatchAsync"/>): on a slow one the question waits behind a picture.
    /// </summary>
    internal static TimeSpan Alive { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>The slowest line a session still works on. A picture may take this long before the line counts as dead.</summary>
    private const int LeastBytesPerSecond = 16_000;

    /// <summary>
    /// The window says "here" to whatever it hears, and every few seconds by itself. Silent for too long: everything held down is
    /// let go of at once, and the line ends when the pictures on their way have had their time.
    /// </summary>
    private static async Task WatchAsync(Link link, Held held, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(Alive / 4, ct).ConfigureAwait(false);
            var silent = System.Diagnostics.Stopwatch.GetElapsedTime(link.Heard);
            if (silent < Alive + Alive) continue;
            held.Let(false);
            if (silent > Alive + Alive + TimeSpan.FromSeconds(link.Bytes / (double)LeastBytesPerSecond)) return;
        }
    }

    /// <summary>A router or switch, reached from this PC. It lasts no longer than the session it belongs to.</summary>
    private async Task TerminalAsync(Stream s, Request r, Device device, CancellationToken ct)
    {
        if (!await Web.UpgradeAsync(s, r, "vxr", ct).ConfigureAwait(false)) return;
        using var ws = Open(s, "vxr");
        if (!MayReach(device)) { await Wire.CloseAsync(ws, "Not allowed there. Connect to its screen first, and see Remote on that PC.").ConfigureAwait(false); return; }
        if (Target.Read(r) is not { } t) { await Wire.CloseAsync(ws, "Check the address and the user name.").ConfigureAwait(false); return; }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, SessionToken());
        try { if (t.Kind != "console") t = t with { Address = (await reach.FindAsync(device, t.Host, t.Port, stop.Token).ConfigureAwait(false)).ToString() }; }
        catch (Exception ex) when (ex is NotAllowedException or TerminalException) { await Wire.CloseAsync(ws, ex.Message).ConfigureAwait(false); return; }
        lock (_lock) _terminalsOpen.Add(stop);
        try
        {
            /* Taken away in the moment in between: never opened. */
            if (!MayReach(device)) { await Wire.CloseAsync(ws, "Not allowed there. Connect to its screen first, and see Remote on that PC.").ConfigureAwait(false); return; }
            TerminalOpened?.Invoke(t.Host, device.Name);
            await terminals.RunAsync(ws, t, () => MayReach(device), stop.Token).ConfigureAwait(false);
        }
        finally { lock (_lock) _terminalsOpen.Remove(stop); }
    }

    // ---- transfers -------------------------------------------------------------------------------

    /// <summary>Terminals are only for the PC that is connected now, and may reach what is behind this one.</summary>
    private bool MayReach(Device d) { lock (_lock) return _viewer?.Id == d.Id && d.May.Network != "none" && ControlAllowed; }
    private CancellationToken SessionToken() { lock (_lock) return _session?.Token ?? new CancellationToken(true); }

    /// <summary>
    /// A transfer may go on without the screen open, if that was allowed: a large file takes longer than you want to watch.
    /// The bar on this PC shows who it is for, and Stop there ends it.
    /// </summary>
    private CancellationTokenSource? Begin(Device d, CancellationToken ct)
    {
        CancellationTokenSource line;
        lock (_lock)
        {
            /* As it is in the list now: changed or forgotten a moment ago counts. */
            if (!ControlAllowed || devices.Get(d.Id) is not { Stopped: false } known || known.May != d.May || (!d.May.Unwatched && _viewer?.Id != d.Id)) return null;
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
            bool screenToo;
            lock (_lock) (now, screenToo) = (_viewer ?? _lines.Values.FirstOrDefault(), _viewer != null);
            if ((now?.Id, screenToo) == _told) return;
            _told = (now?.Id, screenToo);
            ViewerChanged?.Invoke(now, screenToo);
        }
    }

    /// <summary>A plain line to a router or server this PC can reach, for VeraXfer's own SFTP, SCP and FTP on the other side.</summary>
    private async Task TunnelAsync(Stream s, Request r, Device device, CancellationToken ct)
    {
        Task Say(int code, string why) => Web.ReplyAsync(s, code, "application/json", JsonSerializer.SerializeToUtf8Bytes(new { error = why }), ct);
        var host = r.Asked("host") ?? "";
        if (!Target.IsHost(host) || !int.TryParse(r.Asked("port"), System.Globalization.NumberStyles.None, null, out var port) || port is < 1 or > 65535) { await Say(400, "That isn't an address.").ConfigureAwait(false); return; }
        System.Net.IPAddress at;
        try { at = await reach.FindAsync(device, host, port, ct).ConfigureAwait(false); }
        catch (NotAllowedException ex) { await Say(403, ex.Message).ConfigureAwait(false); return; }
        catch (TerminalException ex) { await Say(502, ex.Message).ConfigureAwait(false); return; }
        using var c = new TcpClient(at.AddressFamily) { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await c.ConnectAsync(at, port, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !ct.IsCancellationRequested)) { await Say(502, $"{host} doesn't answer on port {port}.").ConfigureAwait(false); return; }
        /* FTP: only the data port the server itself announces on this line opens, once. */
        using var ftp = reach.Ftp(device, at, port);
        await s.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
        var far = c.GetStream();
        await far.WriteAsync(r.Early, ct).ConfigureAwait(false);
        await Wire.JoinAsync(s, far, ct, ftp != null ? ftp.Heard : null).ConfigureAwait(false);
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
        var answer = new TaskCompletionSource<Rights?>(TaskCreationOptions.RunContinuationsAsynchronously);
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
        Rights? may = null;
        var shown = false;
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
            if (first == answer.Task) may = await answer.Task.ConfigureAwait(false);
            _ = left.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        finally
        {
            lock (_lock) _asking = null;
            if (shown) AskEnded?.Invoke(ask.Id);
        }
        if (may == null) { await Say(new { error = "no" }).ConfigureAwait(false); return; }
        var (_, key) = devices.Add(ask.Name, may);
        DevicesChanged?.Invoke();
        await Say(new { key, name = CleanName(name), home = Files.Wire(folder) }).ConfigureAwait(false);
    }

    /// <summary>Your answer on the PC. An answer to a question that is over does nothing.</summary>
    public void Answer(string id, Rights? may)
    {
        lock (_lock) if (_asking is { } a && a.Ask.Id == id) a.Answer.TrySetResult(may);
    }

    /// <summary>Other rights for a PC, from now on: whatever it was doing ends, and it connects again with the new ones.</summary>
    public void Change(string id, Rights may)
    {
        devices.Change(id, may);
        EndAll(id);
    }

    private void EndAll(string id)
    {
        CancellationTokenSource? now = null;
        lock (_lock) if (_viewer?.Id == id) (now, _why) = (_session, "changed");
        Cut(now);
        EndLines(d => d.Id == id);
        DevicesChanged?.Invoke();
    }

    /// <summary>Outside the lock: what waits on it may need the lock to go away.</summary>
    private static void Cut(CancellationTokenSource? session)
    {
        try { session?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Stop: ends everything now, and keeps out whoever was connected until you let it back in on this PC. Decided here
    /// alone: what the other side says about itself, or how often it tries, counts for nothing.
    /// </summary>
    public void Disconnect()
    {
        CancellationTokenSource? now;
        lock (_lock)
        {
            foreach (var d in _lines.Values) devices.Stop(d.Id, true);
            if (_viewer != null) devices.Stop(_viewer.Id, true);
            /* A file goes over in pieces, each a request of its own: between two of them nobody is on the list, while the bar still
               shows who it is for. Whoever the bar shows is who you stop. */
            if (_told.Id is { } shown) devices.Stop(shown, true);
            (now, _why) = (_session, "stopped");
        }
        Cut(now);
        EndLines(_ => true);
        DevicesChanged?.Invoke();
    }

    public void LetBack(string id)
    {
        devices.Stop(id, false);
        DevicesChanged?.Invoke();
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
        EndAll(id);
    }

    // ---- the live session ------------------------------------------------------------------------

    private async Task LiveAsync(Stream s, Device device, CancellationToken ct)
    {
        using var ws = Open(s, "vxr", watched: true);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        /* The line itself outlives the session by a moment, to say why it ended. Nothing it brings is listened to by then. */
        using var line = new CancellationTokenSource();
        bool mine, stopped;
        lock (_lock)
        {
            var known = devices.Get(device.Id);
            stopped = known?.Stopped == true;
            /* Asked again here: Forget takes the device off the list first and then ends its session, so a device forgotten
               while it was connecting is caught by one or the other. */
            /* Not while a question is on screen either: whoever is in control could press Allow there. */
            mine = !stopped && _session == null && _asking == null && known?.May == device.May;
            if (mine) { (_session, _viewer, _why) = (session, device, ""); }
        }
        if (!mine) { await Wire.CloseAsync(ws, stopped ? "stopped" : "busy").ConfigureAwait(false); return; }
        var held = new Held(input, () => device.May.Control && ControlAllowed && !session.IsCancellationRequested);
        /* Every session starts at the main screen: the one before may have left another. */
        screen.Showing = 0;
        Task listen = Task.CompletedTask, show = Task.CompletedTask, watch = Task.CompletedTask;
        try
        {
            lock (_lock) _held = held;
            Announce();
            var link = new Link { Copied = clipboard.Version };
            listen = ListenAsync(ws, device, held, link, session.Token, line.Token);
            show = ShowAsync(ws, device, link, session.Token, line.Token);
            watch = WatchAsync(link, held, session.Token);
            await Task.WhenAny(listen, show, watch, Task.Delay(Timeout.Infinite, session.Token)).ConfigureAwait(false);
        }
        finally
        {
            await session.CancelAsync().ConfigureAwait(false);
            /* A key or button still down when the line drops would stay down on the PC. */
            held.Release();
            string why;
            lock (_lock)
            {
                why = ct.IsCancellationRequested ? "off" : _why;
                (_session, _viewer, _held) = (null, null, null);
            }
            if (!device.May.Unwatched) EndLines(d => d.Id == device.Id);
            Announce();
            await Wire.CloseAsync(ws, why).ConfigureAwait(false);
            await line.CancelAsync().ConfigureAwait(false);
            /* However they ended: the line was cut, or the other side left. */
            await Task.WhenAll(listen, show, watch).ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).ConfigureAwait(false);
        }
    }

    /// <summary>Updates sent and not yet shown by the viewer.</summary>
    private sealed class Link
    {
        private readonly Dictionary<uint, (long At, int Size)> _sent = new();
        /// <summary>When anything last came from the viewer.</summary>
        public long Heard { get => Volatile.Read(ref _heard); set => Volatile.Write(ref _heard, value); }
        private long _heard = System.Diagnostics.Stopwatch.GetTimestamp();
        /// <summary>Pictures on their way.</summary>
        public long Bytes { get { lock (_sent) return _sent.Values.Sum(s => (long)s.Size); } }
        public SemaphoreSlim Arrived { get; } = new(0);
        public double LastMs { get; private set; } = -1;
        /// <summary>The least time between updates the viewer wants: a small picture among others needs fewer.</summary>
        public int Pace { get; set; } = 33;
        /// <summary>When the viewer last typed or clicked. What is copied just after is what the viewer copied.</summary>
        public DateTime Acted { get; private set; } = DateTime.MinValue;
        /// <summary>The clipboard as last looked at.</summary>
        public uint Copied { get; set; }
        private static readonly TimeSpan Follows = TimeSpan.FromSeconds(5);
        private readonly object _act = new();

        /// <summary>The viewer types or clicks. What is on the clipboard already was copied by somebody at that PC, even if nobody has looked since.</summary>
        public void Act(uint clipboard)
        {
            lock (_act)
            {
                var now = DateTime.UtcNow;
                if (now - Acted >= Follows) Copied = clipboard;
                Acted = now;
            }
        }

        /// <summary>Something new is on the clipboard, and the viewer put it there.</summary>
        public bool IsTheirs(uint clipboard)
        {
            lock (_act)
            {
                if (clipboard == Copied) return false;
                Copied = clipboard;
                return DateTime.UtcNow - Acted < Follows;
            }
        }

        /// <summary>Something was typed or clicked: look at once, not at the next turn.</summary>
        public SemaphoreSlim Stirred { get; } = new(0, 1);
        public void Stir() { if (Stirred.CurrentCount == 0) try { Stirred.Release(); } catch (SemaphoreFullException) { } }
        public int Waiting { get { lock (_sent) return _sent.Count; } }
        public void Sent(uint n, int size) { lock (_sent) _sent[n] = (System.Diagnostics.Stopwatch.GetTimestamp(), size); }

        public void Shown(uint n)
        {
            lock (_sent)
            {
                if (!_sent.Remove(n, out var one)) return;
                LastMs = System.Diagnostics.Stopwatch.GetElapsedTime(one.At).TotalMilliseconds;
            }
            Arrived.Release();
        }

        public double Take() { var ms = LastMs; LastMs = -1; return ms; }
    }

    private async Task ShowAsync(WebSocket ws, Device device, Link link, CancellationToken session, CancellationToken line)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(session, line);
        var ct = both.Token;
        var frames = new FrameMaker();
        uint number = 0;
        (string, bool, int, int)? last = null;
        var pointer = (-1d, -1d);
        var nudge = DateTime.MinValue;
        /* Said once at the start too: after a lost line the window still has the one from before. */
        string? shape = null;
        var still = DateTime.UtcNow;
        var said = DateTime.UtcNow;
        /* Sent whole or not at all: a message cut in the middle would take the line with it, and the reason for ending. */
        Task Send(ReadOnlyMemory<byte> b, WebSocketMessageType type) { said = DateTime.UtcNow; return ws.SendAsync(b, type, true, line).AsTask(); }
        Task Tell(object what) => Send(JsonSerializer.SerializeToUtf8Bytes(what), WebSocketMessageType.Text);
        while (ws.State == WebSocketState.Open)
        {
            /* Two updates on their way at most: more would only be old by the time they are shown. */
            while (link.Waiting >= 2)
                if (!await link.Arrived.WaitAsync(TimeSpan.FromSeconds(20 + link.Bytes / (double)LeastBytesPerSecond), ct).ConfigureAwait(false)) return;
            if (link.Take() is var ms and >= 0) frames.Took(ms);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var now = DateTime.UtcNow;
            if (OperatingSystem.IsWindows() && now - nudge > TimeSpan.FromSeconds(30)) { nudge = now; Awake.Nudge(); }

            var result = frames.Next(screen, number + 1, now, out var message);
            if (ct.IsCancellationRequested) return;
            var state = result == FrameMaker.Result.Hidden ? "hidden" : device.May.Control && ControlAllowed ? "control" : "view";
            var blocked = state == "control" && input.Blocked;
            var all = screen.Monitors.Count;
            if ((state, blocked, all, screen.Showing) != last) { last = (state, blocked, all, screen.Showing); await Tell(new { screens = all, showing = screen.Showing, allScreens = device.May.Screens, blocked, t = "state", state, paste = device.May.Paste, files = device.May.Files != "none" && ControlAllowed, network = device.May.Network != "none" && ControlAllowed }).ConfigureAwait(false); }
            if (result == FrameMaker.Result.Update)
            {
                still = now;
                link.Sent(++number, message.Length);
                /* So the window knows how long the line may be busy with it, and doesn't take that for silence. */
                if (message.Length > LeastBytesPerSecond) await Tell(new { t = "beat", bytes = message.Length }).ConfigureAwait(false);
                await Send(message, WebSocketMessageType.Binary).ConfigureAwait(false);
            }
            var p = screen.Pointer;
            if (Math.Abs(p.X - pointer.Item1) + Math.Abs(p.Y - pointer.Item2) > 0.0005) { pointer = p; await Tell(new { t = "pointer", x = Math.Round(p.X, 4), y = Math.Round(p.Y, 4) }).ConfigureAwait(false); }
            if (screen.Shape is var looks && looks != shape) { shape = looks; await Tell(new { t = "shape", shape }).ConfigureAwait(false); }
            /* A still screen says nothing for hours; the window has to know the line is alive all the same. */
            if (now - said > TimeSpan.FromSeconds(3)) await Tell(new { t = "beat" }).ConfigureAwait(false);
            /* Only what you copy there yourself: never what somebody at that PC, or a password manager, copies. */
            if (link.IsTheirs(clipboard.Version) && device.May.Copy && state == "control")
            {
                var (text, files) = clipboard.Read();
                if (text is { Length: > 0 and <= 1_000_000 }) await Tell(new { t = "copied", text }).ConfigureAwait(false);
                else if (Offer(files.Where(f => _files.MayFetch(f, device.May)).ToList()) is { Count: > 0 } offer) await Tell(new { t = "files", files = offer }).ConfigureAwait(false);
            }
            /* 30 looks a second while things move, 15 just after, 6 when it has been still for a while; once a second when there is nothing to see. Just after
               you typed or clicked it looks more often, because the answer to that is what you are waiting for. */
            var pace = result switch { FrameMaker.Result.Update => 33, FrameMaker.Result.Hidden => 1000, _ => now - link.Acted < TimeSpan.FromMilliseconds(250) ? 15 : now - still < TimeSpan.FromSeconds(3) ? 66 : 160 };
            pace = Math.Max(pace, link.Pace);
            var rest = pace - (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (rest > 0 && result == FrameMaker.Result.Nothing && link.Pace <= 33)
            {
                /* A moment for the program there to draw what the key did. */
                if (await link.Stirred.WaitAsync(rest, ct).ConfigureAwait(false)) await Task.Delay(8, ct).ConfigureAwait(false);
            }
            else if (rest > 0) await Task.Delay(rest, ct).ConfigureAwait(false);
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
    private sealed class Held(IInput input, Func<bool> may)
    {
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
        private readonly HashSet<int> _buttons = new();
        private bool _over;

        public void Key(string code, bool down)
        {
            lock (_keys)
            {
                if (_over || !may() || Keys.Scan(code) == null) return;
                if (down) _keys.Add(code); else _keys.Remove(code);
                input.Key(code, down);
            }
        }

        /// <summary>Everything that isn't held: moving, the wheel, typed text, a paste. Asked again here, so Stop or "view only" lets nothing more through.</summary>
        public void Do(Action act)
        {
            lock (_keys) if (!_over && may()) act();
        }

        public void Button(int b, bool down)
        {
            lock (_keys)
            {
                if (_over || !may()) return;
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

    private async Task ListenAsync(WebSocket ws, Device device, Held held, Link link, CancellationToken session, CancellationToken line)
    {
        var b = new byte[4096];
        while (true)
        {
            var n = 0;
            while (true)
            {
                var m = await ws.ReceiveAsync(b.AsMemory(n), line).ConfigureAwait(false);
                link.Heard = System.Diagnostics.Stopwatch.GetTimestamp();
                /* Ended here: not one more key counts, however fast it follows. */
                if (session.IsCancellationRequested) return;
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
            if (kind == "here") continue;
            if (kind == "shown") { link.Shown((uint)Math.Clamp(N("n"), 0, uint.MaxValue)); continue; }
            /* Its own right, asked at every request. Looking at another screen is looking, not touching. */
            if (kind == "screen") { if (device.May.Screens && (int)Math.Clamp(N("n"), 0, 63) is var which && which < screen.Monitors.Count) { screen.Showing = which; link.Stir(); } continue; }
            if (kind == "pace") { link.Pace = (int)Math.Clamp(N("ms"), 33, 2000); continue; }
            /* Checked for every single message, so "view only" takes hold the moment you choose it. */
            if (!device.May.Control || !ControlAllowed) { held.Let(false); continue; }
            if (kind is "button" or "key" or "text") link.Act(clipboard.Version);
            if (kind is not "move") link.Stir();
            switch (kind)
            {
                case "paste":
                    if (device.May.Paste && T("s") is { Length: > 0 and <= 1_000_000 } pasted)
                    {
                        held.Do(() => clipboard.SetText(pasted));
                        /* Our own doing: not sent back as something copied there. */
                        link.Copied = clipboard.Version;
                    }
                    break;
                case "move":
                    var (x, y) = screen.OnDesk(Math.Clamp(N("x"), 0, 1), Math.Clamp(N("y"), 0, 1));
                    held.Do(() => input.Move(x, y));
                    break;
                case "button": if (N("b") is 0 or 1 or 2) held.Button((int)N("b"), B("down")); break;
                case "wheel":
                    var (across, down) = ((int)Math.Clamp(N("x"), -1200, 1200), (int)Math.Clamp(N("y"), -1200, 1200));
                    held.Do(() => input.Wheel(across, down));
                    break;
                case "key": held.Key(T("code"), B("down")); break;
                case "text": if (T("s") is { Length: > 0 and <= 500 } typed) held.Do(() => input.Type(typed)); break;
                case "release": held.Let(false); break;
            }
        }
    }
}
