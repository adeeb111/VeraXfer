using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Veraxfer.Remote;

/// <summary>A PC that allowed this one: its certificate, where it was last seen, and the key it gave.</summary>
internal sealed record Pc(string Id, string Name, string Address, string Key, string Home = "/");

/// <summary>A router or switch you opened before. Its password is never kept.</summary>
internal sealed record Router(string Via, string Kind, string Host, int Port, string User, bool Old, int Speed);

/// <summary>What you can reach from here. Kept encrypted for this Windows user.</summary>
internal sealed class Pcs
{
    private sealed record Kept(List<Pc>? Pcs, List<Router>? Routers);
    private readonly string _path;
    private readonly Func<byte[], bool, byte[]> _protect;
    private readonly object _lock = new();
    private readonly List<Pc> _all = new();
    private readonly List<Router> _routers = new();

    /// <param name="protect">Encrypts (true) or decrypts (false).</param>
    public Pcs(string path, Func<byte[], bool, byte[]> protect)
    {
        (_path, _protect) = (path, protect);
        try
        {
            if (!File.Exists(path)) return;
            var kept = JsonSerializer.Deserialize<Kept>(protect(File.ReadAllBytes(path), false));
            _all = kept?.Pcs?.Where(p => p is { Id.Length: 64, Key.Length: 64, Name: not null, Address: not null }).ToList() ?? new();
            _routers = kept?.Routers?.Where(r => r is { Via: not null, Kind: not null, Host: not null, User: not null }).ToList() ?? new();
        }
        /* Copied from another PC or damaged: each PC is simply asked again. */
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or CryptographicException) { }
    }

    public IReadOnlyList<Pc> All { get { lock (_lock) return _all.ToList(); } }
    public IReadOnlyList<Router> Routers { get { lock (_lock) return _routers.ToList(); } }
    public Pc? Find(string id) { lock (_lock) return _all.Find(p => p.Id == id); }

    public void Set(Pc pc)
    {
        lock (_lock)
        {
            var i = _all.FindIndex(p => p.Id == pc.Id);
            if (i < 0) _all.Add(pc); else _all[i] = pc;
            Save();
        }
    }

    public void Forget(string id)
    {
        lock (_lock)
        {
            _all.RemoveAll(p => p.Id == id);
            _routers.RemoveAll(r => r.Via == id);
            Save();
        }
    }

    /// <summary>The one used last comes first.</summary>
    public void Set(Router r, bool keep)
    {
        lock (_lock)
        {
            _routers.RemoveAll(x => (x.Via, x.Kind, x.Host, x.Port, x.User) == (r.Via, r.Kind, r.Host, r.Port, r.User));
            if (keep) _routers.Insert(0, r);
            if (_routers.Count > 200) _routers.RemoveAt(200);
            Save();
        }
    }

    private void Save()
    {
        var temp = _path + ".new";
        File.WriteAllBytes(temp, _protect(JsonSerializer.SerializeToUtf8Bytes(new Kept(_all, _routers)), true));
        File.Move(temp, _path, true);
    }
}

/// <summary>
/// The window on your own PC that shows several others at once. The page talks only to this program, on this PC; this holds
/// the keys and the encrypted lines to the other PCs. Files are VeraXfer's own business: the page only says what you want,
/// and VeraXfer reaches the PCs, and the routers behind them, through here.
/// Only the window VeraXfer opened knows the word that makes it do anything.
/// </summary>
internal sealed class Desk(Pcs pcs, string dropped, Terminals here, Func<CancellationToken, Task<IReadOnlyList<Found>>> nearby, Action<object> tell)
{
    /// <summary>The name the page uses for this very PC.</summary>
    private const string Here = "here";
    private const string NoAnswer = "No answer. Is remote control on there, and on the same network or VPN?";
    private const string NotAllowed = "That PC no longer allows this one.";
    /* The terminal draws its own colours and sizes, which needs styles written by the page's own script. */
    private static readonly string Policy = Web.OwnPage.Replace("style-src 'self'", "style-src 'self' 'unsafe-inline'", StringComparison.Ordinal);
    private readonly string _word = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private string _own = "";
    /// <summary>VeraXfer's transfers as it last told them, and a sign that there is something newer.</summary>
    private (string Text, TaskCompletionSource Newer) _jobs = ("{\"jobs\":[]}", new(TaskCreationOptions.RunContinuationsAsynchronously));
    private readonly object _lock = new();

