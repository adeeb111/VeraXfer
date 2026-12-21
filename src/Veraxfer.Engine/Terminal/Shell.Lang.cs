// VeraXfer Terminal: the language: state, output, lexer, parser, running, expansion.
#nullable disable
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Terminal;

public sealed partial class Shell
{
    readonly List<ShJob> shJobs = new List<ShJob>(); int shJobN; readonly Dictionary<int, int> shDone = new Dictionary<int, int>();

    // where the shell is: its folder, its variables, the last exit status. The interactive shell has one; $( ), a pipeline's
    // stages, background jobs and parallel's workers each work on a copy, so a cd or x=1 in there doesn't move yours
    // (shell scrutiny #8). A sourced script shares it, as in bash.
    sealed class ShEnv
    {
        public string Cwd = "/", Prev = "/"; public int LastExit, Depth;
        public readonly Dictionary<string, string> Vars = new Dictionary<string, string>(StringComparer.Ordinal);
        public readonly Dictionary<string, List<string>> Arrs = new Dictionary<string, List<string>>(StringComparer.Ordinal);   /* a=(x y z) */
        public readonly Dictionary<string, Node> Funcs = new Dictionary<string, Node>(StringComparer.Ordinal);        /* name() { ...; } */
        public readonly HashSet<string> RO = new HashSet<string>(StringComparer.Ordinal);   /* review NH-7: readonly names can't be changed or unset */
        public ShEnv Clone()
        {
            var e = new ShEnv { Cwd = Cwd, Prev = Prev, LastExit = LastExit, Depth = Depth };
            lock (Vars) { foreach (var kv in Vars) e.Vars[kv.Key] = kv.Value; foreach (var kv in Arrs) e.Arrs[kv.Key] = kv.Value.ToList(); foreach (var kv in Funcs) e.Funcs[kv.Key] = kv.Value; e.RO.UnionWith(RO); }
            return e;
        }
        /* a line's copy, taken back when the line ends (the caller holds Vars' lock) */
        public void Take(ShEnv e)
        {
            Cwd = e.Cwd; Prev = e.Prev; LastExit = e.LastExit; Depth = e.Depth;
            lock (e.Vars)
            {
                Vars.Clear(); foreach (var kv in e.Vars) Vars[kv.Key] = kv.Value;
                Arrs.Clear(); foreach (var kv in e.Arrs) Arrs[kv.Key] = kv.Value.ToList();
                Funcs.Clear(); foreach (var kv in e.Funcs) Funcs[kv.Key] = kv.Value;
                RO.Clear(); RO.UnionWith(e.RO);
            }
        }
    }
    readonly ShEnv shMain = new ShEnv();
    [ThreadStatic] static ShEnv tEnv;
    [ThreadStatic] static ShJob tJob;   /* the job this thread works for: VeraXfer's lists are asked for with its Ctrl+C */
    [ThreadStatic] static int loopDepth, substDepth, lastSubstExit, funcDepth;
    ShEnv Env { get { return tEnv ?? shMain; } }
    T InSub<T>(Func<T> f) { var saved = tEnv; tEnv = Env.Clone(); try { return f(); } finally { tEnv = saved; } }

    sealed class ShJob { public int Id; public string Cmd = ""; public volatile bool Cancel, Done, Abandoned; public bool Bg; public int Exit; public readonly CancellationTokenSource Cts = new CancellationTokenSource(); public void Stop() { if (!Cancel) CancelAt = DateTime.UtcNow; Cancel = true; try { Cts.Cancel(); } catch (ObjectDisposedException) { } } public readonly StringBuilder Saved = new StringBuilder(); public DateTime CancelAt = DateTime.MinValue; }
    // where output goes: the screen (coloured), or text for the next command in a pipe / a file. Errors have their own way
    // (shell scrutiny #2): dropped (2>/dev/null), kept for a file (2> f), or passed on to where they went before (ErrTo) -
    // never into the data a pipe hands on.
    sealed class ShOut { public StringBuilder Cap, ErrCap; public bool ErrNull; public ShOut ErrTo; public ShJob Job; public bool Screen { get { return Cap == null; } } }
    sealed class ShIn { public string Rest; }   /* hunt-5: one input stream, shared by a function, its caller and $( ) - read takes a line from it for all of them */
    sealed class ShCtx { public ShJob Job; public ShOut Out; public ShIn In; public string Stdin { get { return In == null ? null : In.Rest; } set { In = value == null ? null : new ShIn { Rest = value }; } } public List<string> Args = new List<string>(); public bool Script; public int SkippedLinks; public Dictionary<string, string> Frame; public ShCtx With(ShOut o, string stdin) { return new ShCtx { Job = Job, Out = o, In = ReferenceEquals(stdin, Stdin) ? In : stdin == null ? null : new ShIn { Rest = stdin }, Args = Args, Script = Script, Frame = Frame }; } }   /* Frame: a function's local variables */
    // exit / return / break / continue: unwinds to the script, the function of the loop that owns it (#6, #23)
    sealed class ShFlow : Exception { public readonly string Kind; public readonly int Code; public int Level; public ShFlow(string kind, int code, int level) : base(kind) { Kind = kind; Code = code; Level = level; } }
    // hunters11 shell ML-6: Ctrl+C stops the text tools too - the next line they write ends them
    sealed class ShCancel : Exception { public ShCancel() : base("stopped") { } }
    sealed class ShTooBig : Exception { public ShTooBig() : base("more than 16 MB of output in one go - stopped (write it to a file, or narrow it with grep / head)") { } public ShTooBig(string m) : base(m) { } }
    // review 29 Nov (F05): each command is held to 16 MB, but a pipeline holds one buffer per stage and parallel one per job -
    // every million characters captured, the whole app's managed memory is looked at too (a cheap counter, not a collection)
    const long ShAllCap = 200L * 1048576;
    const int ShMaxCap = 8 * 1024 * 1024;   /* characters (2 bytes each): 16 MB, inside the app's 99 MB budget (review 24 Nov - 64 M characters was 128 MB) */


    void O(ShCtx c, string s, ShellColor col)
    {
        if (c.Job != null && c.Job.Abandoned) return;   /* let go of with ^C^C: nothing more from it (#34) */
        if (shTextCmd && c.Job != null && c.Job.Cancel) throw new ShCancel();   /* only inside a text tool - VeraXfer's own commands still say how far they got after ^C */
        if (c.Out.Screen) { if (c.Job != null && c.Job.Bg) { lock (c.Job.Saved) if (c.Job.Saved.Length < 4 * 1024 * 1024) c.Job.Saved.Append(s); } else SW(s, col); }
        else
        {
            lock (c.Out.Cap)
            {
                if (c.Out.Cap.Length + s.Length > ShMaxCap) throw new ShTooBig();
                if ((c.Out.Cap.Length + s.Length) >> 20 != c.Out.Cap.Length >> 20 && GC.GetTotalMemory(false) > ShAllCap) throw new ShTooBig("the commands running together hold over 200 MB - stopped to keep VeraXfer light (write to a file, or run fewer at once)");
                c.Out.Cap.Append(s);
            }
        }
    }
    void OL(ShCtx c, string s, ShellColor col) { O(c, s + "\n", col); }
    void OL(ShCtx c, string s) { OL(c, s, ShFg); }
    void Err(ShCtx c, string s) { ErrRaw(c, s + "\n", ShRed); }
    void ErrRaw(ShCtx c, string s, ShellColor col)
    {
        var o = c.Out;
        for (int guard = 0; guard < 64; guard++) { if (o.ErrNull) return; if (o.ErrCap != null) { lock (o.ErrCap) o.ErrCap.Append(s); return; } if (o.ErrTo == null) break; o = o.ErrTo; }
        O(c.With(o, c.Stdin), s, col);
    }
    ShOut ShCapture(ShCtx c) { return new ShOut { Cap = new StringBuilder(), Job = c.Job, ErrTo = c.Out }; }
    static readonly HashSet<string> ShKeywords = new HashSet<string> { "if", "then", "else", "elif", "fi", "for", "while", "until", "do", "done", "case", "esac", "in", "function", "time", "!", "{", "}", "[[", "]]" };

