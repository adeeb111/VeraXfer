using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Veraxfer.Engine.Remote;

public sealed record RemoteAsk(string Id, string Name, string From, string Code);
public sealed record RemoteDevice(string Id, string Name, bool Control, DateTime LastSeen);
/// <summary>A PC you can control from here, as the window lists it.</summary>
public sealed record RemotePc(string Id, string Name, string Home);
/// <summary>A router or switch picked in the window. ViaId: the PC it is reached from, null for this one. With: sftp, scp or ftp.</summary>
public sealed record RemoteRouter(string? ViaId, string? ViaName, string Host, int Port, string User, string With, bool Old, string Folder);
/// <summary>What you asked for in the window: which files, and where to.</summary>
public sealed record RemoteWant(string What, string Id, IReadOnlyList<string> PcIds, IReadOnlyList<RemoteRouter> Routers, IReadOnlyList<string> Paths);
public sealed record RemoteViewer(string Name, bool Control);

/// <summary>
/// VeraXfer's end of remote control. The work is done by VeraXferRemote.exe, a program of its own: a fault in it can't reach
/// saved passwords or transfers, and it ends when this link does. They talk over its stdin and stdout, not a port.
/// Events come on a background thread.
/// </summary>
public sealed class RemoteLink : IDisposable
{
    private readonly object _lock = new();
    private Process? _process;

    public bool On { get; private set; }
    public bool Starting { get; private set; }
    public string Address { get; private set; } = "";
    public DateTime Until { get; private set; }
    public RemoteViewer? Viewer { get; private set; }
    public IReadOnlyList<RemoteDevice> Devices { get; private set; } = Array.Empty<RemoteDevice>();
    /// <summary>The last file that arrived, and from which device.</summary>
    public string LastFile { get; private set; } = "";
    /// <summary>Why it isn't on, in words to show; empty when you turned it off.</summary>
    public string Why { get; private set; } = "";

    public event EventHandler? Changed;
    public event EventHandler<RemoteAsk>? Asked;
    public event EventHandler<RemoteWant>? Wanted;
    /// <summary>The PCs the window knows, at its start and whenever one is added or removed.</summary>
    public event EventHandler<IReadOnlyList<RemotePc>>? PcsChanged;
    /// <summary>The question with this id is over: answered, given up, or the other PC left.</summary>
    public event EventHandler<string>? AskEnded;

    /// <summary>Lets PCs you allow see and control this PC, for a limited time. It never turns itself on.</summary>
    public void StartHere(string program, string deviceList, int minutes, string filesFolder) =>
        Start(program, "--list", deviceList, "--minutes", minutes.ToString(System.Globalization.CultureInfo.InvariantCulture), "--files", filesFolder);

    /// <summary>The window that controls your other PCs. <see cref="Address"/> is the page to open, on this PC only.</summary>
    public void StartDesk(string program, string pcList, string droppedFolder) => Start(program, "--desk", pcList, "--dropped", droppedFolder);

