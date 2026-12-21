using System.Globalization;
using Veraxfer.Engine.Agents;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Terminal;
using VxShell = Veraxfer.Engine.Terminal.Shell;

namespace Veraxfer.App.Terminal;

/// <summary>
/// The Terminal section: VeraXfer's own commands (queue, download, deliver, wait...) and the usual text tools,
/// in /downloads and /data. It never starts another program. Commands go through the same actions as veraxfer and agents
/// (<see cref="AgentDesk"/>), with your own rights: you typed the line, so nothing asks again unless the command itself asks.
/// The shell runs on its own thread; the screen is written in batches on the window's thread.
/// </summary>
internal sealed class TerminalView : Panel, IShellScreen
{
    private readonly TermView _term;
    private readonly VxShell _shell;
    private readonly List<string> _hist = new();
    private int _hi = -1;
    private string? _draft;
    private string? _pasteBlock;
    private CancellationTokenSource? _fg;
    private DateTime _fgStarted, _fgCancelAt;
    private string _fgLine = "";
    private readonly System.Windows.Forms.Timer _status = new() { Interval = 250 };
    private int _spin;
    private bool _tabTwice;

    /* A question from a running command (y/N, read): the next Enter answers it. */
    private ManualResetEventSlim? _askWait;
    private string? _askAnswer;
    private readonly ManualResetEventSlim _quit = new(false);

    private static readonly Color Green = Color.FromArgb(110, 200, 140), Amber = Color.FromArgb(225, 180, 90), Red = Color.FromArgb(240, 110, 100),
        Cyan = Color.FromArgb(110, 190, 210), Blue = Color.FromArgb(120, 170, 255), Purple = Color.FromArgb(180, 150, 240);

    public TerminalView(JobManager manager, Func<Func<object?>, Task<object?>> onWindow)
    {
        Dock = DockStyle.Fill;
        /* TermView owns the font from here and disposes it with itself. */
        _term = new TermView(new Font(Theme.Mono.FontFamily, 10.5f)) { Dock = DockStyle.Fill };
        BackColor = _term.Bg;
        /* You typed the line: your own rights, and no second yes. A command that needs one asks here, [y/N]. */
        var desk = new AgentDesk(manager, onWindow, (_, _) => Task.FromResult(true), new AgentAccess { Level = AgentLevel.Act, AskFirst = false });
        var scratch = Path.Combine(AppPaths.Root, "terminal");
        Directory.CreateDirectory(scratch);
        _shell = new VxShell(new ShellHost
        {
            /* Asked each time: a download folder changed in Settings is /downloads at once. */
            DownloadFolder = () => manager.Settings.DefaultFolder,
            ScratchFolder = scratch,
            Call = desk.CallAsync,
            User = Environment.UserName.ToLowerInvariant(),
        });
        _term.TermKey += OnKey;
        _term.TermChar += OnChar;
        _term.Paste = PasteClipboard;
        _term.CopyScrub = VxShell.Scrub;
        _term.CopyAll = CopyAll;
        _term.SaveLog = SaveLog;
        Controls.Add(_term);
        _status.Tick += (_, _) => StatusTick();
        VisibleChanged += (_, _) =>
        {
            if (!Visible) { _status.Stop(); return; }
            if (_term.AllText().Trim() == "") Welcome();
            Prompt();
            _status.Start();
            BeginInvoke(() => _term.Focus());
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            /* Every command and background job is told to stop, and a question waiting on the screen lets go. */
            _quit.Set();
            try { _fg?.Cancel(); }
            catch (ObjectDisposedException) { }
            try { TakeAsk()?.Set(); }
            catch (ObjectDisposedException) { }
            _shell.Dispose();
            _status.Dispose();
            _quit.Dispose();
        }
        base.Dispose(disposing);
    }