    static readonly Regex ScrubAuth = new Regex(@"(?i)\b(authorization\s*:\s*(?:bearer|basic|token|digest|negotiate)?\s*|bearer\s+|x-api-key\s*:\s*|api-key\s*:\s*)([^\s""'\\;|&]{4,})", RegexOptions.Compiled);
    static readonly Regex ScrubVar = new Regex(@"(?i)\b([A-Za-z0-9_]*(?:token|secret|passw(?:or)?d|pwd|api_?key|apikey|access_?key|private_?key|auth_?token|authorization|credentials?)[A-Za-z0-9_]*=)(""[^""]*""|'[^']*'|[^\s;|&]+)", RegexOptions.Compiled);
    static readonly Regex ScrubFlag = new Regex(@"(?i)((?:--?(?:token|password|passwd|pass|secret|api-?key|auth|access-key|client-secret|user|proxy-user)|-u|-U)(?:=|\s+))(""[^""]*""|'[^']*'|[^\s;|&-][^\s;|&]*)", RegexOptions.Compiled);
    // hunt 19 H7-4: the joined forms curl also takes - -uuser:pass, -bSESSION=abc, --cookie=..., -d{...}, -Hvalue
    static readonly Regex ScrubJoined = new Regex(@"(?<=^|\s)(-[uU]|--(?:user|proxy-user|cookie|header|data(?:-raw|-binary|-urlencode)?|form)=)(""[^""]*""|'[^']*'|\S+)", RegexOptions.Compiled);
    static readonly Regex ScrubCurlShort = new Regex(@"(?<=^|\s)(-[bdHF]\s*)(""[^""]*""|'[^']*'|\S+)", RegexOptions.Compiled);   /* only on a curl or wget line: cut -d, grep -F mean other things */
    static readonly Regex CurlLine = new Regex(@"(?i)\b(curl|wget)\b", RegexOptions.Compiled);
    static readonly Regex ScrubSpaced = new Regex(@"(?i)(?<=^|\s)((?:--(?:cookie|header|data(?:-raw|-binary|-urlencode)?|form))\s+)(""[^""]*""|'[^']*'|\S+)", RegexOptions.Compiled);
    static readonly Regex ScrubUrl = new Regex(@"(?i)(\b[a-z][a-z0-9+.-]*://[^\s/:@]+:)([^\s/@]+)(@)", RegexOptions.Compiled);
    // 19 Dec (T13-5): what leaves the terminal (copy, saved log) carries no escape sequences or control characters - pasted
    // into another terminal, an OSC or ANSI sequence would act there
    static readonly Regex ShEsc = new Regex(@"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B\[[0-?]*[ -/]*[@-~]|\x1B[@-_]|\x9B[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);
    internal static string ShPlain(string s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        s = ShEsc.Replace(s, "");
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) if (c >= 0x20 && !(c >= 0x7F && c < 0xA0) || c == '\t' || c == '\n' || c == '\r') sb.Append(c);
        return sb.ToString();
    }
    internal static string ShScrub(string s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        s = ScrubAuth.Replace(s, m => m.Groups[1].Value + "****");
        s = ScrubVar.Replace(s, m => m.Groups[2].Value == "****" ? m.Value : m.Groups[1].Value + "****");
        s = ScrubFlag.Replace(s, m => m.Groups[1].Value + "****");
        s = ScrubJoined.Replace(s, m => m.Groups[2].Value.Contains("****") ? m.Value : m.Groups[1].Value + "****");
        s = ScrubSpaced.Replace(s, m => m.Groups[2].Value.Contains("****") ? m.Value : m.Groups[1].Value + "****");
        if (CurlLine.IsMatch(s)) s = ScrubCurlShort.Replace(s, m => m.Groups[2].Value.Contains("****") ? m.Value : m.Groups[1].Value + "****");
        s = ScrubUrl.Replace(s, m => m.Groups[1].Value + "****" + m.Groups[3].Value);
        return s;
    }
    static string Unlex(IEnumerable<Tok> a)
    {
        return string.Join(" ", a.Select(z =>
        {
            if (z.Op != null) return z.Op == ";" ? ";" : z.Op;
            string w = Regex.Replace(z.W, "\u0005([^\u0006]*)\u0006", "$$($1)"); w = Regex.Replace(w, "\u0007([^\u0006]*)\u0006", "$$(($1))"); w = w.Replace('\u0001', '$').Replace("\u0010", "");
            return z.Q || w.Contains(" ") || w == "" ? "\"" + w.Replace("\"", "\\\"") + "\"" : w;
        }));
    }

