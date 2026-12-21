// VeraXfer Terminal: ported from AdeeboMeter's Terminal (ShellAwk.cs), whole.
#nullable disable
// CA5394: Random here shuffles text (sort -R, shuf), gives $RANDOM and awk's rand(): never a key, a token or anything secret.
#pragma warning disable CA5394
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Terminal;

// awk for Terminal (shell scrutiny #28/#29/#74): a small, honest awk - BEGIN and END run once, patterns (/re/, comparisons,
// && || !), expressions with concatenation and arithmetic, fields ($1, $NF, $(i+1), assignable), variables, arrays
// (count[$1]++ ... for (k in count)), if / while / for, next / exit / break / continue, print and printf, and the usual
// functions: length substr index split tolower toupper sprintf int sqrt sub gsub match. FS " " (the default) splits on runs of
// whitespace, one other character splits on it, anything longer is a regular expression. What it doesn't know it says so.
sealed class ShellAwk
{
    public Action<string> Out; public Func<bool> Cancelled;
    readonly Dictionary<string, string> vars = new Dictionary<string, string>(StringComparer.Ordinal);
    readonly Dictionary<string, Dictionary<string, string>> arrs = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
    List<string> f = new List<string> { "" }; long nr, fnr; long steps;
    internal bool BeginOnly { get { return rules.Count == 0 && ends.Count == 0; } }   /* test6: awk 'BEGIN{...}' reads nothing (POSIX), so it never asks for input */
    readonly List<Action> begins = new List<Action>(), ends = new List<Action>(); readonly List<KeyValuePair<Func<bool>, Action>> rules = new List<KeyValuePair<Func<bool>, Action>>();
    sealed class Next : Exception { } sealed class NextFile : Exception { } sealed class Exit : Exception { public int Code; } sealed class Brk : Exception { } sealed class Cont : Exception { }
    sealed class LV { public Func<string> Get; public Action<string> Set; public string Name; }   /* Name: a plain variable (not a field or an array cell) */
    // hunters17 shell L14: variables that hold a string constant ("10") compare as strings, as POSIX says - set by each assignment
    readonly HashSet<string> strVars = new HashSet<string>(StringComparer.Ordinal);

    public ShellAwk(string program, string fs, IEnumerable<KeyValuePair<string, string>> pre)
    {
        vars["FS"] = fs ?? " "; vars["OFS"] = " "; vars["ORS"] = "\n"; vars["SUBSEP"] = "\u001c";
        foreach (var kv in pre) vars[kv.Key] = kv.Value;
        toks = Lex(program); Program();
    }
    // runs the program over the lines; the exit code
    public int Run(IEnumerable<string> lines) { return Run(new[] { new KeyValuePair<string, IEnumerable<string>>("", lines) }); }
    // file by file: FNR starts again and FILENAME is its name; NR runs on (a finding of the shell fix check)
    bool inEnd;
    public int Run(IEnumerable<KeyValuePair<string, IEnumerable<string>>> inputs)
    {
        try
        {
            try { foreach (var b in begins) b(); } catch (Next) { throw new FormatException("next can't be used in BEGIN"); } catch (NextFile) { throw new FormatException("nextfile can't be used in BEGIN"); }
            if (rules.Count > 0 || ends.Count > 0)
                foreach (var inp in inputs)
                {
                    vars["FILENAME"] = inp.Key; fnr = 0;
                    try
                    {
                        foreach (var line in inp.Value)
                        {
                            nr++; fnr++; SetRecord(line);
                            if ((nr & 0x3FF) == 0) Watch(nr);   /* QA 29 Nov: Ctrl+C and the memory guard on every 1024th line, even when no rule loops or prints */
                            try { foreach (var r in rules) if (r.Key == null || r.Key()) r.Value(); }
                            catch (Next) { }
                        }
                    }
                    catch (NextFile) { }
                }
            inEnd = true;
            try { foreach (var e in ends) e(); } catch (Next) { throw new FormatException("next can't be used in END"); } catch (NextFile) { throw new FormatException("nextfile can't be used in END"); }
            return 0;
        }
        // exit in BEGIN or a rule runs END once; exit inside END stops there (hunt-5: END used to run a second time)
        catch (Exit x) { if (!inEnd && x.Code != 130) { inEnd = true; try { foreach (var e in ends) e(); } catch (Exit x2) { return x2.Code; } catch (Next) { } } return x.Code; }
        catch (Brk) { throw new FormatException("break outside a loop"); }
        catch (Cont) { throw new FormatException("continue outside a loop"); }
    }
    void Tick() { if (++steps > 20000000) throw new FormatException("stopped after 20 million steps (an endless loop?)"); if ((steps & 0xFFFF) == 0) Watch(steps); }
    void Watch(long n)
    {
        if (Cancelled != null && Cancelled()) throw new Exit { Code = 130 };
        if ((n & 0xFFFF) == 0 && GC.GetTotalMemory(false) > 200L * 1048576) throw new FormatException("the arrays hold over 200 MB - stopped to keep AdeeboMeter light (count fewer keys, or narrow the input with grep first)");
    }
    // QA 29 Nov: the parser nests at most 100 deep - ( ! - $ if while for ?: and a=b=c (a StackOverflowException can't be caught)
    int depth;
    void Deep() { if (++depth > 100) throw new FormatException("nested more than 100 deep"); }
    // and a regex is built once, not per line (FS, split, match, sub, gsub)
    readonly Dictionary<string, Regex> rxs = new Dictionary<string, Regex>(StringComparer.Ordinal);
    Regex Rx(string s) { Regex r; if (rxs.TryGetValue(s, out r)) return r; if (rxs.Count > 64) rxs.Clear(); return rxs[s] = new Regex(s, RegexOptions.None, TimeSpan.FromSeconds(2)); }

