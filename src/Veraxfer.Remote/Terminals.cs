using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Veraxfer.Remote;

/// <summary>A router or switch, and how to reach it from the PC that does the reaching.</summary>
internal sealed record Target(string Kind, string Host, int Port, string User, bool Old, int Speed, int Columns, int Rows)
{
    /// <summary>Where it really is, when that was looked up and checked before.</summary>
    public string? Address { get; init; }

    /// <summary>Only what is plainly a name, a number or a path gets through: part of it goes on a command line.</summary>
    public static Target? Read(Request r)
    {
        string S(string k) => r.Asked(k) ?? "";
        int N(string k, int none) => S(k).Length == 0 ? none : int.TryParse(S(k), System.Globalization.NumberStyles.None, null, out var n) ? n : -1;
        var kind = S("kind");
        var t = new Target(kind, S("host").Trim(), N("port", kind == "telnet" ? 23 : 22), S("user").Trim(), S("old") == "1", N("speed", 115200), Math.Clamp(N("cols", 80), 20, 500), Math.Clamp(N("rows", 24), 5, 300));
        return t.Fits() ? t : null;
    }

    internal static bool IsHost(string h) => Regex.IsMatch(h, "^[A-Za-z0-9][A-Za-z0-9.-]{0,252}\\z") || (System.Net.IPAddress.TryParse(h, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.ScopeId == 0);

    private bool Fits() => Kind switch
    {
        "console" => Regex.IsMatch(Host, "^COM[0-9]{1,3}\\z") && Speed is >= 300 and <= 921600,
        "telnet" => IsHost(Host) && Port is >= 1 and <= 65535,
        "ssh" => IsHost(Host) && Port is >= 1 and <= 65535 && Regex.IsMatch(User, "^[A-Za-z0-9_][A-Za-z0-9_.@-]{0,63}\\z"),
        _ => false,
    };

    /// <summary>What ssh.exe is started with.</summary>
    public List<string> Arguments()
    {
        /* Nothing of this PC's own: no config, no keys, no agent. Only a password typed on the other side signs in. */
        var a = new List<string> { "-F", "none", "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none", "-o", "IdentityFile=none", "-o", "PubkeyAuthentication=no", "-o", "User=" + User, "-o", "Port=" + Port.ToString(System.Globalization.CultureInfo.InvariantCulture), "-o", "ServerAliveInterval=20" };
        /* Routers with old software offer nothing newer. Only when you say so, and only for this connection. */
        if (Old) a.AddRange(new[] { "-o", "KexAlgorithms=+diffie-hellman-group14-sha1,diffie-hellman-group1-sha1", "-o", "HostKeyAlgorithms=+ssh-rsa", "-o", "Ciphers=+aes128-cbc,aes256-cbc,3des-cbc" });
        /* No "~." shortcuts: a pasted line must never be able to close the session. */
        /* Connected to by the address that was checked, with its key kept under the name you typed. */
        if (Address != null && Address != Host) a.AddRange(new[] { "-o", "HostKeyAlias=" + Host });
        a.AddRange(new[] { "-e", "none", "-t", "--", Address ?? Host });
        return a;
    }
}

/// <summary>A command line somewhere: bytes out, bytes in, and a size.</summary>
internal interface ITerminal : IDisposable
{
    /// <summary>0 when it is over.</summary>
    ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct);
    Task WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct);
    void Resize(int columns, int rows);
    /// <summary>How its program ended, where there is one.</summary>
    int? ExitCode { get; }
}

/// <summary>Why a terminal couldn't be opened, in words to show.</summary>
internal sealed class TerminalException(string message) : Exception(message);

/// <summary>For sources that can only be read by a waiting thread.</summary>
internal abstract class ThreadedTerminal : ITerminal
{
    private readonly Channel<byte[]> _out = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256) { SingleReader = true });
    private readonly CancellationTokenSource _over = new();
    private byte[] _rest = Array.Empty<byte>();
    protected bool Over => _over.IsCancellationRequested;
    public int? ExitCode { get; protected set; }

    /// <summary>Waits when the reader is behind; once nobody reads any more it only throws away.</summary>
    protected void Put(byte[] b)
    {
        if (Over) return;
        try { _out.Writer.WriteAsync(b, _over.Token).AsTask().GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException) { }
    }

    protected void End() => _out.Writer.TryComplete();

    public async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct)
    {
        while (_rest.Length == 0)
        {
            if (!await _out.Reader.WaitToReadAsync(ct).ConfigureAwait(false)) return 0;
            if (_out.Reader.TryRead(out var next)) _rest = next;
        }
        var n = Math.Min(b.Length, _rest.Length);
        _rest.AsMemory(0, n).CopyTo(b);
        _rest = _rest[n..];
        return n;
    }

    public abstract Task WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct);
    public virtual void Resize(int columns, int rows) { }
    public virtual void Dispose() => _over.Cancel();
}