    // =====================================================================================================================
    // the language: words, operators, and the structures scripts use (for / while / if)
    // In a word: \u0001 is a literal $ ('...' or \$), \u0005...\u0006 a $(command), \u0007...\u0006 a $((sum)).
    sealed class Tok { public string W, Op, M, Delim; public bool Q, Here, Raw, Strip; public List<Tok> Arr; }   /* Here: a here-document's text (Raw: <<'EOF', nothing expanded; Strip: <<-EOF)   // M: per character of W, '1' where it was quoted (case patterns)   // Arr: the words of a=( ... ) */
    // Hunt3: an earlier word of this command is a pasted Windows path (C:/...) - so a \ inside a later word is that path's \, not an escape
    static bool WinPathBefore(List<Tok> l) { for (int k = l.Count - 1; k >= 0 && l[k].Op == null; k--) if (l[k].W != null && l[k].W.Length >= 3 && char.IsLetter(l[k].W[0]) && l[k].W[1] == ':' && l[k].W[2] == '/') return true; return false; }
    internal static List<string> LexWords(string s) { return Lex(s).Where(t => t.Op == null).Select(t => t.W).ToList(); }   /* for the self-test */
    static List<Tok> Lex(string s)
    {
        var l = new List<Tok>(); var sb = new StringBuilder(); var pm = new StringBuilder(); bool had = false, q = false, lit = false; char quote = '\0';
        // 29 Nov: inside [[ ]] && || < > ( ) are words of the test, not pipes or redirects; here-documents wait for their lines
        bool inDbl = false; var pendingHd = new List<Tok>();
        Action pad = () => { while (pm.Length < sb.Length) pm.Append(lit ? '1' : '0'); };
        Action flush = () => { pad(); if (sb.Length > 0 || had) { var tk = new Tok { W = sb.ToString(), Q = q, M = pm.ToString() }; l.Add(tk); if (!q && tk.W == "[[") inDbl = true; else if (!q && tk.W == "]]") inDbl = false; } sb.Clear(); pm.Clear(); had = false; q = false; };
        // round 6 M-3: where quoting starts or stops right after a $name, a mark ends the name there ("$f"bak is $f then bak,
        // not $fbak) - Subst takes the mark out again
        Action edge = () => { if (sb.Length > 1 && System.Text.RegularExpressions.Regex.IsMatch(sb.ToString(), @"\$[A-Za-z_][A-Za-z0-9_]*$")) sb.Append('\u0010'); };
        for (int i = 0; i < s.Length; i++)
        {
            pad(); lit = quote != '\0';   /* what this round appends is quoted if it's inside quotes */
            char ch = s[i];
            // $(command), `command`, $((math)): kept whole for Expand
            if (quote != '\'' && ((ch == '$' && i + 1 < s.Length && s[i + 1] == '(') || ch == '`'))
            {
                int end;
                if (ch == '`') { end = -1; for (int j = i + 1; j < s.Length; j++) { if (s[j] == '\\') { j++; continue; } if (s[j] == '`') { end = j; break; } } if (end < 0) throw new FormatException("a ` isn't closed"); sb.Append('\u0005').Append(s, i + 1, end - i - 1).Append('\u0006'); i = end; had = true; continue; }
                if (i + 2 < s.Length && s[i + 2] == '(' && (end = MathEnd(s, i + 3)) > 0) { sb.Append('\u0007').Append(s, i + 3, end - i - 3).Append('\u0006'); i = end + 1; had = true; continue; }
                if ((end = ParenEnd(s, i + 2)) < 0) throw new FormatException("a $( isn't closed");
                sb.Append('\u0005').Append(s, i + 2, end - i - 2).Append('\u0006'); i = end; had = true; continue;
            }
            // round 6 D2-4: ${...} is one piece, spaces and nested ${} included (${x:-hello world}, ${x:-${y}})
            if (quote == '\0' && ch == '$' && i + 1 < s.Length && s[i + 1] == '{')
            {
                int depth = 0, j = i + 1; for (; j < s.Length; j++) { if (s[j] == '{') depth++; else if (s[j] == '}' && --depth == 0) break; }
                if (j < s.Length) { sb.Append(s, i, j - i + 1); i = j; had = true; continue; }
            }
            if (quote != '\0')
            {
                if (ch == quote) { quote = '\0'; pad(); edge(); continue; }
                if (quote == '"' && ch == '\\' && i + 1 < s.Length && "\"\\$`".IndexOf(s[i + 1]) >= 0) { char n2 = s[++i]; sb.Append(n2 == '$' ? '\u0001' : n2); continue; }
                if (quote == '"' && ch == '\\' && i + 1 < s.Length && s[i + 1] == '\n') { i++; continue; }
                if (quote == '\'' && ch == '$') { sb.Append('\u0001'); continue; }
                sb.Append(ch); continue;
            }
            if (inDbl && sb.Length == 0 && !had && l.Count > 0 && l[l.Count - 1].W == "=~" && ch != ' ' && ch != '\t' && ch != '\n')
            {
                var rb = new StringBuilder(); char qc = '\0'; int j = i;
                for (; j < s.Length; j++) { char cj = s[j]; if (qc != '\0') { if (cj == qc) qc = '\0'; else rb.Append(cj); continue; } if (cj == '\'' || cj == '"') { qc = cj; continue; } if (cj == ' ' || cj == '\t' || cj == '\n') break; if (cj == '\\' && j + 1 < s.Length) { rb.Append(cj).Append(s[++j]); continue; } rb.Append(cj); }
                l.Add(new Tok { W = rb.ToString(), Q = true }); i = j - 1; continue;
            }
            if (ch == '"' || ch == '\'') { edge(); quote = ch; had = true; q = true; continue; }
            if (ch == '\\' && sb.Length >= 2 && char.IsLetter(sb[0]) && sb[1] == ':' && (sb.Length == 2 || sb[2] == '/')) { sb.Append('/'); had = true; continue; }   /* a pasted Windows path (C:\Users\me\Documents) keeps its backslashes, as / */
            if (ch == '\\' && sb.Length > 0 && i + 1 < s.Length && (char.IsLetterOrDigit(s[i + 1]) || "._-(".IndexOf(s[i + 1]) >= 0) && WinPathBefore(l)) { sb.Append('/'); had = true; continue; }   /* Hunt3: the words after a space in a pasted path (C:\Program Files\Common Files) keep theirs too - "Files\Common" became "FilesCommon" */
            if (ch == '\\' && i + 1 < s.Length) { char n2 = s[++i]; if (n2 == '\n') continue; edge(); pad(); lit = true; sb.Append(n2 == '$' ? '\u0001' : n2); had = true; q = true; continue; }
            if (ch == '#' && sb.Length == 0 && !had) { while (i + 1 < s.Length && s[i + 1] != '\n') i++; continue; }   /* a comment: to the end of its line only (#1) */
            if (ch == ' ' || ch == '\t') { flush(); continue; }
            if (ch == '\n')
            {
                flush(); l.Add(new Tok { Op = ";" });
                if (pendingHd.Count > 0)
                {
                    int p = i + 1;
                    foreach (var hd in pendingHd)
                    {
                        var body = new StringBuilder(); bool closed = false;
                        while (p <= s.Length)
                        {
                            int e = s.IndexOf('\n', p); string line = e < 0 ? s.Substring(p) : s.Substring(p, e - p); p = e < 0 ? s.Length + 1 : e + 1;
                            string chk = line.TrimEnd('\r'); if (hd.Strip) chk = chk.TrimStart('\t');
                            if (chk == hd.Delim) { closed = true; break; }
                            body.Append(hd.Strip ? line.TrimEnd('\r').TrimStart('\t') : line.TrimEnd('\r')).Append('\n'); if (e < 0) break;
                        }
                        if (!closed) throw new FormatException("here-document: no line saying " + hd.Delim + " to end it");
                        hd.W = body.ToString();
                    }
                    pendingHd.Clear(); i = p - 1;
                }
                continue;
            }
            string two = i + 1 < s.Length ? s.Substring(i, 2) : "";
            if (inDbl && (two == "&&" || two == "||")) { flush(); l.Add(new Tok { W = two }); i++; continue; }
            if (inDbl && (ch == '<' || ch == '>' || ch == '(' || ch == ')')) { flush(); l.Add(new Tok { W = ch.ToString() }); continue; }
            // 29 Nov: <<< word (a here-string) and <<EOF ... EOF (a here-document; <<-EOF drops leading tabs, <<'EOF' expands nothing)
            if (ch == '<' && i + 2 < s.Length && s[i + 1] == '<' && s[i + 2] == '<') { flush(); l.Add(new Tok { Op = "<<<" }); i += 2; continue; }
            if (two == "<<")
            {
                int j = i + 2; bool strip = false, raw = false; if (j < s.Length && s[j] == '-') { strip = true; j++; }
                while (j < s.Length && (s[j] == ' ' || s[j] == '\t')) j++;
                var dl = new StringBuilder();
                while (j < s.Length && " \t\n;|&<>()".IndexOf(s[j]) < 0) { char cj = s[j]; if (cj == '\'' || cj == '"') { raw = true; int e = s.IndexOf(cj, j + 1); if (e < 0) throw new FormatException("a " + cj + " isn't closed"); dl.Append(s, j + 1, e - j - 1); j = e + 1; continue; } if (cj == '\\') { raw = true; j++; continue; } dl.Append(cj); j++; }
                if (dl.Length == 0) throw new FormatException("<< needs a word that ends the here-document, e.g. <<EOF");
                flush(); l.Add(new Tok { Op = "<<" }); var hdt = new Tok { W = "", Q = true, Here = true, Raw = raw, Strip = strip, Delim = dl.ToString() }; l.Add(hdt); pendingHd.Add(hdt); i = j - 1; continue;
            }
            if (ch == '2' && sb.Length == 0 && !had && two == "2>")   /* 2> 2>> 2>&1: where the errors go */
            {
                flush(); string rest = s.Substring(i);
                if (rest.StartsWith("2>&2", StringComparison.Ordinal)) { i += 3; }   /* round 6: errors to errors - nothing to do */
                else if (rest.StartsWith("2>&1", StringComparison.Ordinal)) { l.Add(new Tok { Op = "2>&1" }); i += 3; }
                else if (rest.StartsWith("2>>", StringComparison.Ordinal)) { l.Add(new Tok { Op = "2>>" }); i += 2; }
                else { l.Add(new Tok { Op = "2>" }); i += 1; }
                continue;
            }
            if (two == "&>") { flush(); l.Add(new Tok { Op = "&>" }); i++; continue; }
            // round 6 D2-7: 1>&2 and 1>&1 - the 1 is the stream's number, not an argument
            if (two == ">&" && sb.Length == 1 && sb[0] == '1' && !q && pm.ToString().IndexOf('1') < 0) { sb.Clear(); pm.Clear(); had = false; }
            if (two == ">&" && i + 2 < s.Length && s[i + 2] == '2') { flush(); l.Add(new Tok { Op = ">&2" }); i += 2; continue; }   /* #21: this output goes the errors' way */
            if (two == ">&" && i + 2 < s.Length && s[i + 2] == '1') { flush(); i += 2; continue; }
            if (two == "&&" || two == "||" || two == ">>") { flush(); l.Add(new Tok { Op = two }); i++; continue; }
            if (two == ";;") { flush(); l.Add(new Tok { Op = ";;" }); i++; continue; }   /* the end of a case arm */
            if (ch == '|' || ch == ';' || ch == '&' || ch == '>' || ch == '<' || ch == '(' || ch == ')') { flush(); l.Add(new Tok { Op = ch.ToString() }); continue; }
            sb.Append(ch);
        }
        if (quote != '\0') throw new FormatException("a " + quote + " isn't closed");   /* #51: a syntax error, not plausible output */
        if (pendingHd.Count > 0) throw new FormatException("here-document: its text goes on the lines after, ending with a line saying " + pendingHd[0].Delim);
        flush(); return l;
    }
    // the ) that closes a $( - quotes and nested ( ) respected; -1 when it never closes
    static int ParenEnd(string s, int from)
    {
        int depth = 1; char q = '\0';
        for (int j = from; j < s.Length; j++)
        {
            char ch = s[j];
            if (q != '\0') { if (ch == q) q = '\0'; else if (ch == '\\' && q == '"') j++; continue; }
            if (ch == '\'' || ch == '"') { q = ch; continue; }
            if (ch == '\\') { j++; continue; }
            if (ch == '(') depth++; else if (ch == ')' && --depth == 0) return j;
        }
        return -1;
    }
    // the first ) of the )) that closes a $((
    static int MathEnd(string s, int from)
    {
        int depth = 0;
        for (int j = from; j < s.Length; j++) { if (s[j] == '(') depth++; else if (s[j] == ')') { if (depth == 0) return j + 1 < s.Length && s[j + 1] == ')' ? j : -1; depth--; } }
        return -1;
    }
    abstract class Node { }
    sealed class NCmd : Node { public List<Tok> Words = new List<Tok>(); }
    sealed class NPipe : Node { public List<Node> Cmds = new List<Node>(); public bool Bg; public string Text; }   /* a stage: a command, or a whole for/while/if (for ... done | sort) */
    sealed class NAndOr : Node { public List<Node> Parts = new List<Node>(); public List<string> Ops = new List<string>(); }
    sealed class NSeq : Node { public List<Node> Items = new List<Node>(); }
    sealed class NFor : Node { public string Var; public List<Tok> In = new List<Tok>(); public NSeq Body; }
    sealed class NWhile : Node { public NSeq Cond, Body; public bool Until; }
    sealed class NIf : Node { public List<NSeq> Conds = new List<NSeq>(), Bodies = new List<NSeq>(); public NSeq Else; }
    sealed class NCase : Node { public Tok Word; public List<KeyValuePair<List<Tok>, NSeq>> Arms = new List<KeyValuePair<List<Tok>, NSeq>>(); }
    sealed class NFunc : Node { public string Name; public Node Body; }
    sealed class NGroup : Node { public NSeq Body; }       /* { ...; } - in this shell */
    sealed class NSubshell : Node { public NSeq Body; }    /* ( ... ) - in a copy of it */
    sealed class NRedir : Node { public Node Inner; public List<Tok> Redirs = new List<Tok>(); }   /* for ... done > file (#9) */
    static bool NeedsTarget(string op) { return op == ">" || op == ">>" || op == "<" || op == "2>" || op == "2>>" || op == "&>" || op == "<<" || op == "<<<"; }
    static bool IsRedir(string op) { return op != null && (NeedsTarget(op) || op == "2>&1" || op == ">&2"); }
    sealed class Parser
    {
        readonly List<Tok> t; int i, depth;
        public Parser(List<Tok> toks) { t = toks; }
        bool Sep() { return i < t.Count && t[i].Op == ";"; }
        bool Kw(params string[] k) { return i < t.Count && t[i].Op == null && !t[i].Q && k.Contains(t[i].W); }
        string Expect(params string[] k) { if (!Kw(k)) throw new FormatException("expected " + string.Join(" or ", k) + (i < t.Count ? " near '" + (t[i].Op ?? t[i].W) + "'" : " at the end")); return t[i++].W; }
        void Deeper() { if (++depth > 120) throw new FormatException("nested more than 120 deep"); }   /* #56 */
        public NSeq List(params string[] stop)
        {
            var s = new NSeq();
            while (true)
            {
                while (Sep()) i++;
                if (i >= t.Count || Kw(stop) || (t[i].Op != null && stop.Contains(t[i].Op))) return s;
                int st = i; var stmt = Statement();
                if (i < t.Count && t[i].Op == "&")   /* #32: anything can go to the background - a loop too */
                {
                    var p = stmt as NPipe; if (p == null || p.Cmds.Count == 0) p = new NPipe { Cmds = { stmt } };
                    p.Bg = true; p.Text = Unlex(t.GetRange(st, i - st)); s.Items.Add(p); i++;
                }
                else
                {
                    s.Items.Add(stmt);
                    if (i < t.Count && !Sep() && !Kw(stop) && !(t[i].Op != null && stop.Contains(t[i].Op))) throw new FormatException("unexpected '" + (t[i].Op ?? t[i].W) + "'");   /* echo (hi), done foo - but "cmd & next" is fine */
                }
            }
        }
        Node Statement()
        {
            Deeper();
            var ao = new NAndOr(); ao.Parts.Add(Pipe());
            while (i < t.Count && (t[i].Op == "&&" || t[i].Op == "||")) { ao.Ops.Add(t[i++].Op); while (Sep()) i++; ao.Parts.Add(Pipe()); }
            depth--;
            return ao.Parts.Count == 1 ? ao.Parts[0] : ao;
        }
        NSeq Cond(string word, params string[] stop) { var c = List(stop); if (c.Items.Count == 0) throw new FormatException(word + " needs a condition"); return c; }   /* #54 */
        Node Compound()
        {
            Node n;
            if (Kw("for"))
            {
                i++; var f = new NFor(); if (i >= t.Count || t[i].Op != null) throw new FormatException("for needs a name"); f.Var = t[i++].W;
                if (Kw("in")) { i++; while (i < t.Count && t[i].Op == null && !Kw("do")) f.In.Add(t[i++]); }
                else f.In.Add(new Tok { W = "\u0009@" });   /* for x; do: the script's arguments */
                while (Sep()) i++; Expect("do"); f.Body = List("done"); Expect("done"); n = f;
            }
            else if (Kw("while", "until")) { bool until = t[i].W == "until"; i++; var w = new NWhile { Cond = Cond(until ? "until" : "while", "do"), Until = until }; Expect("do"); w.Body = List("done"); Expect("done"); n = w; }
            else if (Kw("if"))
            {
                i++; var f = new NIf(); f.Conds.Add(Cond("if", "then")); Expect("then"); f.Bodies.Add(List("elif", "else", "fi"));
                while (Kw("elif")) { i++; f.Conds.Add(Cond("elif", "then")); Expect("then"); f.Bodies.Add(List("elif", "else", "fi")); }
                if (Kw("else")) { i++; f.Else = List("fi"); }
                Expect("fi"); n = f;
            }
            else if (Kw("case"))
            {
                i++; if (i >= t.Count || t[i].Op != null) throw new FormatException("case needs a word"); var cs = new NCase { Word = t[i++] };
                while (Sep()) i++; Expect("in");
                while (true)
                {
                    while (Sep()) i++;
                    if (Kw("esac")) { i++; break; }
                    if (i >= t.Count) throw new FormatException("case without esac");
                    if (t[i].Op == "(") i++;
                    var pats = new List<Tok>();
                    while (true) { if (i >= t.Count || t[i].Op != null) throw new FormatException("case: a pattern is missing"); pats.Add(t[i++]); if (i < t.Count && t[i].Op == "|") { i++; continue; } break; }
                    if (i >= t.Count || t[i].Op != ")") throw new FormatException("case: expected ) after the pattern");
                    i++; var body = List(";;", "esac"); cs.Arms.Add(new KeyValuePair<List<Tok>, NSeq>(pats, body));
                    if (i < t.Count && t[i].Op == ";;") i++;
                }
                n = cs;
            }
            else if (Kw("function") || (i + 2 < t.Count && t[i].Op == null && !t[i].Q && Regex.IsMatch(t[i].W, "^[A-Za-z_][A-Za-z0-9_.-]*$") && t[i + 1].Op == "(" && t[i + 2].Op == ")"))
            {
                if (Kw("function")) i++;
                if (i >= t.Count || t[i].Op != null) throw new FormatException("function needs a name");
                string name = t[i++].W; if (i + 1 < t.Count && t[i].Op == "(" && t[i + 1].Op == ")") i += 2;
                while (Sep()) i++;
                if (!Kw("{") && !(i < t.Count && t[i].Op == "(")) throw new FormatException(name + "(): the body goes in { }");
                return new NFunc { Name = name, Body = Compound() };
            }
            else if (Kw("{")) { i++; var g = List("}"); Expect("}"); n = new NGroup { Body = g }; }
            else if (i < t.Count && t[i].Op == "(") { i++; var g = List(")"); if (i >= t.Count || t[i].Op != ")") throw new FormatException("a ( isn't closed"); i++; n = new NSubshell { Body = g }; }
            else return Cmd();
            // redirects after done / fi belong to the whole loop or if (#9)
            if (i < t.Count && IsRedir(t[i].Op))
            {
                var r = new NRedir { Inner = n };
                while (i < t.Count && IsRedir(t[i].Op)) { var op = t[i++]; r.Redirs.Add(op); if (NeedsTarget(op.Op)) { if (i >= t.Count || t[i].Op != null) throw new FormatException(op.Op + " needs a file name"); r.Redirs.Add(t[i++]); } }
                return r;
            }
            return n;
        }
        NPipe Pipe()
        {
            int st = i; var p = new NPipe(); p.Cmds.Add(Compound());
            while (i < t.Count && t[i].Op == "|") { i++; while (Sep()) i++; p.Cmds.Add(Compound()); }
            p.Text = Unlex(t.GetRange(st, i - st));
            return p;
        }
        NCmd Cmd()
        {
            var c = new NCmd();
            while (i < t.Count && (t[i].Op == null || IsRedir(t[i].Op)))
            {
                if (t[i].Op != null && !NeedsTarget(t[i].Op)) { c.Words.Add(t[i++]); continue; }   /* 2>&1, >&2 */
                if (t[i].Op != null) { var op = t[i++]; if (i >= t.Count || t[i].Op != null) throw new FormatException(op.Op + " needs a file name"); c.Words.Add(op); c.Words.Add(t[i++]); continue; }
                if (!t[i].Q && Regex.IsMatch(t[i].W, @"^[A-Za-z_][A-Za-z0-9_]*\+?=$") && i + 1 < t.Count && t[i + 1].Op == "(")   /* a=( x y z ) */
                {
                    var arr = new Tok { W = t[i].W, Arr = new List<Tok>() }; i += 2;
                    while (i < t.Count && t[i].Op != ")") { if (t[i].Op == ";") { i++; continue; } if (t[i].Op != null) throw new FormatException("an array: unexpected '" + t[i].Op + "'"); arr.Arr.Add(t[i++]); }
                    if (i >= t.Count) throw new FormatException("an array's ( isn't closed"); i++; c.Words.Add(arr); continue;
                }
                c.Words.Add(t[i++]);
            }
            if (c.Words.Count == 0) throw new FormatException("a command is missing" + (i < t.Count ? " before '" + (t[i].Op ?? t[i].W) + "'" : ""));
            return c;
        }
    }
    int ShRunText(string text, ShCtx c) { return ShRunText(text, c, "terminal: "); }
    int ShRunText(string text, ShCtx c, string who) { return ShRunText(text, c, who, false); }
    // passExit: a sourced script's exit ends the script that sourced it too (RG-4) - return still ends only the file
    int ShRunText(string text, ShCtx c, string who, bool passExit)
    {
        NSeq prog;
        try { prog = new Parser(Lex(text.Replace("\r", ""))).List(); }
        catch (FormatException fe) { Err(c, who + fe.Message); return 2; }
        try { return Exec(prog, c); }
        catch (ShFlow fl) { if (passExit && fl.Kind == "exit") throw; return fl.Kind == "exit" || fl.Kind == "return" ? fl.Code : 0; }
    }
    int Exec(Node n, ShCtx c)
    {
        if (c.Job.Cancel) return 130;
        var seq = n as NSeq; if (seq != null) { int r = 0; foreach (var it in seq.Items) { if (c.Job.Cancel) return 130; r = Exec(it, c); Env.LastExit = r; } return r; }
        var ao = n as NAndOr;
        if (ao != null) { int r = Exec(ao.Parts[0], c); Env.LastExit = r; for (int k = 0; k < ao.Ops.Count; k++) { if ((ao.Ops[k] == "&&") == (r == 0)) { r = Exec(ao.Parts[k + 1], c); Env.LastExit = r; } } return r; }   /* #7: $? is right inside the chain */
        var f = n as NFor;
        if (f != null)
        {
            if (Env.RO.Contains(f.Var)) { Err(c, "terminal: " + f.Var + ": readonly variable"); return 1; }   /* round 6 D2-6 */
            List<string> items;
            if (f.In.Count == 1 && f.In[0].W == "\u0009@") items = c.Args.ToList();
            else { try { items = Expand(f.In, c).Select(z => z.StartsWith("\u0008", StringComparison.Ordinal) ? z.Substring(1) : z).ToList(); } catch (Exception e) when (ExpandError(e)) { Err(c, "for: " + e.Message); return 1; } }
            int r = 0; loopDepth++;
            try
            {
                foreach (var w in items)
                {
                    if (c.Job.Cancel) return 130;
                    lock (Env.Vars) Env.Vars[f.Var] = w;
                    try { r = Exec(f.Body, c); }
                    catch (ShFlow fl) { if (fl.Kind != "break" && fl.Kind != "continue") throw; if (fl.Level > 1) { fl.Level--; throw; } if (fl.Kind == "break") break; }
                }
            }
            finally { loopDepth--; }
            return r;
        }
        var wh = n as NWhile;
        if (wh != null)
        {
            int r = 0, guard = 0; loopDepth++;
            try
            {
                while (!c.Job.Cancel && ((Exec(wh.Cond, c) == 0) != wh.Until))
                {
                    try { r = Exec(wh.Body, c); }
                    catch (ShFlow fl) { if (fl.Kind != "break" && fl.Kind != "continue") throw; if (fl.Level > 1) { fl.Level--; throw; } if (fl.Kind == "break") break; }
                    if (++guard > 100000) { Err(c, (wh.Until ? "until" : "while") + ": stopped after 100,000 rounds"); return 1; }
                }
            }
            finally { loopDepth--; }
            return c.Job.Cancel ? 130 : r;
        }
        var nf = n as NIf;
        if (nf != null) { for (int k = 0; k < nf.Conds.Count; k++) if (Exec(nf.Conds[k], c) == 0) return Exec(nf.Bodies[k], c); return nf.Else != null ? Exec(nf.Else, c) : 0; }
        var cs = n as NCase;
        if (cs != null)
        {
            string w; try { w = Tilde(Subst(cs.Word.W, c), cs.Word.Q).Replace('\u0001', '$'); } catch (Exception e) when (ExpandError(e)) { Err(c, "case: " + e.Message); return 1; }
            foreach (var arm in cs.Arms) foreach (var pat in arm.Key) { string cp; try { cp = CasePattern(pat, c); } catch (Exception e) when (ExpandError(e) || e is ShTooBig) { Err(c, "case: " + e.Message); return 1; } if (PatternMatch(cp, w)) return Exec(arm.Value, c); }   /* hunters17 shell L3: a pattern's error is the case's, not the whole script's */
            return 0;
        }
        var fn = n as NFunc; if (fn != null) { lock (Env.Vars) Env.Funcs[fn.Name] = fn.Body; return 0; }
        var gr = n as NGroup; if (gr != null) return Exec(gr.Body, c);
        var sh = n as NSubshell; if (sh != null) return InSub(() => { try { return Exec(sh.Body, c); } catch (ShFlow fl) { if (fl.Kind == "exit") return fl.Code; throw; } });
        var rd = n as NRedir;
        if (rd != null) { List<string> w; try { w = Expand(rd.Redirs, c); } catch (Exception e) when (ExpandError(e)) { Err(c, "terminal: " + e.Message); return 1; } return ApplyRedirs(w, c, cc => Exec(rd.Inner, cc)); }
        var p = n as NPipe; if (p == null) return 0;
        if (p.Bg) return ShBackground(p, c);
        if (p.Cmds.Count == 1) return Stage(p.Cmds[0], c);
        // a pipeline: every stage in its own copy of the folder and variables (#8); errors skip the data and go on (#2)
        string stdin = c.Stdin; int ex = 0;
        for (int k = 0; k < p.Cmds.Count; k++)
        {
            bool last = k == p.Cmds.Count - 1; var o = last ? c.Out : ShCapture(c); var node = p.Cmds[k]; var cc = c.With(o, stdin);
            ex = InSub(() => { try { return Stage(node, cc); } catch (ShFlow fl) { if (fl.Kind == "exit") return fl.Code; throw; } }); if (!last) stdin = o.Cap.ToString();   /* RG-4: exit in a stage ends that stage, like bash's subshell */
            if (c.Job.Cancel) return 130;
        }
        return ex;
    }
    int Stage(Node n, ShCtx c) { var cmd = n as NCmd; return cmd != null ? RunCmd(cmd, c) : Exec(n, c); }
    // what a word's expansion may fail with: that command's (or loop's) error, never the line's - a sum too big, a division by
    // 0, a pattern that took too long
    static bool ExpandError(Exception e) { return e is FormatException || e is DivideByZeroException || e is OverflowException || e is RegexMatchTimeoutException; }
    int ShBackground(NPipe p, ShCtx c)
    {
        if (AgentRun) { Err(c, "terminal: background jobs (&) aren't for this shell with no window - run it in the foreground, or several at once with parallel"); return 1; }
        var job = new ShJob { Id = Interlocked.Increment(ref shJobN), Bg = true, Cmd = Mask(p.Text ?? "(job)") };   /* hunters11 shell ML-1: started, done and jobs show it masked */ lock (shJobs) shJobs.Add(job);
        Node body = p.Cmds.Count == 1 ? p.Cmds[0] : new NPipe { Cmds = p.Cmds, Text = p.Text };
        var env = Env.Clone(); var args = c.Args;
        OL(c, "[" + job.Id + "] started  " + job.Cmd, ShDim);
        new Thread(() =>
        {
            tEnv = env; tJob = job; int ex = 0;
            /* Stage: a single command is run as one (Exec knows only the shapes around commands) */
            try { ex = Stage(body, new ShCtx { Job = job, Out = new ShOut { Job = job }, Args = args, Script = true }); }
            catch (ShFlow fl) { ex = fl.Code; }
            catch (OutOfMemoryException) { GC.Collect(); lock (job.Saved) job.Saved.Append("ran out of memory - stopped\n"); ex = 2; }
            catch (ShCancel) { ex = 130; }
            catch (Exception e) when (e is not OutOfMemoryException) { lock (job.Saved) job.Saved.Append("error: " + e.Message + "\n"); ex = 2; }
            job.Exit = ex; job.Done = true;
            lock (shJobs) { shJobs.Remove(job); shDone[job.Id] = ex; if (shDone.Count > 64) shDone.Remove(shDone.Keys.Min()); shRecent.Add(job); if (shRecent.Count > 20) shRecent.RemoveAt(0); }   /* #55: finished jobs leave the list */
            string outp; lock (job.Saved) outp = job.Saved.ToString();
            job.Cts.Dispose();
            if (job.Abandoned) return;
            /* the job's output, kept while it ran, goes on the screen once it is done (not between the lines of what you run now) */
            SW("[" + job.Id + "] done (exit " + ex + ")  " + job.Cmd + "\n", ex == 0 ? ShGreen : ShAmber);
            if (outp != "") SW(outp.EndsWith("\n", StringComparison.Ordinal) ? outp : outp + "\n", ShFg);
        }, 16 * 1024 * 1024) { IsBackground = true, Name = "veraxfer shell job" }.Start();
        return 0;
    }