    // ---------- values: strings that are numbers when they look like one
    static readonly Regex NumLex = new Regex(@"\G(\d+\.?\d*|\.\d+)([eE][-+]?\d+)?", RegexOptions.CultureInvariant);
    static readonly Regex NumRx = new Regex(@"^\s*[-+]?(\d+\.?\d*|\.\d+)([eE][-+]?\d+)?", RegexOptions.CultureInvariant);
    static double Num(string s) { var m = NumRx.Match(s ?? ""); double d; return m.Success && double.TryParse(m.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : 0; }
    static bool LooksNum(string s) { s = (s ?? "").Trim(); double d; return s != "" && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d); }
    static string Str(double d) { if (double.IsNaN(d)) return "nan"; if (double.IsInfinity(d)) return d > 0 ? "inf" : "-inf"; if (d == Math.Floor(d) && Math.Abs(d) < 1e16) return ((long)d).ToString(CultureInfo.InvariantCulture); if (d == Math.Floor(d) && Math.Abs(d) < 1e30) return d.ToString("F0", CultureInfo.InvariantCulture); return d.ToString("G6", CultureInfo.InvariantCulture); }   /* hunters17 shell L13: whole numbers print whole, as gawk (1e16 was 1E+16) */
    static bool True(string s) { return LooksNum(s) ? Num(s) != 0 : s != ""; }

    // ---------- records and fields
    void SetRecord(string line) { f = new List<string> { line }; f.AddRange(Split(line, Var("FS"))); }
    IEnumerable<string> Split(string s, string fs)
    {
        if (fs == " ") return s.Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (s == "") return new string[0];
        if (fs.Length == 1 && fs != "\\") return s.Split(fs[0]);
        return Rx(fs).Split(s);
    }
    // hunters17 low: a field number or NF from a number like 1e20 became int.MinValue, and NF=2000000000 added two billion
    // empty fields - both are an error now, as in gawk ("too large")
    const int MaxField = 100000;
    static int FieldNo(double d) { if (double.IsNaN(d) || d < 0) throw new FormatException("a field number below 0"); if (d > MaxField) throw new FormatException("a field number over 100,000"); return (int)d; }
    string Field(int i) { if (i < 0) throw new FormatException("a field number below 0"); return i < f.Count ? f[i] : ""; }
    void SetField(int i, string v)
    {
        if (i == 0) { SetRecord(v); return; }
        if (i > MaxField) throw new FormatException("a field number over 100,000");
        while (f.Count <= i) f.Add(""); f[i] = v; f[0] = string.Join(Var("OFS"), f.Skip(1));
    }
    string Var(string n)
    {
        switch (n) { case "NR": return nr.ToString(CultureInfo.InvariantCulture); case "FNR": return fnr.ToString(CultureInfo.InvariantCulture); case "NF": return (f.Count - 1).ToString(CultureInfo.InvariantCulture); }
        string v; return vars.TryGetValue(n, out v) ? v : "";
    }
    void SetVar(string n, string v)
    {
        if (n == "NF") { int k = FieldNo(Num(v)); while (f.Count - 1 > k && f.Count > 1) f.RemoveAt(f.Count - 1); while (f.Count - 1 < k) f.Add(""); f[0] = string.Join(Var("OFS"), f.Skip(1)); return; }
        if (n == "NR") { nr = (long)Num(v); return; }
        if (n == "FNR") { fnr = (long)Num(v); return; }
        vars[n] = v;
    }
    Dictionary<string, string> Arr(string n) { Dictionary<string, string> a; if (!arrs.TryGetValue(n, out a)) arrs[n] = a = new Dictionary<string, string>(StringComparer.Ordinal); return a; }