    internal void Start(string program, params string[] arguments)
    {
        lock (_lock)
        {
            if (_process != null) return;
            if (!File.Exists(program)) { Why = "VeraXferRemote.exe is missing beside VeraXfer. Install VeraXfer again."; }
            else
            {
                var start = new ProcessStartInfo(program) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
                foreach (var a in arguments) start.ArgumentList.Add(a);
                try { _process = Process.Start(start); }
                catch (System.ComponentModel.Win32Exception ex) { Why = "Remote control couldn't start: " + ex.Message; }
                if (_process is { } p)
                {
                    (Starting, Why, LastFile) = (true, "", "");
                    _ = Task.Run(() => ReadAsync(p));
                }
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task ReadAsync(Process p)
    {
        try
        {
            while (await p.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line) Take(line);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        lock (_lock)
        {
            if (_process != p) return;
            _process = null;
            p.Dispose();
            if (Why.Length == 0 && Starting) Why = "Remote control stopped before it was ready.";
            (On, Starting, Viewer, Address) = (false, false, null, "");
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void Take(string line)
    {
        try
        {
            using var d = JsonDocument.Parse(line);
            var o = d.RootElement;
            string S(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            bool B(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
            DateTime D(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTime(out var t) ? t.ToLocalTime() : DateTime.MinValue;
            switch (S(o, "t"))
            {
                case "on": (On, Starting, Address, Until) = (true, false, S(o, "address"), D(o, "until")); break;
                case "desk": (On, Starting, Address) = (true, false, S(o, "address")); break;
                case "file": LastFile = $"{S(o, "name")} from {S(o, "from")}"; break;
                case "off": Why = S(o, "why"); break;
                case "viewer": Viewer = S(o, "id").Length > 0 ? new RemoteViewer(S(o, "name"), B(o, "control")) : null; break;
                case "devices":
                    Devices = o.GetProperty("devices").EnumerateArray().Select(e => new RemoteDevice(S(e, "id"), S(e, "name"), B(e, "control"), D(e, "seen"))).ToList();
                    break;
                case "pcs":
                    PcsChanged?.Invoke(this, o.GetProperty("pcs").EnumerateArray().Select(e => new RemotePc(S(e, "id"), S(e, "name"), S(e, "home"))).Where(p => p.Id.Length == 64 && p.Name.Length > 0).ToList());
                    return;
                case "want":
                    static IReadOnlyList<string> Texts(JsonElement e) => e.EnumerateArray().Select(x => x.GetString() ?? "").ToList();
                    Wanted?.Invoke(this, new RemoteWant(S(o, "what"), S(o, "id"), Texts(o.GetProperty("pcs")),
                        o.GetProperty("routers").EnumerateArray().Select(e => new RemoteRouter(S(e, "via") is { Length: > 0 } v ? v : null, S(e, "viaName") is { Length: > 0 } n ? n : null, S(e, "host"), e.GetProperty("port").GetInt32(), S(e, "user"), S(e, "with"), B(e, "old"), S(e, "folder"))).ToList(),
                        Texts(o.GetProperty("paths"))));
                    return;
                case "ask": Asked?.Invoke(this, new RemoteAsk(S(o, "id"), S(o, "name"), S(o, "from"), S(o, "code"))); return;
                case "ask-over": AskEnded?.Invoke(this, S(o, "id")); return;
                default: return;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return; }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Tell(object what)
    {
        lock (_lock)
        {
            if (_process is not { } p) return;
            try { p.StandardInput.WriteLine(JsonSerializer.Serialize(what)); p.StandardInput.Flush(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    /// <summary>VeraXfer's transfers, for the window to show.</summary>
    public void ShowJobs(object jobs) => Tell(new { t = "jobs", jobs });
    public void Answer(string id, bool allow, bool control) => Tell(new { t = "answer", id, allow, control });
    /// <summary>View only for everybody, until it is allowed again.</summary>
    public void AllowControl(bool on) => Tell(new { t = "control", on });
    public void Disconnect() => Tell(new { t = "disconnect" });
    public void Forget(string deviceId) => Tell(new { t = "forget", id = deviceId });

    /// <summary>Turns it off. If the program doesn't end by itself within three seconds it is ended.</summary>
    public void Stop()
    {
        Process? p;
        lock (_lock) p = _process;
        if (p == null) return;
        Tell(new { t = "stop" });
        _ = Task.Run(async () =>
        {
            await Task.Delay(3000).ConfigureAwait(false);
            lock (_lock) if (_process == p) End(p);
        });
    }

    private static void End(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException or NotSupportedException) { }
    }

    /// <summary>VeraXfer is closing: off now, not in a while.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_process is not { } p) return;
            _process = null;
            try { p.StandardInput.Close(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
            try { if (!p.WaitForExit(1500)) End(p); } catch (InvalidOperationException) { }
            p.Dispose();
        }
    }
}
