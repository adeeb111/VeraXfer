using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Veraxfer.Remote;

/* Started by VeraXfer as "VeraXfer.exe --remote ...", with its questions and answers as lines on stdin and stdout: there is no port between the two
   programs. When VeraXfer closes or crashes, stdin ends, and so does this.
     --list <file> --minutes <n> --files <folder> --on <address or all>   lets PCs you allow use this one
     --desk <file> --dropped <folder>               the window from which you control your other PCs */
public static class RemoteMain
{
    /// <summary>Remote control, in its own process: VeraXfer.exe starts a copy of itself with --remote first. This code has no
    /// reference to the engine, so that process can't reach saved passwords or transfers.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("Remote control needs Windows."); return 2; }
        var minutes = 0;
        var hosting = args is ["--list", _, "--minutes", var time, "--files", _, "--on", _] && int.TryParse(time, out minutes) && minutes is >= 1 and <= 1440;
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
                        case "answer": host?.Answer(S("id"), Read(o)); break;
                        case "change": if (Read(o) is { } may) host?.Change(S("id"), may); break;
                        case "disconnect": host?.Disconnect(); break;
                        case "back": host?.LetBack(S("id")); break;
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

        static Rights? Read(JsonElement o) => o.TryGetProperty("may", out var m) && m.ValueKind == JsonValueKind.Object ? m.Deserialize<Rights>()?.Strict() : null;

        try
        {
            if (hosting) await HostAsync(args[1], args[5], args[7] == "all" ? null : IPAddress.Parse(args[7]));
            else await DeskAsync(args[1], args[3]);
            return 0;
        }
        catch (SocketException ex)
        {
            Tell(new { t = "off", why = ex.SocketErrorCode == SocketError.AddressNotAvailable ? "This PC isn't on that network any more. Choose another one." : $"Port {Secure.Port} is in use on this PC. Is remote control already on in another VeraXfer?" });
            return 1;
        }
        catch (OperationCanceledException) { Tell(new { t = "off", why = "" }); return 0; }

        async Task HostAsync(string list, string folder, IPAddress? on)
        {
            WindowsScreen.UseRealPixels();
            var devices = new Devices(list);
            void TellDevices() => Tell(new { t = "devices", devices = devices.All.Select(d => new { id = d.Id, name = d.Name, may = d.May, seen = d.LastSeen, stopped = d.Stopped }) });
            using var me = Identity.Load(Path.Combine(Path.GetDirectoryName(list)!, "remote-identity.bin"), ForThisUser.Change);
            using var screen = new WindowsScreen();
            host = new Host(Environment.MachineName, me, devices, screen, new WindowsInput(), new WindowsClipboard(), folder, WindowsTerminals.Here(), new Reach());
            host.Asked += a => Tell(new { t = "ask", id = a.Id, name = a.Name, from = a.From, code = a.Code });
            host.AskEnded += id => Tell(new { t = "ask-over", id });
            host.ViewerChanged += (v, sees) => Tell(new { t = "viewer", id = v?.Id, name = v?.Name, control = v?.May.Control ?? false, screen = sees });
            host.DevicesChanged += TellDevices;
            host.FileArrived += (name, from) => Tell(new { t = "file", name, from });
            host.TerminalOpened += (router, from) => Tell(new { t = "terminal", host = router, from });
            using var listener = Web.ListenToOthers(on, Secure.Port);
            using var calls = new UdpClient(new IPEndPoint(on ?? IPAddress.Any, Secure.Port));
            var run = host.RunAsync(listener, off.Token);
            _ = Nearby.AnswerAsync(calls, me.Id, Environment.MachineName, Secure.Port, off.Token);
            TellDevices();
            var own = on != null ? new[] { on.ToString() }.AsEnumerable() : Nearby.Own().Select(a => a.Address.ToString()).Where(a => !a.StartsWith("169.254.", StringComparison.Ordinal)).Take(3);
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
    }
}
