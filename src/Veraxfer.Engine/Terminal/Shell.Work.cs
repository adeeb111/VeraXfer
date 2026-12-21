// VeraXfer Terminal: ported from AdeeboMeter's Terminal (FullView.ShellWork.cs), at work: copied prompts and placeholders, peek, redact, where, close names.
#nullable disable
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Terminal;

public sealed partial class Shell
{
    // real is root or inside it, by every part of the way: never through a link, a device name or a name Windows would trim
    static bool Within(string root, string real)
    {
        if (string.IsNullOrEmpty(real) || string.IsNullOrEmpty(root)) return false;
        try
        {
            string d = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, f = Path.GetFullPath(real).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!f.StartsWith(d, StringComparison.OrdinalIgnoreCase)) return false;
            if (LinkAt(d.TrimEnd(Path.DirectorySeparatorChar))) return false;   /* the allowed folder itself turned into a link since */
            string walk = d.TrimEnd(Path.DirectorySeparatorChar);
            foreach (var part in f.Substring(d.Length).Split(new[] { Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal)) return false;
                if (Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(\..*)?$", RegexOptions.IgnoreCase)) return false;
                walk = Path.Combine(walk, part);
                if (LinkAt(walk)) return false;
            }
            string ff = f.TrimEnd(Path.DirectorySeparatorChar); if (File.Exists(ff) && LinkId(ff) != null) return false;
            return true;
        }
        catch (ArgumentException) { return false; } catch (NotSupportedException) { return false; } catch (PathTooLongException) { return false; }
    }
    // matches with their line numbers and a little around them, 50 at most - grep -n -C 2 -m 50 underneath
    int PeekCmd(List<string> args, ShCtx c)
    {
        if (args.Count < 2) { Err(c, "peek <pattern> <file>  - matches with line numbers and 2 lines around, the first 50 (case doesn't matter)"); return 2; }
        var g = new List<string> { "-n", "-i", "-C", "2", "-m", "50", "--", args[0] }; g.AddRange(args.Skip(1));
        return Grep(g, c);
    }
    // passwords, keys and tokens masked; the original never changed. A file, or what a pipe sends
    static readonly Regex[] RedactRx = {
        new Regex(@"(?i)\b(password|passwd|pass|secret|pre-shared-key|preshared-key|psk|authentication-key|auth-key|md5-key|hmac-key|private-key|api[-_]?key|access[-_]?key|token|community|snmp-community|enable-secret|key-string|(?:tacacs|radius)-server(?:\s+host\s+\S+)?\s+key|message-digest-key\s+\d+\s+md5)(\s*[:=]?\s+|\s*[:=]\s*)((?:[0-9]\s+)?(?:""[^""]*""|'[^']*'|\S+))", RegexOptions.Compiled),   /* 19 Dec PC review: Cisco's "password 7 0822..." / "secret 5 $1$..." - the type digit was masked, the secret left */
        new Regex(@"(?i)\b(hash2?|encrypted|cipher)\s+(""[^""]{6,}""|\S{12,})", RegexOptions.Compiled),
        new Regex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled),
    };
    internal static string Redact(string text, out int hits)
    {
        int n = 0; string s = text ?? "";
        s = RedactRx[2].Replace(s, m => { n++; return "-----PRIVATE KEY REDACTED-----"; });
        s = RedactRx[0].Replace(s, m => { n++; return m.Groups[1].Value + m.Groups[2].Value + "****"; });
        s = RedactRx[1].Replace(s, m => { n++; return m.Value.Substring(0, m.Value.Length - m.Groups[2].Value.Length) + "****"; });
        s = ShScrub(s);
        hits = n; return s;
    }
    int RedactCmd(List<string> args, ShCtx c)
    {
        string text = args.Count == 0 ? (NoInput(c) ? null : c.Stdin) : ReadAll(args[0], c);
        if (text == null) { if (args.Count == 0) Err(c, "redact <file>  (or: cat file | redact) - shows the text with passwords, keys and communities as ****; the file is never changed. Keep it with  redact f > f.redacted.txt"); return 1; }
        int hits; string r = Redact(text, out hits);
        O(c, r.EndsWith("\n", StringComparison.Ordinal) || r == "" ? r : r + "\n", ShFg);
        Err0(c, "redact: " + hits + " secret" + (hits == 1 ? "" : "s") + " masked - look it over before you share it", ShDim);
        return 0;
    }
    void Err0(ShCtx c, string s, ShellColor col) { if (c.Out.Screen) O(c, s + "\n", col); else Err(c, s); }

    // ---------- a copied prompt or a placeholder: not run, explained, the cleaned line put back
    static readonly Regex PromptRx = new Regex(@"^\s*(?:[\w.-]+@[\w.-]+:[^\s$#]*[$#]\s+|\[[^\]\n]{1,60}\][$#]\s+|\$\s+|PS [A-Za-z]:\\[^>\n]*>\s*|[A-Za-z]:\\[^>\n]*>\s*|\*?[AB]:[\w.@-]*#\s+)", RegexOptions.Compiled);
    // 17 Dec: a whole terminal session pasted (prompts, commands and their output) - only the commands are kept: the text
    // after each prompt, with its "> " continuation lines. null when nothing in it is a prompt (a script), or every line is
    // one (CopiedPrompt cleans those). dropped = the output lines left out.
    internal static List<string> TranscriptCommands0(List<string> lines, out int dropped)
    {
        dropped = 0; int prompts = lines.Count(l => PromptRx.IsMatch(l));
        if (prompts == 0 || prompts == lines.Count) return null;
        var keep = new List<string>(); bool inCmd = false;
        foreach (var l in lines)
        {
            var m = PromptRx.Match(l);
            if (m.Success) { string cmd = l.Substring(m.Length).Trim(); if (cmd != "") { keep.Add(cmd); inCmd = true; } else inCmd = false; continue; }
            if (inCmd && l.StartsWith(">", StringComparison.Ordinal)) { keep[keep.Count - 1] += "\n" + l.Substring(1).TrimStart(); continue; }
            inCmd = false; dropped++;
        }
        return keep;
    }
    internal static string CopiedPrompt0(string line, out string why)
    {
        why = null; var m = PromptRx.Match(line ?? "");
        if (m.Success && m.Length < line.Length) { why = "it starts with a copied prompt (" + m.Value.Trim() + ")"; return line.Substring(m.Length); }
        var ph = Regex.Match(line ?? "", @"(?:^|\s)(\.\.\.|…|<(?:file|filename|path|folder|dir|host|ip|name|your[\w-]*)>)(?=\s|$)", RegexOptions.IgnoreCase);
        if (ph.Success) { why = "\"" + ph.Groups[1].Value + "\" looks like a placeholder from instructions - put the real name there"; return line; }
        return null;
    }
    // ---------- "no such file": the names in that folder that come close
    string Near(string f)
    {
        try
        {
            string v = Abs(f); int cut = v.LastIndexOf('/'); string dir = cut <= 0 ? "/" : v.Substring(0, cut), name = v.Substring(cut + 1);
            string real = Real(dir); if (real == null || !Directory.Exists(real) || name == "") return "";
            var t = System.Threading.Tasks.Task.Factory.StartNew(() => Directory.EnumerateFileSystemEntries(real).Take(2000).Select(Path.GetFileName).ToList());
            if (!t.Wait(800)) return "";
            string low = name.ToLowerInvariant();
            var close = t.Result.Select(n => new { n, d = n.ToLowerInvariant().Contains(low) || low.Contains(n.ToLowerInvariant()) ? 0 : EditDist(low, n.ToLowerInvariant(), 4) })
                .Where(z => z.d <= 3).OrderBy(z => z.d).ThenBy(z => z.n.Length).Take(4).Select(z => z.n.IndexOf(' ') >= 0 ? "\"" + z.n + "\"" : z.n).ToList();
            return close.Count > 0 ? " - close: " + string.Join("  ", close) : "";
        }
        catch (Exception e) { if (e is OutOfMemoryException) throw; return ""; }
    }
    // the colours of plain output: errors red, warnings amber, good words green, addresses cyan, times purple, sizes blue
    static readonly Regex HlRx = new Regex(
        @"(?<bad>\b(?:error|errors|err|fail(?:ed|ure|s)?|denied|refused|unreachable|timed? ?out|down|critical|dropped|drops?|loss|invalid|mismatch|not found)\b)" +
        @"|(?<warn>\b(?:warn(?:ing)?|retry|retrying|degraded|flap(?:ping)?|deprecated)\b)" +
        @"|(?<ok>\b(?:ok|up|success(?:ful)?|established|connected|passed|active|enabled)\b)" +
        @"|(?<ip>\b(?:\d{1,3}\.){3}\d{1,3}(?:/\d{1,2})?\b|\b(?:[0-9a-f]{1,4}:){2,7}[0-9a-f]{1,4}(?:/\d{1,3})?\b|\b(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}\b)" +
        @"|(?<time>\b\d{4}[-/]\d\d[-/]\d\d(?:[T ]\d\d:\d\d(?::\d\d(?:\.\d+)?)?)?\b|\b\d\d:\d\d:\d\d(?:\.\d+)?\b)" +
        @"|(?<num>\b\d+(?:\.\d+)?\s?(?:ms|us|%|[KMGT]i?B|[kMG]bps|bps|dBm|dB|pps)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    // grep on the screen: the matched part stands out
    void GrepOut(ShCtx c, string pre, string x, Regex rx)
    {
        if (!c.Out.Screen || rx == null || x.Length > 4000) { OL(c, pre + x); return; }
        if (pre != "") O(c, pre, ShPurple);
        int at = 0;
        foreach (Match m in rx.Matches(x)) { if (m.Length == 0) continue; if (m.Index > at) O(c, x.Substring(at, m.Index - at), ShFg); O(c, m.Value, ShAmber); at = m.Index + m.Length; }
        O(c, (at < x.Length ? x.Substring(at) : "") + "\n", ShFg);
    }
}
