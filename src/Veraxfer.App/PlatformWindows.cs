using System.Runtime.InteropServices;

namespace Veraxfer.App;

/* Windows only. The Linux app has the same three classes of its own: src/Veraxfer.Linux/Linux.cs. */

/// <summary>Progress on the app's taskbar button (ITaskbarList3).</summary>
internal static class TaskbarProgress
{
    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, int flags);
    }

    [ComImport, Guid("56fdf344-fd6d-11d0-958a-006097c9a090"), ClassInterface(ClassInterfaceType.None)]
    private class TaskbarInstance { }

    private static ITaskbarList3? _list;
    private const int NoProgress = 0, Normal = 2, Error = 4;

    private static ITaskbarList3? List
    {
        get
        {
            if (_list != null) return _list;
            try { _list = (ITaskbarList3)new TaskbarInstance(); _list.HrInit(); }
            catch (Exception) { _list = null; }
            return _list;
        }
    }

    public static void Set(IntPtr hwnd, double? fraction, bool error = false)
    {
        try
        {
            var l = List;
            if (l == null) return;
            if (fraction == null) { l.SetProgressState(hwnd, NoProgress); return; }
            l.SetProgressState(hwnd, error ? Error : Normal);
            l.SetProgressValue(hwnd, (ulong)(Math.Clamp(fraction.Value, 0, 1) * 1000), 1000);
        }
        catch (Exception) { }
    }
}

/// <summary>Raises an event when the clipboard changes (AddClipboardFormatListener).</summary>
internal sealed class ClipboardWatcher : NativeWindow, IDisposable
{
    private const int WmClipboardUpdate = 0x031D;
    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    public event EventHandler? Changed;

    public ClipboardWatcher()
    {
        CreateHandle(new CreateParams());
        AddClipboardFormatListener(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmClipboardUpdate) Changed?.Invoke(this, EventArgs.Empty);
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        RemoveClipboardFormatListener(Handle);
        DestroyHandle();
    }
}


/// <summary>Opening things in Windows without a shell: fixed program, typed arguments, no string building.</summary>
internal static class Shell
{
    /// <summary>Shows a file selected in Explorer. Only an existing, fully qualified local path is passed.</summary>
    public static void Reveal(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) return;
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var psi = new System.Diagnostics.ProcessStartInfo(explorer) { UseShellExecute = false };
        psi.ArgumentList.Add("/select,");
        psi.ArgumentList.Add(full);
        System.Diagnostics.Process.Start(psi)?.Dispose();
    }

    /// <summary>Opens a folder in Explorer. Only an existing, fully qualified local folder is passed.</summary>
    public static void OpenFolder(string path)
    {
        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full)) return;
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var psi = new System.Diagnostics.ProcessStartInfo(explorer) { UseShellExecute = false };
        psi.ArgumentList.Add(full);
        System.Diagnostics.Process.Start(psi)?.Dispose();
    }

    /// <summary>Opens a page VeraXfer just wrote (an .html passport) in the default browser, through Explorer.</summary>
    public static void Open(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full) || !full.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) return;
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var psi = new System.Diagnostics.ProcessStartInfo(explorer) { UseShellExecute = false };
        psi.ArgumentList.Add(full);
        System.Diagnostics.Process.Start(psi)?.Dispose();
    }

    /// <summary>ssh with these arguments in a terminal window. Returns why not, or null.</summary>
    public static string? OpenTerminal(string title, IEnumerable<string> args)
    {
        /* Windows Terminal when it is installed, else the classic console. One argument per item, no shell. */
        var wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
        /* Windows' own ssh by its full path: a bare name would also be looked for in the current folder (often Downloads). */
        var ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        if (!File.Exists(ssh)) return "Windows' SSH client isn't installed (Settings › Optional features › OpenSSH Client).";
        var psi = File.Exists(wt) ? new System.Diagnostics.ProcessStartInfo(wt) : new System.Diagnostics.ProcessStartInfo(ssh);
        psi.UseShellExecute = false;
        if (File.Exists(wt)) { psi.ArgumentList.Add("--title"); psi.ArgumentList.Add(title); psi.ArgumentList.Add(ssh); }
        foreach (var a in args) psi.ArgumentList.Add(a);
        System.Diagnostics.Process.Start(psi)?.Dispose();
        return null;
    }

    /// <summary>Opens a text file in Notepad, or in your own editor for a kind of file that has one.</summary>
    public static void Edit(string file, bool textLike)
    {
        if (textLike)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) { Verb = "edit", UseShellExecute = true })?.Dispose();
                return;
            }
            /* No editor registered for it: Notepad below. */
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        var psi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe")) { UseShellExecute = false };
        psi.ArgumentList.Add(file);
        System.Diagnostics.Process.Start(psi)?.Dispose();
    }

    /// <summary>Opens an https page (a known-issue report) in the default browser.</summary>
    public static void OpenUrl(Uri url)
    {
        if (url.Scheme != Uri.UriSchemeHttps) return;
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var psi = new System.Diagnostics.ProcessStartInfo(explorer) { UseShellExecute = false };
        psi.ArgumentList.Add(url.AbsoluteUri);
        System.Diagnostics.Process.Start(psi)?.Dispose();
    }
}
