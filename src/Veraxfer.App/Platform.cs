using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>Passwords and key passphrases, encrypted for this Windows user with DPAPI.</summary>
internal sealed class DpapiSecretStore : ISecretStore
{
    private readonly object _lock = new();
    private Dictionary<string, string> _values;

    public DpapiSecretStore()
    {
        _values = Load();
    }

    private static Dictionary<string, string> Load()
    {
        try
        {
            if (!File.Exists(AppPaths.Secrets)) return new();
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(AppPaths.Secrets), Entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? new();
        }
        catch (Exception) { return new(); }
    }

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("VeraXfer.secrets.v1");

    public string? Get(string key)
    {
        lock (_lock) return _values.TryGetValue(key, out var v) ? v : null;
    }

    public void Set(string key, string? value)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(value)) _values.Remove(key); else _values[key] = value;
            var plain = JsonSerializer.SerializeToUtf8Bytes(_values);
            /* Atomic, keeping the previous copy: a crash mid-write never loses every saved password. */
            SafeFile.WriteAllBytesAtomic(AppPaths.Secrets, ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser), keepBackup: true);
        }
    }
}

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
}
