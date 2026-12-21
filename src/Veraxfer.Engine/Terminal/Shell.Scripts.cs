// VeraXfer Terminal: ported from AdeeboMeter's Terminal (FullView.Shell.cs), scripts, parallel, text shapes, Tab.
#nullable disable
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Terminal;

public sealed partial class Shell
{


    // ---------- scripts, parallel, every tool
    // Carry-over C1: --yes counts only when you type it yourself - a script can't give itself (or another script, alltools or
    // parallel) consent to send test traffic. Typed:  ./x.sh --yes · alltools --yes · parallel --yes ...
    bool YesTyped(List<string> args, ShCtx c, string what)
    {
        bool asked = args.Remove("--yes");
        if (asked && c.Script) { Err(c, what + ": --yes only counts when you type it at the prompt - inside a script the test-traffic tools are skipped"); return false; }
        return asked;
    }
    int Source(string file, List<string> args, ShCtx c) { return Source(file, args, c, false); }
    // sourced: "source x.sh" / ". x.sh" (its exit ends the caller too); "./x.sh", "sh x.sh": a script of its own
    int Source(string file, List<string> args, ShCtx c, bool sourced)
    {
        bool yes = YesTyped(args, c, "source " + file);
        string r = Real(Abs(file)); if (r == null || !File.Exists(r)) { Err(c, "source: " + file + ": no such file"); return 1; }
        if (new FileInfo(r).Length > 512 * 1024) { Err(c, "source: " + file + " is over 512 KB - that's not a script"); return 1; }
        string text; try { text = File.ReadAllText(r); } catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; Err(c, file + ": " + e.Message); return 1; }
        if (Env.Depth >= 8) { Err(c, "source: scripts nested 8 deep - stopped (does a script run itself?)"); return 1; }
        Env.Depth++;
        try { return ShRunText(text, new ShCtx { Job = c.Job, Out = c.Out, In = c.In, Args = args, Yes = c.Yes || yes, Script = true }, file + ": ", sourced); }
        finally { Env.Depth--; }
    }
    // a word as the shell reads it back: 'it''s' quoting, so an item with a quote or a $ stays one plain word (#59)
    static string ShQuote(string s) { return "'" + (s ?? "").Replace("'", "'\\''") + "'"; }
    int Parallel(List<string> args, ShCtx c)
    {
        bool yes = YesTyped(args, c, "parallel"); int jobs = 4;
        for (int k = 0; k < args.Count; k++)
        {
            if (args[k] == ":::") break;
            if (args[k] == "-j") { int v; if (k + 1 >= args.Count || !int.TryParse(args[k + 1], out v)) { Err(c, "parallel: -j needs a number (-j 5)"); return 2; } jobs = v; args.RemoveRange(k, 2); k--; continue; }
            if (Regex.IsMatch(args[k], @"^-j\d+$")) { jobs = int.Parse(args[k].Substring(2), CultureInfo.InvariantCulture); args.RemoveAt(k); k--; continue; }
            if (args[k].StartsWith("-", StringComparison.Ordinal) && k == 0) { Err(c, "parallel: " + args[k] + ": not an option this parallel knows (-j N, --yes)"); return 2; }
            break;
        }
        jobs = Math.Max(1, Math.Min(16, jobs));
        int sep = args.IndexOf(":::"); var cmd = sep >= 0 ? args.Take(sep).ToList() : args; var items = sep >= 0 ? args.Skip(sep + 1).ToList() : SplitLines(c.Stdin ?? "").Where(z => z.Trim() != "").Select(z => z.Trim()).ToList();
        if (cmd.Count == 0 || items.Count == 0) { Err(c, "usage: parallel [-j N] [--yes] command {} ::: item item ...   (or: cat list.txt | parallel ping {} 4)"); return 2; }
        if (items.Count > 500) { Err(c, "parallel: " + items.Count + " items - 500 at most"); return 2; }
        if (!cmd.Any(z => z.Contains("{}"))) cmd.Add("{}");
        var sem = new SemaphoreSlim(jobs); int doneN = 0, worst = 0, running = 0; var threads = new List<Thread>(); var outLock = new object(); bool letGo = false;
        var sw = System.Diagnostics.Stopwatch.StartNew(); var env = Env.Clone(); bool ok = c.Yes || yes; var cargs = c.Args; var agent = tAgent;
        foreach (var it in items)
        {
            if (c.Job.Cancel) break;
            bool got = false; while (!(got = sem.Wait(200)) && !c.Job.Cancel) { }   /* hunters17 low: Ctrl+C is heard while every slot is busy - a plain Wait() sat there until a job ended */
            if (c.Job.Cancel) { if (got) sem.Release(); break; }
            var words = cmd.Select(w => w.Replace("{}", it)).ToList();
            string line = string.Join(" ", words.Select(ShQuote)), shown = string.Join(" ", words.Select(w => w.Contains(" ") ? "\"" + w + "\"" : w));
            Interlocked.Increment(ref running);
            var th = new Thread(() =>
            {
                tEnv = env.Clone(); tAgent = agent; var cap = new ShOut { Cap = new StringBuilder(), Job = c.Job }; cap.ErrCap = cap.Cap; int ex = 0;   /* each item's errors stay with its own output */
                try { ex = ShRunText(line, new ShCtx { Job = c.Job, Out = cap, Args = cargs, Yes = ok, Script = true }); }
                catch (OutOfMemoryException) { GC.Collect(); lock (cap.Cap) cap.Cap.Append("ran out of memory - stopped\n"); ex = 2; }
                catch (Exception e) { lock (cap.Cap) cap.Cap.Append("error: " + e.Message + "\n"); ex = 2; }
                finally { Interlocked.Decrement(ref running); sem.Release(); }
                lock (outLock) { if (letGo) return; doneN++; worst = Math.Max(worst, ex);   /* QA 29 Nov: a job still going after the 15 s give-up writes nothing into the next command */ try { if (c.Out.Screen) OL(c, "── " + ShMasked(shown) + (ex == 0 ? "" : "   (exit " + ex + ")"), ex == 0 ? ShCyan : ShAmber); else if (ex != 0) ErrRaw(c, "parallel: " + shown + " (exit " + ex + ")\n", ShAmber); O(c, cap.Cap.ToString(), ShFg); } catch (ShTooBig) { } }   /* 1.1.6 PC test: into a pipe or a file, only the jobs' own output - like GNU parallel */
            }) { IsBackground = true, Name = "parallel" };
            threads.Add(th); th.Start();
        }
        while (threads.Any(z => z.IsAlive))
        {
            Thread.Sleep(200);
            if (c.Job.Cancel && (DateTime.UtcNow - c.Job.CancelAt).TotalSeconds > 15) { lock (outLock) letGo = true; break; }
        }
        ErrRaw(c, "parallel: " + doneN + " of " + items.Count + " done in " + sw.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s" + (worst > 0 ? " · some failed" : "") + "\n", worst > 0 ? ShAmber : ShGreen);
        return c.Job.Cancel ? 130 : worst;
    }



    // ---------- nano / vim: our own editor on the shell's screen (TermEditor); the command waits until you leave it.
    // Shell scrutiny #18/#47: a file comes back the way it was - its encoding (UTF-8 with or without BOM, UTF-16, or the
    // Windows code page), its line endings and its last newline - and is written to a side file first, then swapped in, so a
    // failed save never leaves half a file. #93: a file with a line too long to edit here is refused, not frozen on.
    sealed class TextShape { public Encoding Enc = new UTF8Encoding(false); public bool Bom, Crlf, FinalNewline = true; }
    const long ShMaxFile = 32L << 20;   /* hunters17: nano, sed -i and friends work on files up to 32 MB - bigger ones are refused, not read whole */
    static string ReadShaped(string path, TextShape sh)
    {
        var fi = new FileInfo(path); if (fi.Exists && fi.Length > ShMaxFile) throw new IOException(fi.Name + " is over 32 MB - too big to edit here");
        var b = File.ReadAllBytes(path);
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) { sh.Enc = new UTF8Encoding(true); sh.Bom = true; return Shape(sh, new UTF8Encoding(false).GetString(b, 3, b.Length - 3)); }
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) { sh.Enc = new UnicodeEncoding(false, true); sh.Bom = true; return Shape(sh, Encoding.Unicode.GetString(b, 2, b.Length - 2)); }
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) { sh.Enc = new UnicodeEncoding(true, true); sh.Bom = true; return Shape(sh, Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2)); }
        try { return Shape(sh, new UTF8Encoding(false, true).GetString(b)); }
        catch (DecoderFallbackException) { sh.Enc = Encoding.Default; return Shape(sh, Encoding.Default.GetString(b)); }   /* ANSI / Windows-1252: its high letters kept */
    }
    static string Shape(TextShape sh, string t)
    {
        int crlf = 0, lf = 0; for (int i = 0; i < t.Length; i++) if (t[i] == '\n') { if (i > 0 && t[i - 1] == '\r') crlf++; else lf++; }
        sh.Crlf = crlf > 0 && crlf >= lf; sh.FinalNewline = t.Length == 0 || t.EndsWith("\n", StringComparison.Ordinal);
        return t;
    }
    void WriteShaped(string path, string body, TextShape sh)
    {
        if (!sh.FinalNewline && body.EndsWith("\n", StringComparison.Ordinal)) body = body.Substring(0, body.Length - 1);
        if (sh.Crlf) body = body.Replace("\n", "\r\n");
        var pre = sh.Bom ? sh.Enc.GetPreamble() : new byte[0]; var data = sh.Enc.GetBytes(body);
        string tmp = path + ".veraxfer-shell-save";
        if (!InWritable(tmp)) throw new UnauthorizedAccessException(Path.GetFileName(tmp) + " (the save's own temporary file) is a link or a name that isn't allowed - nothing was written");   /* QA 29 Nov: a link planted under the temp name can't carry the save out of /data */
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) { fs.Write(pre, 0, pre.Length); fs.Write(data, 0, data.Length); fs.Flush(true); }
        try { if (File.Exists(path)) File.Replace(tmp, path, null, true); else File.Move(tmp, path); }
        catch (IOException) { File.Copy(tmp, path, true); File.Delete(tmp); }   /* a drive that can't swap files (FAT, some shares): copied over, the original was only touched once the copy was whole */
    }
}