    private static Color ColorOf(ShellColor c) => c switch
    {
        ShellColor.Dim => Color.FromArgb(128, 136, 148),
        ShellColor.Green => Green,
        ShellColor.Amber => Amber,
        ShellColor.Red => Red,
        ShellColor.Cyan => Cyan,
        ShellColor.Blue => Blue,
        ShellColor.Purple => Purple,
        _ => Color.FromArgb(205, 211, 219),
    };

    private void Welcome()
    {
        var dim = ColorOf(ShellColor.Dim);
        _term.Write($"  Terminal · VeraXfer {Application.ProductVersion.Split('+')[0]}\n", Blue);
        _term.Write("  Your transfers as commands: queue, status, download, deliver, send, fetch, wait, pause, resume, history, servers.\n", dim);
        _term.Write("  /downloads is your download folder, /data is for scripts and results. /transfers, /servers and /history are for reading.\n", dim);
        _term.Write("  help for everything · Tab completes · Ctrl+C stops · nothing here starts another program\n\n", dim);
    }

    // ---- the screen, from any thread: batched, one window call per burst, in order -----------------------------------------

    private readonly object _swLock = new();
    private List<(string Text, Color Color)>? _batch;

    void IShellScreen.Write(string text, ShellColor color) => Sw(text, ColorOf(color));

    private void Sw(string s, Color col)
    {
        List<(string, Color)>? b = null;
        lock (_swLock)
        {
            if (_batch == null) { _batch = new(); b = _batch; }
            _batch.Add((s, col));
        }
        if (b == null) return;
        OnUi(() =>
        {
            List<(string Text, Color Color)> items;
            lock (_swLock) { if (_batch == b) _batch = null; items = b.ToList(); }
            var run = new System.Text.StringBuilder();
            var rc = _term.Fg;
            var any = false;
            foreach (var (t, c) in items)
            {
                if (any && c != rc) { _term.Write(run.ToString(), rc); run.Clear(); }
                rc = c;
                any = true;
                run.Append(t);
            }
            if (run.Length > 0) _term.Write(run.ToString(), rc);
        });
    }

    /// <summary>Runs on the window's thread, after any writes already queued (a new action closes the batch).</summary>
    private void Ui(Action a) { lock (_swLock) _batch = null; OnUi(a); }

    private void OnUi(Action a)
    {
        try
        {
            if (IsDisposed) return;
            if (InvokeRequired) BeginInvoke(a);
            else a();
        }
        catch (InvalidOperationException) { }
    }

    void IShellScreen.Clear() => Ui(() => _term.ClearScreen());

    string? IShellScreen.Ask(string question, bool secret, CancellationToken ct)
    {
        using var w = new ManualResetEventSlim(false);
        _askAnswer = null;
        _askWait = w;
        Ui(() =>
        {
            if (_askWait != w) return;
            _term.EndLive();
            _term.Write(question, Amber);
            _term.PromptSegs = new();
            _term.Secret = secret;
            _term.ShowInput = true;
            _term.Input = "";
            _term.Caret = 0;
            _term.Invalidate();
        });
        try { WaitHandle.WaitAny(new[] { w.WaitHandle, _quit.WaitHandle, ct.WaitHandle }); }
        catch (ObjectDisposedException) { return null; }
        /* Time up (read -t) or stopped: the question is taken back, so the next line typed is a command again, not its answer. */
        if (Interlocked.CompareExchange(ref _askWait, null, w) == w)
        {
            Ui(() =>
            {
                _term.Write((_term.Secret ? new string('*', _term.Input.Length) : VxShell.Mask(_term.Input)) + "\n", ColorOf(ShellColor.Dim));
                _term.Input = "";
                _term.Caret = 0;
                _term.Secret = false;
                _term.ShowInput = _fg == null;
                _term.PromptSegs = PromptSegs();
                _term.Invalidate();
            });
            return null;
        }
        /* Answered (or Ctrl+C) at the same moment: Submit or Interrupt set it. */
        try { w.Wait(1000, CancellationToken.None); }
        catch (ObjectDisposedException) { return null; }
        Ui(() => { _term.Secret = false; _term.ShowInput = _fg == null; _term.PromptSegs = PromptSegs(); _term.Invalidate(); });
        return _askAnswer;
    }