    public void ShowJobs(string json)
    {
        TaskCompletionSource was;
        lock (_lock) { was = _jobs.Newer; _jobs = (json, new(TaskCreationOptions.RunContinuationsAsynchronously)); }
        was.TrySetResult();
    }

    private void TellPcs() => tell(new { t = "pcs", pcs = pcs.All.Select(p => new { id = p.Id, name = p.Name, home = p.Home }) });

    public string Start(TcpListener listener, CancellationToken ct)
    {
        _own = "127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Web.ServeAsync(listener, ServeAsync, ct);
        TellPcs();
        return $"http://{_own}/#{_word}";
    }

    private bool IsWord(string? w) => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(w ?? ""), Encoding.ASCII.GetBytes(_word));

    private async Task ServeAsync(NetworkStream s, CancellationToken ct)
    {
        using var slow = CancellationTokenSource.CreateLinkedTokenSource(ct);
        slow.CancelAfter(TimeSpan.FromSeconds(10));
        if (await Web.ReadAsync(s, slow.Token).ConfigureAwait(false) is not { } r) return;
        Task Say(int code, object what) => Web.ReplyAsync(s, code, "application/json", JsonSerializer.SerializeToUtf8Bytes(what), ct);
        if (r.Method == "CONNECT") { await ProxyAsync(s, r, ct).ConfigureAwait(false); return; }
        if (r["Host"] != _own) { await Say(421, new { error = "Wrong address." }).ConfigureAwait(false); return; }
        /* VeraXfer itself, not the page: it knows the word and names no site. */
        if (r.Path.StartsWith("/pc/", StringComparison.Ordinal))
        {
            if (r["Origin"] != null || !IsWord(r["X-Desk"])) { await Say(403, new { error = "Only for VeraXfer." }).ConfigureAwait(false); return; }
            await FilesAsync(s, r, Say, ct).ConfigureAwait(false);
            return;
        }
        if (r.Method == "GET" && r.Path is "/live" or "/term")
        {
            /* A browser can't add a header to this kind of line, so the word comes as the second "protocol". */
            var word = r["Sec-WebSocket-Protocol"]?.Split(',').Select(p => p.Trim()).ToArray() is ["vxr", var w] ? w : null;
            if (r["Origin"] != "http://" + _own || !IsWord(word)) { await Say(403, new { error = "Open this window from VeraXfer." }).ConfigureAwait(false); return; }
            if (r.Path == "/term" && r.Asked("pc") == Here) await HereAsync(s, r, ct).ConfigureAwait(false); else await PassAsync(s, r, ct).ConfigureAwait(false);
            return;
        }
        if (r.Method == "GET")
        {
            if (r.Path is "/" or "/view.js" or "/desk.js" or "/routers.js" or "/desk.css" or "/xterm.js" or "/xterm.css" or "/fit.js" && await Web.FileAsync(s, r.Path == "/" ? "desk.html" : r.Path[1..], ct, Policy).ConfigureAwait(false)) return;
            await Say(404, new { error = "Nothing here." }).ConfigureAwait(false);
            return;
        }
        if (r["Origin"] != "http://" + _own || !IsWord(r["X-Desk"])) { await Say(403, new { error = "Open this window from VeraXfer." }).ConfigureAwait(false); return; }
        if (r.Path == "/api/drop")
        {
            try { await Say(200, new { path = await Arrivals.TakeAsync(dropped, r, ct).ConfigureAwait(false) }).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Say(500, new { error = ex.Message }).ConfigureAwait(false); }
            return;
        }
        using var d = JsonDocument.Parse(await r.SmallAsync(ct).ConfigureAwait(false) ?? Array.Empty<byte>());
        var o = d.RootElement.Clone();
        var pc = Wire.Text(o, "pc");
        switch (r.Path)
        {
            case "/api/pcs":
                await Say(200, new { pcs = pcs.All.Select(p => new { id = p.Id, name = p.Name }) }).ConfigureAwait(false);
                return;
            case "/api/nearby":
                var known = pcs.All.Select(p => p.Id).ToHashSet();
                await Say(200, new { found = (await nearby(ct).ConfigureAwait(false)).Where(f => !known.Contains(f.Id)).Select(f => new { name = f.Name, address = f.Address }) }).ConfigureAwait(false);
                return;
            case "/api/add":
                await AddAsync(s, Wire.Text(o, "address"), ct).ConfigureAwait(false);
                return;
            case "/api/forget":
                pcs.Forget(pc);
                TellPcs();
                await Say(200, new { ok = true }).ConfigureAwait(false);
                return;
            case "/api/do":
                await WantAsync(o, Say).ConfigureAwait(false);
                return;
            case "/api/jobs":
                await JobsAsync(s, ct).ConfigureAwait(false);
                return;
            case "/api/ports":
                await Say(200, new { ports = await PortsAsync(pc, ct).ConfigureAwait(false) }).ConfigureAwait(false);
                return;
            case "/api/routers":
                await Say(200, new { routers = pcs.Routers.Select(x => new { via = x.Via, kind = x.Kind, host = x.Host, port = x.Port, user = x.User, old = x.Old, speed = x.Speed }) }).ConfigureAwait(false);
                return;
            case "/api/router":
                int N(string k) => o.TryGetProperty(k, out var v) && v.TryGetInt32(out var n) ? n : 0;
                if (pc == Here || pcs.Find(pc) != null) pcs.Set(new Router(pc, Wire.Text(o, "kind"), Wire.Text(o, "host"), N("port"), Wire.Text(o, "user"), Wire.Yes(o, "old"), N("speed")), !Wire.Yes(o, "forget"));
                await Say(200, new { ok = true }).ConfigureAwait(false);
                return;
        }
        await Say(404, new { error = "Nothing here." }).ConfigureAwait(false);
    }

    // ---- lines to the other PCs ------------------------------------------------------------------

    private static bool IsSilence(Exception ex, CancellationToken ct) => ex is SocketException or IOException or AuthenticationException or WebSocketException || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    /// <summary>An encrypted line to exactly this PC. If it moved to another address, it is looked for on the network.</summary>
    private async Task<SslStream> LineAsync(Pc p, CancellationToken ct)
    {
        try { return await To(p.Address).ConfigureAwait(false); }
        catch (Exception ex) when (IsSilence(ex, ct))
        {
            if ((await nearby(ct).ConfigureAwait(false)).FirstOrDefault(f => f.Id == p.Id) is not { } f || f.Address == p.Address) throw;
            var line = await To(f.Address).ConfigureAwait(false);
            /* Its certificate was right, so this really is where it is now. */
            if (pcs.Find(p.Id) is { } still) pcs.Set(still with { Address = f.Address });
            return line;
        }

        async Task<SslStream> To(string address)
        {
            var at = Secure.ReadAddress(address) ?? throw new IOException("No address.");
            return (await Secure.ConnectAsync(at.Host, at.Port, p.Id, ct).ConfigureAwait(false)).Line;
        }
    }

    private static Task AskAsync(Stream s, string method, string path, string? key, string more, CancellationToken ct) =>
        s.WriteAsync(Encoding.ASCII.GetBytes($"{method} {path} HTTP/1.1\r\nHost: veraxfer\r\n{(key != null ? $"X-Key: {key}\r\n" : "")}{more}\r\n"), ct).AsTask();

    private static string Upgrade() => $"Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))}\r\n";

    private async Task PassAsync(NetworkStream page, Request r, CancellationToken ct)
    {
        async Task Sorry(string why)
        {
            if (!await Web.UpgradeAsync(page, r, "vxr", ct).ConfigureAwait(false)) return;
            using var ws = WebSocket.CreateFromStream(page, new WebSocketCreationOptions { IsServer = true, SubProtocol = "vxr" });
            await Wire.CloseAsync(ws, why).ConfigureAwait(false);
        }
        if (pcs.Find(r.Asked("pc") ?? "") is not { } p) { await Sorry("again").ConfigureAwait(false); return; }
        SslStream? line = null;
        try
        {
            byte[] early;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(20));
                line = await LineAsync(p, limit.Token).ConfigureAwait(false);
                await AskAsync(line, "GET", r.Path + (r.Path == "/term" ? "?" + r.Query : r.Asked("again") == "1" ? "?again=1" : ""), p.Key, Upgrade(), limit.Token).ConfigureAwait(false);
                (var code, early) = await Web.HeadOfAnswerAsync(line, limit.Token).ConfigureAwait(false);
                if (code == 401) { pcs.Forget(p.Id); TellPcs(); }
                if (code != 101) { await Sorry(code == 401 ? "again" : NoAnswer).ConfigureAwait(false); return; }
            }
            catch (Exception ex) when (IsSilence(ex, ct)) { await Sorry(NoAnswer).ConfigureAwait(false); return; }
            if (!await Web.UpgradeAsync(page, r, "vxr", ct).ConfigureAwait(false)) return;
            /* From here on both sides speak the same; this only carries it. */
            await page.WriteAsync(early, ct).ConfigureAwait(false);
            await line.WriteAsync(r.Early, ct).ConfigureAwait(false);
            await Wire.JoinAsync(page, line, ct).ConfigureAwait(false);
        }
        finally { if (line != null) await line.DisposeAsync().ConfigureAwait(false); }
    }

    private async Task HereAsync(NetworkStream page, Request r, CancellationToken ct)
    {
        if (!await Web.UpgradeAsync(page, r, "vxr", ct).ConfigureAwait(false)) return;
        using var ws = WebSocket.CreateFromStream(page, new WebSocketCreationOptions { IsServer = true, SubProtocol = "vxr" });
        if (Target.Read(r) is not { } t) { await Wire.CloseAsync(ws, "Check the address and the user name.").ConfigureAwait(false); return; }
        await here.RunAsync(ws, t, () => true, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<string>> PortsAsync(string pc, CancellationToken ct)
    {
        if (pc == Here) return here.Ports();
        if (pcs.Find(pc) is not { } p) return Array.Empty<string>();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(12));
            await using var line = await LineAsync(p, limit.Token).ConfigureAwait(false);
            await AskAsync(line, "GET", "/ports", p.Key, "", limit.Token).ConfigureAwait(false);
            var (_, o) = await AnswerAsync(line, limit.Token).ConfigureAwait(false);
            return o is { } e && e.TryGetProperty("ports", out var all) ? all.EnumerateArray().Select(x => x.GetString() ?? "").Take(64).ToList() : Array.Empty<string>();
        }
        catch (Exception ex) when (IsSilence(ex, ct) || ex is JsonException or InvalidOperationException) { return Array.Empty<string>(); }
    }

    /// <summary>A short answer, whole. The other side closes the line after it.</summary>
    private static async Task<(int Code, JsonElement? Body)> AnswerAsync(Stream s, CancellationToken ct)
    {
        var (code, early) = await Web.HeadOfAnswerAsync(s, ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        ms.Write(early);
        var b = new byte[4096];
        while (await s.ReadAsync(b, ct).ConfigureAwait(false) is var n and > 0) { ms.Write(b, 0, n); if (ms.Length > 65536) throw new IOException("Too long."); }
        using var d = JsonDocument.Parse(ms.ToArray());
        return (code, d.RootElement.ValueKind == JsonValueKind.Object ? d.RootElement.Clone() : null);
    }

    // ---- getting to know a PC --------------------------------------------------------------------

    private async Task AddAsync(NetworkStream s, string address, CancellationToken ct)
    {
        await Web.HeadAsync(s, 200, "application/x-ndjson", null, ct).ConfigureAwait(false);
        Task Line(object what) => s.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(what).Append((byte)'\n').ToArray(), ct).AsTask();
        if (Secure.ReadAddress(address) is not { } at) { await Line(new { error = "That isn't an address. It looks like 192.168.1.20 or office-pc." }).ConfigureAwait(false); return; }
        try
        {
            /* Somebody has a minute to answer there. */
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(80));
            var (line, id) = await Secure.ConnectAsync(at.Host, at.Port, null, limit.Token).ConfigureAwait(false);
            await using var closing = line.ConfigureAwait(false);
            await AskAsync(line, "GET", "/pair", null, Upgrade(), limit.Token).ConfigureAwait(false);
            /* Nothing is said there before we speak, so nothing can have come early. */
            if ((await Web.HeadOfAnswerAsync(line, limit.Token).ConfigureAwait(false)).Code != 101) throw new IOException("Not VeraXfer.");
            using var ws = WebSocket.CreateFromStream(line, new WebSocketCreationOptions());
            var mine = Secure.Number();
            await Wire.SayAsync(ws, new { name = Host.CleanName(Environment.MachineName), seal = Secure.Seal(mine) }, limit.Token).ConfigureAwait(false);
            var theirs = await Wire.HearAsync(ws, limit.Token).ConfigureAwait(false);
            if (Wire.Text(theirs, "error") is { Length: > 0 }) { await Line(new { error = "That PC is busy with another one, or was asked too often. Try again in a while." }).ConfigureAwait(false); return; }
            var number = Wire.Text(theirs, "number");
            if (number.Length != 64 || !number.All(char.IsAsciiHexDigit)) throw new IOException("Not VeraXfer.");
            await Wire.SayAsync(ws, new { number = Convert.ToHexString(mine) }, limit.Token).ConfigureAwait(false);
            await Line(new { code = Secure.Code(id, mine, Convert.FromHexString(number)) }).ConfigureAwait(false);
            /* The window closing while it waits ends the question there too. */
            var answer = Wire.HearAsync(ws, limit.Token);
            var left = s.ReadAsync(new byte[1], limit.Token).AsTask();
            if (await Task.WhenAny(answer, left).ConfigureAwait(false) == left) { await limit.CancelAsync().ConfigureAwait(false); return; }
            var said = await answer.ConfigureAwait(false);
            if (Wire.Text(said, "key") is not { Length: 64 } key) { await Line(new { error = "It wasn't allowed on that PC." }).ConfigureAwait(false); return; }
            var pc = new Pc(id, Host.CleanName(Wire.Text(said, "name")), address.Trim(), key, Wire.Text(said, "home") is { Length: > 0 } home ? home : "/");
            pcs.Set(pc);
            TellPcs();
            await Line(new { id = pc.Id, name = pc.Name }).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSilence(ex, ct) || ex is JsonException) { await Line(new { error = NoAnswer }).ConfigureAwait(false); }
    }

    // ---- for VeraXfer's transfers ----------------------------------------------------------------

    /// <summary>One request about a file on another PC, carried there and back as it is.</summary>
    private async Task FilesAsync(NetworkStream s, Request r, Func<int, object, Task> say, CancellationToken ct)
    {
        var parts = r.Path.Split('/', 4);
        if (parts.Length != 4 || !parts[3].StartsWith("fs/", StringComparison.Ordinal) || pcs.Find(parts[2]) is not { } p) { await say(401, new { error = NotAllowed }).ConfigureAwait(false); return; }
        SslStream line;
        try { line = await LineAsync(p, ct).ConfigureAwait(false); }
        catch (Exception ex) when (IsSilence(ex, ct)) { await say(502, new { error = NoAnswer }).ConfigureAwait(false); return; }
        await using var closing = line.ConfigureAwait(false);
        using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await AskAsync(line, r.Method, $"/{parts[3]}?{r.Query}", p.Key, $"Content-Length: {r.Length}\r\n", ct).ConfigureAwait(false);
        var back = line.CopyToAsync(s, 1 << 17, over.Token);
        var there = r.CopyAsync(line, null, over.Token);
        /* An answer before the end is a refusal: no use sending the rest. VeraXfer leaving ends it there too. */
        if (await Task.WhenAny(back, there).ConfigureAwait(false) == there && await there.ConfigureAwait(false)) await back.ConfigureAwait(false);
        await over.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(back, there).ConfigureAwait(false); } catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>A proxy for VeraXfer's SFTP, SCP and FTP: what goes in here comes out at the chosen PC. The user name is the PC, the password is the word.</summary>
    private async Task ProxyAsync(NetworkStream s, Request r, CancellationToken ct)
    {
        Task Say(int code) => s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {(HttpStatusCode)code}\r\nContent-Length: 0\r\n\r\n"), ct).AsTask();
        var given = "";
        try { if (r["Proxy-Authorization"] is { } a && a.StartsWith("Basic ", StringComparison.Ordinal)) given = Encoding.UTF8.GetString(Convert.FromBase64String(a[6..])); } catch (FormatException) { }
        var i = given.IndexOf(':', StringComparison.Ordinal);
        if (i < 0 || !IsWord(given[(i + 1)..])) { await Say(407).ConfigureAwait(false); return; }
        if (pcs.Find(given[..i]) is not { } p) { await Say(403).ConfigureAwait(false); return; }
        var colon = r.Path.LastIndexOf(':');
        var host = r.Path[..colon].Trim('[', ']');
        SslStream? line = null;
        try
        {
            byte[] early;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(20));
                line = await LineAsync(p, limit.Token).ConfigureAwait(false);
                await AskAsync(line, "GET", $"/tunnel?host={Uri.EscapeDataString(host)}&port={r.Path[(colon + 1)..]}", p.Key, "", limit.Token).ConfigureAwait(false);
                (var code, early) = await Web.HeadOfAnswerAsync(line, limit.Token).ConfigureAwait(false);
                if (code != 200) { await Say(code is >= 400 and < 600 ? code : 502).ConfigureAwait(false); return; }
            }
            catch (Exception ex) when (IsSilence(ex, ct)) { await Say(502).ConfigureAwait(false); return; }
            await s.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
            await s.WriteAsync(early, ct).ConfigureAwait(false);
            await line.WriteAsync(r.Early, ct).ConfigureAwait(false);
            await Wire.JoinAsync(s, line, ct).ConfigureAwait(false);
        }
        finally { if (line != null) await line.DisposeAsync().ConfigureAwait(false); }
    }

    // ---- what you ask for in the window ----------------------------------------------------------

    private async Task WantAsync(JsonElement o, Func<int, object, Task> say)
    {
        var what = Wire.Text(o, "what");
        if (what is not ("files" or "folder" or "paste" or "dropped" or "fetch" or "browse" or "pause" or "resume" or "remove")) { await say(400, new { error = "Unknown." }).ConfigureAwait(false); return; }
        IEnumerable<JsonElement> Each(string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Take(200) : Array.Empty<JsonElement>();
        var paths = Each("paths").Select(x => x.GetString() ?? "").ToList();
        /* What was dropped lies in VeraXfer's own folder and nowhere else. */
        if (what == "dropped" && !paths.All(p => Path.GetFullPath(p).StartsWith(Path.GetFullPath(dropped) + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(p))) { await say(400, new { error = "That file isn't there any more." }).ConfigureAwait(false); return; }
        var routers = new List<object>();
        foreach (var x in Each("routers"))
        {
            var (via, host, user, with) = (Wire.Text(x, "via"), Wire.Text(x, "host"), Wire.Text(x, "user"), Wire.Text(x, "with"));
            if (!Target.IsHost(host) || !x.TryGetProperty("port", out var v) || !v.TryGetInt32(out var port) || port is < 1 or > 65535 || (via != Here && pcs.Find(via) == null)) { await say(400, new { error = "Check the router's address." }).ConfigureAwait(false); return; }
            routers.Add(new { via = via == Here ? null : via, viaName = pcs.Find(via)?.Name, host, port, user, with, old = Wire.Yes(x, "old"), folder = Wire.Text(x, "folder") });
        }
        tell(new { t = "want", what, id = Wire.Text(o, "id"), pcs = Each("pcs").Select(x => x.GetString() ?? "").Where(x => pcs.Find(x) != null).ToList(), routers, paths });
        await say(200, new { ok = true }).ConfigureAwait(false);
    }

    /// <summary>The list of transfers, again each time it changes, for as long as the window is open.</summary>
    private async Task JobsAsync(NetworkStream s, CancellationToken ct)
    {
        await Web.HeadAsync(s, 200, "application/x-ndjson", null, ct).ConfigureAwait(false);
        while (true)
        {
            string text;
            Task newer;
            lock (_lock) (text, newer) = (_jobs.Text, _jobs.Newer.Task);
            await s.WriteAsync(Encoding.UTF8.GetBytes(text + "\n"), ct).ConfigureAwait(false);
            /* Said again now and then, which also shows whether the window is still there. */
            await Task.WhenAny(newer, Task.Delay(TimeSpan.FromSeconds(15), ct)).ConfigureAwait(false);
        }
    }
}
