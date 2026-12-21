using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>
/// Passwords and key passphrases, encrypted for this Windows user with DPAPI. With the optional
/// master password they are also sealed with a key only the master password gives (see
/// MasterVault): then they stay locked until it is typed, and lock again after 15 minutes
/// unused, on sleep, or with Lock.
/// </summary>
internal sealed class DpapiSecretStore : ISecretStore
{
    private readonly object _lock = new();
    private Dictionary<string, string> _values = new();
    private MasterVault.Envelope? _envelope;
    private byte[]? _key;
    private DateTime _lastUse = DateTime.UtcNow;

    /// <summary>Asks the person for the master password (null when nobody is there or they cancel).</summary>
    public Func<string?>? AskMasterPassword { get; set; }

    public static readonly TimeSpan IdleLock = TimeSpan.FromMinutes(15);

    /// <summary>
    /// True when secrets.bin exists but could not be opened (locked by another program). Nothing is
    /// written over it this run: passwords saved now are kept in memory until VeraXfer closes.
    /// </summary>
    private bool _heldBack;

    /// <summary>When set, says whether the caller is the window's thread, which must never wait on another prompt.</summary>
    public Func<bool>? OnWindowThread { get; set; }

    public DpapiSecretStore()
    {
        if (!File.Exists(AppPaths.Secrets)) return;
        byte[] raw;
        try { raw = ReadWithRetry(AppPaths.Secrets); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _heldBack = true;
            StoreNotices.Add($"Saved passwords could not be read ({ex.Message}). The file is left as it is; passwords you save now last until VeraXfer closes.");
            return;
        }
        try
        {
            var plain = ProtectedData.Unprotect(raw, Entropy, DataProtectionScope.CurrentUser);
            if (MasterVault.TryRead(plain, out var envelope)) _envelope = envelope;
            else _values = JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? new();
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            /* Damaged or from another Windows account: kept aside under its own name before anything new is saved. */
            var kept = AppPaths.Secrets + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                File.Copy(AppPaths.Secrets, kept, overwrite: false);
                StoreNotices.Add($"Saved passwords could not be opened, so you will be asked for them again. The old file is kept as {Path.GetFileName(kept)}.");
            }
            catch (Exception copy) when (copy is IOException or UnauthorizedAccessException)
            {
                _heldBack = true;
                StoreNotices.Add("Saved passwords could not be opened or copied aside. The file is left as it is; passwords you save now last until VeraXfer closes.");
            }
        }
    }

    private static byte[] ReadWithRetry(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return File.ReadAllBytes(path); }
            catch (IOException) when (attempt < 5) { Thread.Sleep(200); }
        }
    }

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("VeraXfer.secrets.v1");

    public bool HasMasterPassword { get { lock (_lock) return _envelope != null; } }
    public bool IsLocked { get { lock (_lock) return _envelope != null && _key == null; } }

    /// <summary>True when a locked vault is known not to hold this name: nothing to unlock for.</summary>
    private bool KnownAbsent(string key)
    {
        lock (_lock) return _envelope?.Keys is { } keys && _key == null && !keys.Contains(key);
    }

    /* Removals asked for while the vault was locked and the person didn't unlock: done at the next unlock. */
    private readonly HashSet<string> _removeLater = new();

    /// <summary>
    /// Whether a password is saved under this name, without asking for the master password: a locked vault answers
    /// from the names it keeps beside the sealed values. A vault written before it kept names answers "maybe" (true).
    /// </summary>
    public bool Contains(string key)
    {
        lock (_lock)
        {
            if (_envelope != null && _key == null) return _envelope.Keys?.Contains(key) ?? true;
            return _values.ContainsKey(key);
        }
    }

    public string? Get(string key)
    {
        if (KnownAbsent(key)) return null;
        if (IsLocked && !TryUnlockByAsking()) return null;
        lock (_lock)
        {
            _lastUse = DateTime.UtcNow;
            return _values.TryGetValue(key, out var v) ? v : null;
        }
    }

    public void Set(string key, string? value)
    {
        /* Removing a name the vault doesn't have needs no master password. */
        if (string.IsNullOrEmpty(value) && KnownAbsent(key)) return;
        /* Saving needs the vault open; if it stays locked the password is simply not saved, and a removal waits for the next unlock. */
        if (IsLocked && !TryUnlockByAsking())
        {
            if (string.IsNullOrEmpty(value)) lock (_lock) _removeLater.Add(key);
            return;
        }
        lock (_lock)
        {
            if (string.IsNullOrEmpty(value)) _values.Remove(key); else _values[key] = value;
            Persist();
        }
    }

    private readonly SemaphoreSlim _asking = new(1, 1);

    /// <summary>One prompt at a time (parallel deliveries share it), up to three tries.</summary>
    private bool TryUnlockByAsking()
    {
        if (AskMasterPassword == null) return false;
        /* The window's thread never waits for a prompt another thread has open: that prompt runs
           on the window's thread, so waiting would freeze both for good. */
        if (!_asking.Wait(0))
        {
            if (OnWindowThread?.Invoke() == true) return false;
            _asking.Wait();
        }
        try
        {
            for (var attempt = 0; attempt < 3 && IsLocked; attempt++)
            {
                var typed = AskMasterPassword();
                if (typed == null) return false;
                Unlock(typed);
            }
            return !IsLocked;
        }
        finally { _asking.Release(); }
    }

    /// <summary>Opens the vault; false for a wrong master password.</summary>
    public bool Unlock(string masterPassword)
    {
        lock (_lock)
        {
            if (_envelope == null) return true;
            if (_key != null) return true;
            var key = MasterVault.DeriveKey(masterPassword, Convert.FromBase64String(_envelope.Salt));
            var opened = MasterVault.Open(key, _envelope);
            if (opened == null) { CryptographicOperations.ZeroMemory(key); return false; }
            _key = key;
            _values = opened;
            _lastUse = DateTime.UtcNow;
            if (_removeLater.Count > 0)
            {
                foreach (var gone in _removeLater) _values.Remove(gone);
                _removeLater.Clear();
                Persist();
            }
            return true;
        }
    }

    /// <summary>Forgets the key and every decrypted password in memory.</summary>
    public void Lock()
    {
        lock (_lock)
        {
            if (_envelope == null || _key == null) return;
            CryptographicOperations.ZeroMemory(_key);
            _key = null;
            _values = new();
        }
    }

    /// <summary>Locks when nothing has used a saved password for 15 minutes.</summary>
    public void LockIfIdle()
    {
        lock (_lock) if (_key != null && DateTime.UtcNow - _lastUse > IdleLock) Lock();
    }

    /// <summary>Turns the master password on (or changes it): everything saved is re-sealed.</summary>
    public void SetMasterPassword(string masterPassword)
    {
        lock (_lock)
        {
            if (_envelope != null && _key == null) throw new InvalidOperationException("Unlock first.");
            var salt = MasterVault.NewSalt();
            if (_key != null) CryptographicOperations.ZeroMemory(_key);
            _key = MasterVault.DeriveKey(masterPassword, salt);
            _envelope = new MasterVault.Envelope { Salt = Convert.ToBase64String(salt) };
            Persist();
        }
    }

    /// <summary>Turns it off again after checking it; saved passwords go back to DPAPI only.</summary>
    public bool RemoveMasterPassword(string masterPassword)
    {
        lock (_lock)
        {
            if (_envelope == null) return true;
            if (!Unlock(masterPassword)) return false;
            CryptographicOperations.ZeroMemory(_key!);
            _key = null;
            _envelope = null;
            Persist();
            return true;
        }
    }

    private void Persist()
    {
        if (_heldBack) return;
        byte[] plain;
        if (_envelope != null && _key != null)
        {
            var salt = Convert.FromBase64String(_envelope.Salt);
            _envelope = MasterVault.Seal(_key, salt, _values);
            plain = JsonSerializer.SerializeToUtf8Bytes(_envelope);
        }
        else plain = JsonSerializer.SerializeToUtf8Bytes(_values);
        try
        {
            /* Atomic, keeping the previous copy: a crash mid-write never loses every saved password. */
            SafeFile.WriteAllBytesAtomic(AppPaths.Secrets, ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser), keepBackup: true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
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
