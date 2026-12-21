// VeraXfer Terminal: the folders. / holds downloads and data (two real folders, read and write) and transfers, servers and
// history (VeraXfer's own, read only, through the Call delegate). Checked on every path: no way out by .., a Windows path,
// a name Windows trims, a device name or a link.
#nullable disable
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Veraxfer.Engine.Agents;

namespace Veraxfer.Engine.Terminal;

public sealed partial class Shell
{
    // the top folders: name, what it is
    static readonly string[][] ShRoots =
    {
        new[] { "downloads", "VeraXfer's download folder - read and write" },
        new[] { "data", "the Terminal's own folder: your scripts and results - read and write" },
        new[] { "transfers", "VeraXfer's list: ls lists them, cat <id> gives one as JSON - read only" },
        new[] { "servers", "your servers in VeraXfer: cat <name> - read only, no passwords" },
        new[] { "history", "finished transfers: ls lists them, cat /history gives them as JSON - read only" },
    };
    const string Outside = "/outside-veraxfer";

    // a path as typed -> the shell's own path (/downloads/x). A Windows path inside one of the two folders is that folder;
    // any other Windows or network path is outside, and nothing there is read or written (it isn't even looked at)
    string Abs(string p)
    {
        p = (p ?? "").Replace('\\', '/');
        if (p == "" || p == ".") return Env.Cwd;
        if (p == "~" || p.StartsWith("~/", StringComparison.Ordinal)) p = "/downloads" + p.Substring(1);
        if (Regex.IsMatch(p, "^[A-Za-z]:(/|$)") || p.StartsWith("//", StringComparison.Ordinal) || Regex.IsMatch(p, "^[A-Za-z]:[^/]"))
        {
            string v = FromWindows(p); if (v == null) return Outside;
            p = v;
        }
        var parts = new List<string>(p.StartsWith("/", StringComparison.Ordinal) ? Array.Empty<string>() : Env.Cwd.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries));
        foreach (var seg in p.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".") continue;
            if (seg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            /* a name Windows trims (".. ", "x.", "...") would be another name on the disk than the one checked: outside */
            if (Trimmed(seg)) return Outside;
            parts.Add(seg);
        }
        if (parts.Count > 0) { var root = ShRoots.FirstOrDefault(z => string.Equals(z[0], parts[0], StringComparison.OrdinalIgnoreCase)); if (root != null) parts[0] = root[0]; }   /* review F3/F4: /DATA, /Downloads are the same folders */
        return "/" + string.Join("/", parts);
    }

    // a name ending in a dot or a space: Windows takes them off, so ".. " is ".." and "x." is "x" on the disk
    static bool Trimmed(string seg) => seg != "." && seg != ".." && (seg.EndsWith('.') || seg.EndsWith(' '));

    // C:/Users/me/Downloads/x -> /downloads/x when the download folder is C:\Users\me\Downloads; null when it is anywhere else
    string FromWindows(string p)
    {
        if (!OperatingSystem.IsWindows() || p.StartsWith("//", StringComparison.Ordinal) || !Regex.IsMatch(p, "^[A-Za-z]:/")) return null;
        foreach (var (name, folder) in new[] { ("downloads", DlFolder), ("data", host.ScratchFolder) })
        {
            string root = RootOf(folder); if (root == null) continue;
            string w = p.Replace('/', '\\').TrimEnd('\\');
            if (string.Equals(w, root, StringComparison.OrdinalIgnoreCase)) return "/" + name;
            if (w.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return "/" + name + "/" + w.Substring(root.Length + 1).Replace('\\', '/');
        }
        return null;
    }

    static string RootOf(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    // the real file or folder behind a path, or null for the virtual ones (/, /transfers, /servers, /history) and for anything
    // that would leave the folder: a name with a colon (C:, a stream), a name Windows trims (".. "), or a link on the way
    string Real(string v)
    {
        var seg = (v ?? "").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (seg.Length == 0) return null;
        string root;
        switch (seg[0].ToLowerInvariant())
        {
            case "downloads": root = RootOf(DlFolder); break;
            case "data": root = RootOf(host.ScratchFolder); break;
            default: return null;
        }
        if (root == null) return null;
        string r = root;
        for (int k = 1; k < seg.Length; k++)
        {
            string s = seg[k];
            if (s.Contains(':', StringComparison.Ordinal) || s.Contains('\\', StringComparison.Ordinal) || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Trimmed(s) || s == "..") return null;
            r = Path.Combine(r, s);
            /* a link inside the folder is never followed (it may point anywhere) */
            if (IsLinkTo(r)) return null;
        }
        try
        {
            string full = Path.GetFullPath(r);
            if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        return r;
    }

    // the folder behind /downloads or /data itself (or a whole drive): never removed or moved, however it was written
    bool IsTop(string real)
    {
        try
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(real));
            if (full.Length <= 3) return true;
            return string.Equals(full, RootOf(DlFolder), StringComparison.OrdinalIgnoreCase) || string.Equals(full, RootOf(host.ScratchFolder), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
    }

    // a symbolic link or a junction (a cloud file is neither); a name that isn't there yet is none
    static bool IsLinkTo(string path) => LinkAt(path);

    // 1.1.6: the Terminal changes files only inside its two folders, never through a link out of them, never a name ending in a
    // dot or space, never a device name, never a hard link (writing it changes the same file under its other name, maybe outside)
    bool InWritable(string real)
    {
        if (!AgentMayWrite) return false;
        return Within(DlFolder, real) || Within(host.ScratchFolder, real);
    }
    const string ReadOnlyNote = ": read-only - the Terminal changes files only inside /downloads and /data, never through a link out of them and never names ending in a dot or space. where shows it";

    // the shell's name for a real path: /downloads/..., /data/...
    string ShName(string real)
    {
        string r = Path.TrimEndingDirectorySeparator(real ?? "");
        foreach (var (name, folder) in new[] { ("/downloads", DlFolder), ("/data", host.ScratchFolder) })
        {
            string root = RootOf(folder); if (root == null) continue;
            if (string.Equals(r, root, StringComparison.OrdinalIgnoreCase)) return name;
            if (r.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return name + r.Substring(root.Length).Replace('\\', '/');
        }
        return r;
    }

    // ---------- the virtual folders, from VeraXfer's tools
    [ThreadStatic] static string virtErr;

    // what's in a virtual folder: (name, d|f, a word about it). known: it is a folder. fetch: ask VeraXfer (else only say whether it is one)
    List<string[]> VirtualList(string v, out bool known) => VirtualList(v, out known, true);

    List<string[]> VirtualList(string v, out bool known, bool fetch)
    {
        known = true; virtErr = null;
        var seg = (v ?? "").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries); var r = new List<string[]>();
        if (seg.Length == 0) { foreach (var x in ShRoots) r.Add(new[] { x[0], "d", x[1] }); return r; }
        if (seg.Length != 1) { known = false; return r; }
        switch (seg[0].ToLowerInvariant())
        {
            case "transfers":
                if (!fetch) return r;
                foreach (var j in VxArray("list_transfers", new JsonObject { ["limit"] = AgentDesk.MostListed }))
                    r.Add(new[] { (string)j?["id"] ?? "?", "f", (j?["state"] + " " + j?["kind"] + "  " + j?["file"]).Trim() });
                return r;
            case "servers":
                if (!fetch) return r;
                foreach (var s in VxArray("list_servers", new JsonObject()))
                    r.Add(new[] { (string)s?["name"] ?? "?", "f", s?["kind"] + " " + s?["address"] + " " + s?["folder"] });
                return r;
            case "history":
                if (!fetch) return r;
                foreach (var h in VxArray("history", new JsonObject { ["limit"] = AgentDesk.MostListed }))
                    r.Add(new[] { (string)h?["file"] ?? "?", "f", h?["finished"] + "  " + h?["result"] });
                return r;
        }
        known = false; return r;
    }

    bool IsDir(string v) { string real = Real(v); if (real != null) return Directory.Exists(real); VirtualList(v, out bool k, false); return k; }

    List<JsonNode> VxArray(string tool, JsonObject args)
    {
        /* Ctrl+C stops it: the token of the job this thread works for */
        CancellationToken ct;
        try { ct = tJob?.Cts.Token ?? CancellationToken.None; }
        catch (ObjectDisposedException) { ct = new CancellationToken(true); }
        var res = VxCall(tool, args, ct);
        if (!res.Ok) { virtErr = res.Text; return new List<JsonNode>(); }
        try { return (JsonNode.Parse(res.Text) as JsonArray)?.ToList() ?? new List<JsonNode>(); }
        catch (JsonException) { virtErr = "VeraXfer's answer wasn't JSON"; return new List<JsonNode>(); }
    }

    // a file in a virtual folder: /transfers/<id>, /servers/<name>, /history (VeraXfer's JSON). failed: said why already
    string VirtualNote(string av, ShCtx c, out bool failed)
    {
        failed = false;
        var seg = av.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (seg.Length == 0) return null;
        string top = seg[0].ToLowerInvariant();
        AgentResult res;
        if (top == "transfers" && seg.Length == 2) res = VxCall("transfer", new JsonObject { ["id"] = seg[1] }, c.Job.Cts.Token);
        else if (top == "history" && seg.Length == 1) res = VxCall("history", new JsonObject { ["limit"] = AgentDesk.MostListed }, c.Job.Cts.Token);
        else if (top == "servers" && seg.Length == 2)
        {
            res = VxCall("list_servers", new JsonObject(), c.Job.Cts.Token);
            if (res.Ok)
            {
                JsonNode one = null;
                try { one = (JsonNode.Parse(res.Text) as JsonArray)?.FirstOrDefault(s => string.Equals((string)s?["name"], seg[1], StringComparison.OrdinalIgnoreCase)); }
                catch (JsonException) { }
                if (one == null) { Err(c, av + ": no such server (ls /servers lists them)"); failed = true; return null; }
                return one.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
            }
        }
        else return null;
        if (!res.Ok) { Err(c, av + ": " + res.Text); failed = true; return null; }
        return res.Text.EndsWith('\n') ? res.Text : res.Text + "\n";
    }

    int WhereCmd(ShCtx c)
    {
        OL(c, "Terminal · VeraXfer - a Linux-like shell: every command is VeraXfer's own code; no cmd, PowerShell, WSL or other program runs, and it never goes on the network itself", ShBlue);
        string cwd = Env.Cwd, real = Real(cwd);
        OL(c, "  here       " + cwd + (real != null ? "   =  " + real + (InWritable(real) ? "   writable" : "   read-only") : "   (VeraXfer's own, read only)"), ShFg);
        OL(c, "  /downloads " + RootOf(DlFolder) + "   read and write", ShGreen);
        OL(c, "  /data      " + RootOf(host.ScratchFolder) + "   read and write (scripts, results)", ShGreen);
        OL(c, "  /transfers /servers /history   VeraXfer's list, servers and history - read only", ShFg);
        OL(c, "  a Windows path inside those two folders works as it is (paste C:\\...\\x); anything else is outside and isn't read", ShDim);
        OL(c, "  transfers move only through VeraXfer: download, deliver, upload, fetch (help lists them)", ShDim);
        return 0;
    }

    // Damerau-Levenshtein (a swap counts as one), stopping early past the limit
    internal static int EditDist(string a, string b, int limit)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            int rowMin = int.MaxValue;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                int v = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) v = Math.Min(v, d[i - 2, j - 2] + 1);
                d[i, j] = v; if (v < rowMin) rowMin = v;
            }
            if (rowMin >= limit) return limit;
        }
        return d[a.Length, b.Length];
    }
}
