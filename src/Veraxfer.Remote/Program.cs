using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Veraxfer.Remote;

/* Started by VeraXfer, with its questions and answers as lines on stdin and stdout: there is no port between the two
   programs. When VeraXfer closes or crashes, stdin ends, and so does this.
     --list <file> --minutes <n> --files <folder>   lets PCs you allow see and control this one
     --desk <file> --dropped <folder>               the window from which you control your other PCs */
if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("Remote control needs Windows."); return 2; }
var minutes = 0;
var hosting = args is ["--list", _, "--minutes", var time, "--files", _] && int.TryParse(time, out minutes) && minutes is >= 1 and <= 1440;
if ((!hosting && args is not ["--desk", _, "--dropped", _]) || !Console.IsInputRedirected)
{
    Console.Error.WriteLine("VeraXfer starts this program: open VeraXfer and choose Remote.");
    return 2;
}

Console.InputEncoding = Console.OutputEncoding = new System.Text.UTF8Encoding(false);
var writing = new object();
void Tell(object what) { lock (writing) { Console.Out.WriteLine(JsonSerializer.Serialize(what)); Console.Out.Flush(); } }
using var off = hosting ? new CancellationTokenSource(TimeSpan.FromMinutes(minutes)) : new CancellationTokenSource();
Host? host = null;
Desk? desk = null;

_ = Task.Run(() =>
{
    while (Console.In.ReadLine() is { } line)
    {
        try
        {
            using var d = JsonDocument.Parse(line);
            var o = d.RootElement;
            string S(string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            bool B(string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
            switch (S("t"))
            {
                case "answer": host?.Answer(S("id"), B("allow"), B("control")); break;
                case "disconnect": host?.Disconnect(); break;
                case "control": if (host != null) host.ControlAllowed = B("on"); break;
                case "forget": host?.Forget(S("id")); break;
                case "jobs": desk?.ShowJobs(line); break;
                case "stop": off.Cancel(); return;
            }
        }
        catch (JsonException) { }
    }
    off.Cancel();
});

try
{
    if (hosting) await HostAsync(args[1], args[5]);
    else await DeskAsync(args[1], args[3]);
    return 0;
}
catch (SocketException) { Tell(new { t = "off", why = $"Port {Secure.Port} is in use on this PC. Is remote control already on in another VeraXfer?" }); return 1; }
catch (OperationCanceledException) { Tell(new { t = "off", why = "" }); return 0; }

async Task HostAsync(string list, string folder)
{
    WindowsScreen.UseRealPixels();
    var devices = new Devices(list);
    void TellDevices() => Tell(new { t = "devices", devices = devices.All.Select(d => new { id = d.Id, name = d.Name, control = d.Control, seen = d.LastSeen }) });
    using var me = Identity.Load(Path.Combine(Path.GetDirectoryName(list)!, "remote-identity.bin"), ForThisUser.Change);
    using var screen = new WindowsScreen();
    host = new Host(Environment.MachineName, me, devices, screen, new WindowsInput(), new WindowsClipboard(), folder, WindowsTerminals.Here());
    host.Asked += a => Tell(new { t = "ask", id = a.Id, name = a.Name, from = a.From, code = a.Code });
    host.AskEnded += id => Tell(new { t = "ask-over", id });
    host.ViewerChanged += v => Tell(new { t = "viewer", id = v?.Id, name = v?.Name, control = v?.Control ?? false });
    host.DevicesChanged += TellDevices;
    host.FileArrived += (name, from) => Tell(new { t = "file", name, from });
    using var listener = Web.ListenToOthers(Secure.Port);
    using var calls = new UdpClient(new IPEndPoint(IPAddress.Any, Secure.Port));
    var run = host.RunAsync(listener, off.Token);
    _ = Nearby.AnswerAsync(calls, me.Id, Environment.MachineName, Secure.Port, off.Token);
    TellDevices();
    var own = Nearby.Own().Select(a => a.Address.ToString()).Where(a => !a.StartsWith("169.254.", StringComparison.Ordinal)).Take(3);
    Tell(new { t = "on", address = string.Join(", ", own.Prepend(Environment.MachineName)), until = DateTime.UtcNow.AddMinutes(minutes) });
    try { await run; } catch (OperationCanceledException) { }
    /* A moment for the last key to be let go of and the viewer to be told. */
    await Task.Delay(300);
    Tell(new { t = "off", why = "" });
}

async Task DeskAsync(string list, string dropped)
{
    desk = new Desk(new Pcs(list, ForThisUser.Change), dropped, WindowsTerminals.Here(), Nearby.FindAsync, Tell);
    using var listener = Web.Listen();
    Tell(new { t = "desk", address = desk.Start(listener, off.Token) });
    await Task.Delay(Timeout.Infinite, off.Token);
}