/// <summary>Telnet: for the many routers and console servers that still speak it. Nothing in it is encrypted.</summary>
internal sealed class TelnetTerminal : ITerminal
{
    private const byte Iac = 255, Dont = 254, Do = 253, Wont = 252, Will = 251, Sb = 250, Se = 240, Echo = 1, GoAhead = 3, Type = 24, Size = 31;
    private readonly TcpClient _c;
    private readonly NetworkStream _s;
    private readonly SemaphoreSlim _writing = new(1);
    private readonly Dictionary<(byte, byte), byte> _said = new();
    private readonly byte[] _in = new byte[8192];
    private readonly List<byte> _sub = new();
    private int _state;
    private byte _verb;
    private bool _cr, _sized;
    private (int C, int R) _size;
    public int? ExitCode => null;

    private TelnetTerminal(TcpClient c, int columns, int rows) => (_c, _s, _size) = (c, c.GetStream(), (columns, rows));

    public static async Task<ITerminal> OpenAsync(Target t, CancellationToken ct)
    {
        var c = new TcpClient { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            await c.ConnectAsync(t.Address ?? t.Host, t.Port, limit.Token).ConfigureAwait(false);
            return new TelnetTerminal(c, t.Columns, t.Rows);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { c.Dispose(); throw new TerminalException($"{t.Host} doesn't answer on port {t.Port}."); }
    }

    private async Task RawAsync(byte[] b, CancellationToken ct)
    {
        await _writing.WaitAsync(ct).ConfigureAwait(false);
        try { await _s.WriteAsync(b, ct).ConfigureAwait(false); } finally { _writing.Release(); }
    }

    public Task WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct)
    {
        var o = new List<byte>(b.Length + 8);
        foreach (var x in b.Span) { o.Add(x); if (x == Iac) o.Add(Iac); else if (x == 13) o.Add(10); }
        return RawAsync(o.ToArray(), ct);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct)
    {
        while (true)
        {
            var n = await _s.ReadAsync(_in.AsMemory(0, Math.Min(_in.Length, b.Length)), ct).ConfigureAwait(false);
            if (n == 0) return 0;
            var reply = new List<byte>();
            var kept = Sort(_in.AsSpan(0, n), b.Span, reply);
            if (reply.Count > 0) await RawAsync(reply.ToArray(), ct).ConfigureAwait(false);
            if (kept > 0) return kept;
        }
    }

    private int Sort(ReadOnlySpan<byte> from, Span<byte> to, List<byte> reply)
    {
        var n = 0;
        foreach (var x in from)
        {
            switch (_state)
            {
                case 0 when x == Iac: _state = 1; break;
                /* Telnet writes a lone carriage return as two bytes. */
                case 0: if (!(x == 0 && _cr)) to[n++] = x; _cr = x == 13; break;
                case 1 when x == Iac: to[n++] = x; _state = 0; break;
                case 1 when x is Will or Wont or Do or Dont: _verb = x; _state = 2; break;
                case 1 when x == Sb: _sub.Clear(); _state = 3; break;
                case 1: _state = 0; break;
                case 2: Agree(x, reply); _state = 0; break;
                case 3 when x == Iac: _state = 4; break;
                case 3: if (_sub.Count < 64) _sub.Add(x); break;
                case 4 when x == Se: if (_sub is [Type, 1, ..]) reply.AddRange(new byte[] { Iac, Sb, Type, 0, (byte)'x', (byte)'t', (byte)'e', (byte)'r', (byte)'m', Iac, Se }); _state = 0; break;
                case 4: _state = 3; break;
            }
        }
        return n;
    }

    private void Agree(byte option, List<byte> reply)
    {
        var (side, answer) = _verb switch
        {
            Will => (Do, option is Echo or GoAhead ? Do : Dont),
            Wont => (Do, Dont),
            Do => (Will, option is GoAhead or Type or Size ? Will : Wont),
            _ => (Will, Wont),
        };
        /* Said once: answering an answer is how two telnets talk for ever. */
        if (_said.TryGetValue((side, option), out var before) ? before == answer : _verb is Wont or Dont) return;
        _said[(side, option)] = answer;
        reply.AddRange(new[] { Iac, answer, option });
        if (option == Size && answer == Will) { _sized = true; reply.AddRange(SizeNow()); }
    }