    // words -> the strings a command gets: $VARS, ${...}, $(cmd), $((sum)), ~, and * globs (not inside quotes).
    // An assignment word (NAME=value) comes back as \u0008NAME=value, unsplit and unglobbed (#25); a redirect's target must
    // expand to exactly one word, else it comes back as \u0004 "ambiguous" (#20).
    List<string> Expand(List<Tok> words, ShCtx c)
    {
        var r = new List<string>(); bool target = false, dbl = false; string tOp = null;
        foreach (var w in Braces(words))
        {
            if (w.Op != null) { r.Add("\u0003" + w.Op); target = NeedsTarget(w.Op); tOp = w.Op; continue; }
            // 29 Nov: a here-document's text, a here-string's word - handed to the command as its input (\u0002), never a file name
            if (target && w.Here) { target = false; r.Add("\u0002" + (w.Raw ? w.W : HereText(w.W, c))); continue; }
            if (target && tOp == "<<<") { target = false; r.Add("\u0002" + Unmark(Tilde(Subst(w.W, c), w.Q).Replace('\u0001', '$')) + "\n"); continue; }
            // [[ ... ]]: no globbing, no splitting; a quoted word is marked (\u0015) so == compares it as text, not as a pattern
            if (!w.Q && w.W == "[[" && !target) { dbl = true; r.Add("[["); continue; }
            if (dbl) { if (!w.Q && w.W == "]]") { dbl = false; r.Add("]]"); continue; } r.Add((w.Q ? "\u0015" : "") + Unmark(Tilde(Subst(w.W, c), w.Q).Replace('\u0001', '$'))); continue; }
            string raw = w.W; bool hadVar = raw.IndexOf('$') >= 0 || raw.IndexOf('\u0005') >= 0 || raw.IndexOf('\u0007') >= 0;
            if (target)
            {
                target = false; string v = Tilde(Subst(raw, c), w.Q).Replace('\u0001', '$');
                if (v == "" || (hadVar && !w.Q && Regex.IsMatch(v, @"\s"))) { r.Add("\u0004" + Unlex(new[] { w })); continue; }
                if (!w.Q && (v.Contains("*") || v.Contains("?"))) { var g = Glob(v); if (g.Count > 1) { r.Add("\u0004" + v); continue; } if (g.Count == 1) v = g[0]; }
                r.Add(v); continue;
            }
            if (w.Arr != null)   /* a=( ... ): \u000E name(+) \0 the words */
            {
                var items = Expand(w.Arr, c).Select(z => z.StartsWith("\u0008", StringComparison.Ordinal) ? z.Substring(1) : z);
                r.Add("\u000E" + raw.TrimEnd('=') + "\u0000" + string.Join("\u001F", items)); continue;
            }
            var em = Regex.Match(raw, @"^([A-Za-z_][A-Za-z0-9_]*)\[([^\]]*)\]=(.*)$", RegexOptions.Singleline);   /* a[i]=value */
            if (em.Success) { r.Add("\u000F" + em.Groups[1].Value + "\u0000" + MathOf(Subst(em.Groups[2].Value, c), c).ToString(CultureInfo.InvariantCulture) + "\u0000" + Tilde(Subst(em.Groups[3].Value, c), w.Q).Replace('\u0001', '$')); continue; }
            var all = Regex.Match(raw, @"^\$\{([A-Za-z_][A-Za-z0-9_]*)\[[@*]\]\}$");   /* "${a[@]}": one word per element */
            if (all.Success) { List<string> arr; lock (Env.Vars) Env.Arrs.TryGetValue(all.Groups[1].Value, out arr); if (arr != null) { foreach (var el in arr.Where(z => z != null).ToList()) if (w.Q) r.Add(el); else foreach (var pt in el.Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries)) AddWord(r, pt, false); continue; } }
            var am = Regex.Match(raw, @"^([A-Za-z_][A-Za-z0-9_]*\+?)=");
            if (am.Success) { string val = Subst(raw.Substring(am.Length), c); val = AssignTilde(val, w.Q).Replace('\u0001', '$'); r.Add("\u0008" + am.Groups[1].Value + "=" + val); continue; }
            if (w.Q && (raw == "$@" || raw == "${@}")) { foreach (var arg in c.Args) r.Add(arg); continue; }   /* round 6 D2-3: "$@" is one word per argument */
            // round 6 D2-2: a word with quoted and plain parts ("$d"/*.txt) still globs its plain part; a quoted * stays a *
            bool part = w.Q && w.M != null && w.M.IndexOf('0') >= 0 && w.M.Length == raw.Length;
            if (part)
            {
                var mk = new StringBuilder(raw.Length); bool anyGlob = false;
                for (int k = 0; k < raw.Length; k++) { char ch = raw[k]; bool qd = w.M[k] == '1'; if (qd && ch == '*') ch = '\u0011'; else if (qd && ch == '?') ch = '\u0012'; else if (qd && ch == '[') ch = '\u0013'; else if (!qd && (ch == '*' || ch == '?' || ch == '[')) anyGlob = true; mk.Append(ch); }
                if (anyGlob) { AddWord(r, Tilde(Subst(mk.ToString(), c), true).Replace('\u0001', '$'), false); continue; }
            }
            string s = Subst(raw, c);
            if (hadVar && !w.Q)
            {
                var parts = s.Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries);   /* HOSTS="a b c"; for h in $HOSTS - split like bash */
                if (parts.Length != 1) { foreach (var pt in parts) AddWord(r, pt.Replace('\u0001', '$'), false); continue; }
            }
            AddWord(r, Tilde(s, w.Q).Replace('\u0001', '$'), w.Q);
        }
        return r;
    }
    // a here-document's text, expanded like a double-quoted string ($x, $(cmd), $((math))) - its own quotes stay as typed
    string HereText(string body, ShCtx c)
    {
        var toks = Lex("\"" + body.Replace("\"", "\u0017") + "\"");
        return toks.Count == 0 ? "" : Unmark(Subst(toks[0].W, c)).Replace('\u0001', '$').Replace('\u0017', '"');
    }
    // 29 Nov: brace expansion, before anything else (as bash): a{b,c}d, {1..10}, {01..05}, {a..e}, {10..0..2}; {} and ${x} stay as typed
    static List<Tok> Braces(List<Tok> words)
    {
        var o = new List<Tok>(); bool target = false;
        foreach (var w in words)
        {
            bool can = w.Op == null && !w.Q && !w.Here && w.Arr == null && !target && w.W != null && w.W.IndexOf('{') >= 0 && !Regex.IsMatch(w.W, @"^[A-Za-z_][A-Za-z0-9_]*\+?=");
            target = w.Op != null && NeedsTarget(w.Op);
            if (!can) { o.Add(w); continue; }
            var ex = Brace(w.W, 0); if (ex.Count <= 1) { o.Add(w); continue; }
            foreach (var e in ex) o.Add(new Tok { W = e, Q = false });
        }
        return o;
    }
    static List<string> Brace(string s, int depth)
    {
        var one = new List<string> { s }; if (depth > 20) return one;
        for (int k = 0; k < s.Length; k++)
        {
            char ch = s[k];
            if (ch == '\u0005' || ch == '\u0007') { int e = s.IndexOf('\u0006', k); if (e < 0) return one; k = e; continue; }   /* $( ) and $(( )) are left alone */
            if (ch == '$' && k + 1 < s.Length && s[k + 1] == '{') { int d0 = 0, j0 = k + 1; for (; j0 < s.Length; j0++) { if (s[j0] == '{') d0++; else if (s[j0] == '}' && --d0 == 0) break; } k = j0; continue; }
            if (ch != '{') continue;
            int depthB = 0, end = -1; var cuts = new List<int>();
            for (int j = k; j < s.Length; j++) { if (s[j] == '{') depthB++; else if (s[j] == '}') { if (--depthB == 0) { end = j; break; } } else if (s[j] == ',' && depthB == 1) cuts.Add(j); }
            if (end < 0) return one;
            string pre = s.Substring(0, k), inner = s.Substring(k + 1, end - k - 1), post = s.Substring(end + 1); var alts = new List<string>();
            if (cuts.Count > 0) { int from = k + 1; foreach (var cpos in cuts) { alts.Add(s.Substring(from, cpos - from)); from = cpos + 1; } alts.Add(s.Substring(from, end - from)); }
            else
            {
                var rn = Regex.Match(inner, @"^(-?\d+)\.\.(-?\d+)(?:\.\.(-?\d+))?$"); var rl = Regex.Match(inner, @"^([A-Za-z])\.\.([A-Za-z])(?:\.\.(-?\d+))?$");
                if (rn.Success)
                {
                    long a0, b0, st = 1; if (!long.TryParse(rn.Groups[1].Value, out a0) || !long.TryParse(rn.Groups[2].Value, out b0)) return one; if (rn.Groups[3].Success) { long.TryParse(rn.Groups[3].Value, out st); st = st == long.MinValue ? long.MaxValue : Math.Abs(st); if (st == 0) st = 1; }
                    int width = (rn.Groups[1].Value.TrimStart('-').StartsWith("0", StringComparison.Ordinal) && rn.Groups[1].Value.TrimStart('-').Length > 1) || (rn.Groups[2].Value.TrimStart('-').StartsWith("0", StringComparison.Ordinal) && rn.Groups[2].Value.TrimStart('-').Length > 1) ? Math.Max(rn.Groups[1].Value.Length, rn.Groups[2].Value.Length) : 0;
                    if (Math.Abs(b0 - a0) / st > 100000) return one;
                    for (long v = a0; a0 <= b0 ? v <= b0 : v >= b0; v += a0 <= b0 ? st : -st) alts.Add(width > 0 ? (v < 0 ? "-" + (-v).ToString(CultureInfo.InvariantCulture).PadLeft(width - 1, '0') : v.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0')) : v.ToString(CultureInfo.InvariantCulture));
                }
                else if (rl.Success) { char a1 = rl.Groups[1].Value[0], b1 = rl.Groups[2].Value[0]; int st1 = 1; if (rl.Groups[3].Success) { int.TryParse(rl.Groups[3].Value, out st1); st1 = Math.Max(1, Math.Abs(st1)); } for (int v = a1; a1 <= b1 ? v <= b1 : v >= b1; v += a1 <= b1 ? st1 : -st1) alts.Add(((char)v).ToString()); }
                else continue;   /* {} or {word}: not a brace expansion - look further on */
            }
            var res = new List<string>(); foreach (var a in alts) { foreach (var x in Brace(pre + a + post, depth + 1)) { res.Add(x); if (res.Count > 100000) return one; } }
            return res;
        }
        return one;
    }
    void AddWord(List<string> r, string s, bool quoted)
    {
        if (!quoted && HasGlob(s) && !s.Contains("://")) { var g = Glob(s); if (g.Count > 0) { r.AddRange(g); return; } }
        r.Add(Unmark(s));
    }
    static string Tilde(string s, bool quoted)
    {
        if (quoted) return s;
        if (s == "~" || s.StartsWith("~/", StringComparison.Ordinal)) return "/downloads" + s.Substring(1);
        // round 6 D2-8: ~user is that user's home (here the home is /downloads - one PC, one person); a:~ mid-word stays
        // as typed, as bash does outside an assignment (assignments go through AssignTilde)
        var um = Regex.Match(s, "^~([A-Za-z_][A-Za-z0-9_.-]*)(/.*)?$"); if (um.Success) return string.Equals(um.Groups[1].Value, Environment.UserName, StringComparison.OrdinalIgnoreCase) ? "/downloads" + um.Groups[2].Value : s;
        return s;
    }
    static string AssignTilde(string s, bool quoted)
    {
        if (quoted) return s;
        if (s == "~" || s.StartsWith("~/", StringComparison.Ordinal)) return "/downloads" + s.Substring(1);
        return Regex.Replace(s, "(^|:)~(?=/|:|$)", "$1/downloads");   /* PATH-style a:~/b - in an assignment's value only */
    }
    static readonly Regex VarRx = new Regex(@"\$(\{(?:[^{}]|\{[^{}]*\})*\}|\?|#|@|\*|\$|\d|[A-Za-z_][A-Za-z0-9_]*)");   /* round 6 D2-4: ${x:-${y}} - one level of nesting */
    // $VARS in the plain parts, $(command) run and its output put in (trailing newlines off), $((math)) worked out
    // review 1.1.6 (security #9): one expanded word is never bigger than what one command may print (8 M characters) -
    // a=$a$a doubling, or a huge ${x} - so no variable can grow past the app's memory budget
    // (QA 29 Nov: checked as it grows - many $v of a big v never build the whole thing first)
    string Subst(string s, ShCtx c) { string r = Subst0(s, c); if (r.Length > ShMaxCap) throw new ShTooBig(); return r; }
    string Subst0(string s, ShCtx c)
    {
        var sb = new StringBuilder(); int i = 0;
        while (i < s.Length)
        {
            int a = s.IndexOfAny(new[] { '\u0005', '\u0007' }, i); string plain = a < 0 ? s.Substring(i) : s.Substring(i, a - i);
            int at = 0;
            for (var m = VarRx.Match(plain); m.Success; m = m.NextMatch())
            {
                string g = m.Groups[1].Value; sb.Append(plain, at, m.Index - at).Append(g.StartsWith("{", StringComparison.Ordinal) ? Param(g.Substring(1, g.Length - 2), c) : Var(g, c)); at = m.Index + m.Length;
                if (sb.Length > ShMaxCap) throw new ShTooBig();
            }
            sb.Append(plain, at, plain.Length - at);
            if (a < 0) break;
            int e = s.IndexOf('\u0006', a); if (e < 0) e = s.Length;
            string inner = s.Substring(a + 1, e - a - 1);
            if (s[a] == '\u0005')
            {
                if (substDepth >= 40) throw new FormatException("$( ) nested more than 40 deep");   /* #56 */
                substDepth++; int saveLoop = loopDepth; loopDepth = 0;
                try
                {
                    var cap = ShCapture(c); var cc = new ShCtx { Job = c.Job, Out = cap, In = c.In, Args = c.Args, Script = true, Frame = c.Frame != null ? new Dictionary<string, string>(c.Frame, StringComparer.Ordinal) : null };   /* review NH-4: local works inside $( ) in a function */
                    int ex = InSub(() => ShRunText(inner, cc)); Env.LastExit = ex; lastSubstExit = ex;
                    sb.Append(cap.Cap.ToString().Replace("\r", "").TrimEnd('\n'));
                }
                finally { substDepth--; loopDepth = saveLoop; }
            }
            else sb.Append(MathOf(MathPrep(inner, c), c).ToString(CultureInfo.InvariantCulture));
            if (sb.Length > ShMaxCap) throw new ShTooBig();
            i = e + 1;
        }
        return sb.ToString().Replace("\u0010", "");
    }
    // ${NAME} ${#NAME} ${NAME:-w} ${NAME:=w} ${NAME:+w} ${NAME:?w} ${NAME#p} ${NAME##p} ${NAME%p} ${NAME%%p} ${NAME/p/r}
    // ${NAME//p/r} ${NAME:off:len} (#57) - a form it doesn't know is an error, not literal text
    string Param(string e, ShCtx c)
    {
        var ar = Regex.Match(e, @"^([#!])?([A-Za-z_][A-Za-z0-9_]*)\[([^\]]+)\]$");   /* ${a[1]} ${a[@]} ${#a[@]} ${!a[@]} ${#a[2]} */
        if (ar.Success)
        {
            List<string> arr; string nm = ar.Groups[2].Value, idx = ar.Groups[3].Value, pre = ar.Groups[1].Value;
            lock (Env.Vars) { Env.Arrs.TryGetValue(nm, out arr); arr = arr != null ? arr.ToList() : null; }
            if (arr == null) { string v0 = Var(nm, c); arr = v0 == "" ? new List<string>() : new List<string> { v0 }; }
            if (idx == "@" || idx == "*") return pre == "#" ? arr.Count(z => z != null).ToString(CultureInfo.InvariantCulture) : pre == "!" ? string.Join(" ", Enumerable.Range(0, arr.Count).Where(z => arr[z] != null)) : string.Join(" ", arr.Where(z => z != null));
            long k = MathOf(MathPrep(idx, c), c); if (k < 0) k += arr.Count;
            string el = (k >= 0 && k < arr.Count ? arr[(int)k] : null) ?? "";
            return pre == "#" ? el.Length.ToString(CultureInfo.InvariantCulture) : el;
        }
        if (e.Length > 1 && e[0] == '#' && Regex.IsMatch(e.Substring(1), @"^([A-Za-z_][A-Za-z0-9_]*|\d+)$")) return Var(e.Substring(1), c).Length.ToString(CultureInfo.InvariantCulture);
        var m = Regex.Match(e, @"^([A-Za-z_][A-Za-z0-9_]*|\d+|[?#@$])(.*)$", RegexOptions.Singleline);
        if (!m.Success) throw new FormatException("${" + e + "}: bad substitution");
        string name = m.Groups[1].Value, rest = m.Groups[2].Value, val = Var(name, c); bool set; lock (Env.Vars) set = Env.Vars.ContainsKey(name) || val != "";
        if (rest == "") return val;
        Func<string, string> word = w => Subst(w, c).Replace('\u0001', '$');
        var op = Regex.Match(rest, @"^(:?[-=+?])(.*)$", RegexOptions.Singleline);
        if (op.Success)
        {
            bool colon = op.Groups[1].Value.StartsWith(":", StringComparison.Ordinal), empty = colon ? val == "" : !set; string w = op.Groups[2].Value;
            switch (op.Groups[1].Value.TrimStart(':'))
            {
                case "-": return empty ? word(w) : val;
                case "=": if (empty) { if (Env.RO.Contains(name)) throw new FormatException(name + ": readonly variable"); string nv = word(w); lock (Env.Vars) Env.Vars[name] = nv; return nv; } return val;
                case "+": return empty ? "" : word(w);
                case "?": if (empty) throw new FormatException(name + ": " + (w == "" ? "not set" : word(w))); return val;
            }
        }
        var cut = Regex.Match(rest, @"^(##|#|%%|%)(.*)$", RegexOptions.Singleline);
        if (cut.Success)
        {
            // one anchored match per form: # shortest and ## longest from the start, % shortest and %% longest from the end
            // (matched right to left) - never a match tried at every length
            string how = cut.Groups[1].Value; bool suffix = how[0] == '%', longest = how.Length == 2;
            string pat = GlobRx(word(cut.Groups[2].Value), !longest);
            if (c.Job.Cancel) throw new ShCancel();
            var rx = new Regex(suffix ? "(?:" + pat + ")\\z" : "\\A(?:" + pat + ")", RegexOptions.Singleline | (suffix ? RegexOptions.RightToLeft : RegexOptions.None), TimeSpan.FromSeconds(2));
            var cm = rx.Match(val);
            if (!cm.Success) return val;
            return suffix ? val.Substring(0, cm.Index) : val.Substring(cm.Length);
        }
        // round 6 D2-18: \/ in the pattern is a slash; & in the replacement is what matched (\& a plain &), as bash 5.2
        var rep = Regex.Match(rest, @"^(//?)((?:\\.|[^/\\])*)(?:/(.*))?$", RegexOptions.Singleline);
        if (rep.Success)
        {
            var rx = new Regex(GlobRx(word(rep.Groups[2].Value.Replace("\\/", "/"))), RegexOptions.Singleline, TimeSpan.FromSeconds(2)); string to = word(rep.Groups[3].Value);
            string rto = to.Replace("$", "$$").Replace("\\&", "\u0002").Replace("&", "$0").Replace("\u0002", "&");
            return rep.Groups[1].Value == "//" ? rx.Replace(val, rto) : rx.Replace(val, rto, 1);
        }
        var sub = Regex.Match(rest, @"^:\s*(-?\d+)(?::(\d+))?$");
        if (sub.Success)
        {
            int off = ClampInt(sub.Groups[1].Value); if (off < 0) off = Math.Max(0, val.Length + off); off = Math.Min(off, val.Length);
            int len = sub.Groups[2].Success ? ClampInt(sub.Groups[2].Value) : val.Length - off;
            return val.Substring(off, Math.Max(0, Math.Min(len, val.Length - off)));
        }
        // 29 Nov: case - ${x^^} all upper, ${x,,} all lower, ${x^} / ${x,} just the first letter (bash 4)
        if (rest == "^^") return val.ToUpperInvariant(); if (rest == ",,") return val.ToLowerInvariant();
        if (rest == "^") return val == "" ? val : char.ToUpperInvariant(val[0]) + val.Substring(1); if (rest == ",") return val == "" ? val : char.ToLowerInvariant(val[0]) + val.Substring(1);
        throw new FormatException("${" + e + "}: bad substitution");
    }
    // round 6 D2-5: * ? and [abc] [a-z] [!x] classes, the same in file names, find -name, case and ${v#pat}; \u0011 \u0012 \u0013
    // are a * ? [ that was quoted - a plain character, never a wildcard (D2-2)
    static string GlobRx(string p) { return GlobRx(p, false); }
    // lazy: * matches as little as it can (${x#pat} and ${x%pat})
    static string GlobRx(string p, bool lazy)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < p.Length; i++)
        {
            char ch = p[i];
            if (ch == '*') sb.Append(lazy ? ".*?" : ".*"); else if (ch == '?') sb.Append('.');
            else if (ch == '\u0011') sb.Append("\\*"); else if (ch == '\u0012') sb.Append("\\?"); else if (ch == '\u0013') sb.Append("\\[");
            else if (ch == '[')
            {
                int j = i + 1; if (j < p.Length && (p[j] == '!' || p[j] == '^')) j++; if (j < p.Length && p[j] == ']') j++;
                while (j < p.Length && p[j] != ']') j++;
                if (j >= p.Length) { sb.Append("\\["); continue; }
                string body = p.Substring(i + 1, j - i - 1); bool neg = body.StartsWith("!", StringComparison.Ordinal) || body.StartsWith("^", StringComparison.Ordinal); if (neg) body = body.Substring(1);
                sb.Append('[').Append(neg ? "^" : "").Append(body.Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]")).Append(']'); i = j;
            }
            else sb.Append(Regex.Escape(ch.ToString()));
        }
        return sb.ToString();
    }
    static bool HasGlob(string s) { return s.IndexOf('*') >= 0 || s.IndexOf('?') >= 0 || (s.IndexOf('[') >= 0 && s.IndexOf(']', s.IndexOf('[') + 1) > 0); }
    static string Unmark(string s) { return s.Replace('\u0011', '*').Replace('\u0012', '?').Replace('\u0013', '['); }
    // a case pattern as written: the quoted parts (and what their $vars hold) match literally, the rest is a glob - so
    // *"$x"* means "contains x", like bash
    string CasePattern(Tok pat, ShCtx c)
    {
        string w = pat.W, m = pat.M ?? new string(pat.Q ? '1' : '0', w.Length); var sb = new StringBuilder(); int i = 0;
        while (i < w.Length)
        {
            char kind = i < m.Length ? m[i] : '0'; int j = i; while (j < w.Length && (j < m.Length ? m[j] : '0') == kind) j++;
            string part = Subst(w.Substring(i, j - i), c).Replace('\u0001', '$');
            if (kind == '1') foreach (char ch in part) { if ("*?[]\\".IndexOf(ch) >= 0) sb.Append('\\'); sb.Append(ch); } else sb.Append(part);
            i = j;
        }
        return sb.ToString();
    }
    // a case pattern: * ? and [abc] / [!a-z] (^ is an ordinary member, as in bash)
    static bool PatternMatch(string pat, string text)
    {
        var sb = new StringBuilder("^");
        for (int i = 0; i < pat.Length; i++)
        {
            char ch = pat[i];
            if (ch == '*') sb.Append(".*"); else if (ch == '?') sb.Append('.');
            else if (ch == '[' && pat.IndexOf(']', i + 2) > 0) { int e = pat.IndexOf(']', i + 2); string set = pat.Substring(i + 1, e - i - 1); bool neg = set.StartsWith("!", StringComparison.Ordinal); if (neg) set = set.Substring(1); set = set.Replace("\\", "\\\\").Replace("^", "\\^"); sb.Append('[').Append(neg ? "^" : "").Append(set).Append(']'); i = e; }
            else if (ch == '\\' && i + 1 < pat.Length) sb.Append(Regex.Escape(pat[++i].ToString()));
            else sb.Append(Regex.Escape(ch.ToString()));
        }
        try { return Regex.IsMatch(text, sb.Append('$').ToString(), RegexOptions.Singleline, TimeSpan.FromSeconds(1)); } catch (ArgumentException) { return pat == text; }
    }
    // inside $(( )): $(command), `command` and ${...} worked out first - $(( n * $(fact $((n-1))) ))
    [ThreadStatic] static int mathPrepDepth;
    string MathPrep(string e, ShCtx c)
    {
        if (mathPrepDepth >= 40) throw new FormatException("$(( )) nested more than 40 deep");
        mathPrepDepth++; try { return MathPrep1(e, c); } finally { mathPrepDepth--; }
    }
    string MathPrep1(string e, ShCtx c)
    {
        if (e.IndexOf("$(", StringComparison.Ordinal) < 0 && e.IndexOf("${", StringComparison.Ordinal) < 0 && e.IndexOf('`') < 0) return e;
        var sb = new StringBuilder();
        for (int i = 0; i < e.Length; i++)
        {
            bool dollar = e[i] == '$' && i + 1 < e.Length && (e[i + 1] == '(' || e[i + 1] == '{');
            if (!dollar && e[i] != '`') { sb.Append(e[i]); continue; }
            if (e[i] == '`') { int q = e.IndexOf('`', i + 1); if (q < 0) throw new FormatException("a ` isn't closed"); sb.Append(Subst("\u0005" + e.Substring(i + 1, q - i - 1) + "\u0006", c)); i = q; continue; }
            char open = e[i + 1], close = open == '(' ? ')' : '}'; int d = 0, j = i + 1;
            for (; j < e.Length; j++) { if (e[j] == open) d++; else if (e[j] == close && --d == 0) break; }
            if (j >= e.Length) throw new FormatException("a $" + open + " isn't closed");
            string body = e.Substring(i + 2, j - i - 2);
            if (open == '{') sb.Append(Param(body, c));
            else if (body.StartsWith("(", StringComparison.Ordinal) && body.EndsWith(")", StringComparison.Ordinal)) sb.Append(MathOf(MathPrep(body.Substring(1, body.Length - 2), c), c).ToString(CultureInfo.InvariantCulture));
            else sb.Append(Subst("\u0005" + body + "\u0006", c).Trim());
            i = j;
        }
        return sb.ToString();
    }
    // $(( )): whole numbers; + - * / % ** ( ) == != < <= > >= && || ! and names or $names (empty = 0). && and || don't work out
    // the side they don't need (#24): $((x && 10/x)) is safe.
    long MathOf(string e, ShCtx c)
    {
        // round 6 D2-9/D2-10: 0x1F, 2#101, 010 (octal, as bash), bitwise & | ^ ~ << >>, a ? b : c, ++ --, = += -= *= /= %= <<= >>= &= |= ^=
        var toks = Regex.Matches(e, @"\s*(0[xX][0-9a-fA-F]+|\d+#[0-9a-zA-Z@_]+|\d+|\$?[A-Za-z_][A-Za-z0-9_]*|\$\d|<<=|>>=|\*\*|\+\+|--|\+=|-=|\*=|/=|%=|&=|\|=|\^=|<<|>>|==|!=|<=|>=|&&|\|\||[-+*/%()<>!~&|^?:=])").Cast<Match>().Select(m => m.Groups[1].Value).ToList();
        if (string.Join("", toks) != Regex.Replace(e, @"\s+", "")) throw new FormatException("$((" + e + ")): not a sum this shell can do");
        { int dp = 0, run = 0; foreach (var t0 in toks) { if (t0 == "(") dp++; else if (t0 == ")") dp--; run = t0 == "-" || t0 == "+" || t0 == "!" || t0 == "(" ? run + 1 : 0; if (dp > 200 || run > 400) throw new FormatException("$(( )): nested more than 200 deep"); } }   /* #56: a bounded depth, never a stack overflow */
        int k = 0, skip = 0; Func<int, long> bin = null; Func<long> unary = null; Func<long> expr = null;
        Func<string, long> lit = t =>
        {
            long n;
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) { if (long.TryParse(t.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out n)) return n; throw new FormatException("$((" + e + ")): " + t + " is too big"); }
            int hash = t.IndexOf('#');
            if (hash > 0) { int b = ClampInt(t.Substring(0, hash)); if (b < 2 || b > 64) throw new FormatException("$((" + e + ")): base " + b + " (2 to 64)"); long v2 = 0; foreach (char ch in t.Substring(hash + 1)) { int d = ch >= '0' && ch <= '9' ? ch - '0' : ch >= 'a' && ch <= 'z' ? ch - 'a' + 10 : ch >= 'A' && ch <= 'Z' ? (b <= 36 ? ch - 'A' + 10 : ch - 'A' + 36) : ch == '@' ? 62 : 63; if (d >= b) throw new FormatException("$((" + e + ")): " + t + " - " + ch + " isn't a base-" + b + " digit"); if (v2 > (long.MaxValue - d) / b) throw new FormatException("$((" + e + ")): " + t + " is too big"); v2 = v2 * b + d; }   /* QA 29 Nov: never wraps round */ return v2; }
            if (t.Length > 1 && t[0] == '0') { long v8 = 0; foreach (char ch in t) { if (ch > '7') throw new FormatException("$((" + e + ")): " + t + " - a number starting with 0 is octal (digits 0-7)"); if (v8 > (long.MaxValue - (ch - '0')) / 8) throw new FormatException("$((" + e + ")): " + t + " is too big"); v8 = v8 * 8 + (ch - '0'); } return v8; }
            if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n;
            throw new FormatException("$((" + e + ")): " + t + " is too big");
        };
        Func<string, bool> isName = t => Regex.IsMatch(t, "^[A-Za-z_][A-Za-z0-9_]*$");
        Action<string, long> setv = (nm, v) => { if (skip > 0) return; if (Env.RO.Contains(nm)) throw new FormatException(nm + ": readonly variable"); lock (Env.Vars) Env.Vars[nm] = v.ToString(CultureInfo.InvariantCulture); };
        Func<string, long> val = w => { long v; return long.TryParse(Var(w.TrimStart('$'), c).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : 0; };
        unary = () =>
        {
            if (k >= toks.Count) throw new FormatException("$((" + e + ")): ends too soon");
            string t = toks[k++];
            if (t == "-") return -unary(); if (t == "+") return unary(); if (t == "!") return unary() == 0 ? 1 : 0; if (t == "~") return ~unary();
            if ((t == "++" || t == "--") && k < toks.Count && isName(toks[k])) { string nm = toks[k++]; long v0 = val(nm) + (t == "++" ? 1 : -1); setv(nm, v0); return v0; }
            if (isName(t) && k < toks.Count && (toks[k] == "++" || toks[k] == "--")) { string op2 = toks[k++]; long v0 = val(t); setv(t, v0 + (op2 == "++" ? 1 : -1)); return v0; }
            if (t == "(") { long v = expr(); if (k >= toks.Count || toks[k] != ")") throw new FormatException("$((" + e + ")): a ( isn't closed"); k++; return v; }
            if (char.IsDigit(t[0])) return lit(t);
            if (Regex.IsMatch(t, @"^\$?[A-Za-z_0-9]")) return val(t);
            throw new FormatException("$((" + e + ")): unexpected " + t);
        };
        var prec = new Dictionary<string, int> { { "||", 1 }, { "&&", 2 }, { "|", 3 }, { "^", 4 }, { "&", 5 }, { "==", 6 }, { "!=", 6 }, { "<", 7 }, { "<=", 7 }, { ">", 7 }, { ">=", 7 }, { "<<", 8 }, { ">>", 8 }, { "+", 9 }, { "-", 9 }, { "*", 10 }, { "/", 10 }, { "%", 10 }, { "**", 11 } };
        int depthA = 0;
        bin = min =>
        {
            if (++depthA > 400) throw new FormatException("$((" + (e.Length > 40 ? e.Substring(0, 40) + "…" : e) + ")): nested too deep (400 levels)");   /* review #56: ** chains and ((((...)))) can't overflow the stack */
            try {
            long l = unary();
            while (k < toks.Count && prec.ContainsKey(toks[k]) && prec[toks[k]] >= min)
            {
                string op = toks[k++];
                if ((op == "&&" && l == 0) || (op == "||" && l != 0)) { skip++; bin(prec[op] + 1); skip--; l = op == "||" ? 1 : 0; continue; }
                long r = bin(op == "**" ? prec[op] : prec[op] + 1);
                switch (op)
                {
                    case "+": l += r; break; case "-": l -= r; break; case "*": l *= r; break;
                    case "/": if (r == 0) { if (skip > 0) { l = 0; break; } throw new DivideByZeroException("$((" + e + ")): division by 0"); } l = Quot(l, r, false, e); break;
                    case "%": if (r == 0) { if (skip > 0) { l = 0; break; } throw new DivideByZeroException("$((" + e + ")): division by 0"); } l = Quot(l, r, true, e); break;
                    case "**": { long p0 = 1; for (long q = 0; q < r && q < 64; q++) p0 *= l; l = p0; break; }
                    case "==": l = l == r ? 1 : 0; break; case "!=": l = l != r ? 1 : 0; break;
                    case "<": l = l < r ? 1 : 0; break; case "<=": l = l <= r ? 1 : 0; break; case ">": l = l > r ? 1 : 0; break; case ">=": l = l >= r ? 1 : 0; break;
                    case "&&": l = l != 0 && r != 0 ? 1 : 0; break; case "||": l = l != 0 || r != 0 ? 1 : 0; break;
                    case "|": l |= r; break; case "^": l ^= r; break; case "&": l &= r; break; case "<<": l = l << (int)(r & 63); break; case ">>": l = l >> (int)(r & 63); break;
                }
            }
            return l;
            } finally { depthA--; }
        };
        var assignOps = new HashSet<string> { "=", "+=", "-=", "*=", "/=", "%=", "<<=", ">>=", "&=", "|=", "^=" };
        expr = () =>
        {
            if (k + 1 < toks.Count && isName(toks[k]) && assignOps.Contains(toks[k + 1]))
            {
                string nm = toks[k], op = toks[k + 1]; k += 2; long r = expr(), l = op == "=" ? 0 : val(nm), v;
                switch (op)
                {
                    case "=": v = r; break; case "+=": v = l + r; break; case "-=": v = l - r; break; case "*=": v = l * r; break;
                    case "/=": case "%=": if (r == 0) { if (skip > 0) { v = 0; break; } throw new DivideByZeroException("$((" + e + ")): division by 0"); } v = Quot(l, r, op == "%=", e); break;
                    case "<<=": v = l << (int)(r & 63); break; case ">>=": v = l >> (int)(r & 63); break; case "&=": v = l & r; break; case "|=": v = l | r; break; default: v = l ^ r; break;
                }
                setv(nm, v); return v;
            }
            long cnd = bin(0);
            if (k < toks.Count && toks[k] == "?")
            {
                k++; long a1, b1;
                if (cnd != 0) { a1 = expr(); if (k >= toks.Count || toks[k] != ":") throw new FormatException("$((" + e + ")): ? needs its :"); k++; skip++; try { b1 = expr(); } finally { skip--; } return a1; }
                skip++; try { a1 = expr(); } finally { skip--; } if (k >= toks.Count || toks[k] != ":") throw new FormatException("$((" + e + ")): ? needs its :"); k++; b1 = expr(); return b1;
            }
            return cnd;
        };
        if (toks.Count == 0) return 0;
        long res = expr(); if (k != toks.Count) throw new FormatException("$((" + e + ")): unexpected " + toks[k]);
        return res;
    }
    // the smallest number over -1 is past the largest (.NET throws OverflowException, which would end the line): an error of the sum
    static long Quot(long l, long r, bool rem, string e)
    {
        if (l == long.MinValue && r == -1) throw new FormatException("$((" + e + ")): the result is too big");
        return rem ? l % r : l / r;
    }
    static readonly Random shRnd = new Random();
}