    private ManualResetEventSlim? TakeAsk() => Interlocked.Exchange(ref _askWait, null);

    // ---- the prompt --------------------------------------------------------------------------------------------------------

    private List<TermView.Seg> PromptSegs()
    {
        var p = _shell.PromptText;
        /* user@veraxfer:/downloads$ : the name in green, the folder in blue. */
        var at = p.IndexOf(':', StringComparison.Ordinal);
        var end = p.LastIndexOf('$');
        if (at <= 0 || end <= at) return new() { new(p, _term.Fg) };
        return new() { new(p[..at], Green), new(":", _term.Fg), new(p[(at + 1)..end], Blue), new(p[end..], _term.Fg) };
    }

    private void Prompt()
    {
        _term.PromptSegs = PromptSegs();
        _term.Title = $"Terminal · {_shell.Cwd}";
        _term.Secret = false;
        _term.ShowInput = (_fg == null || _askWait != null) && _pasteBlock == null;
        _term.Invalidate();
    }

    // ---- keys --------------------------------------------------------------------------------------------------------------

    private void OnChar(object? s, KeyPressEventArgs e)
    {
        if (char.IsControl(e.KeyChar) || _pasteBlock != null) { e.Handled = _pasteBlock != null; return; }
        e.Handled = true;
        _term.ClearSel();
        _term.Follow();
        _term.Input = _term.Input.Insert(_term.Caret, e.KeyChar.ToString());
        _term.Caret++;
        _tabTwice = false;
        _term.Invalidate();
    }

    private void OnKey(object? s, KeyEventArgs e)
    {
        var k = e.KeyCode;
        var inp = _term.Input;
        var c = _term.Caret;
        if (_pasteBlock != null)
        {
            e.SuppressKeyPress = true;
            if (k == Keys.Enter) { var b = _pasteBlock; _pasteBlock = null; Submit(b); }
            else if (k == Keys.Escape || (e.Control && k == Keys.C)) { _pasteBlock = null; _term.Write("Not run.\n", ColorOf(ShellColor.Dim)); Prompt(); }
            return;
        }
        if (k != Keys.Tab) _tabTwice = false;
        void Done() { e.SuppressKeyPress = true; e.Handled = true; _term.Invalidate(); }
        if (e.Control)
        {
            switch (k)
            {
                case Keys.C: Done(); if (!_term.Copy()) Interrupt(); return;
                case Keys.V: Done(); PasteClipboard(); return;
                case Keys.L: Done(); _term.ClearScreen(); Prompt(); return;
                case Keys.U: Done(); _term.Input = inp[c..]; _term.Caret = 0; return;
                case Keys.K: Done(); _term.Input = inp[..c]; return;
                case Keys.A: Done(); _term.Caret = 0; return;
                case Keys.E: Done(); _term.Caret = inp.Length; return;
                case Keys.W or Keys.Back:
                {
                    Done();
                    var a = c;
                    while (a > 0 && inp[a - 1] == ' ') a--;
                    while (a > 0 && inp[a - 1] != ' ' && inp[a - 1] != '/') a--;
                    _term.Input = inp.Remove(a, c - a);
                    _term.Caret = a;
                    return;
                }
            }
        }
        switch (k)
        {
            case Keys.PageUp or Keys.PageDown: Done(); _term.ScrollPage(k == Keys.PageUp ? 1 : -1); return;
            case Keys.Enter: Done(); EnterLine(); return;
            case Keys.Back: Done(); if (c > 0) { _term.Input = inp.Remove(c - 1, 1); _term.Caret--; } return;
            case Keys.Delete: Done(); if (c < inp.Length) _term.Input = inp.Remove(c, 1); return;
            case Keys.Left:
                Done();
                if (c > 0) _term.Caret = e.Control ? Math.Max(0, inp.LastIndexOf(' ', Math.Max(0, c - 2)) + 1) : c - 1;
                return;
            case Keys.Right:
                Done();
                if (c < inp.Length) { var n = inp.IndexOf(' ', c + 1); _term.Caret = e.Control ? (n < 0 ? inp.Length : n) : c + 1; }
                return;
            case Keys.Home: Done(); _term.Caret = 0; return;
            case Keys.End: Done(); _term.Caret = inp.Length; return;
            case Keys.Escape:
                Done();
                /* Esc on an empty line leaves the Terminal; otherwise it clears the line. */
                if (inp == "" && _fg == null) { SelectNextControl(_term, true, true, true, true); return; }
                _term.Input = "";
                _term.Caret = 0;
                return;
            case Keys.Tab: Done(); if (_askWait == null) Complete(); return;
            case Keys.Up or Keys.Down:
                Done();
                if (_askWait != null || _hist.Count == 0) return;
                if (_hi < 0 && k == Keys.Up) _draft = inp;
                _hi = k == Keys.Up ? (_hi < 0 ? _hist.Count - 1 : Math.Max(0, _hi - 1)) : (_hi < 0 ? -1 : _hi + 1);
                if (_hi >= _hist.Count || _hi < 0) { _hi = -1; _term.Input = _draft ?? ""; _draft = null; }
                else _term.Input = _hist[_hi];
                _term.Caret = _term.Input.Length;
                return;
        }
    }