    private byte[] SizeNow()
    {
        var o = new List<byte> { Iac, Sb, Size };
        foreach (var x in new[] { (byte)(_size.C >> 8), (byte)_size.C, (byte)(_size.R >> 8), (byte)_size.R }) { o.Add(x); if (x == Iac) o.Add(Iac); }
        o.AddRange(new[] { Iac, Se });
        return o.ToArray();
    }

    public void Resize(int columns, int rows)
    {
        _size = (columns, rows);
        if (_sized) _ = RawAsync(SizeNow(), CancellationToken.None).ContinueWith(t => t.Exception, TaskScheduler.Default);
    }

    public void Dispose() => _c.Dispose();
}

/// <summary>Opens terminals on this PC and connects them to a window.</summary>
internal sealed class Terminals(Func<List<string>, int, int, ITerminal> ssh, Func<Target, ITerminal> serial, Func<IReadOnlyList<string>> ports)
{
    private const int Most = 24;
    private int _open;

    public IReadOnlyList<string> Ports() => ports();

    /// <param name="may">Asked for every key and every piece of output, so taking control away holds at once.</param>
    public async Task RunAsync(WebSocket ws, Target t, Func<bool> may, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _open) > Most) { Interlocked.Decrement(ref _open); await Wire.CloseAsync(ws, "Too many terminals are open on that PC.").ConfigureAwait(false); return; }
        ITerminal? term = null;
        /* Output stops at once. The line itself is only cut if the other side doesn't answer the goodbye: a cancelled send
           or receive would cut it before the goodbye is said. */
        using var showing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var line = new CancellationTokenSource();
        Task? show = null, type = null;
        var why = "";
        try
        {
            term = t.Kind switch
            {
                "telnet" => await TelnetTerminal.OpenAsync(t, ct).ConfigureAwait(false),
                "console" => serial(t),
                _ => ssh(t.Arguments(), t.Columns, t.Rows),
            };
            show = ShowAsync(ws, term, may, showing.Token, line.Token);
            type = TypeAsync(ws, term, may, line.Token);
            await (await Task.WhenAny(show, type).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (TerminalException ex) { why = ex.Message; }
        catch (System.ComponentModel.Win32Exception ex) { why = "Windows couldn't open that there: " + ex.Message; }
        catch (JsonException) { }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            await showing.CancelAsync().ConfigureAwait(false);
            line.CancelAfter(TimeSpan.FromSeconds(5));
            await Quietly(show).ConfigureAwait(false);
            term?.Dispose();
            Interlocked.Decrement(ref _open);
        }
        if (why.Length == 0 && !may()) why = "Ended on that PC.";
        await Wire.CloseAsync(ws, why).ConfigureAwait(false);
        await Quietly(type).ConfigureAwait(false);
    }

    private static async Task Quietly(Task? t)
    {
        if (t != null) try { await t.ConfigureAwait(false); } catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or JsonException or ObjectDisposedException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static async Task ShowAsync(WebSocket ws, ITerminal term, Func<bool> may, CancellationToken ct, CancellationToken line)
    {
        var b = new byte[16384];
        try
        {
            while (await term.ReadAsync(b, ct).ConfigureAwait(false) is var n and > 0)
            {
                if (!may()) return;
                await ws.SendAsync(b.AsMemory(0, n), WebSocketMessageType.Binary, true, line).ConfigureAwait(false);
            }
        }
        catch (IOException) { }
        if (!may()) return;
        await Wire.SayAsync(ws, new { t = "end", code = term.ExitCode }, line).ConfigureAwait(false);
    }

    private static async Task TypeAsync(WebSocket ws, ITerminal term, Func<bool> may, CancellationToken ct)
    {
        var b = new byte[16384];
        while (true)
        {
            var m = await ws.ReceiveAsync(b.AsMemory(), ct).ConfigureAwait(false);
            if (m.MessageType == WebSocketMessageType.Close) return;
            if (m.MessageType == WebSocketMessageType.Binary) { if (may()) await term.WriteAsync(b.AsMemory(0, m.Count), ct).ConfigureAwait(false); continue; }
            if (!m.EndOfMessage) return;
            using var d = JsonDocument.Parse(b.AsMemory(0, m.Count));
            if (d.RootElement is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("cols", out var c) && o.TryGetProperty("rows", out var r) && c.TryGetInt32(out var cols) && r.TryGetInt32(out var rows))
                term.Resize(Math.Clamp(cols, 20, 500), Math.Clamp(rows, 5, 300));
        }
    }

    /// <summary>The program that came with Windows, by its full path: never one that happens to lie nearby.</summary>
    public static string Ssh => Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
}
