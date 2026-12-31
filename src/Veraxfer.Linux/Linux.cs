// The Linux twins of PlatformWindows.cs and ResourceSampler.cs: same names, same calls.
using System.Diagnostics;
using System.Globalization;

namespace Veraxfer.App;

/// <summary>Progress on the app's icon in the dock. Told over D-Bus to docks that show it (Ubuntu's, KDE's); others ignore it.</summary>
internal static class TaskbarProgress
{
    private static long _next;
    private static int _was = -1;
    public static void Set(IntPtr hwnd, double? fraction, bool error = false)
    {
        var now = fraction is { } f ? (int)(Math.Clamp(f, 0, 1) * 100) : -1;
        /* A small program is started for each step: once in two seconds is enough. */
        if (now == _was || now >= 0 && Environment.TickCount64 < _next) return;
        (_was, _next) = (now, Environment.TickCount64 + 2000);
        Shell.Run("gdbus", "emit", "--session", "--object-path", "/com/veraxfer/app", "--signal", "com.canonical.Unity.LauncherEntry.Update", "application://veraxfer.desktop",
            string.Create(CultureInfo.InvariantCulture, $"{{'progress': <{Math.Max(0, now) / 100.0:0.00}>, 'progress-visible': <{(now >= 0 ? "true" : "false")}>, 'urgent': <{(error ? "true" : "false")}>}}"));
    }
}

/// <summary>Raises an event when the clipboard's text changes: looked at once a second, while VeraXfer is open.</summary>
internal sealed class ClipboardWatcher : IDisposable
{
    private readonly System.Windows.Forms.Timer _look = new() { Interval = 1000 };
    private string? _last;
    public event EventHandler? Changed;
    public ClipboardWatcher()
    {
        _look.Tick += (_, _) =>
        {
            _look.Stop();
            var t = Clipboard.GetText();
            var first = _last == null;
            if (t != _last) { _last = t; if (!first) Changed?.Invoke(this, EventArgs.Empty); }
            _look.Start();
        };
        _look.Start();
    }
    public void Dispose() => _look.Dispose();
}

/// <summary>Opening things on the desktop without a shell: fixed program, typed arguments, no string building.</summary>
internal static class Shell
{
    /// <summary>Shows a file in the file manager. Only an existing, fully qualified local path is passed.</summary>
    public static void Reveal(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) return;
        /* File managers that know how select the file; else its folder opens. */
        _ = Task.Run(() =>
        {
            var uri = new Uri(full).AbsoluteUri.Replace("'", "%27", StringComparison.Ordinal);
            if (Run("gdbus", "call", "--session", "--timeout", "5", "--dest", "org.freedesktop.FileManager1", "--object-path", "/org/freedesktop/FileManager1", "--method", "org.freedesktop.FileManager1.ShowItems", $"['{uri}']", "") is { } p)
                using (p) if (p.WaitForExit(6000) && p.ExitCode == 0) return;
            OpenFolder(Path.GetDirectoryName(full)!);
        });
    }
    /// <summary>Opens a folder in the file manager. Only an existing, fully qualified local folder is passed.</summary>
    public static void OpenFolder(string path) { var full = Path.GetFullPath(path); if (Directory.Exists(full)) Run("xdg-open", full)?.Dispose(); }
    /// <summary>Opens a page VeraXfer just wrote (an .html passport) in the default browser.</summary>
    public static void Open(string path) { var full = Path.GetFullPath(path); if (File.Exists(full) && full.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) Run("xdg-open", full)?.Dispose(); }
    /// <summary>Opens an https page in the default browser.</summary>
    public static void OpenUrl(Uri url) { if (url.Scheme == Uri.UriSchemeHttps) Run("xdg-open", url.AbsoluteUri)?.Dispose(); }

    /// <summary>ssh with these arguments in a terminal window. Returns why not, or null.</summary>
    public static string? OpenTerminal(string title, IEnumerable<string> args)
    {
        if (Find("ssh") is not { } ssh) return "ssh isn't installed (package openssh-client).";
        /* How each takes the program to run: all pass the arguments on one by one, with no shell in between. */
        foreach (var (name, before) in new (string, string[])[] { ("x-terminal-emulator", ["-e"]), ("ptyxis", ["--"]), ("kgx", ["--"]), ("gnome-terminal", ["--"]), ("konsole", ["-e"]), ("xfce4-terminal", ["-x"]), ("mate-terminal", ["-x"]), ("xterm", ["-e"]) })
            if (Find(name) is { } t && Run(t, [.. before, ssh, .. args]) is { } p) { p.Dispose(); return null; }
        return "No terminal program was found on this PC.";
    }

    /// <summary>
    /// Opens a text file in the desktop's text editor, whatever its name ends in: the ending comes from the server, and
    /// "open this" could run some kinds instead of showing them.
    /// </summary>
    public static void Edit(string file, bool textLike)
    {
        _ = Task.Run(() =>
        {
            var editor = "";
            var ask = new ProcessStartInfo("xdg-mime", ["query", "default", "text/plain"]) { UseShellExecute = false, RedirectStandardOutput = true };
            try { using var p = Process.Start(ask)!; editor = p.StandardOutput.ReadToEnd().Trim(); } catch (System.ComponentModel.Win32Exception) { }
            if (editor.EndsWith(".desktop", StringComparison.Ordinal) && Find("gtk-launch") is { } launch && Run(launch, editor[..^8], file) is { } l) using (l) if (l.WaitForExit(4000) && l.ExitCode == 0) return;
            foreach (var e in new[] { "gnome-text-editor", "gedit", "kate", "kwrite", "xed", "mousepad", "pluma", "featherpad" }) if (Find(e) is { } x && Run(x, file) is { } r) { r.Dispose(); return; }
            System.Windows.Forms.Host.Post(() => MessageBox.Show("No text editor was found on this PC.", "VeraXfer", MessageBoxButtons.OK, MessageBoxIcon.Information));
        });
    }

    /// <summary>Where a program is, in the folders of PATH. Never the current folder.</summary>
    internal static string? Find(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin").Split(':').Where(Path.IsPathRooted).Select(d => Path.Combine(d, program)).FirstOrDefault(File.Exists);

    internal static Process? Run(string program, params string[] args)
    {
        var p = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var a in args) p.ArgumentList.Add(a);
        try { return Process.Start(p); }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}

