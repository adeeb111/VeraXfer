// VeraXfer Terminal: more text and shell tools (tac paste column fold comm diff split strings expr bc numfmt xxd od jq [[ alias cal file date).
#nullable disable
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Terminal;

public sealed partial class Shell
{
    int MoreCmd(string cmd, List<string> a, ShCtx c)
    {
        switch (cmd)
        {
            case "tac": { var l = InLines(Files(a), c); if (l == null) return 1; for (int i = l.Count - 1; i >= 0; i--) OL(c, l[i]); return 0; }
            case "paste": return Paste(a, c);
            case "column": return Column(a, c);
            case "fold": return Fold(a, c);
            case "comm": return Comm(a, c);
            case "diff": return Diff(a, c);
            case "split": return SplitCmd(a, c);
            case "strings": return Strings(a, c);
            case "expr": return Expr(a, c);
            case "bc": return Bc(a, c);
            case "numfmt": return Numfmt(a, c);
            case "xxd": case "hexdump": return Xxd(a, c, cmd == "hexdump");
            case "od": return Od(a, c);
            case "jq": return Jq(a, c);
            case "[[": return DblTest(a, c);
            case "alias": return Alias(a, c);
            case "unalias": { if (a.Contains("-a")) { lock (shAliases) shAliases.Clear(); return 0; } int ex = 0; foreach (var n in a) lock (shAliases) if (!shAliases.Remove(n)) { Err(c, "unalias: " + n + ": not found"); ex = 1; } return ex; }
            case "cal": return Cal(a, c);
            case "file": return FileType(a, c);
        }
        return int.MinValue;
    }

