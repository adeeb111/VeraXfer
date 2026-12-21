using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Veraxfer.Engine.Agents;

namespace Veraxfer.Engine.Terminal;

/// <summary>The colours the shell writes in. The screen picks the real colours.</summary>
public enum ShellColor { Normal, Dim, Green, Amber, Red, Cyan, Blue, Purple }

/// <summary>What a line needs before it runs: it only looks, it sends traffic, or it acts (writes, starts, stops or changes something).</summary>
public enum ShellNeed { Look, Traffic, Act }

/// <summary>Where a shell's output goes, and who answers its questions.</summary>
public interface IShellScreen
{
    /// <summary>May be called from any thread.</summary>
    void Write(string text, ShellColor color);
    /// <summary>
    /// y/N questions and <c>read</c>: blocks until answered; null when nobody can answer (headless), on Ctrl+C, or once
    /// <paramref name="ct"/> is cancelled (read -t's time ran out, or the command was stopped). A cancelled question leaves the screen.
    /// </summary>
    string? Ask(string question, bool secret, CancellationToken ct);
    void Clear();
}

/// <summary>What a shell may reach: two real folders, and VeraXfer's tools through <see cref="Call"/>.</summary>
public sealed class ShellHost
{
    /// <summary>Shown as /downloads, read and write. Asked each time, so a change of VeraXfer's download folder is followed.</summary>
    public required Func<string> DownloadFolder { get; init; }
    /// <summary>Shown as /data, read and write: scripts, results. The app passes &lt;VeraXfer data&gt;\terminal, never the data folder itself (it holds settings and secrets).</summary>
    public required string ScratchFolder { get; init; }
    /// <summary>AgentDesk.CallAsync: the only way the shell reaches transfers and servers.</summary>
    public required Func<string, JsonElement, CancellationToken, Task<AgentResult>> Call { get; init; }
    /// <summary>Agents and Ask: no Ask(), a time limit, and what needs the window is refused.</summary>
    public bool Headless { get; init; }
    public string User { get; init; } = "you";
    /// <summary>Headless only: may the run write files in /downloads and /data. Off: it only reads.</summary>
    public bool MayAct { get; init; } = true;
    /// <summary>Headless only: a line is stopped (as Ctrl+C) after this long.</summary>
    public TimeSpan TimeLimit { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>A background job (<c>cmd &amp;</c>), for the screen's status.</summary>
public sealed record ShellJobInfo(int Id, string Command, bool Done, int Exit);

/// <summary>
/// VeraXfer's Terminal: a bash-like shell written in C#. It never starts another program
/// and never touches the network itself. It reads and writes only inside two folders (/downloads and /data, no way out by
/// .., a Windows path or a link), and reaches transfers and servers only through <see cref="ShellHost.Call"/> (AgentDesk), so
/// files move only through the engine. The language: pipes, redirects, globs, variables, functions, arrays, if/for/while/case,
/// $( ), $(( )), background jobs, and the text tools (grep sed awk cut sort uniq jq ...). VeraXfer's own commands are veraxfer's.
/// </summary>
public sealed partial class Shell : IDisposable
{
    private const ShellColor ShFg = ShellColor.Normal, ShDim = ShellColor.Dim, ShGreen = ShellColor.Green, ShAmber = ShellColor.Amber,
        ShRed = ShellColor.Red, ShCyan = ShellColor.Cyan, ShBlue = ShellColor.Blue, ShPurple = ShellColor.Purple;
    private const string ShHost = "veraxfer";

    private readonly ShellHost host;
    private readonly object runLock = new();
    private volatile IShellScreen? screen;
    private readonly List<ShJob> shRecent = new();

    public Shell(ShellHost host) : this(host, reading: false) { }

    private Shell(ShellHost host, bool reading)
    {
        ArgumentNullException.ThrowIfNull(host);
        this.host = host;
        shMain.Cwd = shMain.Prev = "/downloads";
        if (reading) return;
        /* the scratch folder is the shell's own: made when missing (the download folder is VeraXfer's, never made here) */
        try { Directory.CreateDirectory(host.ScratchFolder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    private string ShUser => string.IsNullOrWhiteSpace(host.User) ? "you" : host.User;

    /* the download folder now (VeraXfer's setting can change while the Terminal is open); null when it can't be told */
    private string DlFolder
    {
        get
        {
            try { return host.DownloadFolder(); }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException) { return null!; }
        }
    }

    /// <summary>Stops every background job (their output is dropped): the Terminal is closing.</summary>
    public void StopAll()
    {
        lock (shJobs) foreach (var j in shJobs) { j.Abandoned = true; j.Stop(); }
    }

    public void Dispose() => StopAll();

    /// <summary>The folder the shell is in, as it shows it (/downloads, /data/scripts, /transfers).</summary>
    public string Cwd => shMain.Cwd;

    /// <summary>The prompt, e.g. "you@veraxfer:/downloads$ ".</summary>
    public string PromptText => ShUser + "@" + ShHost + ":" + shMain.Cwd + "$ ";

    /// <summary>The background jobs still running, then the last ones that finished.</summary>
    public IReadOnlyList<ShellJobInfo> Jobs
    {
        get
        {
            lock (shJobs)
                return shJobs.Select(j => new ShellJobInfo(j.Id, j.Cmd, false, 0))
                    .Concat(shRecent.Select(j => new ShellJobInfo(j.Id, j.Cmd, true, j.Exit))).ToList();
        }
    }

    /// <summary>
    /// Runs one line (or a script of several) to the end. Blocking: called on a worker thread, never the window's. Ctrl+C is
    /// <paramref name="ct"/>. Returns the exit status ($?). Only one line runs at a time; background jobs (&amp;) go on after.
    /// </summary>
    public int Run(string line, IShellScreen screen, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(screen);
        line ??= "";
        lock (runLock)
        {
            this.screen = screen;
            var job = new ShJob { Id = 0, Cmd = Mask(line) };
            using var limit = host.Headless ? new CancellationTokenSource(host.TimeLimit) : null;
            using var onCancel = ct.Register(job.Stop);
            using var onLimit = limit?.Token.Register(job.Stop);
            var agent = host.Headless ? new ShAgent { Act = host.MayAct, Traffic = host.MayAct } : null;
            int ex = 0;
            /* the line works on a copy of the shell's folder and variables, taken back only when it ends: a line let go of
               after Ctrl+C (below) never changes the next one's */
            ShEnv env;
            lock (shMain.Vars) env = shMain.Clone();
            void Say(string s, ShellColor col) { if (!job.Abandoned) SW(s, col); }
            /* a deep script has room; nesting is still capped (each cap answers on a 1 MB stack too) */
            var th = new Thread(() =>
            {
                tAgent = agent; tEnv = env; tJob = job;
                try { ex = ShRunText(line.Replace("\r", ""), new ShCtx { Job = job, Out = new ShOut { Job = job } }); }
                catch (ShCancel) { ex = 130; }
                catch (ShFlow fl) { ex = fl.Code; }
                catch (ShTooBig e) { Say(e.Message + "\n", ShRed); ex = 2; }
                catch (OutOfMemoryException) { GC.Collect(); Say("shell: ran out of memory - that command was stopped (VeraXfer carries on)\n", ShRed); ex = 2; }
                /* anything else ends this line, never the app (an unhandled exception on this thread would end VeraXfer) */
                catch (Exception e) { Say("shell: " + e.Message + "\n", ShRed); ex = 2; }
                finally { tAgent = null; tEnv = null; tJob = null; }
            }, 16 * 1024 * 1024) { IsBackground = true, Name = "veraxfer shell" };
            th.Start();
            while (!th.Join(200))
            {
                /* let go after a Ctrl+C that isn't heard: nothing more from it reaches the screen or the shell (#34) */
                if (job.Cancel && (DateTime.UtcNow - job.CancelAt).TotalSeconds > 15) { job.Abandoned = true; ex = 130; break; }
            }
            if (!job.Abandoned) { lock (shMain.Vars) shMain.Take(env); job.Cts.Dispose(); }
            if (job.Cancel && ex == 0) ex = 130;
            if (limit != null && limit.IsCancellationRequested) SW("^C stopped after " + host.TimeLimit.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " s (the time limit)\n", ShAmber);
            job.Exit = ex; job.Done = true; shMain.LastExit = ex;
            return ex;
        }
    }

    /// <summary>The typed line with secrets as **** (for the screen and history).</summary>
    public static string Mask(string line) => ShScrub(line ?? "");

    /// <summary>Text that leaves the terminal (Copy all, Save log): secrets as ****, no escape sequences or control characters.</summary>
    public static string Scrub(string text) => ShPlain(ShScrub(text ?? ""));

    /// <summary>
    /// The cleaned line when it starts with a copied prompt (user@host:~$, PS C:\&gt;, A:node#) or holds a placeholder (..., &lt;file&gt;),
    /// with why; null when the line is fine to run. Such a line isn't run: the screen shows why and gives the cleaned line back.
    /// </summary>
    public static string? CopiedPrompt(string line, out string why)
    {
        var r = CopiedPrompt0(line ?? "", out var w);
        why = w ?? "";
        return r;
    }

    /// <summary>A pasted terminal session: only its commands (with their "&gt; " continuation lines), and how many output lines were left out. Null when it isn't one.</summary>
    public static List<string>? TranscriptCommands(List<string> lines, out int outputDropped) => TranscriptCommands0(lines ?? new List<string>(), out outputDropped);

    /// <summary>Plain output in colours: errors red, warnings amber, good words green, addresses cyan, times purple, sizes blue. Null when nothing in it is coloured.</summary>
    public static IReadOnlyList<(string Text, ShellColor Color)>? Highlight(string text)
    {
        var ms = HlRx.Matches(text ?? "");
        if (ms.Count == 0) return null;
        var o = new List<(string, ShellColor)>();
        int at = 0;
        foreach (Match m in ms)
        {
            if (m.Index > at) o.Add((text!.Substring(at, m.Index - at), ShFg));
            var col = m.Groups["bad"].Success ? ShRed : m.Groups["warn"].Success ? ShAmber : m.Groups["ok"].Success ? ShGreen : m.Groups["ip"].Success ? ShCyan : m.Groups["time"].Success ? ShPurple : ShBlue;
            o.Add((m.Value, col));
            at = m.Index + m.Length;
        }
        if (at < text!.Length) o.Add((text.Substring(at), ShFg));
        return o;
    }

    /// <summary>What a line needs before it runs. A script is its worst line; what can't be read for sure (a command named by a variable, a script file) is Act.</summary>
    public static ShellNeed NeedsOf(string line) => NeedsOf(line, out _);

    /// <summary>As <see cref="NeedsOf(string)"/>, with the reasons.</summary>
    public static ShellNeed NeedsOf(string line, out string why)
    {
        var w = new List<string>();
        int n = ReaderShell.Value.NeedsOf0(line ?? "", 0, w);
        why = string.Join("; ", w.Distinct().Take(4));
        return NeedOf(n);
    }

    /// <summary>As <see cref="NeedsOf(string)"/>, in this shell: its functions, aliases and the scripts in its folders are read too.</summary>
    public ShellNeed NeedsHere(string line, out string why)
    {
        var w = new List<string>();
        var saved = tEnv;
        tEnv = shMain.Clone(); tReading = true;
        try { int n = NeedsOf0(line ?? "", 0, w); why = string.Join("; ", w.Distinct().Take(4)); return NeedOf(n); }
        finally { tEnv = saved; tReading = false; }
    }

    private static ShellNeed NeedOf(int n) => (n & NeedAct) != 0 ? ShellNeed.Act : (n & NeedTraffic) != 0 ? ShellNeed.Traffic : ShellNeed.Look;

    /* a shell with no folders and no tools: NeedsOf only parses with it */
    private static readonly Lazy<Shell> ReaderShell = new(() => new Shell(Reader, reading: true));

    private static readonly ShellHost Reader = new()
    {
        DownloadFolder = () => Path.Combine(Path.GetTempPath(), "veraxfer-shell-none"), ScratchFolder = Path.Combine(Path.GetTempPath(), "veraxfer-shell-none"),
        Call = (_, _, _) => Task.FromResult(AgentResult.Fail("not here")),
    };

    // ---------- the screen, from any thread
    private void SW(string s, ShellColor col)
    {
        var sc = screen;
        if (sc == null || s.Length == 0) return;
        sc.Write(s, col);
    }

    private void ClearScreen() => screen?.Clear();

    // a question from a running command (y/N, read). Headless: nobody to ask - the yes for the whole line was given before it ran
    private string ShAsk(string q, bool secret, ShCtx c) => ShAsk(q, secret, -1, c, out _);

    // hunters11 L-10: read -t - the question goes away after the time, the answer is "nothing" and late is set
    private string ShAsk(string q, bool secret, int ms, ShCtx c, out bool late)
    {
        late = false;
        if (AgentRun || host.Headless) return tAgent is { Act: true } && q.EndsWith("[y/N] ", StringComparison.Ordinal) ? "y" : null;
        var sc = screen;
        if (sc == null || c.Job.Abandoned) return null;
        using var timer = new CancellationTokenSource();
        if (ms >= 0) timer.CancelAfter(ms);
        CancellationToken stop;
        try { stop = c.Job.Cts.Token; }
        catch (ObjectDisposedException) { return null; }
        using var both = CancellationTokenSource.CreateLinkedTokenSource(stop, timer.Token);
        var a = sc.Ask(q, secret, both.Token);
        if (a == null && timer.IsCancellationRequested && !c.Job.Cancel) late = true;
        return a;
    }

    /// <summary>Tab: the candidates for the word at the caret (commands for the first word, else names in the folder), each the whole word.</summary>
    public IReadOnlyList<string> Complete(string line, int caret)
    {
        line ??= "";
        caret = Math.Clamp(caret, 0, line.Length);
        string before = line.Substring(0, caret);
        // hunters11 L-23: a word also starts after ( and $( and `, and a command is completed after time, !, ( and $( too
        // QA 29 Nov: inside a quote that isn't closed yet the word starts after the quote (spaces and all)
        char qc = '\0'; int qAt = 0;
        for (int k = 0; k < before.Length; k++) { char ch = before[k]; if (ch == '\\' && qc != '\'') { k++; continue; } if (qc == '\0') { if (ch == '"' || ch == '\'') { qc = ch; qAt = k + 1; } } else if (ch == qc) qc = '\0'; }
        int ws = qc != '\0' ? qAt : before.LastIndexOfAny(new[] { ' ', '|', ';', '(', '`', '&' }) + 1;
        string word = before.Substring(ws);
        string head = before.Substring(0, ws).TrimEnd();
        string prevCmd = Regex.Match(head, @"(?:^|[|;&(`]\s*)(\S+)[^|;&(`]*$").Groups[1].Value.ToLowerInvariant();
        bool firstWord = head == "" || Regex.IsMatch(head, @"([|;&(`]|(^|[|;&(`\s])(time|!|then|do|else|veraxfer|vxcli))$");
        var pool = new List<string>();
        if (firstWord && !word.Contains('/', StringComparison.Ordinal) && !word.StartsWith('.') && !word.StartsWith('~'))
        {
            pool.AddRange(ShCmds);
            lock (Env.Vars) pool.AddRange(Env.Funcs.Keys);
            lock (shAliases) pool.AddRange(shAliases.Keys);
        }
        else if ((prevCmd is "man" or "help" or "which" or "type") && !word.Contains('/', StringComparison.Ordinal)) pool.AddRange(ShCmds);
        else
        {
            try { pool.AddRange(PathCandidates(word)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return pool.Where(z => z.StartsWith(word, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(z => z, StringComparer.OrdinalIgnoreCase).Take(500).ToList();
    }

    // the names in a folder that start with the word: folders end with /
    private List<string> PathCandidates(string word)
    {
        var r = new List<string>(); string dirPart = word.Contains('/', StringComparison.Ordinal) ? word.Substring(0, word.LastIndexOf('/') + 1) : "";
        string v = Abs(dirPart == "" ? "." : dirPart);
        string real = Real(v);
        /* Tab runs on the window's thread: VeraXfer's lists are never asked for from here (they are fetched on that thread) */
        if (real == null) { foreach (var e in VirtualList(v, out _, false)) r.Add(dirPart + e[0] + (e[1] == "d" ? "/" : "")); return r; }
        if (!Directory.Exists(real)) return r;
        // hunters11 L-23: only names starting with what's typed - a big folder no longer loses the ones past the first thousand
        string pre = word.Substring(dirPart.Length);
        foreach (var d in Directory.EnumerateDirectories(real).Where(z => Path.GetFileName(z).StartsWith(pre, StringComparison.OrdinalIgnoreCase)).Take(500)) r.Add(dirPart + Path.GetFileName(d) + "/");
        foreach (var f in Directory.EnumerateFiles(real).Where(z => Path.GetFileName(z).StartsWith(pre, StringComparison.OrdinalIgnoreCase)).Take(1000)) r.Add(dirPart + Path.GetFileName(f));
        return r;
    }

    /// <summary>For tests: one line run with its output (and errors) collected as text, in the shell's own state.</summary>
    internal string TestShell(string text, out int exit)
    {
        var job = new ShJob();
        var o = new ShOut { Cap = new StringBuilder(), Job = job };
        o.ErrCap = o.Cap;
        exit = ShRunText(text, new ShCtx { Job = job, Out = o, Script = true });
        return o.Cap.ToString().Replace("\r", "", StringComparison.Ordinal);
    }

    internal void TestShellReset()
    {
        shMain.Cwd = shMain.Prev = "/downloads"; shMain.LastExit = 0; shMain.Depth = 0;
        lock (shMain.Vars) { shMain.Vars.Clear(); shMain.Arrs.Clear(); shMain.Funcs.Clear(); shMain.RO.Clear(); }
    }
}