/// <summary>One reading of what VeraXfer and the whole PC are using.</summary>
internal readonly record struct ResourceReading(
    double AppCpu, double AppCpuOneCore, double PcCpu, long AppMemory, double PcMemoryUsed, long PcMemoryTotal);

/// <summary>CPU and memory once per call: VeraXfer's own, and the PC's from /proc. The first call reads 0 CPU.</summary>
internal sealed class ResourceSampler : IDisposable
{
    private readonly Process _self = Process.GetCurrentProcess();
    private readonly Stopwatch _wall = new();
    private TimeSpan _app;
    private long _idle, _all;
    public void Dispose() => _self.Dispose();
    public ResourceReading Sample()
    {
        _self.Refresh();
        var app = _self.TotalProcessorTime;
        double one = 0, pc = 0;
        if (_wall.IsRunning && _wall.Elapsed.TotalSeconds > 0) one = (app - _app).TotalSeconds / _wall.Elapsed.TotalSeconds;
        try
        {
            var n = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(x => long.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            /* Waiting for a disk is idle time too. */
            var (idle, all) = (n[3] + n[4], n.Sum());
            if (_wall.IsRunning && all > _all) pc = Math.Clamp(1 - (double)(idle - _idle) / (all - _all), 0, 1);
            (_idle, _all) = (idle, all);
        }
        catch (Exception ex) when (ex is IOException or FormatException or IndexOutOfRangeException) { }
        long total = 0, free = 0;
        try
        {
            foreach (var l in File.ReadLines("/proc/meminfo").Take(5))
            {
                var w = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (w[0] == "MemTotal:") total = long.Parse(w[1], CultureInfo.InvariantCulture) * 1024;
                if (w[0] == "MemAvailable:") free = long.Parse(w[1], CultureInfo.InvariantCulture) * 1024;
            }
        }
        catch (Exception ex) when (ex is IOException or FormatException) { }
        _app = app;
        _wall.Restart();
        return new ResourceReading(Math.Clamp(one / Environment.ProcessorCount, 0, 1), one, pc, _self.WorkingSet64, total > 0 ? 1 - (double)free / total : 0, total);
    }
}
