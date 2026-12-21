// VeraXfer Terminal: what a line needs before it runs (look, traffic, act) and the headless gate.
#nullable disable
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Terminal;

public sealed partial class Shell
{
    // what one run may do; set on the run's thread (and handed to parallel's workers)
    sealed class ShAgent { public bool Act, Traffic; }
    [ThreadStatic] static ShAgent tAgent;
    [ThreadStatic] static bool tReading;   /* NeedsHere is reading a line before it runs (on a copy of the session) */

    // ---------------------------------------------------------------- what a line needs, before it runs
    // 0 look, 1 test traffic, 2 act (writes or changes something, or the person's yes is part of the command). A script is its
    // worst line; what can't be read for sure (a command named by a variable, a script that can't be opened) is act.
    internal const int NeedTraffic = 1, NeedAct = 2;
    int NeedsOf0(string text, int depth, List<string> why)
    {
        if (depth > 4) { why.Add("nested too deep to read"); return NeedAct; }
        NSeq prog;
        try { prog = new Parser(Lex((text ?? "").Replace("\r", ""))).List(); }
        catch (FormatException) { return 0; }   /* it won't run either: the shell says why */
        return NeedsNode(prog, depth, why);
    }
    int NeedsNode(Node n, int depth, List<string> why)
    {
        if (n == null) return 0;
        int r = 0;
        var seq = n as NSeq; if (seq != null) { foreach (var it in seq.Items) r |= NeedsNode(it, depth, why); return r; }
        var ao = n as NAndOr; if (ao != null) { foreach (var it in ao.Parts) r |= NeedsNode(it, depth, why); return r; }
        var p = n as NPipe; if (p != null) { if (p.Bg) { why.Add("a background job (&)"); r |= NeedAct; } foreach (var it in p.Cmds) r |= NeedsNode(it, depth, why); return r; }
        var f = n as NFor; if (f != null) { r |= NeedsWords(f.In, depth, why); return r | NeedsNode(f.Body, depth, why); }
        var wh = n as NWhile; if (wh != null) return NeedsNode(wh.Cond, depth, why) | NeedsNode(wh.Body, depth, why);
        var nf = n as NIf; if (nf != null) { foreach (var x in nf.Conds) r |= NeedsNode(x, depth, why); foreach (var x in nf.Bodies) r |= NeedsNode(x, depth, why); return r | NeedsNode(nf.Else, depth, why); }
        var cs = n as NCase; if (cs != null) { foreach (var arm in cs.Arms) r |= NeedsNode(arm.Value, depth, why); return r; }
        var fn = n as NFunc; if (fn != null) return NeedsNode(fn.Body, depth, why);
        var gr = n as NGroup; if (gr != null) return NeedsNode(gr.Body, depth, why);
        var sh = n as NSubshell; if (sh != null) return NeedsNode(sh.Body, depth, why);
        var rd = n as NRedir; if (rd != null) return NeedsRedirs(rd.Redirs, why) | NeedsNode(rd.Inner, depth, why);
        var cmd = n as NCmd; if (cmd == null) return 0;
        r |= NeedsRedirs(cmd.Words, why) | NeedsWords(cmd.Words, depth, why);
        var words = new List<Tok>(); bool skipNext = false;
        foreach (var t in cmd.Words) { if (skipNext) { skipNext = false; continue; } if (t.Op != null) { skipNext = NeedsTarget(t.Op); continue; } if (t.Arr == null) words.Add(t); }
        int k = 0; while (k < words.Count && !words[k].Q && Regex.IsMatch(words[k].W ?? "", @"^[A-Za-z_][A-Za-z0-9_]*(\[[^\]]*\])?\+?=")) k++;   /* NAME=value before the command */
        if (k >= words.Count) return r;
        string name = words[k].W ?? "";
        /* \u0005 and \u0007 are the lexer's $( ) and $(( )): $(echo rm) -f x is a command named by what runs */
        if (name.IndexOfAny(new[] { '$', '`', '\u0005', '\u0007' }) >= 0) { why.Add("a command named by a variable or a $( )"); return r | NeedAct; }
        var args = words.Skip(k + 1).Select(t => t.W ?? "").ToList();
        return r | CmdNeeds(name, args, depth, why);
    }
    // > file, >> file, &> file, 2> file: writing (to /dev/null writes nothing)
    static int NeedsRedirs(List<Tok> toks, List<string> why)
    {
        for (int i = 0; i < toks.Count; i++)
        {
            string op = toks[i].Op; if (op == null || !NeedsTarget(op) || op == "<" || op == "<<" || op == "<<<") continue;
            string tg = i + 1 < toks.Count ? toks[i + 1].W ?? "" : "";
            if (tg != "/dev/null") { why.Add("writes to " + tg); return NeedAct; }
        }
        return 0;
    }
    // $( ) and ` ` inside words run commands too
    int NeedsWords(List<Tok> toks, int depth, List<string> why)
    {
        int r = 0;
        foreach (var t in toks)
        {
            string w = t.W ?? ""; if (t.Raw) continue;
            for (int i = w.IndexOf("$(", StringComparison.Ordinal); i >= 0; i = w.IndexOf("$(", i + 2, StringComparison.Ordinal))
            {
                if (i + 2 < w.Length && w[i + 2] == '(') continue;   /* $(( sum )) */
                int d = 0, j = i + 1; for (; j < w.Length; j++) { if (w[j] == '(') d++; else if (w[j] == ')' && --d == 0) break; }
                if (j >= w.Length) { why.Add("a $( ) that doesn't close"); return NeedAct; }
                r |= NeedsOf0(w.Substring(i + 2, j - i - 2), depth + 1, why);
            }
            /* the lexer has already turned $( ) into \u0005...\u0006 (a sum $(( )) is \u0007...\u0006): read what runs in there too */
            foreach (Match m in Regex.Matches(w, "\u0005([^\u0005\u0006]*)\u0006")) r |= NeedsOf0(m.Groups[1].Value, depth + 1, why);
            int b = w.IndexOf('`'); if (b >= 0) { int e = w.IndexOf('`', b + 1); if (e < 0) { why.Add("a ` that doesn't close"); return NeedAct; } r |= NeedsOf0(w.Substring(b + 1, e - b - 1), depth + 1, why); }
        }
        return r;
    }
    // the commands that write, as the shell's own code has them (each goes through Writable); the commands that run other
    // commands (their options, and the values some of them take, come before the command they run)
    static readonly HashSet<string> ShWriteCmds = new HashSet<string> { "cp", "mv", "rm", "rmdir", "mkdir", "touch", "tee", "split" };
    static readonly HashSet<string> ShRunsOthers = new HashSet<string> { "parallel", "xargs", "watch", "time", "sh", "bash" };
    static readonly HashSet<string> ShOptValue = new HashSet<string> { "-I", "-d", "-n", "-P", "-L", "-s", "-E", "-a", "-j", "--interval", "--delimiter", "--max-args", "--max-procs", "--max-lines", "--arg-file" };
    int CmdNeeds(string name, List<string> args, int depth, List<string> why)
    {
        string low = name.ToLowerInvariant();
        Node fb; lock (Env.Vars) Env.Funcs.TryGetValue(name, out fb);
        if (fb != null) return depth > 4 ? NeedAct : NeedsNode(fb, depth + 1, why);
        string al = AliasOf(name);
        if (al != null) return NeedsOf0(al + " " + string.Join(" ", args), depth + 1, why);
        if (low == "source" || low == "." || low.EndsWith(".sh", StringComparison.Ordinal) || low.StartsWith("./", StringComparison.Ordinal))
        {
            string f = low == "source" || low == "." ? args.FirstOrDefault() : name;
            string real = f == null ? null : Real(Abs(f)); string text = null;
            try { if (real != null && File.Exists(real) && new FileInfo(real).Length < 1048576) text = File.ReadAllText(real); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (text == null) { why.Add("a script that can't be read first (" + (f ?? "?") + ")"); return NeedAct; }
            return NeedsOf0(text, depth + 1, why);
        }
        /* eval runs text that can only be read once it runs */
        if (low == "eval") { why.Add("eval runs what it is given"); return NeedAct; }
        /* alias z='rm f' makes z run rm: an alias is what it stands for */
        if (low == "alias")
        {
            int ar = 0;
            foreach (var a in args) { int eq = a.IndexOf('='); if (eq > 0) ar |= NeedsOf0(a.Substring(eq + 1), depth + 1, why); }
            return ar;
        }
        if (ShRunsOthers.Contains(low))
        {
            var rest = args.ToList(); int cut = rest.IndexOf(":::"); if (cut >= 0) rest = rest.Take(cut).ToList();
            while (rest.Count > 0 && rest[0].StartsWith("-", StringComparison.Ordinal))
            {
                string o = rest[0]; rest.RemoveAt(0);
                if (rest.Count > 0 && (ShOptValue.Contains(o) || Regex.IsMatch(rest[0], @"^\d+(\.\d+)?$"))) rest.RemoveAt(0);
            }
            if (rest.Count == 0) return 0;
            return NeedsOf0(string.Join(" ", rest.Select(z => z.Contains(" ") ? "'" + z.Replace("'", "'\\''") + "'" : z)).Replace("{}", "x"), depth + 1, why);
        }
        { int vn = VxNeeds(low, args, why); if (vn >= 0) return vn; }   /* VeraXfer's own commands (Shell.Vx.cs) */
        if (tReading && low == "cd" && args.Count > 0 && !args[0].Contains("$")) { try { string to = args[0] == "-" ? Env.Prev : Abs(args[0]); Env.Prev = Env.Cwd; Env.Cwd = to; } catch (Exception e) { if (e is OutOfMemoryException) throw; } return 0; }   /* the read follows cd, so a script named after it is found */
        if (ShWriteCmds.Contains(low)) { why.Add(low + " changes files"); return NeedAct; }
        /* -i, -i.bak, and -i among other flags (-ni, -Ei, -i.orig.bak) */
        if (low == "sed" && args.Any(z => Regex.IsMatch(z, "^-[nErsuz]*i") || z.StartsWith("--in-place", StringComparison.Ordinal))) { why.Add("sed -i changes a file"); return NeedAct; }
        /* find -exec / -execdir / -ok run a command on each name; -delete removes them */
        if (low == "find")
        {
            int fr = 0;
            for (int i = 0; i < args.Count; i++)
            {
                if (args[i] == "-delete") { why.Add("find -delete removes files"); fr |= NeedAct; continue; }
                if (args[i] is not ("-exec" or "-execdir" or "-ok" or "-okdir")) continue;
                int end = i + 1; while (end < args.Count && args[end] != ";" && args[end] != "\\;" && args[end] != "+") end++;
                var run = args.Skip(i + 1).Take(end - i - 1).Select(z => z == "{}" ? "x" : z).ToList();
                if (run.Count > 0) fr |= NeedsOf0(string.Join(" ", run.Select(z => z.Contains(' ') ? "'" + z.Replace("'", "'\\''") + "'" : z)), depth + 1, why);
                i = end;
            }
            return fr;
        }
        if (low == "uniq" && args.Count(z => !z.StartsWith("-", StringComparison.Ordinal)) >= 2) { why.Add("uniq writes its second file"); return NeedAct; }
        return 0;
    }

    // ---------------------------------------------------------------- held while it runs (the read above can be fooled by a
    // variable; this can't): Dispatch asks AgentGate for every command, InWritable refuses a write without act
    string AgentGate(string low, List<string> args)
    {
        var ag = tAgent; if (ag == null) return null;
        switch (low)
        {
            case "watch": return "watch: runs until stopped and needs the person's screen - run the command once";
        }
        var w = new List<string>(); int need = CmdNeeds(low, args, 3, w);
        if ((need & NeedAct) != 0 && !ag.Act) return low + ": not run - " + (w.FirstOrDefault() ?? "it changes something") + ", and this run wasn't allowed to act";
        if ((need & NeedTraffic) != 0 && !ag.Traffic && !ag.Act) return low + ": not run - it sends test traffic, which this run wasn't cleared for";
        return null;
    }
    string AliasOf(string n) { string v; lock (shAliases) shAliases.TryGetValue(n, out v); return v; }
    static bool AgentRun { get { return tAgent != null; } }
    static bool AgentMayWrite { get { return tAgent == null || tAgent.Act; } }
}