    private void Complete()
    {
        var all = _shell.Complete(_term.Input, _term.Caret);
        if (all.Count == 0) return;
        var line = _term.Input;
        var c = _term.Caret;
        var start = c;
        while (start > 0 && line[start - 1] != ' ') start--;
        var word = line[start..c];
        var common = all.Aggregate((a, b) =>
        {
            var n = 0;
            while (n < a.Length && n < b.Length && a[n] == b[n]) n++;
            return a[..n];
        });
        if (common.Length > word.Length || all.Count == 1)
        {
            var put = all.Count == 1 && !common.EndsWith('/') ? common + " " : common;
            _term.Input = line[..start] + put + line[c..];
            _term.Caret = start + put.Length;
            _term.Invalidate();
            return;
        }
        /* Tab twice shows the choices, as in bash. */
        if (!_tabTwice) { _tabTwice = true; return; }
        _tabTwice = false;
        foreach (var seg in _term.PromptSegs) _term.Write(seg.T, seg.C);
        _term.Write(line + "\n", _term.Fg);
        _term.Write(string.Join("  ", all.Take(200)) + (all.Count > 200 ? $"  … {all.Count - 200} more" : "") + "\n", ColorOf(ShellColor.Dim));
        Prompt();
    }

    private void Interrupt()
    {
        if (TakeAsk() is { } aw)
        {
            _askAnswer = null;
            _term.Write((_term.Secret ? new string('*', _term.Input.Length) : VxShell.Mask(_term.Input)) + "^C\n", ColorOf(ShellColor.Dim));
            _term.Input = "";
            _term.Caret = 0;
            aw.Set();
            return;
        }
        if (_fg is { } fg)
        {
            if (fg.IsCancellationRequested && (DateTime.UtcNow - _fgCancelAt).TotalSeconds > 2)
            {
                _term.Write("^C again: still stopping; it may finish out of sight.\n", Amber);
                return;
            }
            try { fg.Cancel(); }
            catch (ObjectDisposedException) { return; }
            _fgCancelAt = DateTime.UtcNow;
            _term.Write("^C\n", Amber);
            return;
        }
        _term.Write(VxShell.Mask(_term.Input) + "^C\n", ColorOf(ShellColor.Dim));
        _term.Input = "";
        _term.Caret = 0;
        Prompt();
    }

