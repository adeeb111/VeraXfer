using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Veraxfer.Engine.Remote;

/// <summary>What a PC may do here. Screens: all of them, not just the main one. Files: "none", "folder" (downloads only) or "all". Network: "none", "devices" or "any".</summary>
public sealed record RemoteRights(bool Control, bool Paste, bool Copy, string Files, bool Unwatched, string Network, bool Screens = false)
{
    /// <summary>What the question starts with: enough to work, and nothing beyond this PC.</summary>
    public static readonly RemoteRights Usual = new(true, true, true, "folder", true, "none");
    public static readonly RemoteRights Look = new(false, false, false, "none", false, "none");

    public string InWords => string.Join(", ", new[]
    {
        Screens ? "all screens" : "screen", Control ? "control" : "", Paste && Copy ? "clipboard" : Paste ? "paste in" : Copy ? "copy out" : "",
        Files switch { "all" => "all files", "folder" => "downloads folder", _ => "" }, Network switch { "any" => "whole network", "devices" => "routers", _ => "" },
    }.Where(w => w.Length > 0));
}
public sealed record RemoteAsk(string Id, string Name, string From, string Code);
public sealed record RemoteDevice(string Id, string Name, RemoteRights May, DateTime LastSeen, bool Stopped = false);
/// <summary>A PC you can control from here, as the window lists it.</summary>
public sealed record RemotePc(string Id, string Name, string Home);
/// <summary>A router or switch picked in the window. ViaId: the PC it is reached from, null for this one. With: sftp, scp or ftp.</summary>
public sealed record RemoteRouter(string? ViaId, string? ViaName, string Host, int Port, string User, string With, bool Old, string Folder);
/// <summary>What you asked for in the window: which files, and where to.</summary>
public sealed record RemoteWant(string What, string Id, IReadOnlyList<string> PcIds, IReadOnlyList<RemoteRouter> Routers, IReadOnlyList<string> Paths);
/// <summary>Screen: it sees the screen; otherwise it only transfers files.</summary>
public sealed record RemoteViewer(string Name, bool Control, bool Screen)
{
    /// <summary>The router or server it last opened a terminal to through this PC; empty when none.</summary>
    public string Router { get; init; } = "";
}
/// <summary>A network this PC is on, to let others in from. Address "all": every one of them.</summary>
public sealed record RemoteNetwork(string Name, string Address)
{
    public override string ToString() => Address == "all" ? Name : $"{Name} ({Address})";
}

/// <summary>
/// VeraXfer's end of remote control. The work is done by VeraXfer.exe --remote, a process of its own: a fault in it can't reach
/// saved passwords or transfers, and it ends when this link does. They talk over its stdin and stdout, not a port.
/// Events come on a background thread.
/// </summary>
public sealed class RemoteLink : IDisposable
{
    private readonly object _lock = new();
    private Process? _process;

    /* Read from other threads without the lock: the address is set before On, so On never shows without it. */
    private volatile bool _on;
    private volatile string _address = "";
    public bool On { get => _on; private set => _on = value; }
    public bool Starting { get; private set; }
    public string Address { get => _address; private set => _address = value; }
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
    public void StartHere(string program, string deviceList, int minutes, string filesFolder, string on) =>
        Start(program, "--list", deviceList, "--minutes", minutes.ToString(System.Globalization.CultureInfo.InvariantCulture), "--files", filesFolder, "--on", on);

    /// <summary>The window that controls your other PCs. <see cref="Address"/> is the page to open, on this PC only.</summary>
    public void StartDesk(string program, string pcList, string droppedFolder) => Start(program, "--desk", pcList, "--dropped", droppedFolder);

    /// <summary>The networks this PC is on, the one with the way out first, and all of them together last.</summary>
    public static IReadOnlyList<RemoteNetwork> Networks() =>
        System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal)).Select(a => new RemoteNetwork(n.Name, a.Address.ToString())))
            .Append(new RemoteNetwork("All networks", "all")).ToList();

    internal void Start(string program, params string[] arguments)
    {
        lock (_lock)
        {
            if (_process != null) return;
            if (!File.Exists(program)) { Why = "VeraXfer.exe wasn't found where it runs from. Install VeraXfer again."; }
            else
            {
                var start = new ProcessStartInfo(program) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
                start.ArgumentList.Add("--remote");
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
                case "on": (Address, Until, On, Starting) = (S(o, "address"), D(o, "until"), true, false); break;
                case "desk": (Address, On, Starting) = (S(o, "address"), true, false); break;
                case "file": LastFile = $"{S(o, "name")} from {S(o, "from")}"; break;
                case "terminal": if (Viewer is { } v) Viewer = v with { Router = S(o, "host") }; break;
                case "off": Why = S(o, "why"); break;
                case "viewer": Viewer = S(o, "id").Length > 0 ? new RemoteViewer(S(o, "name"), B(o, "control"), B(o, "screen")) : null; break;
                case "devices":
                    Devices = o.GetProperty("devices").EnumerateArray().Select(e => new RemoteDevice(S(e, "id"), S(e, "name"), e.TryGetProperty("may", out var m) ? m.Deserialize<RemoteRights>() ?? RemoteRights.Look : RemoteRights.Look, D(e, "seen"), B(e, "stopped"))).ToList();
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
    /// <param name="may">Null: not allowed.</param>
    public void Answer(string id, RemoteRights? may) => Tell(new { t = "answer", id, may });
    public void Change(string deviceId, RemoteRights may) => Tell(new { t = "change", id = deviceId, may });
    /// <summary>View only for everybody, until it is allowed again.</summary>
    public void AllowControl(bool on) => Tell(new { t = "control", on });
    /// <summary>Stop: ends it now, and keeps that PC out until <see cref="LetBack"/>.</summary>
    public void Disconnect() => Tell(new { t = "disconnect" });
    public void LetBack(string deviceId) => Tell(new { t = "back", id = deviceId });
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
