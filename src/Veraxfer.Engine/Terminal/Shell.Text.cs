// VeraXfer Terminal: ported from AdeeboMeter's Terminal (FullView.ShellSys.cs and ShellAwk.cs), the text tools (cut tr sed awk xargs base64 the hash sums nl rev shuf yes watch df du).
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
    int SysCmd(string cmd, List<string> a, ShCtx c)
    {
        switch (cmd)
        {
            case "df": return Df(a, c);
            case "du": return Du(a, c);
            case "watch": return ShWatch(a, c);
            case "cut": return Cut(a, c);
            case "tr": return Tr(a, c);
            case "sed": return Sed(a, c);
            case "awk": case "gawk": return Awk(a, c);
            case "xargs": return Xargs(a, c);
            case "rev": { var l = InStream(Files(a), c); if (l == null) return 1; foreach (var x in l) { var si = StringInfo.GetTextElementEnumerator(x); var els = new List<string>(); while (si.MoveNext()) els.Add(si.GetTextElement()); els.Reverse(); OL(c, string.Concat(els)); } return 0; }   /* #71: characters, not UTF-16 halves */
            case "nl": { var l = InStream(Files(a), c); if (l == null) return 1; int n = 0; foreach (var x in l) OL(c, (x.Trim() == "" ? "" : (++n).ToString(CultureInfo.InvariantCulture)).PadLeft(6) + (x.Trim() == "" ? "" : "\t" + x)); return 0; }
            case "shuf":   /* Hunt3: -n N (shuf -n 1 file read "1" as a file name) */
                {
                    a = new List<string>(a); int take; string nv = OptVal(a, "-n", OptVal(a, "--head-count", null)); if (nv == null) take = int.MaxValue; else if (!int.TryParse(nv, NumberStyles.None, CultureInfo.InvariantCulture, out take)) { Err(c, "shuf: -n " + nv + ": a number of lines"); return 1; }
                    var l = InLines(Files(a), c); if (l == null) return 1; var rnd = new Random(); foreach (var x in l.OrderBy(z => rnd.Next()).Take(take)) OL(c, x); return 0;
                }
            case "yes": { string w = a.Count > 0 ? string.Join(" ", a) : "y"; for (int i = 0; i < 10000 && !c.Job.Cancel; i++) OL(c, w); return 0; }
            case "base64": return B64(a, c);
            case "md5sum": case "sha1sum": case "sha256sum": case "sha512sum": return HashSum(cmd, a, c);
        }
        return MoreCmd(cmd, a, c);   /* 29 Nov: the deeper commands (FullView.ShellMore.cs) */
    }
    static string Human(double bytes)
    {
        string[] u = { "B", "K", "M", "G", "T", "P" }; int i = 0; while (bytes >= 1024 && i < u.Length - 1) { bytes /= 1024; i++; }
        return (i == 0 ? bytes.ToString("0", CultureInfo.InvariantCulture) : bytes < 10 ? bytes.ToString("0.0", CultureInfo.InvariantCulture) : bytes.ToString("0", CultureInfo.InvariantCulture)) + u[i];
    }
    void Table(ShCtx c, List<string[]> rows, ShellColor head, params bool[] right)
    {
        if (rows.Count == 0) return; int n = rows.Max(r => r.Length); var w = new int[n];
        foreach (var r in rows) for (int i = 0; i < r.Length; i++) w[i] = Math.Max(w[i], (r[i] ?? "").Length);
        for (int k = 0; k < rows.Count; k++)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < rows[k].Length; i++) { string v = rows[k][i] ?? ""; bool rt = i < right.Length && right[i]; if (i == rows[k].Length - 1 && !rt) sb.Append(v); else sb.Append(rt ? v.PadLeft(w[i]) : v.PadRight(w[i])).Append("  "); }
            OL(c, sb.ToString().TrimEnd(), k == 0 ? head : ShFg);
        }
    }



    // ---------- disks
    // #75/#76: like GNU - 1K blocks unless -h, the Filesystem column one word (C:), Use% = used / (used + avail) rounded up
    int Df(List<string> a, ShCtx c)
    {
        string fl = Flags(a); bool h = fl.Contains('h'), m = fl.Contains('m'), typ = fl.Contains('T');
        string unitHead = h ? "Size" : m ? "1M-blocks" : "1K-blocks";
        var rows = new List<string[]> { typ ? new[] { "Filesystem", "Type", unitHead, "Used", "Avail", "Use%", "Mounted on" } : new[] { "Filesystem", unitHead, "Used", "Avail", "Use%", "Mounted on" } };
        // hunt-5: df path... shows only the disks those paths are on. VeraXfer: the disks under /downloads and /data, by those names
        int ex = 0; var shown = new List<KeyValuePair<string, string>>();
        foreach (var pth in Files(a)) { string r = Real(Abs(pth)); if (r == null || (!File.Exists(r) && !Directory.Exists(r))) { Err(c, "df: " + pth + ": no such file or folder in /downloads or /data"); ex = 1; continue; } shown.Add(new KeyValuePair<string, string>(Abs(pth), r)); }
        if (shown.Count == 0 && ex != 0) return ex;
        if (shown.Count == 0) foreach (var top in new[] { "/downloads", "/data" }) { string r = Real(top); if (r != null && Directory.Exists(r)) shown.Add(new KeyValuePair<string, string>(top, r)); }
        foreach (var kv in shown)
        {
            long tot, avail, free; string fs, name;
            try { var d = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(kv.Value))); if (!d.IsReady) continue; tot = d.TotalSize; avail = d.AvailableFreeSpace; free = d.TotalFreeSpace; fs = d.DriveFormat; name = d.Name.TrimEnd(Path.DirectorySeparatorChar); if (name == "") name = "/"; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { continue; }
            long used = tot - free; Func<long, string> f = v => h ? Human(v) : m ? (v / 1048576).ToString(CultureInfo.InvariantCulture) : (v / 1024).ToString(CultureInfo.InvariantCulture);
            string pct = used + avail > 0 ? Math.Ceiling(100.0 * used / (used + avail)).ToString("0", CultureInfo.InvariantCulture) + "%" : "-";
            rows.Add(typ ? new[] { name, fs.ToLowerInvariant(), f(tot), f(used), f(avail), pct, kv.Key } : new[] { name, f(tot), f(used), f(avail), pct, kv.Key });
        }
        if (typ) Table(c, rows, ShBlue, false, false, true, true, true, true, false); else Table(c, rows, ShBlue, false, true, true, true, true, false);
        return ex;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint GetCompressedFileSizeW(string name, out uint high);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h, out ByHandleInfo info);
    [StructLayout(LayoutKind.Sequential)] struct ByHandleInfo { public uint Attrs, CLo, CHi, ALo, AHi, WLo, WHi, Volume, SizeHi, SizeLo, Links, IdxHi, IdxLo; }
    // a file with more than one name (a hard link): its volume and file number, so du counts it once like GNU du; null for an ordinary file
    static string LinkId(string f)
    {
        try { return LinkId1(f); } catch (DllNotFoundException) { return null; } catch (EntryPointNotFoundException) { return null; }
    }
    static string LinkId1(string f)
    {
        using (var hd = CreateFileW(f, 0x80 /* read attributes */, 7, IntPtr.Zero, 3 /* existing */, 0x02000000 | 0x00200000 /* backup semantics, the link itself */, IntPtr.Zero))
        {
            ByHandleInfo bi; if (hd.IsInvalid || !GetFileInformationByHandle(hd, out bi) || bi.Links < 2) return null;
            return bi.Volume.ToString("x8", CultureInfo.InvariantCulture) + ":" + bi.IdxHi.ToString("x8", CultureInfo.InvariantCulture) + bi.IdxLo.ToString("x8", CultureInfo.InvariantCulture);
        }
    }
    // #16/#75/#77/#78: GNU-style - 1K blocks unless -h (or -m), space actually taken on disk (compressed and sparse files count
    // what they use; --apparent-size gives the lengths), junctions never followed, and every folder it couldn't read named.
    // A hard-linked file counts once, wherever its first name is (-l / --count-links: every name)
    int Du(List<string> a, ShCtx c)
    {
        string fl = Flags(a); bool sum = fl.Contains('s'), h = fl.Contains('h'), mb = fl.Contains('m'), apparent = a.Contains("--apparent-size") || fl.Contains('b'), allLinks = fl.Contains('l') || a.Contains("--count-links"); int depth = sum ? 0 : int.MaxValue;
        foreach (var x in a) { var m = Regex.Match(x, @"^(?:--max-depth=|-[a-zA-Z]*d)(\d+)$"); if (m.Success && !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out depth)) depth = int.MaxValue; }   /* Hunt3: -hd1 too; -d99999999999 was an overflow crash */
        int di = a.FindIndex(z => Regex.IsMatch(z, "^-[a-zA-Z]*d$")); if (di >= 0) { if (di + 1 >= a.Count || !int.TryParse(a[di + 1], out depth) || depth < 0) { Err(c, "du: -d needs a number of levels, like -d 1"); return 1; } }   /* hunters11 shell L-22 */
        var paths = a.Where((z, i) => !z.StartsWith("-", StringComparison.Ordinal) && !(i > 0 && i - 1 == di)).DefaultIfEmpty(".").ToList();
        int files = 0, denied = 0; var sw = System.Diagnostics.Stopwatch.StartNew(); bool ex1 = false;
        Func<long, string> unit = v => h ? Human(v) : mb ? ((v + 1048575) / 1048576).ToString(CultureInfo.InvariantCulture) : ((v + 1023) / 1024).ToString(CultureInfo.InvariantCulture);
        Func<string, long> fileSize = f => { if (!apparent && OperatingSystem.IsWindows()) { uint hi; uint lo = GetCompressedFileSizeW(f, out hi); if (!(lo == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0)) return ((long)hi << 32) | lo; } try { return new FileInfo(f).Length; } catch (IOException) { return 0; } };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Func<string, long> once = f => { if (!allLinks) { string id = LinkId(f); if (id != null && !seen.Add(id)) return 0; } return fileSize(f); };
        Func<string, string, int, long> walk = null;
        walk = (dir, shown, level) =>
        {
            long t = 0; if (c.Job.Cancel || files > 1000000) return 0;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir)) { files++; t += once(f); }
                foreach (var d in Directory.EnumerateDirectories(dir)) { if (IsLink(d)) continue; t += walk(d, shown.TrimEnd('/') + "/" + Path.GetFileName(d), level + 1); }
            }
            catch (UnauthorizedAccessException) { denied++; if (denied <= 5) Err(c, "du: cannot read '" + shown + "': permission denied"); ex1 = true; }
            catch (IOException e) { denied++; if (denied <= 5) Err(c, "du: cannot read '" + shown + "': " + e.Message.Trim()); ex1 = true; }
            if (level <= depth && level > 0) OL(c, unit(t).PadRight(8) + shown);
            return t;
        };
        foreach (var p in paths)
        {
            string r = Real(Abs(p)); if (r == null || (!Directory.Exists(r) && !File.Exists(r))) { Err(c, "du: " + p + ": not a folder or file on a disk"); ex1 = true; continue; }
            if (File.Exists(r)) { OL(c, unit(once(r)).PadRight(8) + p); continue; }   /* review NH-6: a file named twice (or a hard link of one) counts once, like the walk */
            long total = walk(r, p, 0);
            OL(c, unit(total).PadRight(8) + p, ShCyan);
        }
        if (denied > 5) Err(c, "du: " + denied + " folders couldn't be read in all - the totals leave them out");
        if (files > 1000000) Err(c, "du: stopped counting at 1,000,000 files - the totals are partial");
        return c.Job.Cancel ? 130 : ex1 ? 1 : 0;
    }


    // #87: every N seconds from one start to the next (not after the command plus N); -n 5, -n5 and --interval=5
    int ShWatch(List<string> a, ShCtx c)
    {
        double every = 2; int k = 0;
        while (k < a.Count && a[k].StartsWith("-", StringComparison.Ordinal))
        {
            string v; if ((a[k] == "-n" || a[k] == "--interval") && k + 1 < a.Count) { v = a[k + 1]; k += 2; } else if (a[k].StartsWith("-n", StringComparison.Ordinal) && a[k].Length > 2) { v = a[k].Substring(2); k++; } else if (a[k].StartsWith("--interval=", StringComparison.Ordinal)) { v = a[k].Substring(11); k++; } else { Err(c, "watch: " + a[k] + ": this watch knows -n SECONDS"); return 2; }
            if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out every)) { Err(c, "watch: " + v + ": not a number of seconds"); return 2; }
        }
        string line = string.Join(" ", a.Skip(k).Select(z => z.Contains(" ") ? ShQuote(z) : z)); every = Math.Max(0.5, Math.Min(3600, every));
        if (line == "") { Err(c, "usage: watch [-n secs] command"); return 2; }
        if (!c.Out.Screen || c.Job.Bg) { Err(c, "watch: needs the screen - not in a pipe or the background"); return 1; }
        var env = Env.Clone();
        while (!c.Job.Cancel)
        {
            var start = DateTime.UtcNow; var cap = new ShOut { Cap = new StringBuilder(), Job = c.Job }; cap.ErrCap = cap.Cap;
            var saved = tEnv; tEnv = env.Clone(); try { ShRunText(line, new ShCtx { Job = c.Job, Out = cap, Args = c.Args, Yes = c.Yes, Script = true }); } finally { tEnv = saved; }
            /* no live area on this screen: each round clears it and writes the frame, as Linux watch does */
            var fr = new StringBuilder("Every " + every.ToString("0.#", CultureInfo.InvariantCulture) + "s: " + line + "    " + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " · Ctrl+C to leave\n\n");
            foreach (var l in SplitLines(cap.Cap.ToString()).Take(60)) fr.Append(l).Append('\n');
            if (c.Job.Cancel) break;
            ClearScreen(); SW(fr.ToString(), ShFg);
            var until = start.AddSeconds(every); while (!c.Job.Cancel && DateTime.UtcNow < until) Thread.Sleep(50);
        }
        return 0;
    }



    // ---------- text tools
    // #60: fields come out in the line's own order, each once
    int Cut(List<string> a, ShCtx c)
    {
        string d = "\t", f = null, ch = null; bool onlyDelim = false; var files = new List<string>();
        for (int i = 0; i < a.Count; i++)
        {
            string w = a[i];
            if (w == "-d" && i + 1 < a.Count) { d = a[++i]; continue; } if (w.StartsWith("-d", StringComparison.Ordinal)) { d = w.Substring(2); continue; }
            if (w == "-f" && i + 1 < a.Count) { f = a[++i]; continue; } if (w.StartsWith("-f", StringComparison.Ordinal)) { f = w.Substring(2); continue; }
            if ((w == "-c" || w == "-b") && i + 1 < a.Count) { ch = a[++i]; continue; } if (w.StartsWith("-c", StringComparison.Ordinal) || w.StartsWith("-b", StringComparison.Ordinal)) { ch = w.Substring(2); continue; }
            if (w == "-s") { onlyDelim = true; continue; }
            files.Add(w);
        }
        if (f == null && ch == null) { Err(c, "usage: cut -d ',' -f 1,3   or   cut -c 1-10"); return 2; }
        if (d.Length != 1) { Err(c, "cut: the delimiter must be one character"); return 2; }
        /* hunters11 shell L-8: GNU's errors, not empty lines */
        foreach (var part in (f ?? ch).Split(','))
        {
            var mm = Regex.Match(part, @"^([0-9]*)-?([0-9]*)$"); int x0, y0;
            if (part == "0" || part.StartsWith("0-", StringComparison.Ordinal)) { Err(c, "cut: fields and characters are numbered from 1"); return 2; }
            if (mm.Success && ((mm.Groups[1].Value != "" && !int.TryParse(mm.Groups[1].Value, out x0)) || (mm.Groups[2].Value != "" && !int.TryParse(mm.Groups[2].Value, out y0)))) { Err(c, "cut: " + part + ": a field or character number too large"); return 2; }   /* QA 29 Nov: never an overflow, never skipped in silence */
            if (mm.Success && int.TryParse(mm.Groups[1].Value, out x0) && int.TryParse(mm.Groups[2].Value, out y0) && part.Contains("-") && y0 < x0) { Err(c, "cut: invalid decreasing range " + part); return 2; }
        }
        var l = InStream(files, c); if (l == null) return 1;
        Func<string, int, List<int>> pick = (spec, max) => { var r = new SortedSet<int>(); foreach (var part in spec.Split(',')) { var m = Regex.Match(part, @"^(\d*)-(\d*)$"); int x, y; if (m.Success) { x = m.Groups[1].Value == "" ? 1 : int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); y = m.Groups[2].Value == "" ? max : int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture); for (int k = x; k <= Math.Min(y, max); k++) r.Add(k); } else if (int.TryParse(part, out x)) r.Add(x); } return r.ToList(); };
        foreach (var x in l)
        {
            if (ch != null) { OL(c, string.Concat(pick(ch, x.Length).Where(k => k >= 1 && k <= x.Length).Select(k => x[k - 1]))); continue; }
            var parts = x.Split(d[0]); if (parts.Length == 1) { if (!onlyDelim) OL(c, x); continue; }
            OL(c, string.Join(d, pick(f, parts.Length).Where(k => k >= 1 && k <= parts.Length).Select(k => parts[k - 1])));
        }
        return 0;
    }
    /* sed's replacement as a .NET one: \1-\9 groups, & the match, \& a literal &, \n \t, \\ a backslash, $ literal */
    internal static string SedRep(string r)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < r.Length; i++)
        {
            char c = r[i];
            if (c == '\\' && i + 1 < r.Length)
            {
                char d = r[++i];
                if (d >= '0' && d <= '9') sb.Append("${").Append(d).Append('}');
                else if (d == 'n') sb.Append('\n'); else if (d == 't') sb.Append('\t'); else if (d == '$') sb.Append("$$"); else sb.Append(d);
            }
            else if (c == '&') sb.Append("$0");
            else if (c == '$') sb.Append("$$");
            else sb.Append(c);
        }
        return sb.ToString();
    }
    static string TrSet(string s)
    {
        s = s.Replace("[:upper:]", "A-Z").Replace("[:lower:]", "a-z").Replace("[:digit:]", "0-9").Replace("[:alpha:]", "A-Za-z").Replace("[:alnum:]", "A-Za-z0-9").Replace("[:space:]", " \t\n\r\f\v").Replace("[:punct:]", "!-/:-@[-`{-~").Replace("[:blank:]", " \t").Replace("[:xdigit:]", "0-9A-Fa-f").Replace("[:graph:]", "!-~").Replace("[:print:]", " -~").Replace("[:cntrl:]", "\u0000-\u001F\u007F");   /* round 6 D2-20: all of POSIX's classes */
        s = ShUnesc(s, true);   /* 19 Dec (T110-2): read left to right - '\\n' is backslash and n */
        var sb = new StringBuilder(); for (int i = 0; i < s.Length; i++) { if (i + 2 < s.Length && s[i + 1] == '-' && s[i] <= s[i + 2]) { for (char x = s[i]; x <= s[i + 2]; x++) sb.Append(x); i += 2; } else sb.Append(s[i]); }
        return sb.ToString();
    }
    // #30: -c (complement), -d, -s and their mixes (-cd, -ds); a third word is refused - tr reads only from a pipe
    int Tr(List<string> a, ShCtx c)
    {
        string fl = string.Concat(a.Where(z => Regex.IsMatch(z, "^-[cCds]+$")).Select(z => z.Substring(1))); bool comp = fl.IndexOf('c') >= 0 || fl.IndexOf('C') >= 0, del = fl.Contains('d'), sq = fl.Contains('s');
        var sets = a.Where(z => !Regex.IsMatch(z, "^-[cCds]+$")).ToList();
        int want = del && !sq ? 1 : sq && !del && sets.Count == 1 ? 1 : 2;
        if (sets.Count == 0) { Err(c, "usage: tr 'a-z' 'A-Z'  ·  tr -d '\\r'  ·  tr -s ' '  ·  tr -cd '0-9'"); return 2; }
        if (sets.Count > 2 || (sets.Count > want && del && !sq)) { Err(c, "tr: extra operand '" + sets[want] + "' - " + (del && !sq ? "-d takes one set" : "tr takes two sets at most") + "; tr reads only what's piped in (cat file | tr ...)"); return 2; }   /* hunters11 L-9: an extra set isn't a file */
        string s1 = TrSet(sets[0]), s2 = sets.Count > 1 ? TrSet(sets[1]) : null;
        Func<char, bool> inS1 = x => (s1.IndexOf(x) >= 0) != comp;
        if (NoInput(c)) return 1;
        string t = c.Stdin; var sb = new StringBuilder(); char last = '\0'; bool lastSq = false;
        foreach (char x in t)
        {
            char o = x; bool member = inS1(x);
            if (del && member) continue;
            if (!del && member && s2 != null && s2.Length > 0) o = comp ? s2[s2.Length - 1] : s2[Math.Min(s1.IndexOf(x), s2.Length - 1)];
            bool sqMember = sq && (del ? (s2 != null && s2.IndexOf(o) >= 0) : s2 != null ? s2.IndexOf(o) >= 0 : inS1(o));
            if (sqMember && lastSq && o == last) continue;
            sb.Append(o); last = o; lastSq = sqMember;
        }
        O(c, sb.ToString(), ShFg); return 0;
    }
    // #27 #66: each expression compiled once; basic regular expressions unless -E; addresses timed out like the rest; -i edits
    // the file itself (its encoding and line endings kept, written whole, then swapped in)
    // hunt-5: commands split on ';' and new lines the way sed does - never inside s/../../ or /re/ (a ';' there is text)
    static IEnumerable<string> SedSplit(string prog)
    {
        var sb = new StringBuilder(); int i = 0;
        Func<char, bool> delimited = d => { while (i < prog.Length) { char ch = prog[i]; sb.Append(ch); i++; if (ch == '\\' && i < prog.Length) { sb.Append(prog[i]); i++; continue; } if (ch == d) return true; } return false; };
        while (i < prog.Length)
        {
            char ch = prog[i];
            if (ch == ';' || ch == '\n') { yield return sb.ToString(); sb.Clear(); i++; continue; }
            if (ch == 's' && Regex.IsMatch(sb.ToString().Trim(), @"^((\d+|\$|/(?:[^/\\]|\\.)*/I?)(,(\d+|\$|/(?:[^/\\]|\\.)*/I?))?)?$") && i + 1 < prog.Length) { char d = prog[i + 1]; sb.Append(ch).Append(d); i += 2; delimited(d); delimited(d); continue; }
            if (ch == '/' && (sb.ToString().Trim() == "" || sb.ToString().TrimEnd().EndsWith(",", StringComparison.Ordinal))) { sb.Append(ch); i++; delimited('/'); continue; }   /* an address pattern, first or after the comma */
            sb.Append(ch); i++;
        }
        if (sb.Length > 0) yield return sb.ToString();
    }
    // one address: N, $ or /re/ (with I) - its length, and the line number it names (0 = a pattern, -1 = the last line)
    static Func<string, int, int, bool> SedAddr(string s, int at, bool ere, out int len, out int num, out string err)
    {
        len = 0; num = 0; err = null;
        var m = Regex.Match(s.Substring(at), @"^(?:(\d+)|(\$)|/((?:[^/\\]|\\.)*)/(I?))");
        if (!m.Success || m.Length == 0) return null;
        len = m.Length;
        if (m.Groups[1].Success) { int v; if (!int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out v) || v < 1) { err = "line numbers start at 1"; return null; } num = v; return (x, n, tot) => n == v; }
        if (m.Groups[2].Success) { num = -1; return (x, n, tot) => n == tot; }
        Regex rx; try { rx = new Regex(ere ? m.Groups[3].Value : BreToNet(m.Groups[3].Value), m.Groups[4].Value == "I" ? RegexOptions.IgnoreCase : RegexOptions.None, TimeSpan.FromSeconds(2)); }
        catch (ArgumentException) { err = m.Groups[3].Value + ": not a pattern"; return null; }
        return (x, n, tot) => rx.IsMatch(x);
    }
    static Func<string, int, int, bool> SedRange(ref string pr, bool ere, out string err)
    {
        int l1, n1; var a1 = SedAddr(pr, 0, ere, out l1, out n1, out err); if (err != null) return null;
        if (a1 == null) return (x, n, tot) => true;
        string rest = pr.Substring(l1);
        if (!rest.StartsWith(",", StringComparison.Ordinal)) { pr = rest.TrimStart(); return a1; }
        int l2, n2; var a2 = SedAddr(rest, 1, ere, out l2, out n2, out err); if (err != null) return null;
        if (a2 == null) { err = "a range needs an end after the comma (2,5 or 2,/re/ or 2,$)"; return null; }
        pr = rest.Substring(1 + l2).TrimStart();
        bool on = false; int endNum = n2;
        return (x, n, tot) =>
        {
            if (n == 1) on = false;   /* a new file */
            if (!on)
            {
                if (!a1(x, n, tot)) return false;
                int end = endNum == -1 ? tot : endNum;
                on = endNum == 0 || end > n;   /* a pattern end is looked for from the next line; a number at or before here: this line only */
                return true;
            }
            if (endNum == 0) { if (a2(x, n, tot)) on = false; return true; }
            int e2 = endNum == -1 ? tot : endNum; if (n >= e2) on = false; return n <= e2;
        };
    }
    int Sed(List<string> a, ShCtx c)
    {
        var progs = new List<string>(); var files = new List<string>(); bool quiet = false, ere = false, inPlace = false; string backup = null;
        for (int i = 0; i < a.Count; i++) { string w = a[i]; if (w == "-e" && i + 1 < a.Count) { progs.Add(a[++i]); continue; } if (Regex.IsMatch(w, "^-[nEri]+$")) { quiet |= w.Contains("n"); ere |= w.Contains("E") || w.Contains("r"); inPlace |= w.Contains("i"); continue; } var bk = Regex.Match(w, @"^-([nEr]*)i([.~_\-A-Za-z0-9]{1,12})$"); if (bk.Success) { quiet |= bk.Groups[1].Value.Contains("n"); ere |= bk.Groups[1].Value.Contains("E") || bk.Groups[1].Value.Contains("r"); inPlace = true; backup = bk.Groups[2].Value; continue; }   /* hunters11 L-6: -i.bak keeps a copy */ if (progs.Count == 0) progs.Add(w); else files.Add(w); }
        if (progs.Count == 0) { Err(c, "usage: sed 's/old/new/g' [file]   ·   sed -n '2,5p'   ·   sed '/re/d'   ·   sed -i 's/a/b/' file"); return 2; }
        var steps = new List<Func<string, int, int, string>>();   /* (line, number, total) -> the line, null = deleted, "\u0000p" in front = print it too */
        foreach (var pr0 in progs.SelectMany(z => SedSplit(z)).Select(z => z.Trim()).Where(z => z != ""))
        {
            string pr = pr0;
            // an address in front of the command - N, $, /re/ (I), or a range of two: 2,5  2,/re/  /a/,/b/  /a/,$ (hunters11 L-6).
            // GNU's way: from the first line the start matches through the first later line the end matches; a number at or
            // before the start line makes it that one line
            string aerr; var inAddr = SedRange(ref pr, ere, out aerr);
            if (aerr != null) { Err(c, "sed: " + aerr); return 2; }
            var sm = Regex.Match(pr, @"^s(.)((?:\\.|(?!\1).)*)\1((?:\\.|(?!\1).)*)\1([gipI0-9]*)$");   /* 20 Dec: a \ pair is one escaped char - s/\\/x/ was read wrong */
            if (sm.Success)
            {
                string sep = sm.Groups[1].Value, flags = sm.Groups[4].Value, pat = sm.Groups[2].Value.Replace("\\" + sep, sep);
                Regex rx; try { rx = new Regex(ere ? pat : BreToNet(pat), flags.IndexOf('i') >= 0 || flags.IndexOf('I') >= 0 ? RegexOptions.IgnoreCase : RegexOptions.None, TimeSpan.FromSeconds(2)); } catch (ArgumentException) { Err(c, "sed: " + pat + ": not a pattern"); return 2; }
                string rep = SedRep(sm.Groups[3].Value.Replace("\\" + sep, sep));   /* 19 Dec (T110-3): read left to right, as GNU sed does */
                bool g = flags.Contains("g"), p = flags.Contains("p"); int nth = 0; string nd = Regex.Match(flags, @"\d+").Value;
                if (nd != "" && (!int.TryParse(nd, out nth) || nth < 1)) { Err(c, "sed: s///" + nd + ": the number picks which match - 1 or more, and not that big"); return 2; }   /* hunters17 shell L12: as GNU sed (0 is refused) */
                var only = inAddr; steps.Add((x, n, tot) => { if (!only(x, n, tot)) return x; string y; if (g) y = rx.Replace(x, rep); else if (nth > 1) { int k = 0; y = rx.Replace(x, m => ++k == nth ? m.Result(rep) : m.Value); } else y = rx.Replace(x, rep, 1); return p && y != x ? "\u0000p" + y : y; });
                continue;
            }
            if (pr == "d" || pr == "p") { bool del = pr == "d"; var only = inAddr; steps.Add((x, n, tot) => only(x, n, tot) ? (del ? null : "\u0000p" + x) : x); continue; }
            Err(c, "sed: this sed knows s/old/new/[g i p N], d and p, after an address N, $, /re/ or a range of two (2,/re/) - not '" + pr0 + "'"); return 2;
        }
        if (inPlace && files.Count == 0) { Err(c, "sed -i: which file?"); return 2; }
        foreach (var target in inPlace ? files : new List<string> { null })
        {
            // RG-1: sed -i reads the file the way it will write it back (its own encoding, BOM, CRLF) - an ANSI é stays é
            TextShape shape = null; IEnumerable<string> l;
            if (target != null)
            {
                string rp = Real(Abs(target)); if (rp == null || !File.Exists(rp)) { Err(c, "sed -i: " + target + ": not a file on a disk"); return 1; }
                shape = new TextShape(); try { l = SplitLines(ReadShaped(rp, shape)); } catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; Err(c, "sed -i: " + target + ": " + e.Message); return 1; }
            }
            else { l = InStream(files, c); if (l == null) return 1; }   /* 17 Dec: line by line, any size ($ is known one line ahead) */
            var outp = new StringBuilder(); long written = 0;
            try
            {
                using (var en = l.GetEnumerator())
                {
                    bool more = en.MoveNext(); int n = 0;
                    while (more)
                    {
                        string x = en.Current; more = en.MoveNext(); n++; int tot = more ? int.MaxValue : n; bool print = false;
                        foreach (var st in steps) { x = st(x, n, tot); if (x == null) break; if (x.StartsWith("\u0000p", StringComparison.Ordinal)) { print = true; x = x.Substring(2); } }
                        if (x == null) continue;
                        if (!quiet) outp.Append(x).Append('\n'); if (print) outp.Append(x).Append('\n');
                        if (written + outp.Length > ShMaxCap) throw new ShTooBig();
                        if (target == null && outp.Length > 65536) { written += outp.Length; O(c, outp.ToString(), ShFg); outp.Clear(); }
                    }
                }
            }
            catch (RegexMatchTimeoutException) { Err(c, "sed: the pattern took too long - stopped"); return 2; }
            if (target == null) { O(c, outp.ToString(), ShFg); continue; }
            string r = Real(Abs(target)); if (!Writable(r, target, "sed -i", c)) return 1;
            if (backup != null) { string bp = Real(Abs(target + backup)); if (bp == null || !Writable(bp, target + backup, "sed -i", c)) return 1; try { File.Copy(r, bp, true); } catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; Err(c, "sed -i: " + target + backup + ": " + e.Message); return 1; } }
            try { WriteShaped(r, outp.ToString(), shape); } catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; Err(c, "sed -i: " + target + ": " + e.Message); return 1; }
        }
        return 0;
    }
    int Xargs(List<string> a, ShCtx c)
    {
        // 29 Nov: GNU's options before the command - -n N / -nN, -I {} (one run per input line, {} replaced), -i, -0, -d X, -t, -r
        int per = 0; string repl = null, delim = null; bool trace = false, noRun = false;
        while (a.Count > 0 && a[0].Length > 1 && a[0].StartsWith("-", StringComparison.Ordinal))
        {
            string o = a[0]; string v = null;
            if ((o == "-n" || o == "-I" || o == "-d") && a.Count > 1) { v = a[1]; a.RemoveRange(0, 2); }
            else if (o.Length > 2 && (o.StartsWith("-n", StringComparison.Ordinal) || o.StartsWith("-I", StringComparison.Ordinal) || o.StartsWith("-d", StringComparison.Ordinal))) { v = o.Substring(2); o = o.Substring(0, 2); a.RemoveAt(0); }
            else if (o == "-i" || o == "-0" || o == "--null" || o == "-t" || o == "--verbose" || o == "-r" || o == "--no-run-if-empty") { if (o == "-r" || o == "--no-run-if-empty") noRun = true; a.RemoveAt(0); }
            else break;
            if (o == "-n") { if (!int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out per) || per < 1) { Err(c, "xargs: -n needs a number"); return 2; } }
            else if (o == "-I") repl = v; else if (o == "-i") repl = "{}"; else if (o == "-d") delim = v == "\\n" ? "\n" : v; else if (o == "-0" || o == "--null") delim = "\0"; else if (o == "-t" || o == "--verbose") trace = true;
        }
        // round 6 D2-21: GNU's input rules - "a b" and 'a b' are one item, \ escapes the next character
        var items = new List<string>(); { var cur = new StringBuilder(); bool have = false; char q = '\0'; string inp = c.Stdin ?? "";
          for (int i = 0; i < inp.Length; i++) { char ch = inp[i];
            if (q != '\0') { if (ch == q) q = '\0'; else cur.Append(ch); continue; }
            if (ch == '"' || ch == '\'') { q = ch; have = true; continue; }
            if (ch == '\\' && i + 1 < inp.Length) { cur.Append(inp[++i]); have = true; continue; }
            if (char.IsWhiteSpace(ch)) { if (have) { items.Add(cur.ToString()); cur.Clear(); have = false; } continue; }
            cur.Append(ch); have = true; }
          if (q != '\0' && repl == null && delim == null) { Err(c, "xargs: unmatched " + (q == '"' ? "double" : "single") + " quote"); return 1; }   /* 19 Dec (T70-4): with -I, -d or -0 the input is whole lines/pieces - a quote is just a character there */
          if (have) items.Add(cur.ToString()); }
        // -I and -d read whole lines (or pieces between the delimiter), not blank-separated words
        if (repl != null || delim != null) items = (c.Stdin ?? "").Split(new[] { delim ?? "\n" }, StringSplitOptions.None).Select(z => z.TrimEnd('\r')).Where(z => z != "").ToList();
        // QA 29 Nov: no input runs the command once with nothing after it, as GNU - unless -r (or -I, which needs an item)
        if (items.Count == 0 && (noRun || repl != null)) return 0;
        var cmd = a.Count == 0 ? new List<string> { "echo" } : a; int worst = 0;
        if (repl != null) per = 1;
        foreach (var chunk in items.Count == 0 ? new[] { items } : per > 0 ? items.Select((v, i) => new { v, i }).GroupBy(z => z.i / per).Select(g => g.Select(z => z.v).ToList()) : new[] { items })
        {
            if (c.Job.Cancel) return 130;
            var line = repl != null ? string.Join(" ", cmd.Select(w => ShQuote(w.Replace(repl, chunk[0])))) : string.Join(" ", cmd.Concat(chunk).Select(ShQuote));
            if (trace) Err(c, line);
            int rc = (InSub(() => { try { return ShRunText(line, new ShCtx { Job = c.Job, Out = c.Out, Args = c.Args, Yes = c.Yes, Script = c.Script, Sub = true }); } catch (ShFlow fl) { if (fl.Kind == "exit") return fl.Code; throw; } })); worst = rc == 0 ? worst : rc == 255 ? 124 : rc >= 126 ? Math.Max(worst, rc) : Math.Max(worst, 123);   /* round 6: GNU's 123 for a failed command; hunt-5: the command runs in its own copy - echo /data | xargs cd moves nothing */
        }
        return worst;
    }
    // #70: wrapped at 76 like GNU (-w 0: one line)
    int B64(List<string> a, ShCtx c)
    {
        bool dec = a.Contains("-d") || a.Contains("--decode"); int wrap = 76; int wi = a.IndexOf("-w"); if (wi >= 0 && wi + 1 < a.Count) int.TryParse(a[wi + 1], out wrap);
        { var wm = a.Select(z => Regex.Match(z, @"^(?:-w|--wrap=)(\d+)$")).FirstOrDefault(m => m.Success); if (wm != null) int.TryParse(wm.Groups[1].Value, out wrap); }   /* Hunt3: base64 -w0 (one line) - the joined form was ignored and it wrapped at 76 */
        var f = a.Where((z, i) => !z.StartsWith("-", StringComparison.Ordinal) && !(i > 0 && a[i - 1] == "-w")).FirstOrDefault();
        byte[] data;
        if (f != null && f != "-") { string r = Real(Abs(f)); if (r == null || !File.Exists(r)) { Err(c, "base64: " + f + ": no such file"); return 1; } if (new FileInfo(r).Length > 20 * 1048576) { Err(c, "base64: over 20 MB"); return 1; } data = File.ReadAllBytes(r); }
        else data = Encoding.UTF8.GetBytes(c.Stdin ?? "");
        if (!dec) { string s = Convert.ToBase64String(data); if (wrap > 0) { var sb = new StringBuilder(); for (int i = 0; i < s.Length; i += wrap) sb.Append(s, i, Math.Min(wrap, s.Length - i)).Append('\n'); O(c, sb.ToString(), ShFg); } else OL(c, s); return 0; }
        try { O(c, Encoding.UTF8.GetString(Convert.FromBase64String(Regex.Replace(Encoding.UTF8.GetString(data), @"\s", ""))), ShFg); return 0; }
        catch (FormatException) { Err(c, "base64: that isn't base64"); return 1; }
    }
    // #11: -c really checks - every listed file is hashed and compared, OK / FAILED each, exit 1 if any failed
    int HashSum(string cmd, List<string> a, ShCtx c)
    {
        // CA5350/CA5351: md5sum and sha1sum print the checksums people compare with published ones; nothing here trusts them for security.
#pragma warning disable CA5350, CA5351
        Func<System.Security.Cryptography.HashAlgorithm> mk = () => cmd == "md5sum" ? (System.Security.Cryptography.HashAlgorithm)System.Security.Cryptography.MD5.Create() : cmd == "sha1sum" ? (System.Security.Cryptography.HashAlgorithm)System.Security.Cryptography.SHA1.Create() : cmd == "sha512sum" ? (System.Security.Cryptography.HashAlgorithm)System.Security.Cryptography.SHA512.Create() : System.Security.Cryptography.SHA256.Create();
#pragma warning restore CA5350, CA5351
        Func<string, string> ofFile0 = r => { using (var h = mk()) using (var fs = new FileStream(r, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) return BitConverter.ToString(h.ComputeHash(fs)).Replace("-", "").ToLowerInvariant(); };
        Func<string, string> ofFile = r => { try { return ofFile0(r); } catch (IOException) { return null; } catch (UnauthorizedAccessException) { return null; } };   /* 20 Dec: a file another program holds locked is "can't read", not the end of the command */
        var files = Files(a); bool check = Flags(a).Contains('c') || a.Contains("--check"), quiet = a.Contains("--quiet");
        if (check)
        {
            /* 19 Dec (T70-2): every sums file named is checked, not only the first (an unreadable one fails the run) */
            int bad = 0, missing = 0, ok = 0, unread = 0;
            var srcs = files.Count == 0 ? new List<string> { "-" } : files;
            foreach (var src in srcs)
            {
            string sums = src == "-" ? c.Stdin ?? "" : ReadAll(src, c); if (sums == null) { unread++; continue; }
            string baseDir = src == "-" ? "" : (src.Contains("/") ? src.Substring(0, src.LastIndexOf('/') + 1) : "");
            foreach (var line in SplitLines(sums).Where(z => z.Trim() != ""))
            {
                var m = Regex.Match(line.Trim(), @"^([0-9a-fA-F]{32,128})\s+\*?(.+)$"); if (!m.Success) { Err(c, cmd + ": a line that isn't 'hash  name': " + line); bad++; continue; }
                string name = m.Groups[2].Value.Trim(), r = Real(Abs(name.StartsWith("/", StringComparison.Ordinal) ? name : baseDir + name));
                if (r == null || !File.Exists(r)) { OL(c, name + ": FAILED open or read", ShRed); missing++; continue; }
                string got = ofFile(r); if (got == null) { OL(c, name + ": FAILED open or read", ShRed); missing++; continue; }
                bool same = string.Equals(got, m.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
                if (same) { ok++; if (!quiet) OL(c, name + ": OK", ShGreen); } else { bad++; OL(c, name + ": FAILED", ShRed); }
            }
            }
            if (bad > 0) Err(c, cmd + ": WARNING: " + bad + " computed checksum" + (bad == 1 ? " did" : "s did") + " NOT match");
            if (missing > 0) Err(c, cmd + ": WARNING: " + missing + " listed file" + (missing == 1 ? "" : "s") + " could not be read");
            if (ok + bad + missing == 0) { Err(c, cmd + ": no checksum lines found"); return 1; }
            if (unread > 0) return 1;
            return bad + missing > 0 ? 1 : 0;
        }
        if (files.Count == 0 || (files.Count == 1 && files[0] == "-")) { using (var h = mk()) OL(c, BitConverter.ToString(h.ComputeHash(Encoding.UTF8.GetBytes(c.Stdin ?? ""))).Replace("-", "").ToLowerInvariant() + "  -"); return 0; }
        int ex = 0;
        foreach (var f in files) { string r = Real(Abs(f)); if (r == null || !File.Exists(r)) { Err(c, cmd + ": " + f + ": no such file"); ex = 1; continue; } string hv = ofFile(r); if (hv == null) { Err(c, cmd + ": " + f + ": can't read it (another program has it open?)"); ex = 1; continue; } OL(c, hv + "  " + f); }
        return ex;
    }
    // awk [-F sep] [-v name=value] 'program' [file...]
    int Awk(List<string> a, ShCtx c)
    {
        string fs = null, prog = null; var files = new List<string>(); var pre = new List<KeyValuePair<string, string>>();
        for (int i = 0; i < a.Count; i++)
        {
            string w = a[i];
            if (prog == null && w == "-F" && i + 1 < a.Count) { fs = a[++i]; continue; }
            if (prog == null && w.StartsWith("-F", StringComparison.Ordinal)) { fs = w.Substring(2); continue; }
            if (prog == null && w == "-v" && i + 1 < a.Count) { var m = Regex.Match(a[++i], "^([A-Za-z_][A-Za-z0-9_]*)=(.*)$", RegexOptions.Singleline); if (!m.Success) { Err(c, "awk: -v needs name=value"); return 2; } pre.Add(new KeyValuePair<string, string>(m.Groups[1].Value, Regex.Replace(m.Groups[2].Value, @"\\([nt\\""])", z => z.Groups[1].Value == "n" ? "\n" : z.Groups[1].Value == "t" ? "\t" : z.Groups[1].Value))); continue; }   /* -v reads escapes, as awk does (19 Dec) */
            if (prog == null) prog = w; else files.Add(w);
        }
        if (prog == null) { Err(c, "usage: awk '{print $1}'  ·  awk -F, 'NR>1 {print $2, $5}'  ·  awk '{n[$1]++} END {for (k in n) print k, n[k]}'"); return 2; }
        if (fs == "t" || fs == "\\t") fs = "\t";   /* -F' ' is the default whitespace split (#74) */
        ShellAwk awk;
        try { awk = new ShellAwk(prog, fs, pre); } catch (FormatException e) { Err(c, "awk: " + e.Message); return 2; } catch (ArgumentException e) { Err(c, "awk: a pattern isn't valid - " + e.Message); return 2; }
        var outp = new StringBuilder(); awk.Out = s => { outp.Append(s); if (outp.Length > 65536) { O(c, outp.ToString(), ShFg); outp.Clear(); } }; awk.Cancelled = () => c.Job.Cancel;
        if (files.Count == 0 && !awk.BeginOnly && NoInput(c)) return 1;
        IEnumerable<string> lines = files.Count == 0 ? (awk.BeginOnly ? new List<string>() : SplitLines(c.Stdin)) : null;
        var inputs = new List<KeyValuePair<string, IEnumerable<string>>>();
        if (files.Count == 0) inputs.Add(new KeyValuePair<string, IEnumerable<string>>("", lines));
        else foreach (var f in files) { var ls = StreamLines(f, c); if (ls == null) return 2; inputs.Add(new KeyValuePair<string, IEnumerable<string>>(f, ls)); }
        int ex;
        try { ex = awk.Run(inputs); }
        catch (FormatException e) { O(c, outp.ToString(), ShFg); Err(c, "awk: " + e.Message); return 2; }
        catch (RegexMatchTimeoutException) { O(c, outp.ToString(), ShFg); Err(c, "awk: a pattern took too long - stopped"); return 2; }
        O(c, outp.ToString(), ShFg); return ex;
    }
}