    /// <summary>A pasted block of lines is shown first and runs only on Enter, so a paste can't run on its own.</summary>
    private void PasteClipboard()
    {
        string t;
        try { t = Clipboard.GetText(); }
        catch (System.Runtime.InteropServices.ExternalException) { return; }
        if (string.IsNullOrEmpty(t) || _pasteBlock != null) return;
        t = t.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = t.Split('\n').Where(z => z.Trim() != "").ToList();
        var pasted = lines.Count;
        var dropped = 0;
        if (VxShell.TranscriptCommands(lines, out var outDropped) is { Count: > 0 } cmds) { lines = cmds; dropped = outDropped; }
        if ((lines.Count <= 1 && dropped == 0) || _askWait != null || _fg != null)
        {
            var one = string.Join(" ", lines).Replace("\t", " ");
            _term.Input = _term.Input.Insert(_term.Caret, one);
            _term.Caret += one.Length;
            _term.Invalidate();
            return;
        }
        _pasteBlock = (_term.Input.Trim() != "" ? _term.Input + "\n" : "") + string.Join("\n", lines);
        _term.Input = "";
        _term.Caret = 0;
        _term.Write("\n", _term.Fg);
        foreach (var l in lines.Take(14)) _term.Write("  │ " + VxShell.Mask(l) + "\n", ColorOf(ShellColor.Dim));
        if (lines.Count > 14) _term.Write($"  │ … {lines.Count - 14} more lines\n", ColorOf(ShellColor.Dim));
        _term.Write(dropped > 0
            ? $"Pasted a copied session ({pasted} lines): kept {lines.Count} commands, left out {dropped} lines of output. Enter runs · Esc cancels\n"
            : $"Pasted {lines.Count} lines. Enter runs them · Esc cancels\n", Amber);
        Prompt();
    }

    private void EnterLine()
    {
        var line = _term.Input;
        _term.Input = "";
        _term.Caret = 0;
        Submit(line);
    }

    private void Submit(string line)
    {
        _term.Follow();
        _term.ClearSel();
        if (TakeAsk() is { } aw)
        {
            _term.Write(_term.Secret ? new string('*', line.Length) + "\n" : line + "\n", _term.Fg);
            _askAnswer = line;
            _term.Secret = false;
            _term.ShowInput = false;
            _term.Invalidate();
            aw.Set();
            return;
        }
        if (_fg != null)
        {
            /* Never lost: the line waits in the box while a command runs. */
            if (line.Trim() != "") { _term.Input = line; _term.Caret = line.Length; _term.Flash("Still running. Your line waits here; Ctrl+C stops the command."); }
            return;
        }
        _term.NumberStop();
        foreach (var sg in _term.PromptSegs) _term.Write(sg.T, sg.C);
        var shown = VxShell.Mask(line);
        _term.Write(shown.Replace("\n", "\n  │ ") + "\n", _term.Fg);
        line = line.Trim();
        _hi = -1;
        _draft = null;
        if (line == "") { Prompt(); return; }
        /* A copied prompt (user@host:~$, PS C:\>) or a placeholder (<file>, ...) is explained, not run. */
        var fixedLines = new List<string>();
        string? why = null;
        foreach (var l in line.Split('\n'))
        {
            var f = VxShell.CopiedPrompt(l, out var w);
            if (f != null) why ??= w;
            fixedLines.Add(f ?? l);
        }
        if (why != null)
        {
            _term.Write($"Not run: {why}.\n", Amber);
            var fx = string.Join("\n", fixedLines);
            if (fixedLines.Count == 1)
            {
                _term.Write("Check the line below and press Enter to run it.\n", ColorOf(ShellColor.Dim));
                Prompt();
                _term.Input = fx;
                _term.Caret = fx.Length;
                _term.Invalidate();
            }
            else
            {
                _pasteBlock = fx;
                foreach (var l in fixedLines.Take(14)) _term.Write("  │ " + VxShell.Mask(l) + "\n", ColorOf(ShellColor.Dim));
                _term.Write("Without the prompts: Enter runs them · Esc cancels\n", Amber);
                Prompt();
            }
            return;
        }
        _term.NumberStart();
        /* History keeps the line as typed, in memory only; never saved to disk. */
        var one = line.Replace("\n", " ; ");
        _hist.Remove(one);
        _hist.Add(one);
        if (_hist.Count > 500) _hist.RemoveAt(0);
        var cts = new CancellationTokenSource();
        _fg = cts;
        _fgStarted = DateTime.UtcNow;
        _fgLine = shown.Replace("\n", " ; ");
        _term.ShowInput = false;
        _term.Invalidate();
        var t = new Thread(() =>
        {
            var ex = 2;
            try { ex = _shell.Run(line, this, cts.Token); }
            catch (OperationCanceledException) { ex = 130; }
            catch (OutOfMemoryException) { GC.Collect(); Sw("Out of memory: that command was stopped. VeraXfer carries on.\n", Red); }
            finally
            {
                /* This thread owns the token's lifetime, so it is let go of even when the Terminal closed while the line ran. */
                var done = ex;
                Ui(() => Finish(cts, done));
                cts.Dispose();
            }
        }, 16 * 1024 * 1024) { IsBackground = true, Name = "VeraXfer Terminal" };
        t.Start();
    }