    // ---------- tokens
    enum K { Num, Str, Re, Id, Op, Sep, End }
    sealed class Tk { public K K; public string S; public override string ToString() { return S; } }
    readonly List<Tk> toks; int p;
    static List<Tk> Lex(string s)
    {
        var l = new List<Tk>(); int i = 0;
        Func<bool> valueBefore = () => { if (l.Count == 0) return false; var t = l[l.Count - 1]; return t.K == K.Num || t.K == K.Str || (t.K == K.Id && !Keywords.Contains(t.S)) || t.S == ")" || t.S == "]" || t.S == "$" || t.S == "++" || t.S == "--"; };
        while (i < s.Length)
        {
            char ch = s[i];
            if (ch == ' ' || ch == '\t' || ch == '\r') { i++; continue; }
            if (ch == '\\' && i + 1 < s.Length && s[i + 1] == '\n') { i += 2; continue; }
            if (ch == '\n' || ch == ';') { l.Add(new Tk { K = K.Sep, S = ch == ';' ? ";" : "\n" }); i++; continue; }
            if (ch == '#') { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (char.IsDigit(ch) || (ch == '.' && i + 1 < s.Length && char.IsDigit(s[i + 1]))) { var m = NumLex.Match(s, i);   /* hunters17 shell L15: matched in place - Substring(i) copied the rest of the program per number */ l.Add(new Tk { K = K.Num, S = m.Value }); i += m.Length; continue; }
            if (char.IsLetter(ch) || ch == '_') { int j = i; while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_')) j++; l.Add(new Tk { K = K.Id, S = s.Substring(i, j - i) }); i = j; continue; }
            if (ch == '"')
            {
                var sb = new StringBuilder(); i++;
                while (i < s.Length && s[i] != '"') { if (s[i] == '\\' && i + 1 < s.Length) { char n = s[++i]; sb.Append(n == 'n' ? '\n' : n == 't' ? '\t' : n == 'r' ? '\r' : n == '\\' ? '\\' : n == '"' ? '"' : n == '/' ? '/' : n); if (n != 'n' && n != 't' && n != 'r' && n != '\\' && n != '"' && n != '/') sb.Insert(sb.Length - 1, '\\'); i++; continue; } sb.Append(s[i++]); }
                if (i >= s.Length) throw new FormatException("a \" isn't closed"); i++; l.Add(new Tk { K = K.Str, S = sb.ToString() }); continue;
            }
            if (ch == '/' && !valueBefore())
            {
                var sb = new StringBuilder(); i++;
                while (i < s.Length && s[i] != '/') { if (s[i] == '\\' && i + 1 < s.Length) { if (s[i + 1] == '/') { sb.Append('/'); i += 2; continue; } sb.Append(s[i]).Append(s[i + 1]); i += 2; continue; } sb.Append(s[i++]); }
                if (i >= s.Length) throw new FormatException("a /regex/ isn't closed"); i++; l.Add(new Tk { K = K.Re, S = sb.ToString() }); continue;
            }
            string[] ops = { "+=", "-=", "*=", "/=", "%=", "^=", "==", "!=", "<=", ">=", "&&", "||", "++", "--", "!~", "**" };
            string two = i + 1 < s.Length ? s.Substring(i, 2) : "";
            if (ops.Contains(two)) { l.Add(new Tk { K = K.Op, S = two == "**" ? "^" : two }); i += 2; continue; }
            if ("+-*/%^=<>!~(){}[],$?:".IndexOf(ch) >= 0) { l.Add(new Tk { K = K.Op, S = ch.ToString() }); i++; continue; }
            throw new FormatException("unexpected '" + ch + "'");
        }
        l.Add(new Tk { K = K.End, S = "" }); return l;
    }
    Tk Peek(int k = 0) { return toks[Math.Min(p + k, toks.Count - 1)]; }
    bool Is(string s) { var t = Peek(); return (t.K == K.Op || t.K == K.Id) && t.S == s; }
    void Expect(string s) { if (!Is(s)) throw new FormatException("expected '" + s + "' near '" + Peek().S + "'"); p++; }
    void Seps() { while (Peek().K == K.Sep) p++; }
    void Nls() { while (Peek().K == K.Sep && Peek().S == "\n") p++; }

    // ---------- program: BEGIN { } · pattern { } · { } · END { }
    void Program()
    {
        Seps();
        while (Peek().K != K.End)
        {
            if (Is("BEGIN")) { p++; Nls(); begins.Add(Block()); }
            else if (Is("END")) { p++; Nls(); ends.Add(Block()); }
            else if (Is("{")) rules.Add(new KeyValuePair<Func<bool>, Action>(null, Block()));
            else
            {
                var e = Expr(true); Func<bool> pat = () => True(e());
                if (Is(",")) throw new FormatException("range patterns (p1, p2) aren't supported here");
                rules.Add(new KeyValuePair<Func<bool>, Action>(pat, Is("{") ? Block() : () => Print(new List<Func<string>>())));
            }
            Seps();
        }
    }
    Action Block()
    {
        Expect("{"); var l = new List<Action>(); Seps();
        while (!Is("}")) { if (Peek().K == K.End) throw new FormatException("a { isn't closed"); l.Add(Stmt()); Seps(); }
        p++; return () => { foreach (var a in l) a(); };
    }
    Action Simple(Action a) { if (!(Peek().K == K.Sep || Is("}") || Peek().K == K.End)) throw new FormatException("unexpected '" + Peek().S + "'"); return a; }
    Action Stmt() { Deep(); try { return Stmt0(); } finally { depth--; } }
    Action Stmt0()
    {
        Tick();
        if (Is("{")) return Block();
        if (Is("if"))
        {
            p++; Expect("("); var c = Expr(true); Expect(")"); Nls(); var then = Stmt(); int save = p; Seps(); Action els = null;
            if (Is("else")) { p++; Nls(); els = Stmt(); } else p = save;
            return () => { if (True(c())) then(); else if (els != null) els(); };
        }
        if (Is("while"))
        {
            p++; Expect("("); var c = Expr(true); Expect(")"); Nls(); var body = Stmt();
            return () => { while (True(c())) { Tick(); try { body(); } catch (Brk) { break; } catch (Cont) { } } };
        }
        if (Is("for"))
        {
            p++; Expect("(");
            if (Peek().K == K.Id && Peek(1).S == "in" && Peek(2).K == K.Id && Peek(3).S == ")")
            {
                string v = Peek().S, an = Peek(2).S; p += 4; Nls(); var body = Stmt();
                return () => { foreach (var k in Arr(an).Keys.ToList()) { Tick(); SetVar(v, k); try { body(); } catch (Brk) { break; } catch (Cont) { } } };
            }
            Func<string> init = Is(";") ? null : Expr(true); Expect(";"); Func<string> cond = Is(";") ? null : Expr(true); Expect(";"); Func<string> step = Is(")") ? null : Expr(true); Expect(")"); Nls(); var b2 = Stmt();
            return () => { if (init != null) init(); while (cond == null || True(cond())) { Tick(); try { b2(); } catch (Brk) { break; } catch (Cont) { } if (step != null) step(); } };
        }
        if (Is("nextfile")) { p++; return Simple(() => { throw new NextFile(); }); }   /* round 6 D2-23 */
        if (Is("next")) { p++; return Simple(() => { throw new Next(); }); }
        if (Is("exit")) { p++; var e = Peek().K == K.Sep || Is("}") || Peek().K == K.End ? null : Expr(true); return Simple(() => { throw new Exit { Code = e == null ? 0 : (int)Num(e()) }; }); }
        if (Is("break")) { p++; return Simple(() => { throw new Brk(); }); }
        if (Is("continue")) { p++; return Simple(() => { throw new Cont(); }); }
        if (Is("delete")) { p++; if (Peek().K != K.Id) throw new FormatException("delete needs an array"); string an = Peek().S; p++; if (Is("[")) { var sub = Subscript(); return Simple(() => Arr(an).Remove(sub())); } return Simple(() => Arr(an).Clear()); }
        if (Is("getline")) throw new FormatException("getline isn't supported here - pipe the input in");
        if (Is("print") || Is("printf"))
        {
            bool pf = Peek().S == "printf"; p++; var args = new List<Func<string>>();
            bool paren = Is("(") && ParenList(); if (paren) p++;
            if (!(Peek().K == K.Sep || Is("}") || Peek().K == K.End || (paren && Is(")"))))
            { args.Add(Expr(false)); while (Is(",")) { p++; Nls(); args.Add(Expr(false)); } }
            if (paren) Expect(")");
            if (Is(">") || Is("|")) throw new FormatException("print to a file or a command isn't supported here - put > file after the whole awk command");
            if (pf && args.Count == 0) throw new FormatException("printf needs a format");
            return Simple(pf ? (Action)(() => Out(Printf(args.Select(z => z()).ToList()))) : () => Print(args));
        }
        var ex = Expr(true); return Simple(() => ex());
    }
    // print (a, b): a parenthesised list - not (a) b
    bool ParenList() { int depth = 0; for (int k = p; k < toks.Count; k++) { var s = toks[k].S; if (toks[k].K == K.Op && s == "(") depth++; else if (toks[k].K == K.Op && s == ")") { if (--depth == 0) { var nx = toks[Math.Min(k + 1, toks.Count - 1)]; return nx.K == K.Sep || nx.K == K.End || nx.S == "}"; } } } return false; }
    void Print(List<Func<string>> args) { Out((args.Count == 0 ? Field(0) : string.Join(Var("OFS"), args.Select(a => a()))) + Var("ORS")); }
    Func<string> Subscript() { Expect("["); var l = new List<Func<string>> { Expr(true) }; while (Is(",")) { p++; l.Add(Expr(true)); } Expect("]"); return () => string.Join(Var("SUBSEP"), l.Select(z => z())); }

    // ---------- expressions, lowest to highest: assignment, ?:, ||, &&, in, ~ !~, comparison, concatenation, + -, * / %, unary, ^, ++ --, $
    Func<string> Expr(bool gt) { return Assign(gt); }
    Func<string> Assign(bool gt) { Deep(); try { return Assign0(gt); } finally { depth--; } }
    Func<string> Assign0(bool gt)
    {
        int save = p; var lv = TryLValue();
        if (lv != null && Peek().K == K.Op && new[] { "=", "+=", "-=", "*=", "/=", "%=", "^=" }.Contains(Peek().S) && !(Peek().S == "=" && Peek(1).S == "="))
        {
            string op = Peek().S; p++; Nls(); int r0 = p; var rhs = Assign(gt); bool rhsStr = op == "=" && p - r0 == 1 && toks[r0].K == K.Str; string vn = lv.Name;
            return () => { string v = rhs(); if (vn != null) { if (rhsStr) strVars.Add(vn); else strVars.Remove(vn); } if (op != "=") { double a = Num(lv.Get()), b = Num(v); v = Str(op == "+=" ? a + b : op == "-=" ? a - b : op == "*=" ? a * b : op == "/=" ? Div(a, b) : op == "%=" ? Mod(a, b) : Math.Pow(a, b)); } lv.Set(v); return v; };
        }
        p = save; return Ternary(gt);
    }
    Func<string> Ternary(bool gt)
    {
        var c = Or(gt); if (!Is("?")) return c;
        p++; var a = Assign(gt); Expect(":"); var b = Assign(gt); return () => True(c()) ? a() : b();
    }
    // QA 29 Nov: a || b || c ..., a && b ..., a b c ..., a + b ..., a * b ... run as a list - a long chain is a loop, not one
    // closure inside the next (that recursed once per term when it ran)
    Func<string> Or(bool gt) { var l = And(gt); if (!Is("||")) return l; var all = new List<Func<string>> { l }; while (Is("||")) { p++; Nls(); all.Add(And(gt)); } return () => { foreach (var x in all) if (True(x())) return "1"; return "0"; }; }
    Func<string> And(bool gt) { var l = In(gt); if (!Is("&&")) return l; var all = new List<Func<string>> { l }; while (Is("&&")) { p++; Nls(); all.Add(In(gt)); } return () => { foreach (var x in all) if (!True(x())) return "0"; return "1"; }; }
    Func<string> In(bool gt)
    {
        var l = Match(gt); int n = 0;
        while (Is("in") && Peek(1).K == K.Id) { Deep(); n++; string an = Peek(1).S; p += 2; var l0 = l; l = () => Arr(an).ContainsKey(l0()) ? "1" : "0"; }
        depth -= n; return l;
    }
    Func<string> Match(bool gt)
    {
        var l = Cmp(gt); int n = 0;
        while (Is("~") || Is("!~")) { Deep(); n++; bool neg = Peek().S == "!~"; p++; var r = ReOf(Cmp(gt)); var l0 = l; l = () => r().IsMatch(l0()) != neg ? "1" : "0"; }
        depth -= n; return l;
    }
    Func<Regex> ReOf(Func<string> e) { return () => Rx(e()); }   /* 20 Dec: the one capped cache - $1 ~ $2 over a big file kept every pattern */
    Func<string> Cmp(bool gt)
    {
        int ls0 = p; var l = Concat(gt); int ls1 = p;
        var t = Peek(); if (t.K == K.Op && (t.S == "<" || t.S == "<=" || t.S == "==" || t.S == "!=" || t.S == ">=" || (t.S == ">" && gt)))
        {
            string op = t.S; p++; int rs0 = p; var r = Concat(gt); int rs1 = p;
            // POSIX: a "string" written in the program makes it a string comparison ("10" < "9" is true); numbers that
            // came in as input (fields, variables from them) compare as numbers when both look like one
            bool strK = toks.Skip(ls0).Take(ls1 - ls0).Any(z => z.K == K.Str) || toks.Skip(rs0).Take(rs1 - rs0).Any(z => z.K == K.Str);
            string lvar = ls1 - ls0 == 1 && toks[ls0].K == K.Id ? toks[ls0].S : null, rvar = rs1 - rs0 == 1 && toks[rs0].K == K.Id ? toks[rs0].S : null;
            return () =>
            {
                string a = l(), b = r(); int c;
                bool sv = (lvar != null && strVars.Contains(lvar)) || (rvar != null && strVars.Contains(rvar));
                if (!strK && !sv && LooksNum(a) && LooksNum(b)) c = Num(a).CompareTo(Num(b)); else c = string.CompareOrdinal(a, b);
                bool ok = op == "<" ? c < 0 : op == "<=" ? c <= 0 : op == "==" ? c == 0 : op == "!=" ? c != 0 : op == ">=" ? c >= 0 : c > 0;
                return ok ? "1" : "0";
            };
        }
        return l;
    }
    bool StartsValue() { var t = Peek(); return t.K == K.Num || t.K == K.Str || t.K == K.Re || (t.K == K.Id && t.S != "in" && t.S != "getline") || (t.K == K.Op && (t.S == "$" || t.S == "(" || t.S == "!" || t.S == "-" || t.S == "+" || t.S == "++" || t.S == "--")); }
    Func<string> Concat(bool gt)
    {
        var l = Add(); var all = new List<Func<string>> { l };
        while (StartsValue() && !(Peek().K == K.Op && (Peek().S == "-" || Peek().S == "+"))) all.Add(Add());   /* "a" "b" and $1 $2 join; a -1 stays a minus */
        if (all.Count == 1) return l;
        return () => { var sb = new StringBuilder(all[0]()); for (int k = 1; k < all.Count; k++) { sb.Append(all[k]()); if (sb.Length > 8 * 1024 * 1024) throw new FormatException("a string over 8 M characters - stopped (review 1.1.6: memory budget)"); } return sb.ToString(); };
    }
    Func<string> Add()
    {
        var l = Mul(); if (!Is("+") && !Is("-")) return l; var ops = new List<string>(); var rs = new List<Func<string>>();
        while (Is("+") || Is("-")) { ops.Add(Peek().S); p++; rs.Add(Mul()); }
        return () => { string v = l(); for (int k = 0; k < rs.Count; k++) { double a = Num(v); v = Str(ops[k] == "+" ? a + Num(rs[k]()) : a - Num(rs[k]())); } return v; };
    }
    static double Div(double a, double b) { if (b == 0) throw new FormatException("division by zero"); return a / b; }
    static double Mod(double a, double b) { if (b == 0) throw new FormatException("division by zero in %"); return a % b; }
    Func<string> Mul()
    {
        var l = Unary(); if (!Is("*") && !Is("/") && !Is("%")) return l; var ops = new List<string>(); var rs = new List<Func<string>>();
        while (Is("*") || Is("/") || Is("%")) { ops.Add(Peek().S); p++; rs.Add(Unary()); }
        return () => { string v = l(); for (int k = 0; k < rs.Count; k++) { double a = Num(v), b = Num(rs[k]()); v = Str(ops[k] == "*" ? a * b : ops[k] == "/" ? Div(a, b) : Mod(a, b)); } return v; };
    }
    Func<string> Unary()
    {
        if (Is("!") || Is("-") || Is("+"))
        {
            string op = Peek().S; p++; Deep(); var e = Unary(); depth--;
            if (op == "!") return () => True(e()) ? "0" : "1"; if (op == "-") return () => Str(-Num(e())); return () => Str(Num(e()));
        }
        return Pow();
    }
    Func<string> Pow() { var l = Post(); if (Is("^")) { p++; Deep(); var r = Unary(); depth--; var l0 = l; return () => Str(Math.Pow(Num(l0()), Num(r()))); } return l; }
    Func<string> Post()
    {
        if (Is("++") || Is("--")) { bool inc = Peek().S == "++"; p++; var lv = TryLValue(); if (lv == null) throw new FormatException("++/-- needs a variable"); return () => { string v = Str(Num(lv.Get()) + (inc ? 1 : -1)); lv.Set(v); return v; }; }
        int save = p; var lv2 = TryLValue();
        if (lv2 != null) { if (Is("++") || Is("--")) { bool inc = Peek().S == "++"; p++; return () => { string old = Str(Num(lv2.Get())); lv2.Set(Str(Num(old) + (inc ? 1 : -1))); return old; }; } return lv2.Get; }
        p = save; return Primary();
    }
    // a variable, an array element or a field - or null (the position is left alone)
    LV TryLValue()
    {
        int save = p; var t = Peek();
        if (t.K == K.Op && t.S == "$")
        {
            p++; Func<string> idx; Deep();
            if (Is("++") || Is("--") || Is("-")) { idx = Unary(); } else { int s2 = p; var lv = TryLValue(); idx = lv != null ? lv.Get : (Func<string>)null; if (idx == null) { p = s2; idx = Primary(); } }
            depth--; var ix = idx; return new LV { Get = () => Field(FieldNo(Num(ix()))), Set = v => SetField(FieldNo(Num(ix())), v) };
        }
        if (t.K == K.Id && !Builtins.Contains(t.S) && !Keywords.Contains(t.S))
        {
            p++; string n = t.S;
            if (Is("[")) { var sub = Subscript(); return new LV { Get = () => { string v; return Arr(n).TryGetValue(sub(), out v) ? v : ""; }, Set = v => Arr(n)[sub()] = v }; }
            if (Is("(")) { p = save; return null; }
            return new LV { Get = () => Var(n), Set = v => SetVar(n, v), Name = n };
        }
        p = save; return null;
    }
    static readonly HashSet<string> Keywords = new HashSet<string> { "BEGIN", "END", "if", "else", "while", "for", "do", "in", "next", "nextfile", "exit", "break", "continue", "delete", "print", "printf", "getline", "function", "return" };
    static readonly HashSet<string> Builtins = new HashSet<string> { "length", "substr", "index", "split", "tolower", "toupper", "sprintf", "int", "sqrt", "log", "exp", "sin", "cos", "atan2", "rand", "srand", "sub", "gsub", "match" };
    Random rnd = new Random(0); double seed;   /* like awk: the same numbers each run until srand() is called */
    Func<string> Primary()
    {
        var t = Peek();
        if (t.K == K.Num) { p++; string v = Str(Num(t.S)); return () => v; }
        if (t.K == K.Str) { p++; string v = t.S; return () => v; }
        if (t.K == K.Re) { p++; var r = new Regex(t.S, RegexOptions.None, TimeSpan.FromSeconds(2)); return () => r.IsMatch(Field(0)) ? "1" : "0"; }
        if (Is("(")) { p++; var e = Expr(true); Expect(")"); return e; }
        if (t.K == K.Id && Builtins.Contains(t.S))
        {
            string fn = t.S; p++;
            if (fn == "length" && !Is("(")) return () => Field(0).Length.ToString(CultureInfo.InvariantCulture);
            Expect("("); var args = new List<Func<string>>(); var lvs = new List<LV>(); var raw = new List<int>();
            if (!Is(")")) { do { if (Is(",")) p++; raw.Add(p); int s2 = p; var lv = TryLValue(); if (lv != null && (Is(",") || Is(")"))) { lvs.Add(lv); args.Add(lv.Get); } else { p = s2; lvs.Add(null); args.Add(Peek().K == K.Re ? RegexArg() : Expr(true)); } } while (Is(",")); }
            Expect(")");
            Func<int, string> A = i => i < args.Count ? args[i]() : "";
            switch (fn)
            {
                case "length": { string an = args.Count == 1 && toks[raw[0]].K == K.Id && toks[raw[0] + 1].S == ")" ? toks[raw[0]].S : null; return () => an != null && arrs.ContainsKey(an) ? Arr(an).Count.ToString(CultureInfo.InvariantCulture) : A(0).Length.ToString(CultureInfo.InvariantCulture); }   /* an array is looked for when it runs, not when it's read */
                case "substr": return () => { string s = A(0); double m = Math.Round(Num(A(1))), n = args.Count > 2 ? Math.Round(Num(A(2))) : double.MaxValue; if (double.IsNaN(m) || double.IsNaN(n)) return "";   /* 20 Dec: NaN threw (as gawk: start below 1 still counts from 1, so substr("abc",0,2) is "a") */ double start = Math.Max(1, m), end = args.Count > 2 ? Math.Min(s.Length + 1, m + n) : s.Length + 1; return end <= start ? "" : s.Substring((int)start - 1, (int)(end - start)); };
                case "index": return () => (A(0).IndexOf(A(1), StringComparison.Ordinal) + 1).ToString(CultureInfo.InvariantCulture);
                case "split": { if (args.Count < 2 || toks[raw[1]].K != K.Id) throw new FormatException("split(s, array[, sep])"); string an = toks[raw[1]].S; return () => { var a = Arr(an); a.Clear(); var parts = Split(A(0), args.Count > 2 ? A(2) : Var("FS")).ToList(); for (int i = 0; i < parts.Count; i++) a[(i + 1).ToString(CultureInfo.InvariantCulture)] = parts[i]; return parts.Count.ToString(CultureInfo.InvariantCulture); }; }
                case "tolower": return () => A(0).ToLowerInvariant();
                case "toupper": return () => A(0).ToUpperInvariant();
                case "sprintf": return () => Printf(args.Select(z => z()).ToList());
                case "int": return () => Str(Math.Truncate(Num(A(0))));
                case "sqrt": return () => Str(Math.Sqrt(Num(A(0))));
                case "log": return () => Str(Math.Log(Num(A(0))));
                case "exp": return () => Str(Math.Exp(Num(A(0))));
                case "sin": return () => Str(Math.Sin(Num(A(0))));
                case "cos": return () => Str(Math.Cos(Num(A(0))));
                case "atan2": return () => Str(Math.Atan2(Num(A(0)), Num(A(1))));
                case "rand": return () => Str(rnd.NextDouble());
                case "srand": return () => { double old = seed; seed = args.Count > 0 ? Num(A(0)) : Math.Floor((DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds); rnd = new Random((int)(long)seed); return Str(old); };
                case "match": return () => { var m = Rx(A(1)).Match(A(0)); SetVar("RSTART", (m.Success ? m.Index + 1 : 0).ToString(CultureInfo.InvariantCulture)); SetVar("RLENGTH", (m.Success ? m.Length : -1).ToString(CultureInfo.InvariantCulture)); return m.Success ? (m.Index + 1).ToString(CultureInfo.InvariantCulture) : "0"; };
                case "sub": case "gsub":
                    {
                        var target = lvs.Count > 2 && lvs[2] != null ? lvs[2] : new LV { Get = () => Field(0), Set = v => SetField(0, v) }; bool all = fn == "gsub";
                        return () => { var rx = Rx(A(0)); string rep = A(1), s = target.Get(); int n = 0; string res = rx.Replace(s, m => { n++; return AwkRep(rep, m.Value); }, all ? -1 : 1); if (res.Length > 8 * 1024 * 1024) throw new FormatException("a string over 8 M characters - stopped");   /* 19 Dec (T110-4): the same cap as joining strings */ if (n > 0) target.Set(res); return n.ToString(CultureInfo.InvariantCulture); };
                    }
            }
        }
        if (t.K == K.Id && Peek(1).S == "(" && !Keywords.Contains(t.S)) throw new FormatException(t.S + "(): not a function this awk knows");
        throw new FormatException("unexpected '" + (t.K == K.End ? "end of the program" : t.S) + "'");
    }
    Func<string> RegexArg() { string s = Peek().S; p++; return () => s; }   /* gsub(/re/, ...): the pattern itself, not "does $0 match" */

    /* 19 Dec (T112-1): an awk replacement read left to right - "\\\\&" is a backslash then the match, "\\&" a literal &, & the match */
    static string AwkRep(string rep, string match)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < rep.Length; i++)
        {
            if (rep[i] == '\\' && i + 1 < rep.Length && (rep[i + 1] == '&' || rep[i + 1] == '\\')) { sb.Append(rep[i + 1]); i++; }
            else if (rep[i] == '&') sb.Append(match);
            else sb.Append(rep[i]);
        }
        return sb.ToString();
    }
    // printf / sprintf: %s %d %i %f %e %g %x %X %o %c %% with flags, width (or *) and precision; the format is used once
    static string Printf(List<string> a)
    {
        if (a.Count == 0) return ""; int ai = 1; long built = 0;
        return Regex.Replace(a[0], @"%([-+ 0#]*)(\*|\d+)?(?:\.(\*|\d+))?([sdiufeEgGxXoc%])", m =>   /* hunters11 shell L-7: %u and .* as in the shell's printf */
        {
            char k = m.Groups[4].Value[0]; if (k == '%') return "%";
            string fl = m.Groups[1].Value; int w = 0; if (m.Groups[2].Value == "*") w = (int)Num(ai < a.Count ? a[ai++] : "0"); else if (m.Groups[2].Success && !int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out w)) w = int.MaxValue;   /* 20 Dec: a huge width is refused below, not read as 0 */
            int pr = -1; if (m.Groups[3].Value == "*") pr = (int)Num(ai < a.Count ? a[ai++] : "0"); else if (m.Groups[3].Success && !int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out pr)) pr = int.MaxValue; string v = ai < a.Count ? a[ai++] : "", r;
            if (w > 1000000 || w < -1000000 || pr > 1000000) throw new FormatException("printf: a width or precision over 1,000,000 isn't done");   /* review 1.1.6 (security #9) */
            if (w < 0) { fl += "-"; w = -w; }   /* 20 Dec: a negative * width means left-justified, as in C */
            switch (k)
            {
                case 's': r = pr >= 0 && v.Length > pr ? v.Substring(0, pr) : v; break;
                case 'c': r = LooksNum(v) ? ((char)(int)Num(v)).ToString() : v.Length > 0 ? v.Substring(0, 1) : ""; break;
                case 'u': { double uv = Math.Truncate(Num(v)); r = (uv < 0 ? unchecked((ulong)(long)uv) : (ulong)uv).ToString(CultureInfo.InvariantCulture); break; }
                case 'd': case 'i': { double dv = Math.Truncate(Num(v)); r = double.IsNaN(dv) ? "nan" : double.IsInfinity(dv) ? (dv > 0 ? "inf" : "-inf") : Math.Abs(dv) < 9.2e18 ? ((long)dv).ToString(CultureInfo.InvariantCulture) : dv.ToString("F0", CultureInfo.InvariantCulture); }   /* hunters17 low: past a long, the digits (as gawk) - it printed -9223372036854775808 */ if (fl.Contains("+") && Num(v) >= 0) r = "+" + r; break;
                case 'x': r = ((long)Num(v)).ToString("x", CultureInfo.InvariantCulture); break;
                case 'X': r = ((long)Num(v)).ToString("X", CultureInfo.InvariantCulture); break;
                case 'o': r = Convert.ToString((long)Num(v), 8); break;
                case 'e': case 'E': case 'g': case 'G': r = CFloat(Num(v), k, pr); if (fl.Contains("+") && Num(v) >= 0) r = "+" + r; break;   /* 19 Dec: C's forms - 1.500000e+00, and %g without trailing zeros */
                default: r = Num(v).ToString("F" + (pr >= 0 ? Math.Min(pr, 99) : 6), CultureInfo.InvariantCulture);   /* 20 Dec: .NET stops at 99 digits (it threw) */ if (fl.Contains("+") && Num(v) >= 0) r = "+" + r; break;
            }
            if (r.Length < w) r = fl.Contains("-") ? r.PadRight(w) : fl.Contains("0") && k != 's' && k != 'c' ? (r.Length > 0 && (r[0] == '-' || r[0] == '+' || r[0] == ' ') ? r[0] + r.Substring(1).PadLeft(w - 1, '0') : r.PadLeft(w, '0'))   /* 20 Dec: the sign goes first - %+05d is +0042 */ : r.PadLeft(w);
            built += r.Length; if (built > 8 * 1024 * 1024) throw new FormatException("a string over 8 M characters - stopped");   /* 19 Dec (T112-4): the same cap as joining strings */
            return r;
        });   /* 19 Dec (T110-1): escapes were already read in the program's strings - a "\\n" in the data stays as typed */
    }
    // C's %e and %g: a two-digit exponent at least; %g picks the shorter form after rounding and drops trailing zeros
    internal static string CFloat(double d, char k, int prec)
    {
        if (double.IsNaN(d)) return "nan"; if (double.IsInfinity(d)) return d > 0 ? "inf" : "-inf";
        int p6 = prec >= 0 ? Math.Min(prec, 99) : 6; string e = k == 'e' || k == 'g' ? "e" : "E";
        if (k == 'e' || k == 'E') return Regex.Replace(d.ToString(e + p6, CultureInfo.InvariantCulture), @"([eE][+-])0*(\d\d)", "$1$2");
        int pg = Math.Max(1, p6); double ad = Math.Abs(d);
        int ex10 = ad == 0 ? 0 : int.Parse(ad.ToString("e" + (pg - 1), CultureInfo.InvariantCulture).Split('e')[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (ex10 < -4 || ex10 >= pg) { string v = d.ToString(e + (pg - 1), CultureInfo.InvariantCulture); v = Regex.Replace(v, @"\.?0+([eE])", "$1"); return Regex.Replace(v, @"([eE][+-])0*(\d\d)", "$1$2"); }
        string f = d.ToString("F" + Math.Max(0, pg - 1 - ex10), CultureInfo.InvariantCulture); return f.Contains(".") ? f.TrimEnd('0').TrimEnd('.') : f;
    }
}
