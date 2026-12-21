using System.Diagnostics;
using System.Text;
using Veraxfer.Engine.Agents;

namespace Veraxfer.App.Ask;

/// <summary>
/// One running app that Ask uses: its own MCP server, started from the program and arguments the person chose in VeraXfer,
/// with its input and output as lines (no network port). Every line from the page passes <see cref="AppGate"/> first.
/// </summary>
internal sealed class AppLink : IDisposable
{
    private const int MostLine = 4 * 1048576;
    private readonly Process _p;
    private readonly Action<string> _toPage;
    private readonly Action<string> _closed;
    private readonly Func<HeldCall, Task<bool>> _ask;
    private readonly object _writing = new();
    private int _done;

    public AskApp App { get; }
    public AppGate Gate { get; }

    private AppLink(AskApp app, Process p, Action<string> toPage, Action<string> closed, Func<HeldCall, Task<bool>> ask)
    {
        App = app;
        Gate = new AppGate(app.Access);
        _p = p;
        _toPage = toPage;
        _closed = closed;
        _ask = ask;
    }

    /// <summary>
    /// Starts the app. Its answers go to <paramref name="toPage"/>, a line at a time; <paramref name="closed"/> when it ends;
    /// <paramref name="ask"/> asks the person about one held change (true: run exactly that call).
    /// </summary>
    public static AppLink Start(AskApp app, Action<string> toPage, Action<string> closed, Func<HeldCall, Task<bool>> ask)
    {
        if (!Path.IsPathFullyQualified(app.Program) || !File.Exists(app.Program)) throw new InvalidOperationException($"{app.Name}'s program isn't there any more.");
        var si = new ProcessStartInfo(app.Program, app.Arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(app.Program)!,
        };
        var p = Process.Start(si) ?? throw new InvalidOperationException($"{app.Name} didn't start.");
        var link = new AppLink(app, p, toPage, closed, ask);
        _ = link.ReadAsync();
        _ = link.DrainAsync();
        return link;
    }

    /// <summary>A line from the page: to the app if the gate lets it pass, after the person's yes if it is a change, otherwise the gate's answer back to the page.</summary>
    public void Send(string line)
    {
        var g = Gate.ToApp(line);
        switch (g.Verdict)
        {
            case GateVerdict.Pass:
                Write(line);
                return;
            case GateVerdict.Ask:
                _ = AskThenSendAsync(g.Held!);
                return;
            default:
                AskLog.Write($"app {App.Name}: refused a call from Ask");
                if (g.Reply.Length > 0) _toPage(g.Reply);
                return;
        }
    }

    private async Task AskThenSendAsync(HeldCall held)
    {
        bool yes;
        try { yes = await _ask(held).ConfigureAwait(false); }
        catch (Exception ex) when (ex is AgentRefusedException or OperationCanceledException or InvalidOperationException) { yes = false; }
        var line = Gate.Release(held, yes && _done == 0, out var refusal);
        AskLog.Write($"app {App.Name}: {held.Tool} {(line != null ? "allowed" : "refused")}");
        if (line != null) Write(line);
        else if (refusal.Length > 0) _toPage(refusal);
    }

    private void Write(string line)
    {
        try
        {
            lock (_writing)
            {
                _p.StandardInput.WriteLine(line);
                _p.StandardInput.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { End("it stopped"); }
    }

    private async Task ReadAsync()
    {
        var r = _p.StandardOutput;
        var sb = new StringBuilder();
        var buf = new char[8192];
        try
        {
            int n;
            while ((n = await r.ReadAsync(buf, 0, buf.Length)) > 0)
                for (var i = 0; i < n; i++)
                {
                    if (buf[i] == '\n')
                    {
                        var line = sb.ToString().TrimEnd('\r');
                        sb.Clear();
                        if (line.Length == 0) continue;
                        Gate.FromApp(line);
                        _toPage(line);
                    }
                    else if (sb.Length >= MostLine) { End("it sent a line that is too long"); return; }
                    else sb.Append(buf[i]);
                }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
        End("it ended");
    }

    /* what it writes to its error output is read and let go, so it never blocks on a full pipe */
    private async Task DrainAsync()
    {
        try
        {
            var buf = new char[4096];
            while (await _p.StandardError.ReadAsync(buf, 0, buf.Length) > 0) { }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
    }

    private void End(string why)
    {
        if (Interlocked.Exchange(ref _done, 1) != 0) return;
        try { if (!_p.HasExited) _p.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        _closed(why);
    }

    public void Dispose()
    {
        End("closed");
        _p.Dispose();
    }
}