    private void Finish(CancellationTokenSource cts, int exit)
    {
        if (_fg == cts) _fg = null;
        _term.EndLive();
        if (!_term.AtLineStart) _term.Write("\n", _term.Fg);
        if (exit == 130) _term.Write("stopped\n", ColorOf(ShellColor.Dim));
        Prompt();
    }

    /// <summary>Never looks hung: a quiet command shows what is running and for how long.</summary>
    private void StatusTick()
    {
        if (_fg == null || _askWait != null) { _term.ClearStatus(); return; }
        if (!_term.StatusOn && (DateTime.UtcNow - _term.LastWrite).TotalSeconds < 1.5) return;
        if (!_term.CanStatus) return;
        var secs = (int)(DateTime.UtcNow - _fgStarted).TotalSeconds;
        var spin = "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏".Substring(_spin++ % 10, 1);
        _term.Status(new()
        {
            new(spin + " ", Cyan), new("running: ", ColorOf(ShellColor.Dim)), new(_fgLine, _term.Fg),
            new($"  ·  {secs.ToString(CultureInfo.CurrentCulture)} s  ·  Ctrl+C stops", ColorOf(ShellColor.Dim)),
        });
    }

    private void CopyAll()
    {
        var t = _term.SelectedText();
        var sel = t != "";
        if (!sel) t = _term.AllText();
        if (t.Trim() == "") { _term.Flash("Nothing to copy yet."); return; }
        try { Clipboard.SetText(VxShell.Scrub(t).Replace("\n", "\r\n")); _term.Flash(sel ? "Copied the selection" : "Copied the whole session"); }
        catch (System.Runtime.InteropServices.ExternalException) { _term.Flash("The clipboard is busy. Try again."); }
    }

    private void SaveLog()
    {
        var t = _term.AllText();
        if (t.Trim() == "") { _term.Flash("Nothing to save yet."); return; }
        try
        {
            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var name = "Terminal-session-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var f = Path.Combine(docs, name + ".txt");
            /* Never over an earlier save. */
            for (var k = 2; File.Exists(f) && k < 100; k++) f = Path.Combine(docs, $"{name} ({k}).txt");
            File.WriteAllText(f, VxShell.Scrub(t).Replace("\n", "\r\n"));
            _term.Flash("Saved: Documents\\" + Path.GetFileName(f));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _term.Flash("Couldn't save: " + ex.Message); }
    }
}