    // ================================================================== sort's helpers
    // 10K < 2M < 1G (powers of 1024, as GNU sort -h); a plain number stays itself
    internal static double HumanNum(string s)
    {
        var m = Regex.Match(s ?? "", @"^\s*(-?\d+(?:\.\d+)?)\s*([KMGTPE]?)", RegexOptions.IgnoreCase); if (!m.Success) return double.MinValue;
        double v = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); int p = "KMGTPE".IndexOf(char.ToUpperInvariant(m.Groups[2].Value.Length > 0 ? m.Groups[2].Value[0] : ' ')) + 1;
        return v * Math.Pow(1024, p);
    }
    // v1.2 < v1.10: runs of digits compare as numbers
    static List<string> VersionParts(string s) { return Regex.Matches(s ?? "", @"\d+|\D+").Cast<Match>().Select(m => m.Value).ToList(); }
    static int VersionCmp(List<string> pa, List<string> pb)
    {
        for (int i = 0; i < Math.Min(pa.Count, pb.Count); i++)
        {
            bool da = char.IsDigit(pa[i][0]), db = char.IsDigit(pb[i][0]); int r;
            if (da && db) { string x = pa[i].TrimStart('0'), y = pb[i].TrimStart('0'); r = x.Length != y.Length ? x.Length.CompareTo(y.Length) : string.CompareOrdinal(x, y); }
            else r = string.CompareOrdinal(pa[i], pb[i]);
            if (r != 0) return r;
        }
        return pa.Count.CompareTo(pb.Count);
    }

    // ================================================================== text
    static string OptVal(List<string> a, string opt, string def)
    {
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] == opt && i + 1 < a.Count) { string v = a[i + 1]; a.RemoveRange(i, 2); return v; }
            if (a[i].StartsWith(opt, StringComparison.Ordinal) && a[i].Length > opt.Length && !opt.StartsWith("--", StringComparison.Ordinal)) { string v = a[i].Substring(opt.Length); a.RemoveAt(i); return v; }
            if (opt.StartsWith("--", StringComparison.Ordinal) && a[i].StartsWith(opt + "=", StringComparison.Ordinal)) { string v = a[i].Substring(opt.Length + 1); a.RemoveAt(i); return v; }
        }
        return def;
    }
    /* 19 Dec (T107-3): read left to right - "\\n" is a backslash then n, never a backslash then a newline */
    static string Unesc(string s) { return ShUnesc(s, false); }
    /* the shell's one escape reader (paste, column, tr): \t \n \r \f \v \\ read left to right; \0 is a NUL, or nothing when keepNul is false */
    internal static string ShUnesc(string s, bool keepNul)
    {
        var sb = new StringBuilder(); s = s ?? "";
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char c = s[++i];
                switch (c) { case 't': sb.Append('\t'); break; case 'n': sb.Append('\n'); break; case 'r': sb.Append('\r'); break; case 'f': sb.Append('\f'); break; case 'v': sb.Append('\v'); break; case '\\': sb.Append('\\'); break; case '0': if (keepNul) sb.Append('\0'); break; default: sb.Append('\\').Append(c); break; }
            }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }
    int Paste(List<string> a, ShCtx c)
    {
        a = new List<string>(a); bool serial = false; string d = null;
        for (int i = 0; i < a.Count; i++) { var m = Regex.Match(a[i], @"^-(s*)(d(.*))?(s*)$"); if (!m.Success || a[i] == "-") continue; if (m.Groups[1].Value != "" || m.Groups[4].Value != "") serial = true; if (m.Groups[2].Success) { d = m.Groups[3].Value; if (d == "" && i + 1 < a.Count) { d = a[i + 1]; a.RemoveAt(i + 1); } } a.RemoveAt(i--); }
        if (a.Remove("--serial")) serial = true; d = Unesc(OptVal(a, "--delimiters", d ?? "\t")); if (d == "") d = "\t";
        var files = Files(a); if (files.Count == 0) files.Add("-");
        var cols = new List<List<string>>(); foreach (var f in files) { var t = f == "-" ? (NoInput(c) ? null : c.Stdin) : ReadAll(f, c); if (t == null) return 1; cols.Add(SplitLines(t).ToList()); }
        if (serial) { foreach (var col in cols) { var sb = new StringBuilder(); for (int i = 0; i < col.Count; i++) { if (i > 0) sb.Append(d[(i - 1) % d.Length]); sb.Append(col[i]); } OL(c, sb.ToString()); } return 0; }
        int rows = cols.Max(z => z.Count);
        for (int r = 0; r < rows; r++) { var sb = new StringBuilder(); for (int k = 0; k < cols.Count; k++) { if (k > 0) sb.Append(d[(k - 1) % d.Length]); if (r < cols[k].Count) sb.Append(cols[k][r]); } OL(c, sb.ToString()); }
        return 0;
    }
    int Column(List<string> a, ShCtx c)
    {
        a = new List<string>(a); string sep = OptVal(a, "-s", null), osep = OptVal(a, "-o", "  "); bool table = a.Remove("-t");
        var l = InLines(Files(a), c); if (l == null) return 1;
        if (!table) { foreach (var x in l) OL(c, x); return 0; }
        var rows = l.Where(z => z.Trim() != "").Select(z => sep != null ? z.Split(new[] { Unesc(sep) }, StringSplitOptions.None) : Regex.Split(z.Trim(), @"\s+")).ToList();
        int n = rows.Count == 0 ? 0 : rows.Max(z => z.Length); var w = new int[n];
        foreach (var r in rows) for (int k = 0; k < r.Length; k++) w[k] = Math.Max(w[k], r[k].Length);
        foreach (var r in rows) OL(c, string.Join(osep, r.Select((v, k) => k == r.Length - 1 ? v : v.PadRight(w[k]))).TrimEnd());
        return 0;
    }
    int Fold(List<string> a, ShCtx c)
    {
        a = new List<string>(a); int w; if (!int.TryParse(OptVal(a, "-w", OptVal(a, "--width", "80")), out w) || w < 1) { Err(c, "fold: -w needs a width"); return 2; } bool spaces = a.Remove("-s");
        var l = InLines(Files(a), c); if (l == null) return 1;
        foreach (var x in l)
        {
            string s = x; if (s.Length == 0) { OL(c, ""); continue; }
            while (s.Length > w) { int cut = w; if (spaces) { int sp = s.LastIndexOf(' ', w - 1); if (sp > 0) cut = sp + 1; } OL(c, s.Substring(0, cut)); s = s.Substring(cut); }
            OL(c, s);
        }
        return 0;
    }
    int Comm(List<string> a, ShCtx c)
    {
        string fl = string.Concat(a.Where(z => Regex.IsMatch(z, @"^-[123]+$")).Select(z => z.Substring(1))); var files = a.Where(z => !Regex.IsMatch(z, @"^-[123]+$")).ToList();   /* -12 is flags here, not a number */
        if (files.Count != 2) { Err(c, "usage: comm [-123] file1 file2   (both sorted)"); return 2; }
        var x = InLines(new List<string> { files[0] }, c); var y = InLines(new List<string> { files[1] }, c); if (x == null || y == null) return 1;
        bool s1 = fl.Contains('1'), s2 = fl.Contains('2'), s3 = fl.Contains('3'); int i = 0, j = 0;
        Action<int, string> put = (col, v) => { if ((col == 1 && s1) || (col == 2 && s2) || (col == 3 && s3)) return; int tabs = (col >= 2 && !s1 ? 1 : 0) + (col == 3 && !s2 ? 1 : 0); OL(c, new string('\t', tabs) + v); };
        while (i < x.Count || j < y.Count)
        {
            int r = i >= x.Count ? 1 : j >= y.Count ? -1 : string.CompareOrdinal(x[i], y[j]);
            if (r < 0) put(1, x[i++]); else if (r > 0) put(2, y[j++]); else { put(3, x[i]); i++; j++; }
        }
        return 0;
    }
    // diff: the classic hunks (2c2 < ---) or -u unified with 3 lines of context; -q says only whether, -i / -w loosen the compare
    int Diff(List<string> a, ShCtx c)
    {
        a = new List<string>(a); bool uni = a.Remove("-u") | a.Remove("--unified"), brief = a.Remove("-q") | a.Remove("--brief"), ic = a.Remove("-i"), ws = a.Remove("-w") | a.Remove("-b");
        var files = Files(a); if (files.Count != 2) { Err(c, "usage: diff [-u -q -i -w] file1 file2   (- is the pipe)"); return 2; }
        var x = InLines(new List<string> { files[0] }, c); var y = InLines(new List<string> { files[1] }, c); if (x == null || y == null) return 2;
        // QA 29 Nov: 4 bytes a cell - 6 M cells is 24 MB, inside the app's budget (25 M was 100 MB)
        if ((long)x.Count * y.Count > 6000000) { Err(c, "diff: those files are too long to compare here (" + x.Count + " × " + y.Count + " lines) - narrow them first (grep, head)"); return 2; }
        Func<string, string> norm = s => { if (ws) s = Regex.Replace(s, @"\s+", " ").Trim(); return ic ? s.ToLowerInvariant() : s; };
        var nx = x.Select(norm).ToArray(); var ny = y.Select(norm).ToArray(); int n = nx.Length, m = ny.Length;
        var L = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--) for (int j = m - 1; j >= 0; j--) L[i, j] = nx[i] == ny[j] ? L[i + 1, j + 1] + 1 : Math.Max(L[i + 1, j], L[i, j + 1]);
        var ops = new List<KeyValuePair<char, int[]>>(); { int i = 0, j = 0; while (i < n || j < m) { if (i < n && j < m && nx[i] == ny[j]) { ops.Add(new KeyValuePair<char, int[]>('=', new[] { i, j })); i++; j++; } else if (j < m && (i >= n || L[i, j + 1] >= L[i + 1, j])) { ops.Add(new KeyValuePair<char, int[]>('+', new[] { i, j })); j++; } else { ops.Add(new KeyValuePair<char, int[]>('-', new[] { i, j })); i++; } } }
        if (ops.All(o => o.Key == '=')) return 0;
        if (brief) { OL(c, "Files " + files[0] + " and " + files[1] + " differ"); return 1; }
        if (uni)
        {
            OL(c, "--- " + files[0], ShRed); OL(c, "+++ " + files[1], ShGreen);
            int k = 0;
            while (k < ops.Count)
            {
                while (k < ops.Count && ops[k].Key == '=') k++; if (k >= ops.Count) break;
                int s = Math.Max(0, k - 3), e = k;
                while (true) { while (e < ops.Count && ops[e].Key != '=') e++; int run = 0; while (e + run < ops.Count && ops[e + run].Key == '=') run++; if (e + run >= ops.Count || run > 6) { e = Math.Min(ops.Count, e + Math.Min(run, 3)); break; } e += run; }
                int xs = ops[s].Value[0], ys = ops[s].Value[1], xc = ops.Skip(s).Take(e - s).Count(o => o.Key != '+'), yc = ops.Skip(s).Take(e - s).Count(o => o.Key != '-');
                OL(c, "@@ -" + (xs + 1) + "," + xc + " +" + (ys + 1) + "," + yc + " @@", ShCyan);
                for (int q = s; q < e; q++) { var o = ops[q]; if (o.Key == '=') OL(c, " " + x[o.Value[0]]); else if (o.Key == '-') OL(c, "-" + x[o.Value[0]], ShRed); else OL(c, "+" + y[o.Value[1]], ShGreen); }
                k = e;
            }
            return 1;
        }
        for (int k = 0; k < ops.Count;)
        {
            if (ops[k].Key == '=') { k++; continue; }
            int s = k; while (k < ops.Count && ops[k].Key != '=') k++;
            var del = ops.Skip(s).Take(k - s).Where(o => o.Key == '-').Select(o => o.Value[0]).ToList(); var add = ops.Skip(s).Take(k - s).Where(o => o.Key == '+').Select(o => o.Value[1]).ToList();
            Func<List<int>, int, string> rng = (l, before) => l.Count == 0 ? before.ToString(CultureInfo.InvariantCulture) : l.Count == 1 ? (l[0] + 1).ToString(CultureInfo.InvariantCulture) : (l[0] + 1) + "," + (l[l.Count - 1] + 1);
            int xb = ops[s].Value[0], yb = ops[s].Value[1];
            string head = del.Count > 0 && add.Count > 0 ? rng(del, xb) + "c" + rng(add, yb) : del.Count > 0 ? rng(del, xb) + "d" + yb : xb + "a" + rng(add, yb);
            OL(c, head, ShCyan); foreach (var d in del) OL(c, "< " + x[d], ShRed); if (del.Count > 0 && add.Count > 0) OL(c, "---"); foreach (var ad in add) OL(c, "> " + y[ad], ShGreen);
        }
        return 1;
    }
    // -l N lines a piece, or -b N[K|M] bytes a piece (as GNU: K is 1024, M 1048576)
    int SplitCmd(List<string> a, ShCtx c)
    {
        a = new List<string>(a); int lines; long bytes = 0;
        string bv = OptVal(a, "-b", null);
        if (bv != null)
        {
            var bm = Regex.Match(bv, @"^(\d{1,12})([KkMm]?)$");
            if (!bm.Success || (bytes = long.Parse(bm.Groups[1].Value, CultureInfo.InvariantCulture) * (bm.Groups[2].Value == "" ? 1 : char.ToUpperInvariant(bm.Groups[2].Value[0]) == 'K' ? 1024 : 1048576)) < 1) { Err(c, "split: -b needs a number of bytes (e.g. 500, 64K, 10M)"); return 2; }
        }
        if (!int.TryParse(OptVal(a, "-l", "1000"), out lines) || lines < 1) { Err(c, "split: -l needs a number of lines"); return 2; }
        var files = Files(a); string src = files.Count > 0 ? files[0] : "-", prefix = files.Count > 1 ? files[1] : "x";
        Func<int, string> nameOf = p => prefix + (char)('a' + p / 26) + (char)('a' + p % 26);
        int parts;
        if (bytes > 0)
        {
            var b = InBytes(new List<string> { src }, c); if (b == null) return 1;
            long np = (b.LongLength + bytes - 1) / bytes; if (np > 676) { Err(c, "split: that's over 676 pieces - use a bigger -b"); return 1; }
            parts = (int)np;
            for (int p = 0; p < parts; p++)
            {
                if (c.Job.Cancel) return 130;
                string name = nameOf(p); string r = Real(Abs(name)); if (r == null) { Err(c, "split: " + name + ": can't write there"); return 1; }
                if (!Writable(r, name, "split", c)) return 1;
                long from = p * bytes; int len = (int)Math.Min(bytes, b.LongLength - from);
                using (var fs = new FileStream(r, FileMode.Create, FileAccess.Write, FileShare.None)) fs.Write(b, (int)from, len);
            }
        }
        else
        {
            var l = InLines(new List<string> { src }, c); if (l == null) return 1;
            parts = (l.Count + lines - 1) / lines; if (parts > 676) { Err(c, "split: that's over 676 pieces - use a bigger -l"); return 1; }
            for (int p = 0; p < parts; p++)
            {
                if (c.Job.Cancel) return 130;
                string name = nameOf(p); string r = Real(Abs(name)); if (r == null) { Err(c, "split: " + name + ": can't write there"); return 1; }
                if (!Writable(r, name, "split", c)) return 1;
                File.WriteAllText(r, string.Join("\n", l.Skip(p * lines).Take(lines)) + "\n");
            }
        }
        if (c.Out.Screen) OL(c, parts + " piece" + (parts == 1 ? "" : "s") + ": " + prefix + "aa" + (parts > 1 ? " ... " + prefix + (char)('a' + (parts - 1) / 26) + (char)('a' + (parts - 1) % 26) : ""), ShDim);
        return 0;
    }
    byte[] InBytes(List<string> files, ShCtx c)
    {
        if (files.Count == 0 || files[0] == "-") return NoInput(c) ? null : Encoding.UTF8.GetBytes(c.Stdin ?? "");
        string r = Real(Abs(files[0])); if (r == null || !File.Exists(r)) { Err(c, files[0] + ": no such file"); return null; }
        if (new FileInfo(r).Length > ShReadCap) { Err(c, files[0] + ": over 20 MB"); return null; }
        try { return File.ReadAllBytes(r); } catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; Err(c, files[0] + ": " + e.Message); return null; }
    }
    int Strings(List<string> a, ShCtx c)
    {
        a = new List<string>(a); int min; if (!int.TryParse(OptVal(a, "-n", "4"), out min) || min < 1) min = 4;
        var b = InBytes(Files(a), c); if (b == null) return 1; var sb = new StringBuilder();
        foreach (var x in b) { if (x >= 32 && x < 127 || x == 9) sb.Append((char)x); else { if (sb.Length >= min) OL(c, sb.ToString()); sb.Clear(); } }
        if (sb.Length >= min) OL(c, sb.ToString()); return 0;
    }
    // expr: numbers + - * / %, comparisons, & |, length / substr / index, and STRING : REGEX
    int Expr(List<string> a, ShCtx c)
    {
        int i = 0, depth = 0; Func<string> orE = null, andE = null, cmpE = null, addE = null, mulE = null, prim = null;   /* QA 29 Nov: ( at most 200 deep */
        Func<string, bool> truthy = s => s != "" && s != "0";
        Func<string, long> num = s => { long v; if (!long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v)) throw new FormatException("non-integer argument: " + s); return v; };
        orE = () => { string v = andE(); while (i < a.Count && a[i] == "|") { i++; string r = andE(); v = truthy(v) ? v : truthy(r) ? r : "0"; } return v; };
        andE = () => { string v = cmpE(); while (i < a.Count && a[i] == "&") { i++; string r = cmpE(); v = truthy(v) && truthy(r) ? v : "0"; } return v; };
        cmpE = () =>
        {
            string v = addE();
            while (i < a.Count && new[] { "=", "==", "!=", "<", "<=", ">", ">=" }.Contains(a[i]))
            {
                string op = a[i++], r = addE(); long x, y; int cmp = long.TryParse(v, out x) && long.TryParse(r, out y) ? x.CompareTo(y) : string.CompareOrdinal(v, r);
                bool b = op == "=" || op == "==" ? cmp == 0 : op == "!=" ? cmp != 0 : op == "<" ? cmp < 0 : op == "<=" ? cmp <= 0 : op == ">" ? cmp > 0 : cmp >= 0; v = b ? "1" : "0";
            }
            return v;
        };
        addE = () => { string v = mulE(); while (i < a.Count && (a[i] == "+" || a[i] == "-")) { string op = a[i++]; long r = num(mulE()); v = (op == "+" ? num(v) + r : num(v) - r).ToString(CultureInfo.InvariantCulture); } return v; };
        mulE = () =>
        {
            string v = prim();
            while (i < a.Count && (a[i] == "*" || a[i] == "/" || a[i] == "%" || a[i] == ":"))
            {
                string op = a[i++]; string rs = prim();
                if (op == ":") { var m = Regex.Match(v, "^(?:" + BreToNet(rs) + ")", RegexOptions.None, TimeSpan.FromSeconds(2)); v = !m.Success ? (Regex.IsMatch(rs, @"\\\(") ? "" : "0") : m.Groups.Count > 1 ? m.Groups[1].Value : m.Length.ToString(CultureInfo.InvariantCulture); continue; }
                long r = num(rs); if ((op == "/" || op == "%") && r == 0) throw new FormatException("division by zero");
                v = (op == "*" ? num(v) * r : op == "/" ? num(v) / r : num(v) % r).ToString(CultureInfo.InvariantCulture);
            }
            return v;
        };
        prim = () =>
        {
            if (i >= a.Count) throw new FormatException("missing argument");
            string t = a[i++];
            if (t == "(") { if (++depth > 200) throw new FormatException("( nested more than 200 deep"); string v = orE(); depth--; if (i >= a.Count || a[i] != ")") throw new FormatException("a ( isn't closed"); i++; return v; }
            if (t == "length" && i < a.Count) return a[i++].Length.ToString(CultureInfo.InvariantCulture);
            if (t == "substr" && i + 2 < a.Count) { string s = a[i++]; int p = (int)num(a[i++]), l = (int)num(a[i++]); return p < 1 || p > s.Length ? "" : s.Substring(p - 1, Math.Max(0, Math.Min(l, s.Length - p + 1))); }
            if (t == "index" && i + 1 < a.Count) { string s = a[i++], chars = a[i++]; int k = s.IndexOfAny(chars.ToCharArray()); return (k + 1).ToString(CultureInfo.InvariantCulture); }
            return t;
        };
        try { string v = orE(); if (i < a.Count) throw new FormatException("syntax error near '" + a[i] + "'"); OL(c, v); return truthy(v) ? 0 : 1; }
        catch (FormatException e) { Err(c, "expr: " + e.Message); return 2; } catch (OverflowException) { Err(c, "expr: number too big"); return 2; }
        catch (RegexMatchTimeoutException) { Err(c, "expr: the pattern took too long - stopped"); return 2; }
    }
    // bc: + - * / % ^, ( ), variables, scale=N (digits after the point - 0 by default, as bc), -l gives scale 20 and s c a l e sqrt
    int Bc(List<string> a, ShCtx c)
    {
        bool math = a.Contains("-l") || a.Contains("--mathlib"); var files = Files(a);
        string text = files.Count > 0 ? ReadAll(files[0], c) : (NoInput(c) ? null : c.Stdin); if (text == null) return 1;
        var vars = new Dictionary<string, decimal>(StringComparer.Ordinal); int scale = math ? 20 : 0; int ex = 0;
        foreach (var raw in text.Split('\n', ';'))
        {
            string line = Regex.Replace(raw, @"/\*.*?\*/|#.*$", "").Trim(); if (line == "" || line == "quit") continue;
            try
            {
                var sm = Regex.Match(line, @"^scale\s*=\s*(\d+)$"); if (sm.Success) { scale = Math.Min(28, int.Parse(sm.Groups[1].Value, CultureInfo.InvariantCulture)); continue; }
                var am = Regex.Match(line, @"^([a-z][a-z0-9_]*)\s*=\s*(.+)$"); if (am.Success) { vars[am.Groups[1].Value] = BcEval(am.Groups[2].Value, vars, scale, math); continue; }
                decimal v = BcEval(line, vars, scale, math); vars["last"] = v;
                OL(c, BcFmt(v, scale));
            }
            catch (Exception e) { if (!(e is FormatException || e is OverflowException || e is DivideByZeroException)) throw; Err(c, "bc: " + (e is DivideByZeroException ? "divide by zero" : e.Message)); ex = 1; }
        }
        return ex;
    }
    // bc cuts, it doesn't round: 2/3 with scale=2 is .66
    static decimal BcTrunc(decimal v, int scale) { decimal f = 1; for (int k = 0; k < scale; k++) f *= 10; return decimal.Truncate(v * f) / f; }
    static string BcFmt(decimal v, int scale)
    {
        v = BcTrunc(v, scale);
        string s = v.ToString("0." + new string('#', Math.Max(1, scale)), CultureInfo.InvariantCulture); if (scale == 0) s = v.ToString("0", CultureInfo.InvariantCulture);
        if (s.StartsWith("0.", StringComparison.Ordinal)) s = s.Substring(1); else if (s.StartsWith("-0.", StringComparison.Ordinal)) s = "-" + s.Substring(2);
        return s;
    }
    static decimal BcEval(string s, Dictionary<string, decimal> vars, int scale, bool math)
    {
        int i = 0, depth = 0; Func<decimal> add = null, mul = null, pow = null, un = null, at = null;
        Action deeper = () => { if (++depth > 200) throw new FormatException("( - or ^ nested more than 200 deep"); };   /* QA 29 Nov: a StackOverflowException can't be caught, it ends the app */
        Action ws = () => { while (i < s.Length && s[i] == ' ') i++; };
        Func<decimal, decimal> sc = v => BcTrunc(v, scale);
        add = () => { decimal v = mul(); ws(); while (i < s.Length && (s[i] == '+' || s[i] == '-')) { char o = s[i++]; decimal r = mul(); v = o == '+' ? v + r : v - r; ws(); } return v; };
        mul = () => { decimal v = pow(); ws(); while (i < s.Length && (s[i] == '*' || s[i] == '/' || s[i] == '%')) { char o = s[i++]; decimal r = pow(); if ((o == '/' || o == '%') && r == 0) throw new DivideByZeroException(); v = o == '*' ? v * r : o == '/' ? sc(v / r) : v - r * decimal.Truncate(v / r); ws(); } return v; };
        pow = () => { decimal v = un(); ws(); if (i < s.Length && s[i] == '^') { i++; deeper(); decimal e = pow(); depth--; if (e != decimal.Truncate(e)) throw new FormatException("the power must be a whole number"); decimal r = 1; int n = (int)Math.Abs(e); if (n > 1000) throw new OverflowException(); for (int k = 0; k < n; k++) r *= v; return e < 0 ? sc(1 / r) : r; } return v; };
        un = () => { ws(); if (i < s.Length && (s[i] == '-' || s[i] == '+')) { bool neg = s[i++] == '-'; deeper(); decimal u = un(); depth--; return neg ? -u : u; } return at(); };
        at = () =>
        {
            ws(); if (i >= s.Length) throw new FormatException("an expression is missing");
            if (s[i] == '(') { i++; deeper(); decimal v = add(); depth--; ws(); if (i >= s.Length || s[i] != ')') throw new FormatException("a ( isn't closed"); i++; return v; }
            if (char.IsDigit(s[i]) || s[i] == '.') { int st = i; while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++; return decimal.Parse(s.Substring(st, i - st), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture); }
            if (char.IsLetter(s[i]))
            {
                int st = i; while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++; string name = s.Substring(st, i - st); ws();
                if (i < s.Length && s[i] == '(')
                {
                    i++; deeper(); decimal arg = add(); depth--; ws(); if (i >= s.Length || s[i] != ')') throw new FormatException("a ( isn't closed"); i++; double d = (double)arg;
                    switch (name)
                    {
                        case "sqrt": if (arg < 0) throw new FormatException("square root of a negative number"); return sc((decimal)Math.Sqrt(d));
                        case "length": return arg.ToString(CultureInfo.InvariantCulture).Replace("-", "").Replace(".", "").TrimStart('0').Length;
                        case "s": if (math) return sc((decimal)Math.Sin(d)); break; case "c": if (math) return sc((decimal)Math.Cos(d)); break; case "a": if (math) return sc((decimal)Math.Atan(d)); break;
                        case "l": if (math) { if (arg <= 0) throw new FormatException("log of a number that isn't positive"); return sc((decimal)Math.Log(d)); } break; case "e": if (math) return sc((decimal)Math.Exp(d)); break;
                    }
                    throw new FormatException(name + "(): not a bc function" + (math ? "" : " (s c a l e need bc -l)"));
                }
                decimal v; return vars.TryGetValue(name, out v) ? v : 0;
            }
            throw new FormatException("can't read '" + s.Substring(i) + "'");
        };
        decimal res = add(); ws(); if (i < s.Length) throw new FormatException("can't read '" + s.Substring(i) + "'"); return res;
    }
    int Numfmt(List<string> a, ShCtx c)
    {
        a = new List<string>(a); string to = OptVal(a, "--to", null), from = OptVal(a, "--from", null), suffix = OptVal(a, "--suffix", "");
        var vals = Files(a); if (vals.Count == 0) { var l = InLines(vals, c); if (l == null) return 1; vals = l.Where(z => z.Trim() != "").ToList(); }
        int ex = 0;
        foreach (var v0 in vals)
        {
            string v = v0.Trim(); double d;
            var m = Regex.Match(v, @"^(-?\d+(?:\.\d+)?)([KMGTPE]?)(i?)$", RegexOptions.IgnoreCase);
            if (!m.Success) { Err(c, "numfmt: invalid number: " + v); ex = 2; continue; }
            d = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); int p = "KMGTPE".IndexOf(m.Groups[2].Value.ToUpperInvariant() == "" ? " " : m.Groups[2].Value.ToUpperInvariant()) + 1;
            if (p > 0) { if (from == null) { Err(c, "numfmt: " + v + ": a suffix needs --from=si, iec or auto"); ex = 2; continue; } d *= Math.Pow(from == "si" ? 1000 : 1024, p); }
            if (to == null) { OL(c, d.ToString("0.##", CultureInfo.InvariantCulture) + suffix); continue; }
            double b = to == "si" ? 1000 : 1024; int k = 0; while (Math.Abs(d) >= b && k < 6) { d /= b; k++; }
            string unit = k == 0 ? "" : "KMGTPE"[k - 1].ToString() + (to == "iec-i" ? "i" : "");
            OL(c, (k == 0 ? d.ToString("0", CultureInfo.InvariantCulture) : Math.Abs(d) < 10 ? (Math.Ceiling(d * 10) / 10).ToString("0.0", CultureInfo.InvariantCulture) : Math.Ceiling(d).ToString("0", CultureInfo.InvariantCulture)) + unit + suffix);
        }
        return ex;
    }
    int Xxd(List<string> a, ShCtx c, bool hexdump)
    {
        a = new List<string>(a); bool plain = a.Remove("-p") | a.Remove("-ps"); int cols, len; if (!int.TryParse(OptVal(a, "-c", plain ? "30" : "16"), out cols) || cols < 1) cols = 16; cols = Math.Min(cols, 256);   /* hunters17 low: as GNU xxd (256 at most) - -c 2000000000 built a 4 GB row and i += cols overflowed */ if (!int.TryParse(OptVal(a, "-l", "-1"), out len)) len = -1;
        var b = InBytes(Files(a), c); if (b == null) return 1; if (len >= 0 && len < b.Length) Array.Resize(ref b, len);
        // QA 29 Nov: each row is copied out of the array - Skip(i) walked from the start every row on .NET Framework (quadratic)
        Func<int, int, byte[]> rowAt = (i, n) => { var r = new byte[Math.Min(n, b.Length - i)]; Array.Copy(b, i, r, 0, r.Length); return r; };
        if (plain) { for (int i = 0; i < b.Length; i += cols) { if (c.Job.Cancel) return 130; OL(c, string.Concat(rowAt(i, cols).Select(x => x.ToString("x2", CultureInfo.InvariantCulture)))); } return 0; }
        for (int i = 0; i < b.Length; i += cols)
        {
            if (c.Job.Cancel) return 130;
            var row = rowAt(i, cols); var hex = new StringBuilder();
            for (int k = 0; k < cols; k++) { hex.Append(k < row.Length ? row[k].ToString("x2", CultureInfo.InvariantCulture) : "  "); if (hexdump || k % 2 == 1) hex.Append(' '); }
            string asc = new string(row.Select(x => x >= 32 && x < 127 ? (char)x : '.').ToArray());
            OL(c, (hexdump ? i.ToString("x8", CultureInfo.InvariantCulture) + "  " : i.ToString("x8", CultureInfo.InvariantCulture) + ": ") + hex + (hexdump ? " |" + asc + "|" : " " + asc));
        }
        return 0;
    }
    int Od(List<string> a, ShCtx c)
    {
        a = new List<string>(a); string t = OptVal(a, "-t", null), addr = OptVal(a, "-A", "o"); bool chars = a.Remove("-c") || t == "c", hex1 = t == "x1", hex2 = a.Remove("-x") || t == "x2", dec = a.Remove("-d") || t == "d2" || t == "u2";
        var b = InBytes(Files(a), c); if (b == null) return 1;
        Func<int, string> ad = n => addr == "n" ? "" : (addr == "x" ? Convert.ToString(n, 16).PadLeft(7, '0') : addr == "d" ? n.ToString(CultureInfo.InvariantCulture).PadLeft(7, '0') : Convert.ToString(n, 8).PadLeft(7, '0'));
        for (int i = 0; i < b.Length; i += 16)
        {
            if (c.Job.Cancel) return 130;
            var row = new byte[Math.Min(16, b.Length - i)]; Array.Copy(b, i, row, 0, row.Length); var sb = new StringBuilder(ad(i));   /* QA 29 Nov: not Skip(i) - quadratic on .NET Framework */
            if (chars) foreach (var x in row) sb.Append(x == 10 ? "  \\n" : x == 13 ? "  \\r" : x == 9 ? "  \\t" : x == 0 ? "  \\0" : x >= 32 && x < 127 ? "   " + (char)x : " " + Convert.ToString(x, 8).PadLeft(3, '0'));
            else if (hex1) foreach (var x in row) sb.Append(" " + x.ToString("x2", CultureInfo.InvariantCulture));
            else for (int k = 0; k < row.Length; k += 2) { int w = row[k] | (k + 1 < row.Length ? row[k + 1] << 8 : 0); sb.Append(" " + (hex2 ? w.ToString("x4", CultureInfo.InvariantCulture) : dec ? w.ToString(CultureInfo.InvariantCulture).PadLeft(5) : Convert.ToString(w, 8).PadLeft(6, '0'))); }
            OL(c, sb.ToString());
        }
        if (addr != "n") OL(c, ad(b.Length));
        return 0;
    }

    // ================================================================== jq - a small, honest jq: paths (.a.b[0] .[] .["k"]), pipes,
    // keys length type values, select(expr), map(f), has("k"), -r raw strings, -c compact
    int Jq(List<string> a, ShCtx c)
    {
        a = new List<string>(a); bool raw = a.Remove("-r") | a.Remove("--raw-output"), compact = a.Remove("-c") | a.Remove("--compact-output");
        var files = Files(a); if (files.Count == 0) { Err(c, "usage: jq [-r -c] '<filter>' [file]   e.g.  curl ... | jq '.items[0].name'"); return 2; }
        string filter = files[0]; string text = files.Count > 1 ? ReadAll(files[1], c) : (NoInput(c) ? null : c.Stdin); if (text == null) return 1;
        object doc = ShellJson.Parse(text.Trim()); if (doc == null && text.Trim() != "null") { Err(c, "jq: the input isn't JSON"); return 2; }
        try
        {
            foreach (var v in JqRun(filter.Trim(), new List<object> { doc }))
                OL(c, raw && v is string ? (string)v : JqWrite(v, compact ? -1 : 0));
            return 0;
        }
        catch (FormatException e) { Err(c, "jq: " + e.Message); return 3; }
    }
    [ThreadStatic] static int jqDepth;   /* QA 29 Nov: map(map(...)) and select( ) at most 64 deep, as Json.Parse - a StackOverflowException ends the app */
    static List<object> JqRun(string f, List<object> input)
    {
        if (jqDepth >= 64) throw new FormatException("filters nested more than 64 deep");
        jqDepth++;
        try
        {
            var stages = JqSplit(f, '|'); var cur = input;
            foreach (var st in stages) { var nx = new List<object>(); foreach (var v in cur) nx.AddRange(JqOne(st.Trim(), v)); cur = nx; }
            return cur;
        }
        finally { jqDepth--; }
    }
    static List<string> JqSplit(string f, char sep)
    {
        var l = new List<string>(); int depth = 0, from = 0; bool q = false;
        for (int i = 0; i < f.Length; i++) { char ch = f[i]; if (ch == '"' && (i == 0 || f[i - 1] != '\\')) q = !q; if (q) continue; if (ch == '(' || ch == '[' || ch == '{') depth++; else if (ch == ')' || ch == ']' || ch == '}') depth--; else if (ch == sep && depth == 0) { l.Add(f.Substring(from, i - from)); from = i + 1; } }
        l.Add(f.Substring(from)); return l;
    }
    static List<object> JqOne(string f, object v)
    {
        var res = new List<object>(); if (f == "" || f == ".") { res.Add(v); return res; }
        var d = v as Dictionary<string, object>; var l = v as List<object>;
        switch (f)
        {
            case "keys": if (d != null) res.Add(d.Keys.OrderBy(k => k, StringComparer.Ordinal).Cast<object>().ToList()); else if (l != null) res.Add(Enumerable.Range(0, l.Count).Select(k => (object)(double)k).ToList()); else throw new FormatException("keys of a " + JqType(v)); return res;
            case "length": res.Add(d != null ? (double)d.Count : l != null ? (double)l.Count : v is string ? (double)((string)v).Length : v == null ? 0.0 : v is double ? Math.Abs((double)v) : 0.0); return res;
            case "type": res.Add(JqType(v)); return res;
            case "values": case ".[]": if (d != null) res.AddRange(d.Values); else if (l != null) res.AddRange(l); else throw new FormatException("can't iterate over a " + JqType(v)); return res;
            case "not": res.Add(!JqTrue(v)); return res;
            case "tostring": res.Add(v is string ? v : JqWrite(v, -1)); return res;
        }
        var fm = Regex.Match(f, @"^(select|map|has)\((.*)\)$", RegexOptions.Singleline);
        if (fm.Success)
        {
            string arg = fm.Groups[2].Value.Trim();
            if (fm.Groups[1].Value == "select") { if (JqCond(arg, v)) res.Add(v); return res; }
            if (fm.Groups[1].Value == "has") { string k = arg.Trim('"'); res.Add(d != null ? d.ContainsKey(k) : l != null && Regex.IsMatch(k, @"^\d+$") && int.Parse(k, CultureInfo.InvariantCulture) < l.Count); return res; }
            var items = d != null ? d.Values.ToList() : l; if (items == null) throw new FormatException("map over a " + JqType(v));
            res.Add(items.SelectMany(x => JqRun(arg, new List<object> { x })).ToList()); return res;
        }
        if (f.StartsWith("\"", StringComparison.Ordinal) && f.EndsWith("\"", StringComparison.Ordinal) && f.Length >= 2) { res.Add(Regex.Unescape(f.Substring(1, f.Length - 2))); return res; }
        double num; if (double.TryParse(f, NumberStyles.Float, CultureInfo.InvariantCulture, out num)) { res.Add(num); return res; }
        if (!f.StartsWith(".", StringComparison.Ordinal)) throw new FormatException("this jq knows paths (.a.b[0] .[]), | , keys, length, type, values, select(), map(), has() - not '" + f + "'");
        // a path: .a .a.b .[0] .a[1] .["k"] .[] .a[]  (a trailing ? makes a missing step quiet)
        var cur = new List<object> { v }; int i = 1;
        while (i <= f.Length)
        {
            if (i >= f.Length) break;
            var next = new List<object>(); char ch = f[i];
            if (ch == '.') { i++; continue; }
            if (ch == '[')
            {
                int e = f.IndexOf(']', i); if (e < 0) throw new FormatException("a [ isn't closed"); string inside = f.Substring(i + 1, e - i - 1).Trim(); i = e + 1;
                foreach (var x in cur)
                {
                    var xd = x as Dictionary<string, object>; var xl = x as List<object>;
                    if (inside == "") { if (xd != null) next.AddRange(xd.Values); else if (xl != null) next.AddRange(xl); else throw new FormatException("can't iterate over a " + JqType(x)); continue; }
                    if (inside.StartsWith("\"", StringComparison.Ordinal)) { object o; next.Add(xd != null && xd.TryGetValue(inside.Trim('"'), out o) ? o : null); continue; }
                    int n; if (!int.TryParse(inside, out n)) throw new FormatException("[" + inside + "]: a number or a \"key\"");
                    if (xl == null) { if (x == null) { next.Add(null); continue; } throw new FormatException("can't index a " + JqType(x) + " with a number"); }
                    if (n < 0) n += xl.Count; next.Add(n >= 0 && n < xl.Count ? xl[n] : null);
                }
            }
            else
            {
                int st = i; while (i < f.Length && (char.IsLetterOrDigit(f[i]) || f[i] == '_' || f[i] == '-' || f[i] == '$')) i++; string key = f.Substring(st, i - st); if (key == "") throw new FormatException("can't read '" + f + "'");
                bool opt = i < f.Length && f[i] == '?'; if (opt) i++;
                foreach (var x in cur) { var xd = x as Dictionary<string, object>; object o; if (xd != null) next.Add(xd.TryGetValue(key, out o) ? o : null); else if (x == null) next.Add(null); else if (!opt) throw new FormatException("can't index a " + JqType(x) + " with \"" + key + "\""); }
            }
            cur = next;
        }
        return cur;
    }
    static bool JqCond(string e, object v)
    {
        foreach (var op in new[] { "==", "!=", ">=", "<=", ">", "<" })
        {
            var parts = JqSplitOp(e, op); if (parts == null) continue;
            var l = JqRun(parts[0].Trim(), new List<object> { v }).FirstOrDefault(); var r = JqRun(parts[1].Trim(), new List<object> { v }).FirstOrDefault();
            int cmp = l is double && r is double ? ((double)l).CompareTo((double)r) : string.CompareOrdinal(JqWrite(l, -1), JqWrite(r, -1));
            return op == "==" ? cmp == 0 : op == "!=" ? cmp != 0 : op == ">=" ? cmp >= 0 : op == "<=" ? cmp <= 0 : op == ">" ? cmp > 0 : cmp < 0;
        }
        return JqTrue(JqRun(e, new List<object> { v }).FirstOrDefault());
    }
    static string[] JqSplitOp(string e, string op) { bool q = false; for (int i = 0; i + op.Length <= e.Length; i++) { if (e[i] == '"') q = !q; if (!q && string.CompareOrdinal(e, i, op, 0, op.Length) == 0 && !(op.Length == 1 && i + 1 < e.Length && e[i + 1] == '=')) return new[] { e.Substring(0, i), e.Substring(i + op.Length) }; } return null; }
    static bool JqTrue(object v) { return v != null && !(v is bool && !(bool)v); }
    static string JqType(object v) { return v == null ? "null" : v is bool ? "boolean" : v is double ? "number" : v is string ? "string" : v is List<object> ? "array" : "object"; }
    // 19 Dec (T13-4): every control character escaped, as JSON requires - a raw \b or U+0001 made strict parsers refuse the output
    internal static string JqStr(string s)
    {
        var sb = new StringBuilder(s.Length + 2); sb.Append('"');
        foreach (char c in s)
        {
            if (c == '\\') sb.Append("\\\\"); else if (c == '"') sb.Append("\\\"");
            else if (c == '\n') sb.Append("\\n"); else if (c == '\r') sb.Append("\\r"); else if (c == '\t') sb.Append("\\t");
            else if (c == '\b') sb.Append("\\b"); else if (c == '\f') sb.Append("\\f");
            else if (c < 0x20 || c == '\u2028' || c == '\u2029') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        return sb.Append('"').ToString();
    }
    static string JqWrite(object v, int ind)
    {
        if (v == null) return "null"; if (v is bool) return (bool)v ? "true" : "false";
        if (v is double) { double d = (double)v; return d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture); }
        var s = v as string; if (s != null) return JqStr(s);
        string pad = ind < 0 ? "" : new string(' ', (ind + 1) * 2), end = ind < 0 ? "" : new string(' ', ind * 2), nl = ind < 0 ? "" : "\n", sep = ind < 0 ? ":" : ": ";
        var l = v as List<object>; if (l != null) return l.Count == 0 ? "[]" : "[" + nl + string.Join("," + nl, l.Select(x => pad + JqWrite(x, ind < 0 ? -1 : ind + 1))) + nl + end + "]";
        var d0 = v as Dictionary<string, object>; if (d0 != null) return d0.Count == 0 ? "{}" : "{" + nl + string.Join("," + nl, d0.Select(kv => pad + JqWrite(kv.Key, -1) + sep + JqWrite(kv.Value, ind < 0 ? -1 : ind + 1))) + nl + end + "}";
        return "null";
    }

    // ================================================================== the shell: [[ ]], alias
    [ThreadStatic] static HashSet<string> aliasBusy;
    readonly Dictionary<string, string> shAliases = new Dictionary<string, string>(StringComparer.Ordinal);   /* this shell only: an agent's alias never changes the Terminal's */
    int Alias(List<string> a, ShCtx c)
    {
        if (a.Count == 0) { List<KeyValuePair<string, string>> all; lock (shAliases) all = shAliases.OrderBy(k => k.Key, StringComparer.Ordinal).ToList(); foreach (var kv in all) OL(c, "alias " + kv.Key + "='" + kv.Value.Replace("'", "'\\''") + "'"); return 0; }
        int ex = 0;
        foreach (var w in a)
        {
            int eq = w.IndexOf('=');
            if (eq <= 0) { string v; lock (shAliases) if (shAliases.TryGetValue(w, out v)) OL(c, "alias " + w + "='" + v + "'"); else { Err(c, "alias: " + w + ": not found"); ex = 1; } continue; }
            string name = w.Substring(0, eq); if (!Regex.IsMatch(name, @"^[A-Za-z0-9_.:-]+$")) { Err(c, "alias: " + name + ": not a valid name"); ex = 1; continue; }
            lock (shAliases) shAliases[name] = w.Substring(eq + 1);
        }
        return ex;
    }
    // an alias: its text with the arguments after it, run in this shell (an alias can cd); never itself again inside
    int RunAlias(string name, List<string> args, ShCtx c, out bool ran)
    {
        ran = false; string text; lock (shAliases) if (!shAliases.TryGetValue(name, out text)) return 0;
        if (aliasBusy == null) aliasBusy = new HashSet<string>(); if (aliasBusy.Contains(name)) return 0;
        if (aliasBusy.Count >= 40) { ran = true; Err(c, name + ": aliases nested 40 deep - stopped (a1 runs a2 runs a3 ...)"); return 1; }   /* QA 29 Nov: a long chain can't overflow the stack */
        ran = true; aliasBusy.Add(name);
        try { return ShRunText(text + (args.Count > 0 ? " " + string.Join(" ", args.Select(ShQuote)) : ""), c); }
        finally { aliasBusy.Remove(name); }
    }
    // [[ ]]: && || ! ( ), == != (a pattern on the right unless it was quoted), =~ (a regex; BASH_REMATCH gets the groups),
    // < > on strings, and everything test knows (-f -d -z -n -eq ...)
    int DblTest(List<string> a, ShCtx c)
    {
        if (a.Count == 0 || a[a.Count - 1] != "]]") { Err(c, "[[: missing ]]"); return 2; }
        var t = a.Take(a.Count - 1).ToList(); int i = 0, depth = 0;   /* QA 29 Nov: ( and ! at most 200 deep (a StackOverflowException ends the app) */
        Action deeper = () => { if (++depth > 200) throw new FormatException("( or ! nested more than 200 deep"); };
        Func<string, string> plain = s => s.StartsWith("\u0015", StringComparison.Ordinal) ? s.Substring(1) : s;
        Func<bool> orE = null, andE = null, notE = null, prim = null;
        orE = () => { bool v = andE(); while (i < t.Count && t[i] == "||") { i++; bool r = andE(); v = v || r; } return v; };
        andE = () => { bool v = notE(); while (i < t.Count && t[i] == "&&") { i++; bool r = notE(); v = v && r; } return v; };
        notE = () => { if (i < t.Count && t[i] == "!") { i++; deeper(); bool nv = !notE(); depth--; return nv; } return prim(); };
        prim = () =>
        {
            if (i >= t.Count) throw new FormatException("an argument is missing");
            if (t[i] == "(") { i++; deeper(); bool v = orE(); depth--; if (i >= t.Count || t[i] != ")") throw new FormatException("a ( isn't closed"); i++; return v; }
            if (i + 2 < t.Count + 0 + 1 && i + 1 < t.Count && new[] { "==", "=", "!=", "=~", "<", ">" }.Contains(t[i + 1]) && i + 2 < t.Count)
            {
                string l = plain(t[i]), op = t[i + 1], rRaw = t[i + 2], r = plain(rRaw); bool quoted = rRaw.StartsWith("\u0015", StringComparison.Ordinal); i += 3;
                if (op == "=~")
                {
                    Match m; try { m = Regex.Match(l, r, RegexOptions.None, TimeSpan.FromSeconds(2)); } catch (ArgumentException e) { throw new FormatException("=~ " + r + ": not a regex (" + e.Message.Split('-').Last().Trim() + ")"); }
                    lock (Env.Vars) Env.Arrs["BASH_REMATCH"] = m.Success ? m.Groups.Cast<Group>().Select(g => g.Value).ToList() : new List<string>();
                    return m.Success;
                }
                if (op == "<") return string.CompareOrdinal(l, r) < 0; if (op == ">") return string.CompareOrdinal(l, r) > 0;
                bool eq = quoted ? l == r : Regex.IsMatch(l, "^" + GlobRx(r) + "$", RegexOptions.Singleline, TimeSpan.FromSeconds(2));   /* QA 29 Nov: a timeout, as =~ has */
                return op == "!=" ? !eq : eq;
            }
            // everything else: test's own primaries (unary -f -z ..., binary -eq -lt -nt ...)
            int j = i; var piece = new List<string>(); while (j < t.Count && t[j] != "&&" && t[j] != "||" && t[j] != ")") piece.Add(plain(t[j++]));
            i = j; if (piece.Count == 1) return piece[0] != "";
            return Test(piece);
        };
        try { bool v = orE(); if (i < t.Count) throw new FormatException("unexpected '" + plain(t[i]) + "'"); return v ? 0 : 1; }
        catch (FormatException e) { Err(c, "[[: " + e.Message); return 2; }
        catch (RegexMatchTimeoutException) { Err(c, "[[: the pattern took too long - stopped"); return 2; }
    }
    int Cal(List<string> a, ShCtx c)
    {
        var now = DateTime.Today; int m = now.Month, y = now.Year, v;
        var bad = a.FirstOrDefault(z => !int.TryParse(z, out v)); if (bad != null) { Err(c, "cal: " + bad + ": not a month or a year - usage: cal [month] [year]"); return 1; }   /* QA 29 Nov: never dropped without a word */
        var nums = a.Select(z => int.Parse(z, CultureInfo.InvariantCulture)).ToList();
        if (nums.Count > 2) { Err(c, "cal: at most a month and a year (cal 3 2026)"); return 2; }   /* hunters17 shell L7 */
        if (nums.Count == 1) { if (nums[0] >= 1 && nums[0] <= 12) m = nums[0]; else y = nums[0]; } else if (nums.Count >= 2) { m = nums[0]; y = nums[1]; }
        if (m < 1 || m > 12 || y < 1 || y > 9999) { Err(c, "cal: usage: cal [month] [year]"); return 1; }
        var ci = CultureInfo.CurrentCulture; var first = new DateTime(y, m, 1); int fdow = (int)ci.DateTimeFormat.FirstDayOfWeek;
        string title = first.ToString("MMMM yyyy", ci); OL(c, title.PadLeft((20 + title.Length) / 2), ShBlue);
        OL(c, string.Join(" ", Enumerable.Range(0, 7).Select(k => ci.DateTimeFormat.GetShortestDayName((DayOfWeek)((k + fdow) % 7)).PadLeft(2).Substring(0, 2))), ShDim);
        int off = ((int)first.DayOfWeek - fdow + 7) % 7; var sb = new StringBuilder(new string(' ', off * 3));
        for (int d = 1; d <= DateTime.DaysInMonth(y, m); d++)
        {
            sb.Append(d.ToString(CultureInfo.InvariantCulture).PadLeft(2)); off++;
            if (off % 7 == 0) { OL(c, sb.ToString()); sb.Clear(); } else sb.Append(' ');
        }
        if (sb.Length > 0) OL(c, sb.ToString().TrimEnd());
        return 0;
    }
    // file: what a file is, from its first bytes (as file(1) does with its magic numbers)
    int FileType(List<string> a, ShCtx c)
    {
        var files = Files(a); if (files.Count == 0) { Err(c, "usage: file <name>..."); return 1; } int ex = 0;
        foreach (var f in files)
        {
            string r = Real(Abs(f)); string what;
            if (r != null && Directory.Exists(r)) what = "directory";
            else if (r == null || !File.Exists(r)) { OL(c, f + ": cannot open (No such file or directory)"); ex = 1; continue; }
            else
            {
                byte[] h = new byte[600]; int n; try { using (var s = new FileStream(r, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) n = s.Read(h, 0, h.Length); } catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; OL(c, f + ": cannot open (" + e.Message + ")"); ex = 1; continue; }
                what = Magic(h, n, new FileInfo(r).Length);
            }
            OL(c, f + ": " + what);
        }
        return ex;
    }
    static string Magic(byte[] h, int n, long size)
    {
        if (size == 0) return "empty";
        Func<string, bool> at0 = s => n >= s.Length && Enumerable.Range(0, s.Length).All(k => h[k] == (byte)s[k]);
        Func<int, int, int> be = (o, len) => { int v = 0; for (int k = 0; k < len; k++) v = (v << 8) | h[o + k]; return v; };
        if (at0("MZ")) { int pe = n > 0x40 ? BitConverter.ToInt32(h, 0x3C) : -1; if (pe > 0 && pe + 6 < n && h[pe] == 'P' && h[pe + 1] == 'E') { int mach = BitConverter.ToUInt16(h, pe + 4); return "PE32" + (mach == 0x8664 || mach == 0xAA64 ? "+" : "") + " executable (Windows), " + (mach == 0x8664 ? "x86-64" : mach == 0xAA64 ? "Aarch64" : mach == 0x14c ? "Intel 80386" : "machine 0x" + mach.ToString("x", CultureInfo.InvariantCulture)); } return "MS-DOS executable"; }
        if (at0("\u007fELF")) return n > 4 ? "ELF " + (h[4] == 2 ? "64" : "32") + "-bit executable (Linux)" : "ELF executable (Linux)";   /* hunters17 shell L6: never a byte past the file's end */
        if (at0("%PDF")) return "PDF document" + (n > 8 ? ", version " + Encoding.ASCII.GetString(h, 5, 3) : "");
        if (at0("\u0089PNG")) return n >= 24 ? "PNG image data, " + be(16, 4) + " x " + be(20, 4) : "PNG image data";
        if (n >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return "JPEG image data";
        if (at0("GIF8")) return n >= 10 ? "GIF image data, " + BitConverter.ToUInt16(h, 6) + " x " + BitConverter.ToUInt16(h, 8) : "GIF image data";
        if (at0("BM") && n > 26) return "PC bitmap, " + BitConverter.ToInt32(h, 18) + " x " + Math.Abs(BitConverter.ToInt32(h, 22));
        if (at0("PK\u0003\u0004")) { string body = Encoding.ASCII.GetString(h, 0, n); return body.Contains("word/") ? "Microsoft Word 2007+" : body.Contains("xl/") ? "Microsoft Excel 2007+" : body.Contains("ppt/") ? "Microsoft PowerPoint 2007+" : "Zip archive data"; }
        if (n >= 2 && h[0] == 0x1F && h[1] == 0x8B) return "gzip compressed data";
        if (at0("7z\u00bc\u00af")) return "7-zip archive data"; if (at0("Rar!")) return "RAR archive data";
        if (at0("SQLite format 3")) return "SQLite 3.x database";
        if (at0("ID3") || (n >= 2 && h[0] == 0xFF && (h[1] & 0xE0) == 0xE0)) return "Audio file (MPEG layer III)";
        if (at0("RIFF") && n >= 12) { string k = Encoding.ASCII.GetString(h, 8, 4); return k == "WAVE" ? "RIFF (little-endian) data, WAVE audio" : k == "AVI " ? "RIFF (little-endian) data, AVI" : k == "WEBP" ? "RIFF (little-endian) data, Web/P image" : "RIFF (little-endian) data"; }
        if (n >= 12 && Encoding.ASCII.GetString(h, 4, 4) == "ftyp") return "ISO Media, MP4 / QuickTime";
        if (at0("\u00d4\u00c3\u00b2\u00a1") || at0("\u00a1\u00b2\u00c3\u00d4")) return "pcap capture file"; if (n >= 4 && h[0] == 0x0A && h[1] == 0x0D && h[2] == 0x0D && h[3] == 0x0A) return "pcapng capture file";
        if (n >= 3 && h[0] == 0xEF && h[1] == 0xBB && h[2] == 0xBF) return "UTF-8 Unicode (with BOM) text" + Crlf(h, n);
        if (n >= 2 && ((h[0] == 0xFF && h[1] == 0xFE) || (h[0] == 0xFE && h[1] == 0xFF))) return "Unicode text, UTF-16, " + (h[0] == 0xFF ? "little" : "big") + "-endian text";
        if (h.Take(n).Any(b => b == 0)) return "data";
        string txt = Encoding.UTF8.GetString(h, 0, n).TrimStart();
        string kind = txt.StartsWith("<?xml", StringComparison.Ordinal) ? "XML document" : Regex.IsMatch(txt, "^<(!doctype html|html)", RegexOptions.IgnoreCase) ? "HTML document" : txt.StartsWith("#!", StringComparison.Ordinal) ? "script, " + txt.Split('\n')[0].Trim() + "," : (txt.StartsWith("{", StringComparison.Ordinal) || txt.StartsWith("[", StringComparison.Ordinal)) && ShellJson.Parse(txt) != null ? "JSON data" : "";
        bool ascii = h.Take(n).All(b => b < 128);
        return (kind != "" ? kind + ", " : "") + (ascii ? "ASCII text" : "UTF-8 Unicode text") + Crlf(h, n);
    }
    static string Crlf(byte[] h, int n) { for (int k = 1; k < n; k++) if (h[k] == 10 && h[k - 1] == 13) return ", with CRLF line terminators"; return ""; }


    // ================================================================== the system
    // date: -u (UTC), -d / --date (a given date), -R, -I, +FORMAT with the strftime letters people use
    int ShDate(List<string> a, ShCtx c)
    {
        a = new List<string>(a); bool utc = a.Remove("-u") | a.Remove("--utc") | a.Remove("--universal"); string given = OptVal(a, "-d", OptVal(a, "--date", null));
        DateTimeOffset t = utc ? DateTimeOffset.UtcNow : DateTimeOffset.Now;
        if (given != null) { DateTimeOffset g; long ep; if (given.StartsWith("@", StringComparison.Ordinal) && long.TryParse(given.Substring(1), out ep)) { if (ep < -62135596800L || ep > 253402300799L) { Err(c, "date: '" + given + "' is outside years 1-9999"); return 1; } t = DateTimeOffset.FromUnixTimeSeconds(ep); }   /* 20 Dec: it threw */ else if (given == "yesterday") t = t.AddDays(-1); else if (given == "tomorrow") t = t.AddDays(1); else if (DateTimeOffset.TryParse(given, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out g)) t = g; else { Err(c, "date: invalid date '" + given + "'"); return 1; } if (utc) t = t.ToUniversalTime(); else t = t.ToLocalTime(); }
        string fmt = a.FirstOrDefault(z => z.StartsWith("+", StringComparison.Ordinal));
        if (a.Contains("-R")) fmt = "+%a, %d %b %Y %H:%M:%S %z"; else if (a.Contains("-I") || a.Contains("--iso-8601")) fmt = "+%F";
        OL(c, fmt == null ? t.ToString("ddd MMM d HH:mm:ss ", CultureInfo.InvariantCulture) + (utc ? "UTC" : Zone(t)) + t.ToString(" yyyy", CultureInfo.InvariantCulture) : Strftime(fmt.Substring(1), t, utc));
        return 0;
    }
    static string Zone(DateTimeOffset t) { var tz = TimeZoneInfo.Local; string n = tz.IsDaylightSavingTime(t) ? tz.DaylightName : tz.StandardName; var ab = string.Concat(n.Split(' ').Where(w => w.Length > 0 && char.IsUpper(w[0])).Select(w => w[0])); return ab.Length >= 2 && ab.Length <= 5 ? ab : "UTC" + t.ToString("zzz", CultureInfo.InvariantCulture); }
    static string Strftime(string f, DateTimeOffset t, bool utc)
    {
        var sb = new StringBuilder(); var ci = CultureInfo.InvariantCulture;
        for (int i = 0; i < f.Length; i++)
        {
            if (f[i] != '%' || i + 1 >= f.Length) { sb.Append(f[i]); continue; }
            char k = f[++i];
            switch (k)
            {
                case 'Y': sb.Append(t.ToString("yyyy", ci)); break; case 'y': sb.Append(t.ToString("yy", ci)); break; case 'm': sb.Append(t.ToString("MM", ci)); break; case 'd': sb.Append(t.ToString("dd", ci)); break;
                case 'e': sb.Append(t.Day.ToString(ci).PadLeft(2)); break; case 'H': sb.Append(t.ToString("HH", ci)); break; case 'I': sb.Append(t.ToString("hh", ci)); break; case 'M': sb.Append(t.ToString("mm", ci)); break;
                case 'S': sb.Append(t.ToString("ss", ci)); break; case 'p': sb.Append(t.Hour < 12 ? "AM" : "PM"); break; case 'a': sb.Append(t.ToString("ddd", ci)); break; case 'A': sb.Append(t.ToString("dddd", ci)); break;
                case 'b': case 'h': sb.Append(t.ToString("MMM", ci)); break; case 'B': sb.Append(t.ToString("MMMM", ci)); break; case 'j': sb.Append(t.DayOfYear.ToString("000", ci)); break;
                case 'u': sb.Append(((int)t.DayOfWeek == 0 ? 7 : (int)t.DayOfWeek).ToString(ci)); break; case 'w': sb.Append(((int)t.DayOfWeek).ToString(ci)); break; case 's': sb.Append(t.ToUnixTimeSeconds().ToString(ci)); break;
                case 'N': sb.Append((t.Ticks % TimeSpan.TicksPerSecond * 100).ToString("000000000", ci)); break; case 'z': sb.Append(t.ToString("zzz", ci).Replace(":", "")); break; case 'Z': sb.Append(utc ? "UTC" : Zone(t)); break;
                case 'F': sb.Append(t.ToString("yyyy-MM-dd", ci)); break; case 'T': sb.Append(t.ToString("HH:mm:ss", ci)); break; case 'D': sb.Append(t.ToString("MM/dd/yy", ci)); break; case 'R': sb.Append(t.ToString("HH:mm", ci)); break;
                case 'c': sb.Append(t.ToString("ddd MMM d HH:mm:ss yyyy", ci)); break; case 'V': sb.Append(CultureInfo.InvariantCulture.Calendar.GetWeekOfYear(t.DateTime, CalendarWeekRule.FirstFourDayWeek, DayOfWeek.Monday).ToString("00", ci)); break;
                case 'n': sb.Append('\n'); break; case 't': sb.Append('\t'); break; case '%': sb.Append('%'); break; default: sb.Append('%').Append(k); break;
            }
        }
        return sb.ToString();
    }
}
