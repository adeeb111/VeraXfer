// VeraXfer Terminal: variables, globs, folders, one command, redirects, the built-in commands and the file commands.
#nullable disable
// CA5394: Random here shuffles text (sort -R, shuf), gives $RANDOM and awk's rand(): never a key, a token or anything secret.
#pragma warning disable CA5394
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Terminal;

public sealed partial class Shell
{
    string Var(string n, ShCtx c)
    {
        if (n == "?") return Env.LastExit.ToString(CultureInfo.InvariantCulture);
        if (n == "#") return c.Args.Count.ToString(CultureInfo.InvariantCulture);
        if (n == "@" || n == "*") return string.Join(" ", c.Args);   /* round 6 D2-3: $* too */
        if (n == "$") { using (var me = System.Diagnostics.Process.GetCurrentProcess()) return me.Id.ToString(CultureInfo.InvariantCulture); }
        if (n == "0") return "veraxfer-shell";
        int k; if (int.TryParse(n, out k)) return k >= 1 && k <= c.Args.Count ? c.Args[k - 1] : "";
        string v; List<string> av; lock (Env.Vars) { if (Env.Vars.TryGetValue(n, out v)) return v; if (Env.Arrs.TryGetValue(n, out av)) return av.Count > 0 ? av[0] ?? "" : ""; }   /* $a: the first element */
        switch (n) { case "HOME": return "/downloads"; case "PWD": return Env.Cwd; case "OLDPWD": return Env.Prev; case "USER": return ShUser; case "HOSTNAME": return ShHost; case "SHELL": return "/bin/veraxfer-shell"; case "RANDOM": lock (shRnd) return shRnd.Next(32768).ToString(CultureInfo.InvariantCulture); }   /* CA5394: $RANDOM is for scripts, never a secret */
        return "";
    }
    [ThreadStatic] static int globDepth;
    List<string> Glob(string pat)
    {
        var r = new List<string>(); string dirV = pat.Contains("/") ? pat.Substring(0, pat.LastIndexOf('/')) : "", name = pat.Substring(pat.LastIndexOf('/') + 1);
        // round 6 D2-19: */x.txt and d*/f - the folder part is expanded first (folders only), one level at a time
        if (HasGlob(dirV))
        {
            if (++globDepth > 8) { globDepth--; return r; }
            try { foreach (var d in Glob(dirV)) { string rd = Real(Abs(d)); bool isDir = rd != null ? Directory.Exists(rd) : true; if (isDir && r.Count < 5000) r.AddRange(Glob(d + "/" + name)); } }
            finally { globDepth--; }
            return r;
        }
        string av = Abs(dirV == "" ? (pat.StartsWith("/", StringComparison.Ordinal) ? "/" : ".") : dirV);
        var rx = new Regex("^" + GlobRx(name) + "$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));   /* QA 29 Nov: a timeout - *a*a*a*b on a long name never hangs */
        Func<string, bool> ok = z => { try { return rx.IsMatch(z) && (name.StartsWith(".", StringComparison.Ordinal) || !z.StartsWith(".", StringComparison.Ordinal)); } catch (RegexMatchTimeoutException) { throw new FormatException(pat + ": the pattern took too long - stopped"); } };
        string pre = dirV == "" ? (pat.StartsWith("/", StringComparison.Ordinal) ? "/" : "") : dirV + "/";
        string real = Real(av);
        if (real == null) { bool known; foreach (var e in VirtualList(av, out known).Select(z => z[0]).Where(ok).OrderBy(z => z, StringComparer.OrdinalIgnoreCase)) r.Add(pre + e); return r; }   /* #58: /transfers/* and the other virtual folders */
        if (!Directory.Exists(real)) return r;
        // QA 29 Nov: at most 100,000 names - a folder of millions can't build a word list without end
        try { var names = Directory.EnumerateFileSystemEntries(real).Select(Path.GetFileName).Where(ok).Take(100001).ToList(); if (names.Count > 100000) throw new FormatException(pat + ": matches more than 100,000 names - narrow the pattern"); foreach (var e in names.OrderBy(z => z, StringComparer.OrdinalIgnoreCase)) r.Add(pre + e); }
        catch (Exception ex) { if (!(ex is IOException || ex is UnauthorizedAccessException)) throw; }
        return r;
    }

    // rm -r and mv of a folder: never into a link inside it (it would empty the folder the link points to)
    static bool HasLinkInside(string dir)
    {
        try { var st = new Stack<string>(); st.Push(dir); int n = 0; while (st.Count > 0) { if (n++ >= 200000) return true; var d0 = st.Pop(); foreach (var e in Directory.EnumerateFileSystemEntries(d0)) { if (IsLink(e)) return true; if (Directory.Exists(e)) st.Push(e); } } return false; }   /* hunt 19 H7-2: too big to look through all of it counts as "may hold a link" - refused, never deleted through */
        catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; return true; }
    }
    bool Writable(string real, string shown, string cmd, ShCtx c) { if (!AgentMayWrite) { Err(c, cmd + ": " + shown + ": not written - this run may only read and measure (writing needs Act and the person's yes)"); return false; } if (InWritable(real)) return true; Err(c, cmd + ": " + shown + ReadOnlyNote); return false; }
    // case as it is on disk (cd documents -> Documents), so the prompt and a copy show the real name. Only where a name is
    // shown or made (cd, cp, mv, ls of one file): Real doesn't call it, so walking a folder never reads its parent once per file.
    // One name is asked for, never the whole folder listed.
    static readonly EnumerationOptions FixOpts = new EnumerationOptions { MatchType = MatchType.Simple, MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0, IgnoreInaccessible = true, RecurseSubdirectories = false };
    static string Fix(string real)
    {
        try
        {
            var parent = Path.GetDirectoryName(real); string name = Path.GetFileName(real);
            if (parent == null || name == "" || name.IndexOfAny(new[] { '*', '?' }) >= 0) return real;
            return Directory.EnumerateFileSystemEntries(parent, name, FixOpts).FirstOrDefault(z => string.Equals(Path.GetFileName(z), name, StringComparison.OrdinalIgnoreCase)) ?? real;
        }
        catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException || e is ArgumentException)) throw; }
        return real;
    }

    // =====================================================================================================================
    // one command: assignments (alone, or FOO=bar for this command only - #25), redirects, then a built-in or a tool
    int RunCmd(NCmd cmd, ShCtx c)
    {
        lastSubstExit = -1;
        List<string> words;
        try { words = Expand(cmd.Words, c); }
        catch (Exception e) when (ExpandError(e)) { Err(c, "terminal: " + e.Message); return 1; }   /* #24: an error ends this command, not the script */
        var redirs = new List<string>(); var args = new List<string>(); var assigns = new List<KeyValuePair<string, string>>();
        for (int k = 0; k < words.Count; k++)
        {
            string w = words[k];
            if (w.StartsWith("\u0003", StringComparison.Ordinal)) { redirs.Add(w); if (NeedsTarget(w.Substring(1))) redirs.Add(k + 1 < words.Count ? words[++k] : "\u0004?"); continue; }
            if (w.StartsWith("\u000E", StringComparison.Ordinal) || w.StartsWith("\u000F", StringComparison.Ordinal))
            {
                if (args.Count > 0 && !new[] { "local", "declare", "typeset", "export", "readonly" }.Contains(args[0])) { Err(c, "terminal: an array assignment (a=(...)) only works at the start of a line or after local / declare - not as an argument of " + args[0]); return 2; }   /* review NH-1 */
                { string an = w.Substring(1).Split('\u0000')[0].TrimEnd('+'); if (Env.RO.Contains(an)) { Err(c, "terminal: " + an + ": readonly variable"); return 1; } }   /* round 6 D2-6 */
                ArrayAssign(w, c, args.Count > 0 && args[0] == "local"); continue;
            }
            if (w.StartsWith("\u0008", StringComparison.Ordinal)) { string kv = w.Substring(1); if (args.Count == 0) { int eq = kv.IndexOf('='); assigns.Add(new KeyValuePair<string, string>(kv.Substring(0, eq), kv.Substring(eq + 1))); } else args.Add(kv); continue; }
            args.Add(w);
        }
        { var ro = assigns.Select(z => z.Key.TrimEnd('+')).FirstOrDefault(z => Env.RO.Contains(z)); if (ro != null) { Err(c, "terminal: " + ro + ": readonly variable"); return 1; } }
        if (args.Count == 0)   /* only assignments and/or redirects: > file still makes the file, < file still has to exist (#35) */
        {
            lock (Env.Vars) foreach (var a in assigns) { if (a.Key.EndsWith("+", StringComparison.Ordinal)) { string k = a.Key.TrimEnd('+'), ov; Env.Vars.TryGetValue(k, out ov); if (ov == null) { List<string> av; if (Env.Arrs.TryGetValue(k, out av) && av.Count > 0) ov = av[0]; } if ((ov ?? "").Length + a.Value.Length > ShMaxCap) throw new ShTooBig(); Env.Vars[k] = (ov ?? "") + a.Value; } else Env.Vars[a.Key] = a.Value; }   /* x+=more */
            int st = lastSubstExit >= 0 ? lastSubstExit : 0;
            return redirs.Count == 0 ? st : ApplyRedirs(redirs, c, cc => st);
        }
        Dictionary<string, string> old = null;
        if (assigns.Count > 0) { old = new Dictionary<string, string>(); lock (Env.Vars) foreach (var a in assigns) { string ov; old[a.Key] = Env.Vars.TryGetValue(a.Key, out ov) ? ov : null; Env.Vars[a.Key] = a.Value; } }
        try { return redirs.Count == 0 ? Dispatch(args, c) : ApplyRedirs(redirs, c, cc => Dispatch(args, cc)); }
        finally { if (old != null) lock (Env.Vars) foreach (var kv in old) { if (kv.Value == null) Env.Vars.Remove(kv.Key); else Env.Vars[kv.Key] = kv.Value; } }
    }
    // a=( ... ) / a+=( ... ) / a[i]=value
    void ArrayAssign(string w, ShCtx c, bool local)
    {
        var parts = w.Substring(1).Split('\u0000'); string name = parts[0].TrimEnd('+'); bool append = parts[0].EndsWith("+", StringComparison.Ordinal);
        lock (Env.Vars)
        {
            if (local && c.Frame != null && !c.Frame.ContainsKey("\u000E" + name)) { List<string> o0; c.Frame["\u000E" + name] = Env.Arrs.TryGetValue(name, out o0) ? ArrPack(o0) : null; }
            List<string> arr; if (!Env.Arrs.TryGetValue(name, out arr)) { arr = new List<string>(); string sv; if (Env.Vars.TryGetValue(name, out sv)) { arr.Add(sv); Env.Vars.Remove(name); } Env.Arrs[name] = arr; }
            if (w[0] == '\u000E') { var items = parts[1] == "" ? new string[0] : parts[1].Split('\u001F'); if (!append) arr.Clear(); arr.AddRange(items); }
            else { long k; long.TryParse(parts[1], out k); if (k < 0) k += arr.Count; if (k < 0 || k > 100000) return; while (arr.Count <= k) arr.Add(null); arr[(int)k] = parts[2]; }   /* null: a gap - a[5]=x after 3 items (bash's arrays are sparse) */
            Env.Vars.Remove(name);
        }
    }
    // review NH-2: a saved array keeps its gaps and an empty one stays empty
    static string ArrPack(List<string> a) { return a.Count == 0 ? "\u0003" : string.Join("\u001F", a.Select(z => z ?? "\u0002")); }
    static List<string> ArrUnpack(string v) { return v == "\u0003" ? new List<string>() : v.Split('\u001F').Select(z => z == "\u0002" ? null : z).ToList(); }
    // a function: its own $1 $2 $#, local variables put back after, return N
    int CallFunc(string name, Node body, List<string> args, ShCtx c)
    {
        if (funcDepth >= 100) { Err(c, name + ": functions called 100 deep - stopped (does it call itself forever?)"); return 1; }
        var frame = new Dictionary<string, string>(StringComparer.Ordinal); funcDepth++;
        try { return Exec(body, new ShCtx { Job = c.Job, Out = c.Out, In = c.In, Args = args, Script = c.Script, Frame = frame }); }
        catch (ShFlow fl) { if (fl.Kind == "return") return fl.Code; throw; }
        finally
        {
            funcDepth--;
            lock (Env.Vars) foreach (var kv in frame)
                {
                    if (kv.Key.StartsWith("\u000E", StringComparison.Ordinal)) { string an = kv.Key.Substring(1); if (kv.Value == null) Env.Arrs.Remove(an); else Env.Arrs[an] = ArrUnpack(kv.Value); }
                    else if (kv.Value == null) Env.Vars.Remove(kv.Key); else Env.Vars[kv.Key] = kv.Value;
                }
        }
    }
    // > >> < 2> 2>> &> 2>&1 >&2, for a command or a whole loop. Errors keep going where they went unless redirected; 2>&1 sends
    // them along with the output (into a file or a pipe - #21); > f 2> f is one file, not one overwriting the other (#63).
    // RG-3: redirects in the order they're written, like bash - "2>&1 > f" sends errors where the output went BEFORE the
    // file (the screen), "> f 2>&1" sends both to f, and "> a > b" still creates (empties) a. A destination is the screen's
    // output, the screen's errors, /dev/null or a file; every file is emptied (>) or created (>>) as its redirect is met.
    sealed class RTarget { public string Kind, Path, Shown; }   /* Kind: out, err, null, file */
    int ApplyRedirs(List<string> r, ShCtx c, Func<ShCtx, int> body)
    {
        string inFile = null, inText = null; var outT = new RTarget { Kind = "out" }; var errT = new RTarget { Kind = "err" };
        var files = new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase); var trunc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existed = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase); bool wasThere = false;
        Func<string, bool, RTarget> open = (tg, app) =>
        {
            if (tg == "/dev/null") return new RTarget { Kind = "null" };
            string real = Real(Abs(tg)); if (real == null) { Err(c, "terminal: " + tg + ": can't write there - only into /data or a folder you allowed (where shows them)"); return null; }
            if (Directory.Exists(real)) { Err(c, "terminal: " + tg + ": is a folder"); return null; }
            if (!Writable(real, tg, "terminal", c)) return null;
            string full; try { full = Path.GetFullPath(real); } catch (ArgumentException) { Err(c, "terminal: " + tg + ": not a file name"); return null; } catch (NotSupportedException) { Err(c, "terminal: " + tg + ": not a file name"); return null; }
            wasThere = File.Exists(full);
            // 14 Dec: checked now, written when the command ends - a command that fails with nothing to say leaves no empty file behind
            // (and sort f > f reads f before it's replaced); can it be written at all is asked now, so a wrong place fails before running
            try { using (new FileStream(full, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { } if (!File.Exists(full)) throw new IOException("can't create it"); }
            catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; Err(c, "terminal: " + tg + ": " + e.Message); return null; }
            if (!files.ContainsKey(full)) { files[full] = new StringBuilder(); if (!existed.ContainsKey(full)) existed[full] = wasThere; }
            if (!app) trunc.Add(full);
            return new RTarget { Kind = "file", Path = full, Shown = tg };
        };
        for (int k = 0; k < r.Count; k++)
        {
            string op = r[k].Substring(1), tg = NeedsTarget(op) && k + 1 < r.Count ? r[++k] : null;
            if (tg != null && tg.StartsWith("\u0004", StringComparison.Ordinal)) { Err(c, "terminal: " + (tg.Length > 1 ? tg.Substring(1) : "") + ": ambiguous redirect - the name must be one word (quote it)"); return 1; }
            RTarget t;
            switch (op)
            {
                case ">": case ">>": t = open(tg, op == ">>"); if (t == null) return 1; outT = t; break;
                case "&>": t = open(tg, false); if (t == null) return 1; outT = t; errT = t; break;
                case "2>": case "2>>": t = open(tg, op == "2>>"); if (t == null) return 1; errT = t; break;
                case "2>&1": errT = outT.Kind == "out" ? new RTarget { Kind = "out" } : outT; break;
                case ">&2": outT = errT.Kind == "err" ? new RTarget { Kind = "err" } : errT; break;
                case "<": inFile = tg; inText = null; break;
                case "<<": case "<<<": inText = tg != null && tg.StartsWith("", StringComparison.Ordinal) ? tg.Substring(1) : tg ?? ""; inFile = null; break;   /* 29 Nov: here-document / here-string */
            }
        }
        if (inText != null) c = c.With(c.Out, inText);
        if (inFile != null)
        {
            if (inFile == "/dev/null") c = c.With(c.Out, "");
            else { string t = ReadAll(inFile, c); if (t == null) return 1; c = c.With(c.Out, t); }   /* #10, #73: capped like every read */
        }
        var screenOut = new ShOut { Cap = c.Out.Cap, Job = c.Job };   /* the output as it was, with nothing about errors */
        StringBuilder toErr = null;
        var o = new ShOut { Job = c.Job };
        switch (outT.Kind)
        {
            case "out": o.Cap = c.Out.Cap; break;
            case "file": o.Cap = files[outT.Path]; break;
            case "err": o.Cap = toErr = new StringBuilder(); break;
            default: o.Cap = new StringBuilder(); break;   /* /dev/null: kept, then thrown away */
        }
        switch (errT.Kind)
        {
            case "null": o.ErrNull = true; break;
            case "file": o.ErrCap = files[errT.Path]; break;
            case "out": o.ErrTo = screenOut; break;
            default: o.ErrTo = c.Out; break;
        }
        int ex = body(c.With(o, c.Stdin));
        if (c.Job.Abandoned) return ex;
        if (toErr != null && toErr.Length > 0) ErrRaw(c, toErr.ToString(), ShRed);
        try
        {
            foreach (var f in files)
            {
                bool was; existed.TryGetValue(f.Key, out was);
                if (f.Value.Length == 0 && ex != 0)
                {   /* failed and said nothing into it: the file stays as it was - an empty one we made is taken away again */
                    if (!was) try { if (File.Exists(f.Key) && new FileInfo(f.Key).Length == 0) File.Delete(f.Key); } catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; }
                    Err(c, "terminal: nothing written to " + ShName(f.Key) + " - the command failed (exit " + ex + ")" + (was ? "; the file is as it was" : ""));
                    continue;
                }
                if (trunc.Contains(f.Key)) File.WriteAllText(f.Key, f.Value.ToString()); else if (f.Value.Length > 0) File.AppendAllText(f.Key, f.Value.ToString());
            }
        }
        catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; Err(c, "terminal: " + e.Message); return 1; }
        return ex;
    }
    int Dispatch(List<string> a, ShCtx c)
    {
        string cmd = a[0], low = cmd.ToLowerInvariant(); var args = a.Skip(1).ToList();
        try
        {
            if (AgentRun) { string no = AgentGate(low, args); if (no != null) { Err(c, no); return 126; } }   /* the shell with no window: what this run may do (Shell.Needs.cs) */
            Node fb; lock (Env.Vars) Env.Funcs.TryGetValue(cmd, out fb);
            if (fb != null) return CallFunc(cmd, fb, args, c);
            { bool ranA; int ra = RunAlias(cmd, args, c, out ranA); if (ranA) return ra; }   /* 29 Nov: alias ll='ls -l' */
            if (cmd.EndsWith(".sh", StringComparison.OrdinalIgnoreCase) || cmd.StartsWith("./", StringComparison.Ordinal)) return Source(cmd, args, c);
            { int ra2 = VxCmd(low, args, c); if (ra2 != int.MinValue) return ra2; }   /* VeraXfer's own commands, vxcli's (Shell.Vx.cs) */
            int r = Builtin(low, args, c); if (r != int.MinValue) return r;
            var near = ShCmds.Where(w => w.StartsWith(low.Substring(0, Math.Min(2, low.Length)), StringComparison.OrdinalIgnoreCase)).Distinct().Take(6).ToList();
            Err(c, "terminal: " + cmd + ": command not found - the Terminal runs VeraXfer's own commands, never other programs (no cmd, PowerShell or .exe)" + (near.Count > 0 ? " - did you mean: " + string.Join(", ", near) + "?" : "  (help lists them)"));
            return 127;
        }
        catch (ShCancel) { return 130; }
        catch (Exception e) { if (e is OutOfMemoryException || e is ThreadAbortException || e is ShFlow) throw; Err(c, cmd + ": " + e.Message); return 2; }
    }

    [ThreadStatic] static bool shTextCmd;
    static readonly HashSet<string> ShTextCmds = new HashSet<string> { "seq", "sort", "grep", "egrep", "fgrep", "sed", "cut", "rev", "nl", "shuf", "uniq", "tr", "awk", "head", "tail", "cat", "tac", "wc", "paste", "column", "fold", "expand", "base64", "xxd", "od", "find", "ls", "tree", "du" };
    // a whole number however long it is written: past int's range it is int.MaxValue / int.MinValue (hunters17 shell L1)
    internal static int ClampInt(string s) { long v; s = (s ?? "").Trim(); if (long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v)) return v > int.MaxValue ? int.MaxValue : v < int.MinValue ? int.MinValue : (int)v; return s.StartsWith("-", StringComparison.Ordinal) ? int.MinValue : int.MaxValue; }
    int Builtin(string cmd, List<string> args, ShCtx c)
    {
        bool was = shTextCmd; shTextCmd = ShTextCmds.Contains(cmd);
        try { return Builtin0(cmd, args, c); }
        // hunters17 shell L1: a number too big for a command (${x:99999999999}, sort -k 99999999999, nc -w 1e12, date -d @9e18,
        // bc scale=..., jq has(...) and the rest) is that command's error with a plain word - never "shell: Value was either too
        // large..." and never the whole jq run lost
        catch (OverflowException) { Err(c, cmd + ": a number is too big"); return 2; }
        catch (ArgumentOutOfRangeException) { Err(c, cmd + ": a number is out of range"); return 2; }
        finally { shTextCmd = was; }
    }
    int Builtin0(string cmd, List<string> args, ShCtx c)
    {
        switch (cmd)
        {
            case "help": if (args.Count > 0) { int hx = 0; foreach (var ha in args) hx = Math.Max(hx, Man(ha, c)); return hx; } Help(c); return 0;   /* 19 Dec (T74-4): every page asked for */
            case "man": if (args.Count == 0) { Err(c, "usage: man <tool or command>"); return 1; } { int mx = 0; foreach (var ma in args.Where(z => !z.StartsWith("-", StringComparison.Ordinal))) mx = Math.Max(mx, Man(ma, c)); return mx; }
            case "pwd": OL(c, Env.Cwd + (Real(Env.Cwd) != null && !args.Contains("-L") ? "   (" + Real(Env.Cwd) + ")" : "")); return 0;
            case "cd":
                if (args.Count > 1)   /* cd C:\My Documents without quotes - fine when the words together name a real folder */
                { string joined = string.Join(" ", args); if (IsDir(Abs(joined))) return Cd(joined, c); Err(c, "cd: too many words - put a path with spaces in quotes: cd \"" + joined + "\""); return 1; }
                return Cd(args.Count == 0 ? "~" : args[0], c);
            case "ls": case "ll": case "dir": return Ls(args, cmd == "ll", c);
            case "tree": { var td = args.Where(z => !z.StartsWith("-", StringComparison.Ordinal)).ToList(); if (td.Count == 0) td.Add("."); int tx = 0; foreach (var d0 in td) tx = Math.Max(tx, Tree(d0, c)); return tx; }   /* T74-4: every folder named */
            case "cat": return Cat(args, c);
            case "head": case "tail": return HeadTail(cmd == "head", args, c);
            case "grep": case "egrep": case "fgrep": return Grep(cmd == "egrep" ? new[] { "-E" }.Concat(args).ToList() : cmd == "fgrep" ? new[] { "-F" }.Concat(args).ToList() : args, c);
            case "sort":
                {
                    // -k N[,M][flags] (fields N to M, blank-separated or -t's), -t sep, -n -g -h -V -r -u -f -s -R -c/-C. Round 6 D2-25: the
                    // end field counts; equal keys fall back to the whole line (GNU's last resort, off with -s); -r reverses the comparison.
                    // a key's own letters (-k2,2nr) count - they were read and ignored; -h sizes
                    // (10K < 2M < 1G), -V versions (v1.2 < v1.10), -R a real shuffle, -c / -C check the order instead of printing
                    int key = 0, keyEnd = 0; string sep = null, keyFl = ""; var rest = new List<string>();
                    for (int k = 0; k < args.Count; k++)
                    {
                        string w = args[k]; Match km; string kspec = null;
                        /* Hunt3: -nk2 / -rnk3,3 (flags, then k and its field) are one word - the key was dropped and the whole line sorted */
                        if ((km = Regex.Match(w, @"^-([a-su-zA-Z]*)k(.*)$")).Success && !w.StartsWith("--", StringComparison.Ordinal)) { if (km.Groups[1].Value != "") rest.Add("-" + km.Groups[1].Value); if (km.Groups[2].Value != "") kspec = km.Groups[2].Value; else if (k + 1 < args.Count) kspec = args[++k]; }
                        if (kspec != null)
                        {
                            var ks = Regex.Match(kspec, @"^(\d+)(?:\.\d+)?([a-zA-Z]*)(?:,(\d+)(?:\.\d+)?([a-zA-Z]*))?$"); if (!ks.Success) { Err(c, "sort: -k " + kspec + ": a field number, e.g. -k2 or -k2,2n"); return 2; }
                            key = int.Parse(ks.Groups[1].Value, CultureInfo.InvariantCulture); keyEnd = ks.Groups[3].Success && ks.Groups[3].Value != "" ? int.Parse(ks.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
                            keyFl = ks.Groups[2].Value + ks.Groups[4].Value; continue;
                        }
                        if (w.StartsWith("-t", StringComparison.Ordinal) && w.Length > 2) { sep = w.Substring(2); continue; }
                        if (w == "-t" && k + 1 < args.Count) { sep = args[++k]; continue; }
                        if (w == "--human-numeric-sort") w = "-h"; else if (w == "--version-sort") w = "-V"; else if (w == "--random-sort") w = "-R"; else if (w == "--reverse") w = "-r"; else if (w == "--unique") w = "-u"; else if (w == "--numeric-sort") w = "-n";
                        rest.Add(w);
                    }
                    var fl = Flags(rest) + keyFl; var l = InLines(Files(rest), c); if (l == null) return 1;
                    // perf hunt M9 (29 Nov): each line's key and number worked out once, not on every comparison (a 200,000-line sort -k
                    // was millions of splits)
                    var kmemo = new Dictionary<string, string>(StringComparer.Ordinal); var nmemo = new Dictionary<string, double>(StringComparer.Ordinal); var hmemo = new Dictionary<string, double>(StringComparer.Ordinal); var vmemo = new Dictionary<string, List<string>>(StringComparer.Ordinal);   /* hunters17: -h and -V parse each key once, not on every compare */
                    Func<string, string> kf = z =>
                    {
                        if (key <= 1 && keyEnd == 0) return z;
                        string got; if (kmemo.TryGetValue(z, out got)) return got;
                        var parts = sep != null ? z.Split(new[] { sep }, StringSplitOptions.None) : Regex.Split(z.Trim(), @"\s+");
                        int from = Math.Max(1, key) - 1, to = keyEnd > 0 ? Math.Min(parts.Length, keyEnd) : parts.Length;
                        return kmemo[z] = from < to ? string.Join(sep ?? " ", parts.Skip(from).Take(to - from)) : "";
                    };
                    bool rev = fl.Contains('r'), num = fl.Contains('n') || fl.Contains('g'), hum = fl.Contains('h'), ver = fl.Contains('V'), uq = fl.Contains('u'), ic = fl.Contains('f'), stable = fl.Contains('s');
                    bool check = fl.Contains('c') || fl.Contains('C'), quietCheck = fl.Contains('C');
                    var sc = ic ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                    Func<string, double> nv = z => { double d; if (nmemo.TryGetValue(z, out d)) return d; return nmemo[z] = double.TryParse(Regex.Match(z, @"^\s*-?(\d+(\.\d*)?|\.\d+)").Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : 0; };   /* hunt-5: the number at the start, as GNU */
                    Func<string, double> hv = z => { double d; if (hmemo.TryGetValue(z, out d)) return d; return hmemo[z] = HumanNum(z); };
                    Func<string, List<string>> vv = z => { List<string> p; if (vmemo.TryGetValue(z, out p)) return p; return vmemo[z] = VersionParts(z); };
                    Comparison<string> byKey = (a, b) => num ? nv(kf(a)).CompareTo(nv(kf(b))) : hum ? hv(kf(a)).CompareTo(hv(kf(b))) : ver ? VersionCmp(vv(kf(a)), vv(kf(b))) : sc.Compare(kf(a), kf(b));
                    Comparison<string> full = (a, b) => { int r0 = byKey(a, b); if (r0 == 0 && !stable) r0 = string.CompareOrdinal(a, b); return rev ? -r0 : r0; };
                    if (check)
                    {
                        for (int i = 1; i < l.Count; i++)
                            if (full(l[i - 1], l[i]) > 0 || (uq && byKey(l[i - 1], l[i]) == 0)) { if (!quietCheck) Err(c, "sort: -:" + (i + 1) + ": disorder: " + l[i]); return 1; }
                        return 0;
                    }
                    if (fl.Contains('R')) { var rnd = new Random(); foreach (var x in l.OrderBy(z => rnd.Next())) OL(c, x); return 0; }
                    var sorted = l.Select((z, ix) => new KeyValuePair<string, int>(z, ix)).ToList();
                    sorted.Sort((x, y) => { int r0 = full(x.Key, y.Key); return r0 != 0 ? r0 : x.Value.CompareTo(y.Value); });
                    string prevU = null; bool firstU = true;
                    foreach (var x in sorted) { if (uq) { if (!firstU && byKey(x.Key, prevU) == 0) continue; firstU = false; prevU = x.Key; } OL(c, x.Key); }
                    return 0;
                }
            case "uniq":   /* #72: -c -d -u -i; round 6 D2-15: -f N (skip fields), -s N (skip characters), uniq in out */
                {
                    int skipF = 0, skipC = 0; var ua = new List<string>(); var fl = "";
                    for (int k = 0; k < args.Count; k++)
                    {
                        string a = args[k]; Match um;
                        if ((um = Regex.Match(a, @"^-([fs])(\d*)$")).Success) { string v = um.Groups[2].Value; if (v == "") { if (k + 1 >= args.Count) { Err(c, "uniq: " + a + " needs a number"); return 1; } v = args[++k]; } int nv; if (!int.TryParse(v, out nv) || nv < 0) { Err(c, "uniq: " + v + ": not a number"); return 1; } if (um.Groups[1].Value == "f") skipF = nv; else skipC = nv; continue; }
                        if (a.Length > 1 && a.StartsWith("-", StringComparison.Ordinal)) { if (Regex.IsMatch(a, "^-[cdui]+$")) { fl += a.Substring(1); continue; } Err(c, "uniq: " + a + ": not an option this uniq knows (-c -d -u -i -f N -s N)"); return 1; }
                        ua.Add(a);
                    }
                    if (ua.Count > 2) { Err(c, "uniq: one input and one output file at most"); return 1; }
                    var l = InStream(ua.Count > 0 ? new List<string> { ua[0] } : new List<string>(), c); if (l == null) return 1;
                    bool cnt = fl.Contains('c'), dup = fl.Contains('d'), uniqOnly = fl.Contains('u'); var cmp = fl.Contains('i') ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                    Func<string, string> key = x => { string y = x; for (int q = 0; q < skipF; q++) { var fm = Regex.Match(y, @"^\s*\S+"); y = fm.Success ? y.Substring(fm.Length) : ""; } return skipC >= y.Length ? "" : y.Substring(skipC); };
                    var outL = new List<string>(); string prev = null, prevK = null; int n = 0;
                    Action fl0 = () => { if (prev == null) return; if (dup && n < 2) return; if (uniqOnly && n > 1) return; outL.Add(cnt ? n.ToString(CultureInfo.InvariantCulture).PadLeft(7) + " " + prev : prev); };
                    foreach (var x in l) { string kx = key(x); if (prev != null && cmp.Equals(kx, prevK)) { n++; continue; } fl0(); prev = x; prevK = kx; n = 1; }
                    fl0();
                    if (ua.Count == 2) { string r = Real(Abs(ua[1])); if (r == null) { Err(c, "uniq: " + ua[1] + ": can't write there"); return 1; } if (!Writable(r, ua[1], "uniq", c)) return 1; File.WriteAllText(r, outL.Count == 0 ? "" : string.Join("\n", outL) + "\n"); return 0; }
                    foreach (var x in outL) OL(c, x); return 0;
                }
            case "wc": return Wc(args, c);
            case "tee": { string txt = c.Stdin ?? ""; foreach (var f in Files(args)) { string r = Real(Abs(f)); if (r == null) { Err(c, "tee: " + f + ": can't write there"); return 1; } if (!Writable(r, f, "tee", c)) return 1; if (Flags(args).Contains('a')) File.AppendAllText(r, txt); else File.WriteAllText(r, txt); } O(c, txt, ShFg); return 0; }
            case "echo":   /* #31: -n leaves the newline off; -e reads \n \t \\ escapes */
                {
                    bool nl = true, esc = false; int k = 0;
                    while (k < args.Count && Regex.IsMatch(args[k], "^-[neE]+$")) { if (args[k].Contains("n")) nl = false; if (args[k].Contains("e")) esc = true; if (args[k].Contains("E")) esc = false; k++; }
                    string t = string.Join(" ", args.Skip(k)); if (esc) t = Escapes(t);
                    O(c, nl ? t + "\n" : t, ShFg); return 0;
                }
            case "printf": return Printf(args, c);
            case "cp": case "mv": return CpMv(cmd == "mv", args, c);
            case "mkdir": { if (Files(args).Count == 0) { Err(c, "mkdir: missing operand"); return 1; } int mbad = 0; foreach (var d in Files(args)) { string r = Real(Abs(d)); if (r == null) { Err(c, "mkdir: " + d + ": not on a disk"); mbad = 1; continue; } if (!Writable(r, d, "mkdir", c)) { mbad = 1; continue; } if (Directory.Exists(r) && !Flags(args).Contains('p')) { Err(c, "mkdir: " + d + ": already exists"); mbad = 1; continue; } Directory.CreateDirectory(r); } return mbad; }   /* L4: each one tried */
            case "touch":   /* #91: flags are flags; -c never creates */
                {
                    bool noCreate = Flags(args).Contains('c');
                    if (Files(args).Count == 0) { Err(c, "touch: missing file operand"); return 1; }   /* round 6 D2-11 */
                    int tbad = 0; foreach (var f in Files(args)) { string r = Real(Abs(f)); if (r == null) { Err(c, "touch: " + f + ": not on a disk"); tbad = 1; continue; } if (!Writable(r, f, "touch", c)) { tbad = 1; continue; } if (File.Exists(r)) File.SetLastWriteTime(r, DateTime.Now); else if (!noCreate) File.WriteAllText(r, ""); }
                    return tbad;
                }
            case "rm": return Rm(args, c);
            case "where": return WhereCmd(c);
            case "peek": return PeekCmd(args, c);
            case "redact": return RedactCmd(args, c);
            case "rmdir": { foreach (var d in Files(args)) { string v = Abs(d), r = Real(v); if (r == null || !Directory.Exists(r)) { Err(c, "rmdir: " + d + ": not a folder"); return 1; } if (!Writable(r, d, "rmdir", c)) return 1; if (v.Count(ch => ch == '/') <= 1 || IsTop(r)) { Err(c, "rmdir: won't remove " + d); return 1; } if (Directory.EnumerateFileSystemEntries(r).Any()) { Err(c, "rmdir: " + d + ": not empty"); return 1; } Directory.Delete(r); } return 0; }
            case "find": return Find(args, c);
            case "stat": return Stat(args, c);
            case "basename": { if (args.Count == 0) { Err(c, "basename: missing operand"); return 1; } string b = args[0].TrimEnd('/'); b = b.Substring(b.LastIndexOf('/') + 1); if (args.Count > 1 && b.EndsWith(args[1], StringComparison.Ordinal) && b != args[1]) b = b.Substring(0, b.Length - args[1].Length); OL(c, b); return 0; }
            case "dirname": if (args.Count == 0) { Err(c, "dirname: missing operand"); return 1; } foreach (var dn0 in args) OL(c, DirName(dn0)); return 0;   /* 19 Dec: "/" is "/", and every name given gets its line */
            case "realpath": case "readlink": foreach (var f in Files(args)) { string v = Abs(f), r = Real(v); OL(c, r != null ? v + "   (" + r + ")" : v); } return 0;
            case "which": case "type": { int miss = 0; foreach (var w in args) { bool fn; lock (Env.Vars) fn = Env.Funcs.ContainsKey(w); bool kw = ShKeywords.Contains(w); /* hunters11 L-12: functions and keywords too */ bool known = fn || kw || ShCmds.Contains(w); if (!known) miss++; OL(c, fn ? w + " is a function (defined in this session)" : kw ? w + " is a shell keyword" : VxCommands.Has(w) ? w + " is one of VeraXfer's commands (vxcli's)" : ShCmds.Contains(w) ? w + " is a shell command" : w + ": not found"); } return miss > 0 || args.Count == 0 ? 1 : 0; }   /* round 6 D2-11: not found is exit 1 */
            // #6: exit / return stop the script (with their code); typed at the prompt, exit also leaves the shell page
            case "exit": case "quit": case "logout": case "return":
                {
                    int code = Env.LastExit; if (args.Count > 0 && !int.TryParse(args[0], out code)) { Err(c, cmd + ": " + args[0] + ": a number is needed"); code = 2; }
                    throw new ShFlow(cmd == "return" ? "return" : "exit", code & 255, 1);
                }
            case "break": case "continue":   /* #23 */
                {
                    int lv = 1; if (args.Count > 0 && (!int.TryParse(args[0], out lv) || lv < 1)) { Err(c, cmd + ": " + args[0] + ": a loop count is needed"); return 1; }
                    if (loopDepth == 0) { Err(c, cmd + ": only meaningful in a for, while or until loop"); return 1; }   /* hunters11 shell L-11: an error, so a script sees it */
                    throw new ShFlow(cmd, 0, Math.Min(lv, loopDepth));
                }
            case "source": case ".": case "sh": case "bash": if (args.Count == 0) { Err(c, "usage: source <file.sh> [args]"); return 1; } return Source(args[0], args.Skip(1).ToList(), c, cmd == "source" || cmd == ".");
            case "parallel": return Parallel(args, c);
            case "jobs": lock (shJobs) foreach (var j in shJobs.Where(z => !z.Done)) OL(c, "[" + j.Id + "]  Running   " + j.Cmd, ShCyan); return 0;
            case "wait":   /* #55: wait %n waits for that job */
                {
                    var ids = args.Select(w => { int id; return int.TryParse(w.TrimStart('%'), out id) ? id : -1; }).Where(z => z > 0).ToList(); int last = 0;
                    if (args.Count > 0 && ids.Count == 0) { Err(c, "wait: " + args[0] + ": not a job (%1 or 1)"); return 127; }
                    var until = DateTime.UtcNow.AddMinutes(60);
                    while (!c.Job.Cancel && DateTime.UtcNow < until)
                    {
                        bool any; lock (shJobs) any = shJobs.Any(z => !z.Done && z != c.Job && (ids.Count == 0 || ids.Contains(z.Id)));
                        if (!any) break; Thread.Sleep(100);
                    }
                    lock (shJobs) foreach (var id in ids) { int ex; if (shDone.TryGetValue(id, out ex)) last = ex; else if (!shJobs.Any(z => z.Id == id)) { Err(c, "wait: %" + id + ": no such job"); last = 127; } }
                    return c.Job.Cancel ? 130 : last;
                }
            case "kill":
                {
                    int ex0 = 0;
                    foreach (var w in args.Where(z => !Regex.IsMatch(z, "^-[0-9A-Z]+$")))
                    {
                        int id; if (!w.StartsWith("%", StringComparison.Ordinal) || !int.TryParse(w.Substring(1), out id)) { Err(c, "kill: " + w + ": only this shell's jobs (%1) - Terminal never stops Windows programs"); ex0 = 1; continue; }
                        ShJob j; lock (shJobs) j = shJobs.FirstOrDefault(z => z.Id == id);
                        if (j == null) { bool fin; lock (shJobs) fin = shDone.ContainsKey(id); Err(c, "kill: %" + id + (fin ? ": already finished" : ": no such job")); ex0 = 1; continue; }
                        j.Stop(); OL(c, "[" + id + "] stopping  " + j.Cmd, ShAmber);
                    }
                    return ex0;
                }
            case "sleep": { double s = 0; if (args.Count == 0) { Err(c, "sleep: missing operand"); return 1; } foreach (var sa in args) { var sm = Regex.Match(sa, @"^([0-9.]+)([smhd]?)$"); double one; if (!sm.Success || !double.TryParse(sm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out one)) { Err(c, "sleep: " + sa + ": a number of seconds (or 2m, 1h)"); return 1; } s += one * (sm.Groups[2].Value == "m" ? 60 : sm.Groups[2].Value == "h" ? 3600 : sm.Groups[2].Value == "d" ? 86400 : 1); }   /* round 6 D2-22: every argument counts, as GNU */ if (s > 3600) Err(c, "sleep: at most 1 hour here - sleeping 1h");   /* hunters11 shell L-15 */ var until = DateTime.UtcNow.AddSeconds(Math.Min(3600, s)); while (!c.Job.Cancel && DateTime.UtcNow < until) Thread.Sleep(50); return c.Job.Cancel ? 130 : 0; }
            case "seq":   /* round 6 D2-22: fractions (0 0.5 2) with as many decimals as the inputs have; -w pads with zeros */
                {
                    bool pad = args.Contains("-w"); string ssep = null; var sargs = new List<string>(args);
                    for (int k = 0; k < sargs.Count; k++) { string w = sargs[k]; if (w == "-s" && k + 1 < sargs.Count) { ssep = Escapes(sargs[k + 1]); sargs.RemoveRange(k--, 2); } else if (w.StartsWith("-s", StringComparison.Ordinal) && w.Length > 2) { ssep = Escapes(w.Substring(2)); sargs.RemoveAt(k--); } }   /* Hunt3: seq -s, 1 5 (and -s ' ') - the separator was taken for a number or dropped */
                    var raw = sargs.Where(z => z != "-w" && (!z.StartsWith("-", StringComparison.Ordinal) || Regex.IsMatch(z, @"^-[\d.]"))).ToList();
                    var nums = raw.Select(z => { decimal v; return decimal.TryParse(z, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? (decimal?)v : null; }).ToList();
                    if (nums.Count == 0 || nums.Count > 3 || nums.Any(z => z == null)) { Err(c, "usage: seq [-w] [-s sep] [first [step]] last"); return 1; }
                    decimal a0 = nums.Count > 1 ? nums[0].Value : 1, st = nums.Count > 2 ? nums[1].Value : 1, b0 = nums[nums.Count - 1].Value; if (st == 0) { Err(c, "seq: the step can't be 0"); return 1; }
                    int dec = raw.Select(z => z.Contains(".") ? z.Length - z.IndexOf('.') - 1 : 0).DefaultIfEmpty(0).Max(); string fmt = dec > 0 ? "0." + new string('0', dec) : "0";
                    int width = pad ? new[] { a0, b0 }.Select(z => z.ToString(fmt, CultureInfo.InvariantCulture).Length).Max() : 0; int n = 0; var joined = ssep != null ? new StringBuilder() : null;
                    for (decimal v = a0; st > 0 ? v <= b0 : v >= b0; v += st)
                    {
                        string t = v.ToString(fmt, CultureInfo.InvariantCulture); if (pad) t = v < 0 ? "-" + t.Substring(1).PadLeft(width - 1, '0') : t.PadLeft(width, '0');
                        if (joined != null) { if (n > 0) joined.Append(ssep); joined.Append(t); if (joined.Length > ShMaxCap) throw new ShTooBig(); } else OL(c, t);   /* T112-2: seq -s is capped as it grows */
                        if (++n >= 1000000) { Err(c, "seq: stopped at 1,000,000 numbers"); break; }
                        if ((n & 4095) == 0 && c.Job.Cancel) break;   /* Hunt3: Ctrl+C stops it */
                        if ((st > 0 && v > decimal.MaxValue - st) || (st < 0 && v < decimal.MinValue - st)) break;   /* Hunt3: no overflow at decimal's end */
                    }
                    if (joined != null && n > 0) OL(c, joined.ToString());
                    return 0;
                }
            case "date": return ShDate(args, c);   /* -u, -d, +%a %b %s %Z ... (Shell.More.cs) */
            case "whoami": OL(c, ShUser); return 0;
            case "hostname": OL(c, ShHost); return 0;
            case "uname": OL(c, args.Contains("-a") ? "Terminal " + ShHost + " " + Environment.OSVersion.Version + " " + typeof(Shell).Assembly.GetName().Version + " " + (Environment.Is64BitOperatingSystem ? "x86_64" : "i686") + " " + (OperatingSystem.IsWindows() ? "Windows" : "Unix") : "Terminal"); return 0;
            case "env": case "set": case "printenv": if (cmd == "printenv" && args.Count > 0) { int miss = 0; foreach (var nm in args) { string pv = Var(nm, c); lock (Env.Vars) { if (!Env.Vars.ContainsKey(nm) && !Env.Arrs.ContainsKey(nm) && pv == "") { miss = 1; continue; } } OL(c, pv); } return miss; }   /* printenv NAME: just its value */
                lock (Env.Vars) { foreach (var kv in Env.Vars.OrderBy(z => z.Key)) OL(c, kv.Key + "=" + kv.Value); foreach (var kv in Env.Arrs.OrderBy(z => z.Key)) OL(c, kv.Key + "=(" + string.Join(" ", kv.Value.Where(z => z != null).Select(ShQuote)) + ")"); if (cmd == "set") foreach (var kv in Env.Funcs.OrderBy(z => z.Key)) OL(c, kv.Key + " () { ... }"); } OL(c, "HOME=/downloads  PWD=" + Env.Cwd + "  USER=" + ShUser, ShDim); return 0;
            case "local":
                {
                    if (c.Frame == null) { Err(c, "local: only inside a function"); return 1; }
                    bool localBad = false;
                    foreach (var w in args.Where(z => !z.StartsWith("-", StringComparison.Ordinal)))
                    {
                        var m = Regex.Match(w, "^([A-Za-z_][A-Za-z0-9_]*)(?:=(.*))?$", RegexOptions.Singleline); if (!m.Success) { Err(c, "local: " + w + ": not a name"); localBad = true; continue; }
                        string nm = m.Groups[1].Value, ov;
                        lock (Env.Vars) { if (!c.Frame.ContainsKey(nm)) c.Frame[nm] = Env.Vars.TryGetValue(nm, out ov) ? ov : null; List<string> la; if (Env.Arrs.TryGetValue(nm, out la)) { if (!c.Frame.ContainsKey("\u000E" + nm)) c.Frame["\u000E" + nm] = ArrPack(la); Env.Arrs.Remove(nm); } Env.Vars[nm] = m.Groups[2].Success ? m.Groups[2].Value : ""; }   /* review NH-3: local a hides the array a too */
                    }
                    return localBad ? 1 : 0;
                }
            case "export": case "declare": case "typeset": case "readonly":
                {
                    bool ro = cmd == "readonly" || (args.Contains("-r") && (cmd == "declare" || cmd == "typeset"));
                    foreach (var w in args.Where(z => !z.StartsWith("-", StringComparison.Ordinal)))
                    {
                        var m = Regex.Match(w, "^([A-Za-z_][A-Za-z0-9_]*)(?:=(.*))?$", RegexOptions.Singleline); if (!m.Success) continue; string nm = m.Groups[1].Value;
                        if (m.Groups[2].Success) { if (Env.RO.Contains(nm)) { Err(c, cmd + ": " + nm + ": readonly variable"); return 1; } lock (Env.Vars) Env.Vars[nm] = m.Groups[2].Value; }
                        if (ro) lock (Env.Vars) Env.RO.Add(nm);
                    }
                    return 0;
                }
            case "unset":
                { bool unsetBad = false;
                lock (Env.Vars)
                    foreach (var w in args)
                    {
                        if (w == "-f" || w == "-v") continue;
                        var em = Regex.Match(w, @"^([A-Za-z_][A-Za-z0-9_]*)\[(-?\d+)\]$"); List<string> arr;
                        if (Env.RO.Contains(em.Success ? em.Groups[1].Value : w)) { Err(c, "unset: " + w + ": readonly variable"); unsetBad = true; continue; }
                        if (em.Success) { if (Env.Arrs.TryGetValue(em.Groups[1].Value, out arr)) { int k = int.Parse(em.Groups[2].Value, CultureInfo.InvariantCulture); if (k < 0) k += arr.Count; if (k >= 0 && k < arr.Count) arr[k] = null; } continue; }   /* review NH-8: a[-1] is the last one */
                        if (args.Contains("-f")) Env.Funcs.Remove(w); else { bool hadVar = Env.Vars.Remove(w) | Env.Arrs.Remove(w); if (!args.Contains("-v") && !hadVar) Env.Funcs.Remove(w); }   /* hunters11 shell L-13: as bash - a variable goes first, the function only when there is none */
                    }
                return unsetBad ? 1 : 0; }   /* round 6 D2-11 */
            case "read": return Read(args, c);
            case "test": case "[":   /* #52: [ needs its ] */
                {
                    if (cmd == "[") { if (args.Count == 0 || args[args.Count - 1] != "]") { Err(c, "[: missing ]"); return 2; } args = args.Take(args.Count - 1).ToList(); }
                    try { return Test(args) ? 0 : 1; } catch (FormatException fe) { Err(c, cmd + ": " + fe.Message); return 2; }
                }
            case "clear": case "cls": ClearScreen(); return 0;
            case "less": case "more": return Cat(args, c);
            case "true": case ":": return 0;
            case "false": return 1;
            case "time":   /* #67: the timing goes the errors' way, not into a pipe */
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew(); int r = args.Count == 0 ? 0 : Dispatch(args, c);
                    ErrRaw(c, "real " + sw.Elapsed.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture) + " s\n", ShDim); return r;
                }
            case "hash": { if (args.Count == 0) { Err(c, "usage: hash <file> - SHA-256 (sha256sum and the hashf tool do more)"); return 1; } return HashSum("sha256sum", args, c); }
        }
        return SysCmd(cmd, args, c);   /* the text tools, df, du (Shell.Text.cs) */
    }
    static string Flags(List<string> args) { return string.Concat(args.Where(z => z.Length > 1 && z.StartsWith("-", StringComparison.Ordinal) && !z.StartsWith("--", StringComparison.Ordinal) && !Regex.IsMatch(z, @"^-\d")).Select(z => z.Substring(1))); }
    static List<string> Files(List<string> args) { return args.Where(z => z == "-" || !z.StartsWith("-", StringComparison.Ordinal)).ToList(); }
    static string Escapes(string t)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < t.Length; i++)
        {
            if (t[i] != '\\' || i + 1 >= t.Length) { sb.Append(t[i]); continue; }
            char n = t[++i];
            switch (n) { case 'n': sb.Append('\n'); break; case 't': sb.Append('\t'); break; case '\\': sb.Append('\\'); break; case 'r': sb.Append('\r'); break; case 'a': sb.Append('\a'); break; case 'e': sb.Append('\u001b'); break; case '0': sb.Append('\0'); break; default: sb.Append('\\').Append(n); break; }
        }
        return sb.ToString();
    }
    // #22: the format is used again until the arguments run out; %s %d %i %f %x %o %c %b %% with flags, width and precision
    int Printf(List<string> args, ShCtx c)
    {
        if (args.Count == 0) { Err(c, "usage: printf FORMAT [arguments...]"); return 2; }
        string fmt = args[0]; var rest = args.Skip(1).ToList(); int ai = 0, ex = 0; var sb = new StringBuilder();
        var spec = new Regex(@"%([-+ 0#]*)(\d+|\*)?(?:\.(\d+|\*)?)?([sdifxXocbeEgGu%])");   /* round 6 D2-24: %e %g %u and .* too */
        do
        {
            int start = ai;
            long built = 0;   /* 19 Dec (T112-3): counted while one format is filled - 100 wide specs never build 100 M characters first */
            string outp = spec.Replace(Escapes(fmt.Replace("\\%", "%%")), m =>
            {
                char k = m.Groups[4].Value[0]; if (k == '%') return "%";
                string flags = m.Groups[1].Value; int width = 0; if (m.Groups[2].Value == "*") { int.TryParse(ai < rest.Count ? rest[ai++] : "0", out width); } else if (m.Groups[2].Success) int.TryParse(m.Groups[2].Value, out width);
                if (width < 0) { flags += "-"; width = width == int.MinValue ? int.MaxValue : -width; }   /* as C: a negative * width is left-justified */
                int prec = -1; if (m.Groups[3].Value == "*") { int.TryParse(ai < rest.Count ? rest[ai++] : "0", out prec); if (prec < 0) prec = -1; }   /* a negative * precision is as if none was given */ else if (m.Groups[3].Success && m.Groups[3].Value != "") { if (!int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out prec)) prec = int.MaxValue; } else if (m.Value.Contains(".")) prec = 0;
                if (width > 1000000 || width < -1000000 || prec > 1000000) throw new ShTooBig();   /* review 1.1.6 (security #9): checked before any padding */
                string a = ai < rest.Count ? rest[ai++] : ""; string v;
                switch (k)
                {
                    case 's': v = prec >= 0 && a.Length > prec ? a.Substring(0, prec) : a; break;
                    case 'b': v = Escapes(a); break;
                    case 'e': case 'E': case 'g': case 'G':
                        {
                            double d; if (!double.TryParse(a == "" ? "0" : a, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) { Err(c, "printf: " + a + ": not a number"); ex = 1; d = 0; }
                            int p6 = prec >= 0 ? prec : 6;
                            if (double.IsNaN(d) || double.IsInfinity(d)) { v = double.IsNaN(d) ? "nan" : d > 0 ? "inf" : "-inf"; if (k == 'E' || k == 'G') v = v.ToUpperInvariant(); }   /* 20 Dec: C prints nan / inf - reading NaN's exponent threw */
                            else if (k == 'e' || k == 'E') { v = d.ToString((k == 'e' ? "e" : "E") + p6, CultureInfo.InvariantCulture); v = Regex.Replace(v, @"([eE][+-])0*(\d\d)", "$1$2"); }   /* C's two-digit exponent: 1.500000e+00 */
                            else { int pg = Math.Max(1, p6); double ad = Math.Abs(d); int ex10 = ad == 0 ? 0 : int.Parse(ad.ToString("e" + (pg - 1), CultureInfo.InvariantCulture).Split('e')[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);   /* 19 Dec: the exponent after rounding to the precision, as C does (999999.5 is 1e+06) */ if (ex10 < -4 || ex10 >= pg) { v = d.ToString((k == 'g' ? "e" : "E") + (pg - 1), CultureInfo.InvariantCulture); v = Regex.Replace(v, @"\.?0+([eE])", "$1"); v = Regex.Replace(v, @"([eE][+-])0*(\d\d)", "$1$2"); } else { v = d.ToString("F" + Math.Max(0, pg - 1 - ex10), CultureInfo.InvariantCulture); if (v.Contains(".")) v = v.TrimEnd('0').TrimEnd('.'); } }
                            if (flags.Contains("+") && d >= 0) v = "+" + v; break;
                        }
                    case 'c': v = a.Length > 0 ? a.Substring(0, 1) : ""; break;
                    case 'f': { double d; if (!double.TryParse(a == "" ? "0" : a, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) { Err(c, "printf: " + a + ": not a number"); ex = 1; d = 0; } v = d.ToString("F" + (prec >= 0 ? prec : 6), CultureInfo.InvariantCulture); if (flags.Contains("+") && d >= 0) v = "+" + v; break; }
                    default:
                        {
                            long n; if (!long.TryParse(a == "" ? "0" : a, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) { Err(c, "printf: " + a + ": not a whole number"); ex = 1; n = 0; }
                            v = k == 'u' ? ((ulong)n).ToString(CultureInfo.InvariantCulture) : k == 'x' ? n.ToString("x", CultureInfo.InvariantCulture) : k == 'X' ? n.ToString("X", CultureInfo.InvariantCulture) : k == 'o' ? Convert.ToString(n, 8) : n.ToString(CultureInfo.InvariantCulture);
                            if (flags.Contains("+") && n >= 0 && (k == 'd' || k == 'i')) v = "+" + v; break;
                        }
                }
                if (built + Math.Max(v.Length, width) > ShMaxCap) throw new ShTooBig(); built += Math.Max(v.Length, width);
                if (v.Length < width) v = flags.Contains("-") ? v.PadRight(width) : flags.Contains("0") && k != 's' ? (v.StartsWith("-", StringComparison.Ordinal) ? "-" + v.Substring(1).PadLeft(width - 1, '0') : v.PadLeft(width, '0')) : v.PadLeft(width);
                return v;
            });
            sb.Append(outp); if (sb.Length > 65536) { O(c, sb.ToString(), ShFg); sb.Clear(); }   /* QA 29 Nov: out as it goes, so O()'s caps see it - never 100 MB held here first */
            if (ai == start) break;   /* the format takes no arguments: once */
        } while (ai < rest.Count);
        O(c, sb.ToString(), ShFg); return ex;
    }
    // #61: every file, and a total; -c bytes, -m characters
    int Wc(List<string> args, ShCtx c)
    {
        string fl = Flags(args); var files = Files(args);
        if (fl.Contains('L'))   /* round 6 D2-13: the longest line's length (as GNU, in characters) */
        {
            int exL = 0; long all = 0; var srcs = files.Count == 0 ? new List<string> { "-" } : files;
            foreach (var f in srcs) { var ls = StreamLines(f, c); if (ls == null) { exL = 1; continue; } long mx = 0; foreach (var x in ls) mx = Math.Max(mx, x.Length); all = Math.Max(all, mx); OL(c, mx.ToString(CultureInfo.InvariantCulture).PadLeft(7) + (files.Count > 0 ? " " + f : "")); }
            if (files.Count > 1) OL(c, all.ToString(CultureInfo.InvariantCulture).PadLeft(7) + " total");
            return exL;
        }
        bool l = fl.Contains('l'), w = fl.Contains('w'), b = fl.Contains('c'), m = fl.Contains('m'); if (!l && !w && !b && !m) { l = w = b = true; }
        long tl = 0, tw = 0, tb = 0, tm = 0; int ex = 0;
        Action<long, long, long, long, string> line = (a1, a2, a3, a4, name) => { var p = new List<string>(); if (l) p.Add(a1.ToString(CultureInfo.InvariantCulture).PadLeft(7)); if (w) p.Add(a2.ToString(CultureInfo.InvariantCulture).PadLeft(7)); if (m) p.Add(a4.ToString(CultureInfo.InvariantCulture).PadLeft(7)); if (b) p.Add(a3.ToString(CultureInfo.InvariantCulture).PadLeft(8)); string s0 = string.Join(" ", p).TrimStart(); OL(c, name == null ? s0 : s0 + " " + name); };
        Action<IEnumerable<string>, string> count = (ls, name) => { long a1 = 0, a2 = 0, a3 = 0, a4 = 0; foreach (var x in ls) { a1++; a2 += Regex.Matches(x, @"\S+").Count; a4 += x.Length + 1; a3 += Encoding.UTF8.GetByteCount(x) + 1; } tl += a1; tw += a2; tb += a3; tm += a4; line(a1, a2, a3, a4, name); };
        if (files.Count == 0) { if (NoInput(c)) return 1; string t = c.Stdin; long a1 = t.Count(ch => ch == '\n'), a2 = Regex.Matches(t, @"\S+").Count; line(a1, a2, Encoding.UTF8.GetByteCount(t), t.Length, null); return 0; }
        // #61: what GNU wc counts - newline characters, the file's real bytes, characters and words - not rebuilt lines
        foreach (var f in files)
        {
            string av = f == "-" ? null : Abs(f), rp = av == null ? null : Real(av);
            if (rp == null) { var ls = StreamLines(f, c); if (ls == null) { ex = 1; continue; } string t = string.Join("\n", ls) + (ls.Any() ? "\n" : ""); long w0 = Regex.Matches(t, @"\S+").Count; tl += t.Count(ch => ch == '\n'); tw += w0; tb += Encoding.UTF8.GetByteCount(t); tm += t.Length; line(t.Count(ch => ch == '\n'), w0, Encoding.UTF8.GetByteCount(t), t.Length, f); continue; }
            if (!File.Exists(rp)) { Err(c, "wc: " + f + ": " + (Directory.Exists(rp) ? "is a folder" : "no such file")); ex = 1; continue; }
            long a1 = 0, a2 = 0, a3, a4 = 0; bool inW = false;
            try
            {
                using (var fs = new FileStream(rp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    a3 = fs.Length;
                    using (var rd = new StreamReader(fs, Encoding.UTF8, true))
                    {
                        var buf = new char[65536]; int got;
                        while ((got = rd.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (c.Job.Cancel) return 130;
                            for (int i = 0; i < got; i++) { char ch = buf[i]; if (ch == '\n') a1++; bool sp = char.IsWhiteSpace(ch); if (!sp && !inW) a2++; inW = !sp; }
                            a4 += got;
                        }
                    }
                }
            }
            catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; Err(c, "wc: " + f + ": " + e.Message); ex = 1; continue; }
            tl += a1; tw += a2; tb += a3; tm += a4; line(a1, a2, a3, a4, f);
        }
        if (files.Count > 1) line(tl, tw, tb, tm, "total");
        return ex;
    }
    // #53: read a b c - one field each, the last takes the rest; from a pipe, or asked at the prompt
    int Read(List<string> args, ShCtx c)
    {
        bool sec = false, raw = false, partial = false; string ask = ""; var names = new List<string>();
        string arrName = null; double tmo = -1; int nchars = -1; char delim = '\n';
        for (int i = 0; i < args.Count; i++)   /* RG-8: the flags bash's read has take their value; an unknown one is an error, never a variable name */
        {
            string x = args[i];
            if (x == "-s") sec = true; else if (x == "-r") raw = true;
            else if (x == "-p" || x == "-t" || x == "-n" || x == "-N" || x == "-d" || x == "-a" || x == "-u")
            {
                if (i + 1 >= args.Count) { Err(c, "read: " + x + " needs a value"); return 2; }
                string v = args[++i]; if (x == "-p") ask = v; else if (x == "-a") arrName = v;
                // hunters11 L-10: -t seconds, -n / -N characters, -d a stop character; -u only 0 (there's one input here)
                else if (x == "-t") { if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out tmo) || tmo < 0) { Err(c, "read: " + v + ": not a number of seconds"); return 2; } }
                else if (x == "-n" || x == "-N") { if (!int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out nchars)) { Err(c, "read: " + v + ": not a number of characters"); return 2; } raw |= x == "-N"; }
                else if (x == "-d") delim = v.Length == 0 ? '\0' : v[0];
                else if (x == "-u" && v != "0") { Err(c, "read: -u " + v + ": this shell has one input (0)"); return 1; }
            }
            else if (x.StartsWith("-", StringComparison.Ordinal) && x.Length > 1) { Err(c, "read: " + x + ": not a flag read knows (-r -s -p -a -t -n -d)"); return 2; }
            else names.Add(x);
        }
        if (arrName != null && !Regex.IsMatch(arrName, "^[A-Za-z_][A-Za-z0-9_]*$")) { Err(c, "read: " + arrName + ": not a name"); return 2; }
        if (names.Count == 0) names.Add("REPLY");
        { var ro = names.Concat(arrName != null ? new[] { arrName } : new string[0]).FirstOrDefault(z => Env.RO.Contains(z)); if (ro != null) { Err(c, "read: " + ro + ": readonly variable"); return 1; } }   /* round 6 D2-6 */
        string ans;
        if (c.Stdin != null)
        {
            if (c.Stdin == "") return 1;
            // round 6 D2-16: without -r a backslash keeps the next character and a backslash at the end joins the next line (bash)
            var line = new StringBuilder();
            while (true)
            {
                string pend = c.In.Rest; int nl = delim == '\n' ? pend.IndexOf('\n') : pend.IndexOf(delim);
                if (nchars >= 0 && (nl < 0 || nl > nchars) && pend.Length >= nchars) { line.Append(pend.Substring(0, nchars)); c.In.Rest = pend.Substring(nchars); break; }   /* -n N: N characters (or the line, if shorter) */
                string part = (nl < 0 ? pend : pend.Substring(0, nl)).TrimEnd('\r'); c.In.Rest = nl < 0 ? "" : pend.Substring(nl + 1); if (nl < 0) partial = true;
                if (raw) { line.Append(part); break; }
                bool join = false;
                for (int q = 0; q < part.Length; q++) { if (part[q] == '\\') { if (q + 1 < part.Length) line.Append(part[++q]); else join = true; } else line.Append(part[q]); }
                if (!join || nl < 0) break;
            }
            ans = line.ToString();
        }
        else
        {
            if (c.Job.Bg) { Err(c, "read: nothing to read here - pipe lines into it (cat list.txt | while read h; do ...; done)"); return 1; }
            bool late; ans = ShAsk(ask, sec, tmo < 0 ? -1 : (int)Math.Min(int.MaxValue, tmo * 1000), c, out late);
            if (late) return 142;   /* timed out (bash: more than 128) */
            if (ans == null) return 130;
            if (delim != '\n' && delim != '\0') { int di = ans.IndexOf(delim); if (di >= 0) ans = ans.Substring(0, di); }
            if (nchars >= 0 && ans.Length > nchars) ans = ans.Substring(0, nchars);   /* typed a whole line: the first N characters */
        }
        if (arrName != null) { lock (Env.Vars) { Env.Vars.Remove(arrName); Env.Arrs[arrName] = ans.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).ToList(); } return partial ? 1 : 0; }   /* read -a a: one element per word */
        if (names.Count == 1) { lock (Env.Vars) Env.Vars[names[0]] = names[0] == "REPLY" ? ans : ans.Trim(); return partial ? 1 : 0; }
        var rest = ans.Trim();
        lock (Env.Vars)
            for (int i = 0; i < names.Count; i++)
            {
                if (i == names.Count - 1) { Env.Vars[names[i]] = rest; break; }
                var m = Regex.Match(rest, @"^(\S*)\s*(.*)$", RegexOptions.Singleline); Env.Vars[names[i]] = m.Groups[1].Value; rest = m.Groups[2].Value;
            }
        return partial ? 1 : 0;   /* round 6 D2-16: a last line with no newline is read, and says end-of-input (bash) */
    }

    int Cd(string p, ShCtx c)
    {
        bool dash = p == "-"; if (dash) p = Env.Prev;
        string v = Abs(p);
        if (!IsDir(v))
        {
            // "cd downloads" / "cd data" from anywhere: the top folder of that name
            string bare = p.Trim('/').ToLowerInvariant();
            if (!p.Contains("/") && ShRoots.Any(z => z[0] == bare)) v = "/" + bare;
            else { Err(c, "cd: " + p + ": no such folder" + Near(p)); return 1; }
        }
        string real = Real(v); if (real != null) { var seg = v.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries); v = "/" + seg[0] + VirtualTail(real, seg[0] == "data" ? host.ScratchFolder : DlFolder); }
        Env.Prev = Env.Cwd; Env.Cwd = v;
        if (dash) OL(c, Env.Cwd);   /* round 6 D2-22: cd - says where it went, as bash */
        return 0;
    }
    // the part of a real path under its root, with the disk's own capitals
    static string VirtualTail(string real, string root)
    {
        string full = Path.GetFullPath(real), r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        if (!full.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return "";
        var parts = full.Substring(r.Length).Split(new[] { Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries); string acc = r + Path.DirectorySeparatorChar, outp = "";
        foreach (var pt in parts) { string fixd = Fix(Path.Combine(acc, pt)); string name = Path.GetFileName(fixd); outp += "/" + name; acc = Path.Combine(acc, name); }
        return outp;
    }
    [ThreadStatic] static int lsMore;
    int Ls(List<string> args, bool longForm, ShCtx c)
    {
        // Flags() skips "-<digit>..." (head -5); ls takes no numbers, so -1 and -1r are its flags here
        string fl = string.Concat(args.Where(z => z.Length > 1 && z.StartsWith("-", StringComparison.Ordinal) && !z.StartsWith("--", StringComparison.Ordinal)).Select(z => z.Substring(1))); bool all = fl.Contains('a'); longForm |= fl.Contains('l');
        bool byTime = fl.Contains('t'), bySize = fl.Contains('S'), rev = fl.Contains('r'), selfOnly = fl.Contains('d'), onePer = fl.Contains('1'), human = fl.Contains('h');   /* hunters11 shell L-1 */
        { var odd = fl.Where(ch => "alhtrS1d".IndexOf(ch) < 0).ToList(); if (odd.Count > 0) { Err(c, "ls: -" + odd[0] + ": not an option this ls knows (-a -l -h -t -S -r)"); return 2; } }
        var targets = Files(args); if (targets.Count == 0) targets.Add(".");
        if (targets.Count > 1)   /* Hunt3: ls C:\Users\me\My Documents without quotes, as cd - the words together name one real folder */
        {
            Func<string, bool> there = t => { string v0 = Abs(t); if (IsDir(v0)) return true; string r0 = Real(v0); return r0 != null && File.Exists(r0); };
            string joined = string.Join(" ", targets); if (!targets.All(there) && there(joined)) targets = new List<string> { joined };
        }
        int ex = 0;
        foreach (var tg in targets)
        {
            string v = Abs(tg); if (targets.Count > 1) OL(c, v + ":", ShBlue);
            string real = Real(v);
            if (real == null)
            {
                bool known; var l = VirtualList(v, out known); if (!known) { Err(c, "ls: " + tg + ": no such folder"); ex = 1; continue; }
                if (virtErr != null) { Err(c, "ls: " + tg + ": " + virtErr); ex = 1; continue; }
                int w = l.Count == 0 ? 0 : l.Max(z => z[0].Length) + 2;
                foreach (var e in l) { O(c, (e[0] + (e[1] == "d" ? "/" : "")).PadRight(w + 1), e[1] == "d" ? ShBlue : e[1] == "x" ? ShGreen : ShFg); OL(c, e[2], ShDim); }
                continue;
            }
            if (File.Exists(real)) { var fi = new FileInfo(Fix(real)); OL(c, longForm ? FmtLs(fi, human) : fi.Name); continue; }
            if (selfOnly && Directory.Exists(real)) { var dd = new DirectoryInfo(real); OL(c, longForm ? FmtLs(dd, human) : tg, ShBlue); continue; }
            if (!Directory.Exists(real)) { Err(c, "ls: " + tg + ": no such file or folder"); ex = 1; continue; }
            try
            {
                var di = new DirectoryInfo(real);
                // round 6 D2-13: -t newest first, -S biggest first, -r reverses (any of them); plain ls keeps folders first, by name.
                // hunters17 low: only the 5,000 shown are kept while the folder is read (a sorted set) - a folder of a million
                // files was held whole in memory first, then sorted
                var oic = StringComparer.OrdinalIgnoreCase;
                Comparison<FileSystemInfo> cmp = byTime ? (Comparison<FileSystemInfo>)((x, y) => { int r = y.LastWriteTimeUtc.CompareTo(x.LastWriteTimeUtc); return r != 0 ? r : oic.Compare(x.Name, y.Name) != 0 ? oic.Compare(x.Name, y.Name) : string.CompareOrdinal(x.Name, y.Name); })
                    : bySize ? (x, y) => { int r = (y is FileInfo ? ((FileInfo)y).Length : 0).CompareTo(x is FileInfo ? ((FileInfo)x).Length : 0); return r != 0 ? r : oic.Compare(x.Name, y.Name) != 0 ? oic.Compare(x.Name, y.Name) : string.CompareOrdinal(x.Name, y.Name); }
                    : (Comparison<FileSystemInfo>)((x, y) => { int r = (x is DirectoryInfo ? 0 : 1).CompareTo(y is DirectoryInfo ? 0 : 1); return r != 0 ? r : oic.Compare(x.Name, y.Name) != 0 ? oic.Compare(x.Name, y.Name) : string.CompareOrdinal(x.Name, y.Name); });
                if (rev) { var c0 = cmp; cmp = (x, y) => c0(y, x); }
                var keep = new SortedSet<FileSystemInfo>(Comparer<FileSystemInfo>.Create(cmp)); int allN = 0;
                foreach (var z in di.EnumerateFileSystemInfos())
                {
                    if (!all && ((z.Attributes & FileAttributes.Hidden) != 0 || z.Name.StartsWith(".", StringComparison.Ordinal))) continue;
                    allN++; if ((allN & 4095) == 0 && c.Job.Cancel) break;
                    if (keep.Count < 5000) keep.Add(z); else if (cmp(z, keep.Max) < 0) { keep.Remove(keep.Max); keep.Add(z); }
                }
                var ents = keep.ToList(); if (allN > 5000) lsMore += allN - 5000;
                if (longForm || onePer) { if (longForm) OL(c, "total " + ents.Sum(e => e is FileInfo ? (((FileInfo)e).Length + 1023) / 1024 : 4).ToString(CultureInfo.InvariantCulture)); foreach (var e in ents) OL(c, longForm ? FmtLs(e, human) : e.Name + (e is DirectoryInfo && c.Out.Screen ? "/" : ""), e is DirectoryInfo ? ShBlue : IsScript(e.Name) ? ShGreen : ShFg); if (c.Out.Screen && longForm) OL(c, ents.Count + " entries", ShDim); }
                else
                {
                    // columns, like ls on a terminal (one name per line into a pipe or a file)
                    var names = ents.Select(e => e.Name + (e is DirectoryInfo && c.Out.Screen ? "/" : "")).ToList(); int colw = names.Count == 0 ? 0 : Math.Min(40, names.Max(z => z.Length) + 2), per = Math.Max(1, 100 / Math.Max(1, colw));
                    for (int i = 0; i < names.Count; i++) { var e = ents[i]; string n = c.Out.Screen && names[i].Length > colw - 1 ? names[i].Substring(0, colw - 2) + "…" : names[i]; O(c, c.Out.Screen ? n.PadRight(colw) : n, e is DirectoryInfo ? ShBlue : IsScript(e.Name) ? ShGreen : ShFg); if (!c.Out.Screen || (i + 1) % per == 0 || i == names.Count - 1) O(c, "\n", ShFg); }
                }
            }
            catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; Err(c, "ls: " + tg + ": " + e.Message); ex = 1; }
        }
        if (lsMore > 0) { Err(c, "ls: showed the first 5,000 - " + lsMore.ToString("N0", CultureInfo.InvariantCulture) + " more (narrow it with a name, or use find)"); lsMore = 0; }   /* hunters11 shell L-2 */
        return ex;
    }
    static bool IsScript(string n) { return n.EndsWith(".sh", StringComparison.OrdinalIgnoreCase); }
    // 17 Dec: ls -l in Linux's own columns (mode, links, owner, group, size, date, name), so people and scripts can read it;
    // -h gives 4.0K / 41M. What can't be written here shows no w; folders and .sh files show x.
    internal string FmtLs(FileSystemInfo e, bool human)
    {
        var fi = e as FileInfo; bool dir = e is DirectoryInfo, ro = (e.Attributes & FileAttributes.ReadOnly) != 0 || !InWritable(e.FullName), x = dir || IsScript(e.Name);
        string w = ro ? "-" : "w", xs = x ? "x" : "-";
        string mode = (dir ? "d" : "-") + "r" + w + xs + "r-" + xs + "r-" + xs;
        long len = fi == null ? 4096 : fi.Length;
        return mode + " 1 " + ShUser + " " + ShUser + " " + (human ? LsHuman(len).PadLeft(5) : len.ToString(CultureInfo.InvariantCulture).PadLeft(10)) + " " + LsWhen(e.LastWriteTime, DateTime.Now) + " " + e.Name;
    }
    // GNU's -h: under 1024 as is; then K, M, G, T with one decimal below 10 (4.0K), whole above (41M), always rounded up
    internal static string LsHuman(long n)
    {
        if (n < 1024) return n.ToString(CultureInfo.InvariantCulture);
        double v = n; string u = "KMGTPE"; int i = -1;
        do { v /= 1024; i++; } while (v >= 1024 && i < u.Length - 1);
        if (v < 10) { double r = Math.Ceiling(v * 10) / 10; if (r >= 10) return "10" + u[i]; return r.ToString("0.0", CultureInfo.InvariantCulture) + u[i]; }
        double rw = Math.Ceiling(v); if (rw >= 1024 && i < u.Length - 1) return "1.0" + u[i + 1];
        return rw.ToString("0", CultureInfo.InvariantCulture) + u[i];
    }
    // GNU's date column: "Dec 17 12:30" within six months, "Dec 17  2025" further back or in the future
    internal static string LsWhen(DateTime t, DateTime now)
    {
        string md = t.ToString("MMM", CultureInfo.InvariantCulture) + " " + t.Day.ToString(CultureInfo.InvariantCulture).PadLeft(2);
        double days = (now - t).TotalDays;
        return md + " " + (days >= 0 && days < 182 ? t.ToString("HH:mm", CultureInfo.InvariantCulture) : " " + t.Year.ToString(CultureInfo.InvariantCulture));
    }
    // hunters11 shell M-1: the link itself (a symbolic link or a junction), whether its target exists or not. Other reparse
    // points aren't links: a OneDrive or other cloud file is one, and Downloads under OneDrive stays writable. A name that
    // isn't there yet is no link; anything that can't be read counts as one (fails closed)
    static bool LinkAt(string path)
    {
        try { return LinkOf(path); }
        catch (FileNotFoundException) { return false; } catch (DirectoryNotFoundException) { return false; }
        catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; return true; }
    }
    // as LinkAt, but a name that isn't there counts as a link too (the walks skip it)
    static bool IsLink(string path) { try { return LinkOf(path); } catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; return true; } }
    static bool LinkOf(string path)
    {
        var a = File.GetAttributes(path);
        if ((a & FileAttributes.ReparsePoint) == 0) return false;
        FileSystemInfo fi = (a & FileAttributes.Directory) != 0 ? new DirectoryInfo(path) : new FileInfo(path);
        return fi.LinkTarget != null;
    }
    int Tree(string p, ShCtx c)
    {
        string real = Real(Abs(p)); if (real == null || !Directory.Exists(real)) { Err(c, "tree: " + p + ": not a folder on a disk"); return 1; }
        int n = 0; Action<string, string, int> walk = null;
        walk = (dir, pre, depth) =>
        {
            if (depth > 3) { treeDeep = true; return; } if (n > 400 || c.Job.Cancel) return; string[] ents; try { ents = Directory.GetFileSystemEntries(dir).Where(z => !Path.GetFileName(z).StartsWith(".", StringComparison.Ordinal)).OrderBy(z => !Directory.Exists(z)).ThenBy(z => z, StringComparer.OrdinalIgnoreCase).ToArray(); } catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; return; }
            for (int i = 0; i < ents.Length && n <= 400; i++) { bool last = i == ents.Length - 1, d = Directory.Exists(ents[i]); n++; O(c, pre + (last ? "└── " : "├── "), ShDim); OL(c, Path.GetFileName(ents[i]) + (d ? "/" : ""), d ? ShBlue : ShFg); if (d && !IsLink(ents[i])) walk(ents[i], pre + (last ? "    " : "│   "), depth + 1); }
        };
        OL(c, Abs(p), ShBlue); treeDeep = false; walk(real, "", 1); if (n > 400) OL(c, "... (stopped at 400)", ShDim); if (treeDeep) OL(c, "... (3 levels shown - deeper folders aren't listed; use find for all of it)", ShDim); return 0;   /* hunters11 shell L-3 */
    }
    [ThreadStatic] static bool treeDeep;
    internal static long ShReadCap = 20L * 1048576;   /* commands that need a file whole (sort, tac, cat of a small file...); the self-test lowers it */
    string ReadAll(string f, ShCtx c)
    {
        if (f == "-") return NoInput(c) ? null : c.Stdin;
        string av = Abs(f);
        { var vn = VirtualNote(av, c, out bool vf); if (vf) return null; if (vn != null) return vn; }
        string r = Real(av); if (r == null || !File.Exists(r)) { Err(c, f + ": " + (r != null && Directory.Exists(r) ? "is a folder" : "no such file" + Near(f))); return null; }
        var fi = new FileInfo(r); if (fi.Length > ShReadCap) { Err(c, f + ": over " + (ShReadCap >> 20) + " MB (" + (fi.Length / 1048576) + " MB) - this command needs the file whole. cat, grep, head, tail, wc, sed, awk, cut, uniq, nl and rev read files of any size; for the rest, narrow it first (grep x " + f + " | sort)"); return null; }
        try { return File.ReadAllText(r); } catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; Err(c, f + ": " + e.Message); return null; }
    }
    // a file's lines one at a time, any size (#26) - head, tail, grep and wc use it; - is the pipe
    IEnumerable<string> StreamLines(string f, ShCtx c)
    {
        if (f == "-") return NoInput(c) ? null : SplitLines(c.Stdin);
        string av = Abs(f);
        { var vn = VirtualNote(av, c, out bool vf); if (vf) return null; if (vn != null) return SplitLines(vn); }
        string r = Real(av); if (r == null || !File.Exists(r)) { Err(c, f + ": " + (r != null && Directory.Exists(r) ? "is a folder" : "no such file" + Near(f))); return null; }
        return FileLines(r, c);
    }
    // RG-6: a line longer than 16 MB is cut - and said so once, never silently
    IEnumerable<string> FileLines(string path, ShCtx c)
    {
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var rd = new StreamReader(fs, Encoding.UTF8, true))
        {
            var sb = new StringBuilder(); int ch, n = 0; bool cut = false;
            while ((ch = rd.Read()) >= 0)
            {
                if (sb.Length >= 16 << 20 && ch != '\r' && ch != '\n') { if (!cut) { cut = true; Err(c, Path.GetFileName(path) + ": a line over 16 MB - the rest of that line is left out"); } continue; }
                if (ch == '\r') { if (rd.Peek() == '\n') rd.Read(); yield return sb.ToString(); sb.Clear(); if ((++n & 4095) == 0 && c.Job.Cancel) yield break; continue; }
                if (ch == '\n') { yield return sb.ToString(); sb.Clear(); if ((++n & 4095) == 0 && c.Job.Cancel) yield break; continue; }
                sb.Append((char)ch);
            }
            if (sb.Length > 0) yield return sb.ToString();
        }
    }
    // \r\n, \n and a lone \r all end a line (#69)
    static List<string> SplitLines(string t)
    {
        if (string.IsNullOrEmpty(t)) return new List<string>();
        var l = t.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        if (l.Count > 0 && l[l.Count - 1] == "") l.RemoveAt(l.Count - 1);
        return l;
    }
    // hunters11 L-14: a text tool typed bare (no file, nothing piped in) says so - this shell has no way to type input to it,
    // and an empty answer or "0 0 0" would look like a real result
    bool NoInput(ShCtx c)
    {
        if (c.In != null) return false;
        Err(c, "nothing to read - give a file name, or pipe text in (echo hello | sort, cat notes.txt | wc -l)");
        return true;
    }
    // 17 Dec (a 41 MB modem log): the files' lines one at a time, any size - for commands that work line by line (cat, sed,
    // cut, uniq, nl, rev). Every file is checked before the first line, so a missing one stops it with nothing written.
    IEnumerable<string> InStream(List<string> files, ShCtx c)
    {
        if (files.Count == 0) return NoInput(c) ? null : SplitLines(c.Stdin);
        var parts = new List<IEnumerable<string>>();
        foreach (var f in files) { var s = StreamLines(f, c); if (s == null) return null; parts.Add(s); }
        return parts.SelectMany(z => z);
    }
    List<string> InLines(List<string> files, ShCtx c)
    {
        if (files.Count == 0) return NoInput(c) ? null : SplitLines(c.Stdin);
        var l = new List<string>(); foreach (var f in files) { var t = ReadAll(f, c); if (t == null) return null; l.AddRange(SplitLines(t)); } return l;
    }
    int Cat(List<string> args, ShCtx c)
    {
        var files = Files(args); bool num = Flags(args).Contains('n');
        if (files.Count == 0) files.Add("-");   /* #33: no file, or -, is the pipe */
        int ex = 0, n = 0;
        foreach (var f in files)
        {
            string big = BigFile(f);
            if (big != null)   /* 17 Dec: over the whole-file cap, cat reads it line by line */
            {
                if (Binary(big)) { Err(c, "cat: " + f + ": a binary file - sha256sum, base64 or the hashf tool can read it"); ex = 1; continue; }
                foreach (var ln in FileLines(big, c)) OL(c, num ? (++n).ToString(CultureInfo.InvariantCulture).PadLeft(6) + "  " + ln : ln);
                continue;
            }
            var t = ReadAll(f, c); if (t == null) { ex = 1; continue; }
            if (f != "-" && t.Take(8000).Count(ch => ch == '\0') > 2) { Err(c, "cat: " + f + ": a binary file - sha256sum, base64 or the hashf tool can read it"); ex = 1; continue; }
            if (num) { foreach (var ln in SplitLines(t)) OL(c, (++n).ToString(CultureInfo.InvariantCulture).PadLeft(6) + "  " + ln); }
            else { O(c, t, ShFg); if (t.Length > 0 && !t.EndsWith("\n", StringComparison.Ordinal) && c.Out.Screen) O(c, "\n", ShFg); }
        }
        return ex;
    }
    // a real file over the whole-file cap (its path on the disk), or null
    string BigFile(string f)
    {
        if (f == "-") return null; string av = Abs(f);
        string r = Real(av); return r != null && File.Exists(r) && new FileInfo(r).Length > ShReadCap ? r : null;
    }
    static bool Binary(string path)
    {
        try { using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { var b = new byte[8000]; int n = fs.Read(b, 0, b.Length), z = 0; for (int i = 0; i < n; i++) if (b[i] == 0) z++; return z > 2; } }
        catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; return false; }
    }
    int HeadTail(bool head, List<string> args, ShCtx c)
    {
        int n = 10; bool fromStart = false; var files = new List<string>(); long bytesN = long.MinValue; bool bytesFromStart = false;
        for (int k = 0; k < args.Count; k++)
        {
            string a = args[k]; string v = null;
            if (a == "-n" && k + 1 < args.Count) v = args[++k]; else if (a.StartsWith("-n", StringComparison.Ordinal) && a.Length > 2) v = a.Substring(2); else if (Regex.IsMatch(a, @"^-\d+$")) v = a.Substring(1);
            if (v != null) { if (v.StartsWith("+", StringComparison.Ordinal)) { fromStart = true; v = v.Substring(1); } if (!int.TryParse(v, out n)) { Err(c, (head ? "head" : "tail") + ": " + v + ": not a number"); return 1; } if (n == int.MinValue) n++; continue; }   /* QA 29 Nov: -2147483648 can't be negated */
            if ((a == "-c" && k + 1 < args.Count) || (a.StartsWith("-c", StringComparison.Ordinal) && a.Length > 2))   /* round 6 D2-14: bytes */
            {
                string cv = a == "-c" ? args[++k] : a.Substring(2); bool fromS = cv.StartsWith("+", StringComparison.Ordinal); long nb;
                if (!long.TryParse(cv.TrimStart('+'), NumberStyles.Integer, CultureInfo.InvariantCulture, out nb)) { Err(c, (head ? "head" : "tail") + ": " + cv + ": not a number of bytes"); return 1; }
                if (nb == long.MinValue) nb++; bytesN = nb; bytesFromStart = fromS; continue;
            }
            if (a == "-f") { Err(c, "tail -f: use  watch -n 2 tail " + string.Join(" ", args.Where(z => z != "-f")) + "  here"); return 1; }
            files.Add(a);
        }
        if (files.Count == 0) files.Add("-");
        int ex = 0;
        if (bytesN != long.MinValue)
        {
            foreach (var f in files)
            {
                if (files.Count > 1) { if (f != files[0]) OL(c, ""); OL(c, "==> " + f + " <==", ShBlue); }
                string t = ReadAll(f, c); if (t == null) { ex = 1; continue; }
                var by = Encoding.UTF8.GetBytes(t); long n2 = bytesN;
                byte[] part = head ? (n2 >= 0 ? by.Take((int)Math.Min(by.Length, n2)).ToArray() : by.Take((int)Math.Max(0, by.Length + n2)).ToArray())
                                  : bytesFromStart ? by.Skip((int)Math.Min(by.Length, Math.Max(0, n2 - 1))).ToArray() : by.Skip((int)Math.Max(0, by.Length - Math.Abs(n2))).ToArray();
                O(c, Encoding.UTF8.GetString(part).Replace("\r", ""), ShFg);
            }
            return ex;
        }
        foreach (var f in files)
        {
            if (files.Count > 1) { if (f != files[0]) OL(c, ""); OL(c, "==> " + f + " <==", ShBlue); }   /* 19 Dec: a blank line between files, as GNU head/tail */
            var ls = StreamLines(f, c); if (ls == null) { ex = 1; continue; }
            // hunt-5: head -n -5 = all but the last 5 (GNU); tail -n -5 = the last 5
            if (head && n < 0) { var q0 = new Queue<string>(); foreach (var x in ls) { q0.Enqueue(x); if (q0.Count > -n) OL(c, q0.Dequeue()); } }
            else if (head) foreach (var x in ls.Take(n)) OL(c, x);
            else if (fromStart) foreach (var x in ls.Skip(Math.Max(0, n - 1))) OL(c, x);
            else { int keep = Math.Abs(n); var q = new Queue<string>(); foreach (var x in ls) { q.Enqueue(x); if (q.Count > keep) q.Dequeue(); } foreach (var x in q) OL(c, x); }
        }
        return ex;
    }
    // GNU's basic regular expressions (grep and sed by default): \| \+ \? \( \) \{ \} are the operators, | + ? ( ) { } plain
    // characters - so 'loss\|average' and '[0-9]\+' do what they do on Linux (#27). -E switches to extended.
    static string BreToNet(string p)
    {
        var sb = new StringBuilder(); bool inSet = false;
        for (int i = 0; i < p.Length; i++)
        {
            char ch = p[i];
            if (inSet) { sb.Append(ch); if (ch == ']' && sb.Length > 1 && sb[sb.Length - 2] != '[' && !(sb.Length > 2 && sb[sb.Length - 2] == '^' && sb[sb.Length - 3] == '[')) inSet = false; continue; }
            if (ch == '[') { inSet = true; sb.Append(ch); if (i + 1 < p.Length && p[i + 1] == '^') { sb.Append('^'); i++; } if (i + 1 < p.Length && p[i + 1] == ']') { sb.Append("\\]"); i++; } continue; }
            if (ch == '\\' && i + 1 < p.Length) { char n = p[++i]; if ("|+?(){}".IndexOf(n) >= 0) sb.Append(n); else sb.Append('\\').Append(n); continue; }
            if ("|+?(){}".IndexOf(ch) >= 0) { sb.Append('\\').Append(ch); continue; }
            sb.Append(ch);
        }
        return sb.ToString();
    }
    // 19 Dec: POSIX classes inside brackets ([[:digit:]], [[:space:]]...) - .NET doesn't know them and read them as letters
    internal static string Posix(string p)
    {
        if (p.IndexOf("[:", StringComparison.Ordinal) < 0) return p;
        return p.Replace("[:digit:]", "0-9").Replace("[:alpha:]", "A-Za-z").Replace("[:alnum:]", "A-Za-z0-9").Replace("[:upper:]", "A-Z").Replace("[:lower:]", "a-z")
                .Replace("[:space:]", @"\s").Replace("[:blank:]", @" \t").Replace("[:punct:]", @"!-/:-@\[-`{-~").Replace("[:xdigit:]", "0-9A-Fa-f").Replace("[:word:]", @"\w");
    }
    internal static string DirName(string a)
    {
        string t = a.TrimEnd('/'); if (t == "") return a.StartsWith("/", StringComparison.Ordinal) ? "/" : ".";
        int i = t.LastIndexOf('/'); if (i < 0) return "."; t = t.Substring(0, i).TrimEnd('/'); return t == "" ? "/" : t;
    }
    static Regex ShRegex(string pat, bool ere, bool fixedStr, bool ic, bool word)
    {
        string p = fixedStr ? Regex.Escape(pat) : Posix(ere ? pat : BreToNet(pat));
        if (word) p = @"(?<![\w])(?:" + p + @")(?![\w])";
        return new Regex(p, (ic ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    }
    int Grep(List<string> args, ShCtx c)
    {
        bool ic = false, inv = false, num = false, count = false, ere = false, fx = false, word = false, only = false, quiet = false, list = false, names = false, noNames = false, recurse = false;
        // -A -B -C lines around a match, -m a match limit, -x the whole line, -P Perl patterns, -L files without one
        bool whole = false, perl = false, listNot = false; int before = 0, after = 0, maxCount = -1;
        string pat = null; var files = new List<string>(); bool opts = true; var incl = new List<string>(); var excl = new List<string>(); var epats = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            if (opts && a == "--") { opts = false; continue; }
            if (opts && a == "-e" && i + 1 < args.Count) { pat = args[++i]; epats.Add(pat); continue; }   /* Hunt3: every -e counts (grep -e a -e b), not only the last */
            // hunt-5: long options read, and an option grep here doesn't know is an error - never quietly turned into other flags
            if (opts && a.StartsWith("--", StringComparison.Ordinal) && a.Length > 2)
            {
                string ln = a.Substring(2), lv = null; int eq = ln.IndexOf('='); if (eq >= 0) { lv = ln.Substring(eq + 1); ln = ln.Substring(0, eq); }
                switch (ln)
                {
                    case "ignore-case": ic = true; continue; case "invert-match": inv = true; continue; case "line-number": num = true; continue; case "count": count = true; continue;
                    case "extended-regexp": ere = true; continue; case "fixed-strings": fx = true; continue; case "word-regexp": word = true; continue; case "only-matching": only = true; continue;
                    case "quiet": case "silent": quiet = true; continue; case "files-with-matches": list = true; continue; case "recursive": recurse = true; continue;
                    case "with-filename": names = true; continue; case "no-filename": noNames = true; continue; case "color": case "colour": continue;
                    case "line-regexp": whole = true; continue; case "perl-regexp": perl = true; continue; case "files-without-match": listNot = true; continue;
                    case "after-context": case "before-context": case "context": case "max-count":
                        {
                            if (lv == null) { if (i + 1 >= args.Count) { Err(c, "grep: --" + ln + " needs a number"); return 2; } lv = args[++i]; }
                            int nv0; if (!int.TryParse(lv, NumberStyles.None, CultureInfo.InvariantCulture, out nv0)) { Err(c, "grep: --" + ln + "=" + lv + ": a number"); return 2; }
                            if (ln == "after-context") after = nv0; else if (ln == "before-context") before = nv0; else if (ln == "context") after = before = nv0; else maxCount = nv0; continue;
                        }
                    case "regexp": if (lv == null) { if (i + 1 >= args.Count) { Err(c, "grep: --regexp needs a pattern"); return 2; } lv = args[++i]; } pat = lv; epats.Add(lv); continue;
                    case "include": case "exclude": if (lv == null) { if (i + 1 >= args.Count) { Err(c, "grep: --" + ln + " needs a pattern like *.txt"); return 2; } lv = args[++i]; } (ln == "include" ? incl : excl).Add(lv); continue;
                }
                Err(c, "grep: " + a + ": not an option grep here knows (-i -v -n -c -E -F -P -w -x -o -l -L -q -r -H -h -A -B -C -m, --include=, --exclude=)"); return 2;
            }
            var cm = opts ? Regex.Match(a, @"^-([ABCm])(\d*)$") : Match.Empty;
            if (cm.Success)
            {
                string v = cm.Groups[2].Value; if (v == "") { if (i + 1 >= args.Count) { Err(c, "grep: -" + cm.Groups[1].Value + " needs a number"); return 2; } v = args[++i]; }
                int nv; if (!int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out nv)) { Err(c, "grep: -" + cm.Groups[1].Value + " " + v + ": a number"); return 2; }
                switch (cm.Groups[1].Value) { case "A": after = nv; break; case "B": before = nv; break; case "C": after = before = nv; break; default: maxCount = nv; break; }
                continue;
            }
            { var dm = opts ? Regex.Match(a, @"^-([a-zA-Z]*)(\d+)$") : Match.Empty; int dn; if (dm.Success && int.TryParse(dm.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out dn)) { after = before = dn; if (dm.Groups[1].Value == "") continue; a = "-" + dm.Groups[1].Value; } }   /* Hunt3: -NUM is -C NUM (GNU): grep -2 err log searched for "-2" in files "err" and "log" */
            if (opts && a.StartsWith("-", StringComparison.Ordinal) && a.Length > 1) { foreach (char f in a.Substring(1)) switch (f) { case 'i': ic = true; break; case 'v': inv = true; break; case 'n': num = true; break; case 'c': count = true; break; case 'E': ere = true; break; case 'F': fx = true; break; case 'w': word = true; break; case 'o': only = true; break; case 'q': quiet = true; break; case 'l': list = true; break; case 'H': names = true; break; case 'h': noNames = true; break; case 'r': case 'R': recurse = true; break; case 's': break; case 'x': whole = true; break; case 'P': perl = true; break; case 'L': listNot = true; break; default: Err(c, "grep: -" + f + ": not an option grep here knows (-i -v -n -c -E -F -P -w -x -o -l -L -q -r -H -h -A -B -C -m)"); return 2; } continue; }
            if (pat == null) pat = a; else files.Add(a);
        }
        if (pat == null) { Err(c, "usage: grep [-i -v -n -c -E -F -w -o -l -q -r] pattern [file...]"); return 2; }
        Regex rx;
        try
        {
            Func<string, Regex> mk = p0 => perl ? new Regex(word ? @"(?<![\w])(?:" + p0 + @")(?![\w])" : p0, (ic ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)) : ShRegex(p0, ere, fx, ic, word);   /* -P: .NET's own patterns are Perl's (\d \w \s, lookarounds, lazy) */
            rx = mk(pat);
            if (epats.Count > 1) rx = new Regex(string.Join("|", epats.Select(z => "(?:" + mk(z) + ")")), rx.Options, TimeSpan.FromSeconds(2));   /* Hunt3: grep -e a -e b matches either */
            if (whole) rx = new Regex("^(?:" + rx + ")$", rx.Options, TimeSpan.FromSeconds(2));
        } catch (ArgumentException e) { Err(c, "grep: " + pat + ": not a pattern (" + e.Message.Split('-').Last().Trim() + ")"); return 2; }
        // #47 (28 Nov): -r walks folder by folder - a folder it can't read is named and skipped (its siblings are still
        // searched), and reaching the file limit says so, so a "no match" is never shown as a complete search when it wasn't
        var skipped = new List<string>(); bool capped = false; const int Cap = 20000;
        // 19 Dec (612c8f4b): --include/--exclude are applied while walking, so the 20,000 limit counts only files grep will read
        Func<string, bool> wanted = nm => (incl.Count == 0 || incl.Any(gp => Regex.IsMatch(nm, "^" + GlobRx(gp) + "$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))) && !excl.Any(gp => Regex.IsMatch(nm, "^" + GlobRx(gp) + "$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)));
        if (recurse)
        {
            var more = new List<string>();
            foreach (var f in files.DefaultIfEmpty("."))
            {
                string r = Real(Abs(f)); if (r == null || !Directory.Exists(r)) { more.Add(f); continue; }
                string root = r.TrimEnd(Path.DirectorySeparatorChar), shown = f.TrimEnd('/');
                var todo = new Stack<string>(); todo.Push(root);
                while (todo.Count > 0 && !capped)
                {
                    if (c.Job != null && c.Job.Cancel) throw new ShCancel();
                    string d = todo.Pop(); string rel = d.Length > root.Length ? d.Substring(root.Length + 1).Replace(Path.DirectorySeparatorChar, '/') + "/" : "";
                    string[] fs, ds;
                    try { fs = Directory.GetFiles(d); ds = Directory.GetDirectories(d); }
                    catch (UnauthorizedAccessException) { skipped.Add(shown + "/" + rel.TrimEnd('/')); continue; }
                    catch (IOException) { skipped.Add(shown + "/" + rel.TrimEnd('/')); continue; }
                    catch (System.Security.SecurityException) { skipped.Add(shown + "/" + rel.TrimEnd('/')); continue; }
                    Array.Sort(fs, StringComparer.OrdinalIgnoreCase); Array.Sort(ds, StringComparer.OrdinalIgnoreCase);
                    foreach (var x in fs) { string nm = Path.GetFileName(x); if (!wanted(nm)) continue; if (more.Count >= Cap) { capped = true; break; } more.Add(shown + "/" + rel + nm); }
                    for (int k = ds.Length - 1; k >= 0; k--)
                    {
                        if (!IsLink(ds[k])) todo.Push(ds[k]);   /* links and junctions aren't followed (no loops); a cloud folder is */
                    }
                }
            }
            files = more;
        }
        Action tell = () =>
        {
            foreach (var s in skipped.Take(5)) Err(c, "grep: " + s + ": can't read this folder - skipped");
            if (skipped.Count > 5) Err(c, "grep: " + (skipped.Count - 5) + " more folders couldn't be read - skipped");
            if (capped) Err(c, "grep: stopped after " + Cap.ToString("N0") + " files - the search isn't complete (narrow it: a smaller folder, or --include=*.txt)");
        };
        if ((incl.Count > 0 || excl.Count > 0) && files.Count > 0) { Func<string, List<string>, bool> any = (f, gl) => { string nm = f.Substring(f.LastIndexOf('/') + 1); return gl.Any(g => Regex.IsMatch(nm, "^" + GlobRx(g) + "$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))); };   /* QA 29 Nov: a timeout, as every glob */ files = files.Where(f => (incl.Count == 0 || any(f, incl)) && !any(f, excl)).ToList(); if (files.Count == 0) { tell(); return skipped.Count > 0 || capped ? 2 : 1; } }   /* --include / --exclude: by file name */
        if (files.Count == 0) { if (recurse) { tell(); return skipped.Count > 0 || capped ? 2 : 1; } files.Add("-"); }
        bool prefix = !noNames && (names || recurse || files.Count > 1);   /* #62: which file matched (always with -r, as GNU grep) */
        int hits = 0, ex = 1;
        foreach (var f in files)
        {
            var ls = StreamLines(f, c); if (ls == null) { ex = 2; continue; }
            int i = 0, here = 0, afterLeft = 0, lastOut = 0; var back = new Queue<KeyValuePair<int, string>>(); bool ctx = before > 0 || after > 0, shows = !count && !list && !listNot;
            Func<int, string, string> side = (n, t) => (prefix ? f + "-" : "") + (num ? n + "-" : "") + t;   /* a context line: '-' where a match has ':' (GNU) */
            try
            {
                foreach (var x in ls)
                {
                    i++;
                    bool m = rx.IsMatch(x) != inv;
                    if (!m)
                    {
                        if (afterLeft > 0 && shows) { OL(c, side(i, x)); lastOut = i; afterLeft--; }
                        else if (before > 0) { back.Enqueue(new KeyValuePair<int, string>(i, x)); if (back.Count > before) back.Dequeue(); }
                        if (maxCount >= 0 && here >= maxCount && afterLeft == 0) break;
                        continue;
                    }
                    if (maxCount >= 0 && here >= maxCount) break;
                    here++; hits++; if (quiet) return 0; if (list || listNot) break; if (count) continue;
                    if (ctx) { int first = back.Count > 0 ? back.Peek().Key : i; if (lastOut > 0 && first > lastOut + 1) OL(c, "--"); foreach (var b in back) OL(c, side(b.Key, b.Value)); back.Clear(); }
                    string pre = (prefix ? f + ":" : "") + (num ? i + ":" : "");
                    if (only && !inv) { foreach (Match mm in rx.Matches(x)) if (mm.Length > 0) OL(c, pre + mm.Value); } else if (!inv) GrepOut(c, pre, x, rx); else OL(c, pre + x);   /* Hunt3: -o never prints an empty match (grep -o 'x*') */
                    lastOut = i; afterLeft = after;
                }
            }
            catch (RegexMatchTimeoutException) { Err(c, "grep: the pattern took too long on " + f + " - stopped"); return 2; }
            if (list && here > 0) OL(c, f);
            if (listNot && here == 0) OL(c, f);
            if (count) OL(c, (prefix ? f + ":" : "") + here);
        }
        tell(); if (skipped.Count > 0 || capped) ex = 2;   /* #47: an incomplete search is never a clean "no match" */
        return ex == 2 ? 2 : hits > 0 ? 0 : ex;   /* round 6 D2-12: an error is exit 2 even when something matched (GNU) */
    }
    int CpMv(bool move, List<string> args, ShCtx c)
    {
        bool rec = Flags(args).IndexOfAny(new[] { 'r', 'R', 'a' }) >= 0, noClobber = Flags(args).Contains('n'); var p = Files(args);
        if (p.Count < 2) { Err(c, "usage: " + (move ? "mv" : "cp [-r]") + " source... target"); return 1; }
        string dst = Real(Abs(p[p.Count - 1])); if (dst == null) { Err(c, "can't write to " + p[p.Count - 1] + " - only folders on a disk"); return 1; } if (!Writable(dst, p[p.Count - 1], move ? "mv" : "cp", c)) return 1;
        if (p.Count > 2 && !Directory.Exists(dst)) { Err(c, (move ? "mv" : "cp") + ": " + p[p.Count - 1] + " isn't a folder (several sources need one)"); return 1; }
        int ex = 0;
        foreach (var s in p.Take(p.Count - 1))
        {
            string src = Real(Abs(s)); if (src == null || (!File.Exists(src) && !Directory.Exists(src))) { Err(c, s + ": no such file"); ex = 1; continue; } if (move && !Writable(src, s, "mv", c)) { ex = 1; continue; }   /* mv takes the file away from where it was */
            if (move && IsTop(src)) { Err(c, "mv: won't move " + s + " - a top folder"); ex = 1; continue; }
            string to = Directory.Exists(dst) ? Path.Combine(dst, Path.GetFileName(Fix(src.TrimEnd(Path.DirectorySeparatorChar)))) : dst;
            if (!InWritable(to)) { Err(c, (move ? "mv: " : "cp: ") + p[p.Count - 1] + "/" + Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar)) + ReadOnlyNote); ex = 1; continue; }   /* hunters11 shell M-2: the real target, not only the folder */
            if (string.Equals(Path.GetFullPath(src).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(to).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) { Err(c, s + " and " + p[p.Count - 1] + " are the same file"); ex = 1; continue; }
            if (noClobber && (File.Exists(to) || Directory.Exists(to))) continue;
            bool sameVol = string.Equals(Path.GetPathRoot(Path.GetFullPath(src)), Path.GetPathRoot(Path.GetFullPath(to)), StringComparison.OrdinalIgnoreCase);
            if (File.Exists(src))
            {
                if (!move) { File.Copy(src, to, true); continue; }
                // #19: the existing file is replaced only once the new one is in place - never deleted first
                // QA 29 Nov: the part file is a name of its own - checked like any other, so a link planted under it can't carry the copy out of /data
                if (!sameVol) { string tmp = to + ".vxpart"; if (!InWritable(tmp)) { Err(c, "mv: " + p[p.Count - 1] + "/" + Path.GetFileName(tmp) + ReadOnlyNote); ex = 1; continue; } File.Copy(src, tmp, true); if (File.Exists(to)) File.Replace(tmp, to, null); else File.Move(tmp, to); File.Delete(src); }
                else if (File.Exists(to)) File.Replace(src, to, null); else File.Move(src, to);
                continue;
            }
            // a folder: never into itself (#88)
            string full = Path.GetFullPath(src).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(to).TrimEnd(Path.DirectorySeparatorChar).StartsWith(full, StringComparison.OrdinalIgnoreCase) || (Path.GetFullPath(to).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).StartsWith(full, StringComparison.OrdinalIgnoreCase)) { Err(c, (move ? "mv" : "cp") + ": " + s + " can't go inside itself"); ex = 1; continue; }
            if (!move && !rec) { Err(c, "cp: " + s + " is a folder - use cp -r"); ex = 1; continue; }
            if (move && sameVol && !Directory.Exists(to)) { Directory.Move(src, to); continue; }
            if (move && Directory.Exists(to)) { Err(c, "mv: " + p[p.Count - 1] + "/" + Path.GetFileName(src) + " already exists"); ex = 1; continue; }
            /* VeraXfer never deletes a folder recursively (SecurityTests.No_recursive_delete_exists_anywhere): a folder moves
               only within one disk, where it is renamed, not copied and deleted */
            if (move) { Err(c, "mv: " + s + " is a folder on another disk - VeraXfer doesn't delete folders with things in them; cp -r it instead"); ex = 1; continue; }
            c.SkippedLinks = 0; try { CopyDir(src, to, c); } catch (UnauthorizedAccessException ue) { Err(c, (move ? "mv: " : "cp: ") + ue.Message); ex = 1; continue; }
            if (c.SkippedLinks > 0) Err(c, (move ? "mv: " : "cp: ") + s + ": skipped " + c.SkippedLinks + " link" + (c.SkippedLinks == 1 ? "" : "s") + " - links are not followed");
            if (c.Job.Cancel) return 130;
            if (move && HasLinkInside(src)) { Err(c, "mv: " + s + " has a link (junction or symlink) inside - copied, but the original is kept"); ex = 1; continue; }
        }
        return ex;
    }
    void CopyDir(string a, string b, ShCtx c)
    {
        if (!InWritable(b)) throw new UnauthorizedAccessException(ShName(b) + ReadOnlyNote);   /* hunters11 shell M-2 */
        Directory.CreateDirectory(b);
        foreach (var f in Directory.GetFiles(a)) { if (c.Job.Cancel) return; if (IsLink(f)) { c.SkippedLinks++; continue; } string t = Path.Combine(b, Path.GetFileName(f)); if (!InWritable(t)) throw new UnauthorizedAccessException(ShName(t) + ReadOnlyNote); File.Copy(f, t, true); }
        foreach (var d in Directory.GetDirectories(a)) { if (IsLink(d)) { c.SkippedLinks++; continue; } CopyDir(d, Path.Combine(b, Path.GetFileName(d)), c); }   /* hunters14 SHELL-L1: counted, and said at the end */
    }
    int Rm(List<string> args, ShCtx c)
    {
        string fl = Flags(args); bool rec = fl.IndexOfAny(new[] { 'r', 'R' }) >= 0, force = fl.Contains('f');
        var p = Files(args); if (p.Count == 0) { Err(c, "usage: rm [-r] [-f] file..."); return 1; }
        bool bad = false;
        foreach (var s in p)
        {
            string v = Abs(s), r = Real(v); if (r == null) { Err(c, "rm: " + s + ": not on a disk"); return 1; }
            /* hunters11 shell L-19: removing a link inside /data removes only the link - what it points to is never touched */
            string rp = Path.GetDirectoryName(r.TrimEnd(Path.DirectorySeparatorChar));
            if (LinkAt(r) && rp != null && InWritable(rp))
            {
                if (!force && (c.Job.Bg || c.Script)) { Err(c, "rm: " + s + " - add -f in a script (it can't ask you)"); return 1; }
                if (!force && !(ShAsk("remove the link " + s + " (only the link)? [y/N] ", false, c) ?? "").Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase)) continue;
                if ((File.GetAttributes(r) & FileAttributes.Directory) != 0) Directory.Delete(r, false); else File.Delete(r);
                continue;
            }
            if (!Writable(r, s, "rm", c)) { bad = true; continue; }   /* hunters17 shell L4: the other files still go, as GNU rm */
            if (v.Count(ch => ch == '/') <= 1 || IsTop(r)) { Err(c, "rm: won't remove " + s + " - a top folder or a whole drive"); return 1; }
            bool dir = Directory.Exists(r); if (!dir && !File.Exists(r)) { if (!force) { Err(c, "rm: " + s + ": no such file"); bad = true; } continue; }   /* hunt-5: a missing file is exit 1 (rm -f stays quiet and 0) */
            if (dir && !rec) { Err(c, "rm: " + s + " is a folder - rm -r"); return 1; }
            /* VeraXfer never deletes a folder recursively (SecurityTests.No_recursive_delete_exists_anywhere): rm -r removes
               an empty folder; one with things in it is refused, so a slip of the tab key can't empty a download folder */
            if (dir && Directory.EnumerateFileSystemEntries(r).Any()) { Err(c, "rm: " + s + " isn't empty - VeraXfer's Terminal doesn't delete folders with things in them; remove the files first (rm " + s + "/*), then the folder"); return 1; }
            if (!force) { if (c.Job.Bg || c.Script) { Err(c, "rm: " + s + " - add -f in a script (it can't ask you)"); return 1; } string ans = ShAsk("remove " + (dir ? "the folder " : "") + s + (dir ? " and everything in it" : "") + "? [y/N] ", false, c); if (ans == null || !ans.Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase)) { OL(c, "kept", ShDim); continue; } }
            if (dir && HasLinkInside(r)) { Err(c, "rm: " + s + " has a link (junction or symlink) inside - remove that link in File Explorer first, so nothing it points to is touched"); return 1; }
            if (dir) Directory.Delete(r, false); else File.Delete(r);
        }
        return bad ? 1 : 0;
    }
    int Find(List<string> args, ShCtx c)
    {
        // the start is what comes before the first option (find -name x looked in a folder
        // called x); -exec cmd {} \; (once per match) and -exec cmd {} + (once for all) run through this shell, each in its own copy;
        // -size [+-]N[ckMG], -mtime / -mmin [+-]N, -empty and -path. No -delete: find never removes things here.
        args = new List<string>(args);
        List<string> exec = null; bool execAll = false;
        int ei = args.IndexOf("-exec");
        if (ei >= 0)
        {
            int end = ei + 1; while (end < args.Count && args[end] != ";" && args[end] != "\\;" && args[end] != "+") end++;
            if (end >= args.Count || end == ei + 1) { Err(c, "find: -exec needs a command ending in \\; or +  (e.g. find . -name '*.log' -exec wc -l {} \\;)"); return 1; }
            exec = args.GetRange(ei + 1, end - ei - 1); execAll = args[end] == "+"; args.RemoveRange(ei, end - ei + 1);
            // QA 29 Nov: with + the names go in as words of their own, so {} inside a word (backup-{}) can't take them - GNU says so too
            if (execAll && exec.Any(w => w != "{}" && w.Contains("{}"))) { Err(c, "find: with -exec ... +, {} must be a word of its own - use \\; to run once per file (find . -name '*.log' -exec cp {} backup-{} \\;)"); return 1; }
        }
        string start = args.Count > 0 && !args[0].StartsWith("-", StringComparison.Ordinal) ? args[0] : ".";
        Func<string, string> val = o => { int k = args.IndexOf(o); return k >= 0 && k + 1 < args.Count ? args[k + 1] : null; };
        int ni = args.IndexOf("-name"), ii = args.IndexOf("-iname");
        string pat = val("-name") ?? val("-iname") ?? "*", type = val("-type") ?? ""; int maxDepth = int.MaxValue; if (val("-maxdepth") != null && (!int.TryParse(val("-maxdepth"), out maxDepth) || maxDepth < 0)) { Err(c, "find: -maxdepth needs a whole number 0 or more, not '" + val("-maxdepth") + "'"); return 1; }   /* hunters17 shell L5: was silently 0 */
        string pathPat = val("-path") ?? val("-wholename"), size = val("-size"), mtime = val("-mtime"), mmin = val("-mmin"); bool empty = args.Contains("-empty");
        string real = Real(Abs(start)); if (real == null || !Directory.Exists(real)) { Err(c, "find: " + start + ": not a folder on a disk"); return 1; }
        var rx = new Regex("^" + GlobRx(pat) + "$", ni >= 0 ? RegexOptions.None : RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)); int n = 0, denied = 0, seen = 0; bool walkCapped = false;   /* hunt-5: -name is exact case, -iname isn't */
        var prx = pathPat != null ? new Regex("^" + GlobRx(pathPat).Replace("[^/]*", ".*") + "$", RegexOptions.None, TimeSpan.FromSeconds(1)) : null;   /* QA 29 Nov: both with a timeout */
        // [+-]N: more than, less than, exactly - GNU's rule for -size, -mtime and -mmin
        Func<string, double, bool> cmp = (spec, v) => { if (spec == null) return true; double want; string s = spec.TrimStart('+', '-'); if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out want)) return false; return spec.StartsWith("+", StringComparison.Ordinal) ? v > want : spec.StartsWith("-", StringComparison.Ordinal) ? v < want : Math.Abs(v - want) < 0.5; };
        if (size != null && !Regex.IsMatch(size, @"^[+-]?\d+[ckMGb]?$")) { Err(c, "find: -size " + size + ": e.g. +1M, -100k, 512c"); return 1; }
        Func<string, bool, bool> keep = (x, isD) =>
        {
            try
            {
                if (prx != null && !prx.IsMatch(baseOf(start) + x.Substring(real.TrimEnd(Path.DirectorySeparatorChar).Length).Replace(Path.DirectorySeparatorChar, '/'))) return false;
                if (size != null) { if (isD) return false; long len = new FileInfo(x).Length; char u = size[size.Length - 1]; double unit = u == 'c' ? 1 : u == 'k' ? 1024 : u == 'M' ? 1 << 20 : u == 'G' ? 1 << 30 : 512; string sp = char.IsDigit(u) ? size : size.Substring(0, size.Length - 1); if (!cmp(sp, Math.Ceiling(len / unit))) return false; }
                if (mtime != null || mmin != null) { var age = DateTime.Now - (isD ? Directory.GetLastWriteTime(x) : File.GetLastWriteTime(x)); if (!cmp(mtime, Math.Floor(age.TotalDays)) || !cmp(mmin, Math.Ceiling(age.TotalMinutes))) return false; }
                if (empty) return isD ? !Directory.EnumerateFileSystemEntries(x).Any() : new FileInfo(x).Length == 0;
                return true;
            }
            catch (IOException) { return false; } catch (UnauthorizedAccessException) { return false; }
        };
        var stack = new Stack<KeyValuePair<string, int>>(); stack.Push(new KeyValuePair<string, int>(real, 0)); string baseV = start.TrimEnd('/');
        var hits = new List<string>();
        Action<string, bool> found = (shown, isD) => { n++; if (exec != null) hits.Add(shown); else OL(c, shown, isD ? ShBlue : ShFg); };
        /* hunters11 shell L-4: -type takes f, d or l; the start point is printed first, and -maxdepth 0 is just it */
        if (type != "" && type != "f" && type != "d" && type != "l") { Err(c, "find: -type " + type + ": this find knows f (file), d (folder) and l (link)"); return 1; }
        try
        {
            if (type != "f" && type != "l" && rx.IsMatch(Path.GetFileName(real.TrimEnd(Path.DirectorySeparatorChar)) ?? "") && size == null && keep(real, true)) found(baseV == "" ? "/" : baseV, true);
            if (maxDepth > 0)
                while (stack.Count > 0 && n < 5000 && seen < 500000 && !c.Job.Cancel)   /* QA 29 Nov: and at most 500,000 names looked at - a search that finds nothing ends too */
                {
                    var d = stack.Pop(); string[] fs, ds;
                    try { fs = Directory.GetFiles(d.Key); ds = Directory.GetDirectories(d.Key); } catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; denied++; continue; }
                    seen += fs.Length + ds.Length;
                    foreach (var x in ds.Concat(fs))
                    {
                        bool isD = Directory.Exists(x); if ((type == "f" && isD) || (type == "d" && !isD) || (type == "l" && !LinkAt(x))) continue;
                        if (rx.IsMatch(Path.GetFileName(x)) && keep(x, isD)) found(baseV + x.Substring(real.TrimEnd(Path.DirectorySeparatorChar).Length).Replace(Path.DirectorySeparatorChar, '/'), isD);
                    }
                    if (d.Value + 1 < maxDepth) foreach (var x in ds.Reverse()) if (!IsLink(x)) stack.Push(new KeyValuePair<string, int>(x, d.Value + 1));   /* #88: never round a junction */
                }
        }
        catch (RegexMatchTimeoutException) { Err(c, "find: the pattern took too long - stopped"); return 2; }
        if (n >= 5000) Err(c, "find: stopped at 5,000 results");
        else if (seen >= 500000 && stack.Count > 0 && !c.Job.Cancel) { Err(c, "find: stopped after looking at 500,000 names - start lower down (find /downloads/some-folder ...) or add -maxdepth"); walkCapped = true; }
        if (denied > 0) Err(c, "find: " + denied + " folder" + (denied == 1 ? "" : "s") + " couldn't be read (no permission)");
        int worst = 0;
        if (exec != null && hits.Count > 0)
            foreach (var group in execAll ? new[] { hits } : hits.Select(h => new List<string> { h }))
            {
                if (c.Job.Cancel) return 130;
                var words = new List<string>(); foreach (var w in exec) { if (w == "{}") words.AddRange(group.Select(ShQuote)); else words.Add(ShQuote(group.Count == 1 ? w.Replace("{}", group[0]) : w)); }
                string line = string.Join(" ", words);
                int rc = InSub(() => { try { return ShRunText(line, new ShCtx { Job = c.Job, Out = c.Out, Args = c.Args, Script = c.Script }); } catch (ShFlow fl) { if (fl.Kind == "exit") return fl.Code; throw; } });
                if (rc != 0) worst = 1;
            }
        if (c.Job.Cancel) return 130;   /* Ctrl+C: stopped, not "a command failed" */
        return denied > 0 || walkCapped ? 1 : worst;
    }
    static string baseOf(string start) { return start.TrimEnd('/'); }
    int Stat(List<string> args, ShCtx c)
    {
        int ex = 0;
        if (Files(args).Count == 0) { Err(c, "stat: missing operand"); return 1; }   /* round 6 D2-11 */
        foreach (var f in Files(args))
        {
            string r = Real(Abs(f)); if (r == null) { Err(c, "stat: " + f + ": not on a disk"); ex = 1; continue; }
            if (File.Exists(r)) { var fi = new FileInfo(r); O(c, "  File: ", ShBlue); OL(c, f); O(c, "  Size: ", ShBlue); OL(c, fi.Length.ToString("N0", CultureInfo.CurrentCulture) + " bytes" + ((fi.Attributes & FileAttributes.ReadOnly) != 0 ? " · read-only" : "")); O(c, "Modify: ", ShBlue); OL(c, fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)); O(c, "Create: ", ShBlue); OL(c, fi.CreationTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)); O(c, "  Path: ", ShBlue); OL(c, r); }
            else if (Directory.Exists(r)) { var di = new DirectoryInfo(r); O(c, "  Folder: ", ShBlue); OL(c, f + (IsLink(r) ? "  (a link/junction)" : "")); O(c, "  Modify: ", ShBlue); OL(c, di.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)); O(c, "  Path: ", ShBlue); OL(c, r); OL(c, "  (du -sh " + f + " adds up its size)", ShDim); }
            else { Err(c, "stat: " + f + ": no such file"); ex = 1; }
        }
        return ex;
    }
    // test / [ : ! ( ) -a -o, -z -n -f -d -e -s -r -w, = != < > (strings), -eq -ne -lt -le -gt -ge (numbers) - #52
    bool Test(List<string> a)
    {
        int i = 0, depth = 0;   /* QA 29 Nov: ( and ! nest at most 200 deep - a StackOverflowException can't be caught, it ends the app */
        Func<bool> orE = null, andE = null, notE = null, prim = null;
        Action deeper = () => { if (++depth > 200) throw new FormatException("( or ! nested more than 200 deep"); };
        orE = () => { bool v = andE(); while (i < a.Count && a[i] == "-o") { i++; bool r = andE(); v = v || r; } return v; };
        andE = () => { bool v = notE(); while (i < a.Count && a[i] == "-a") { i++; bool r = notE(); v = v && r; } return v; };
        notE = () => { if (i < a.Count && a[i] == "!" && i + 1 < a.Count) { i++; deeper(); bool nv = !notE(); depth--; return nv; } return prim(); };
        prim = () =>
        {
            if (i >= a.Count) throw new FormatException("an argument is missing");
            if (a[i] == "(") { i++; deeper(); bool v = orE(); depth--; if (i >= a.Count || a[i] != ")") throw new FormatException("a ( isn't closed"); i++; return v; }
            if (i + 2 < a.Count + 0 && i + 1 < a.Count && Regex.IsMatch(a[i + 1], "^(=|==|!=|<|>|-eq|-ne|-lt|-le|-gt|-ge|-nt|-ot)$") && i + 2 < a.Count)
            {
                string l = a[i], op = a[i + 1], r = a[i + 2]; i += 3;
                switch (op)
                {
                    case "=": case "==": return l == r; case "!=": return l != r;
                    case "<": return string.CompareOrdinal(l, r) < 0; case ">": return string.CompareOrdinal(l, r) > 0;
                    case "-nt": case "-ot": { string x = Real(Abs(l)), y = Real(Abs(r)); if (x == null || y == null || !File.Exists(x) || !File.Exists(y)) return false; int cmp = File.GetLastWriteTimeUtc(x).CompareTo(File.GetLastWriteTimeUtc(y)); return op == "-nt" ? cmp > 0 : cmp < 0; }
                }
                long x0, y0; if (!long.TryParse(l.Trim(), out x0) || !long.TryParse(r.Trim(), out y0)) throw new FormatException((long.TryParse(l.Trim(), out x0) ? r : l) + ": a whole number is needed");
                switch (op) { case "-eq": return x0 == y0; case "-ne": return x0 != y0; case "-lt": return x0 < y0; case "-le": return x0 <= y0; case "-gt": return x0 > y0; default: return x0 >= y0; }
            }
            if (Regex.IsMatch(a[i], "^-[zndefsrwxL]$") && i + 1 < a.Count)
            {
                string op = a[i], v = a[i + 1]; i += 2; string av = Abs(v), r = Real(av);
                switch (op)
                {
                    case "-z": return v == ""; case "-n": return v != "";
                    case "-f": return r != null && File.Exists(r);
                    case "-d": return IsDir(av);
                    case "-e": case "-r": return (r != null && (File.Exists(r) || Directory.Exists(r))) || IsDir(av);
                    case "-s": return r != null && File.Exists(r) && new FileInfo(r).Length > 0;
                    case "-w": return r != null && InWritable(r) && (!File.Exists(r) || (File.GetAttributes(r) & FileAttributes.ReadOnly) == 0);   /* the shell's own rule: only inside /data */
                    case "-x": return r != null && File.Exists(r) && IsScript(r);
                    case "-L": return r != null && (File.Exists(r) || Directory.Exists(r)) && IsLink(r);
                }
            }
            return a[i++] != "";
        };
        if (a.Count == 0) return false;
        bool res = orE(); if (i < a.Count) throw new FormatException("too many arguments near '" + a[i] + "'");
        return res;
    }
}
