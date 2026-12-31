// What only Windows has, and what stands in for it here.
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.Win32
{
    public enum PowerModes { Resume = 1, StatusChange, Suspend }
    public enum SessionSwitchReason { ConsoleConnect = 1, ConsoleDisconnect, RemoteConnect, RemoteDisconnect, SessionLogon, SessionLogoff, SessionLock, SessionUnlock, SessionRemoteControl }
    public class PowerModeChangedEventArgs(PowerModes m) : EventArgs { public PowerModes Mode { get; } = m; }
    public class SessionSwitchEventArgs(SessionSwitchReason r) : EventArgs { public SessionSwitchReason Reason { get; } = r; }
    public delegate void PowerModeChangedEventHandler(object sender, PowerModeChangedEventArgs e);
    public delegate void SessionSwitchEventHandler(object sender, SessionSwitchEventArgs e);

    /// <summary>Sleep and the lock screen, as systemd-logind tells them (through dbus-monitor, which comes with D-Bus). Where there is none, nothing is told.</summary>
    public static class SystemEvents
    {
        private static PowerModeChangedEventHandler? _power;
        private static SessionSwitchEventHandler? _session;
        private static System.Diagnostics.Process? _ear;
        public static event PowerModeChangedEventHandler PowerModeChanged { add { _power += value; Listen(); } remove => _power -= value; }
        public static event SessionSwitchEventHandler SessionSwitch { add { _session += value; Listen(); } remove => _session -= value; }
        private static void Listen()
        {
            if (_ear != null) return;
            try
            {
                var p = new System.Diagnostics.ProcessStartInfo("dbus-monitor") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var a in new[] { "--system", "type='signal',interface='org.freedesktop.login1.Manager',member='PrepareForSleep'", "type='signal',interface='org.freedesktop.login1.Session',member='Lock'" }) p.ArgumentList.Add(a);
                _ear = System.Diagnostics.Process.Start(p)!;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { _ear.Kill(); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } };
                _ear.ErrorDataReceived += (_, _) => { };
                _ear.BeginErrorReadLine();
                var sleep = false;
                _ear.OutputDataReceived += (_, e) =>
                {
                    var l = e.Data ?? "";
                    if (l.Contains("member=Lock", StringComparison.Ordinal)) Tell(() => _session?.Invoke(null!, new SessionSwitchEventArgs(SessionSwitchReason.SessionLock)));
                    else if (l.Contains("member=PrepareForSleep", StringComparison.Ordinal)) sleep = true;
                    else if (sleep && l.Contains("boolean", StringComparison.Ordinal)) { sleep = false; var on = l.Contains("true", StringComparison.Ordinal); Tell(() => _power?.Invoke(null!, new PowerModeChangedEventArgs(on ? PowerModes.Suspend : PowerModes.Resume))); }
                };
                _ear.BeginOutputReadLine();
            }
            catch (System.ComponentModel.Win32Exception) { _ear = new System.Diagnostics.Process(); }
        }
        private static void Tell(Action a) => System.Windows.Forms.Host.Post(a);
    }
}

namespace System.Security.Cryptography
{
    public enum DataProtectionScope { CurrentUser, LocalMachine }

    /// <summary>
    /// Saved passwords are sealed (AES-256-GCM) with a key in a file only this user can open. That keeps out other users and
    /// whoever gets hold of the data folder alone. It doesn't keep out somebody with the whole disk, as Windows' own does:
    /// for that there is VeraXfer's master password.
    /// </summary>
    public static class ProtectedData
    {
        private static readonly byte[] Mark = "VXL1"u8.ToArray();
        private static byte[] Key()
        {
            var dir = Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"), "veraxfer");
            var file = Path.Combine(dir, "key");
            const UnixFileMode mine = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Directory.CreateDirectory(dir, mine | UnixFileMode.UserExecute);
            if (!File.Exists(file))
            {
                try { using var f = new FileStream(file, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = mine }); f.Write(RandomNumberGenerator.GetBytes(32)); f.Flush(true); }
                /* Another VeraXfer made it a moment ago. */
                catch (IOException) when (File.Exists(file)) { }
            }
            if ((File.GetUnixFileMode(file) & ~mine) != 0) File.SetUnixFileMode(file, mine);
            var k = File.ReadAllBytes(file);
            return k.Length == 32 ? k : throw new CryptographicException("The key for saved passwords is damaged.");
        }
        public static byte[] Protect(byte[] data, byte[]? extra, DataProtectionScope s)
        {
            using var a = new AesGcm(Key(), 16);
            var o = new byte[4 + 12 + 16 + data.Length];
            Mark.CopyTo(o, 0);
            RandomNumberGenerator.Fill(o.AsSpan(4, 12));
            a.Encrypt(o.AsSpan(4, 12), data, o.AsSpan(32), o.AsSpan(16, 16), extra);
            return o;
        }
        public static byte[] Unprotect(byte[] d, byte[]? extra, DataProtectionScope s)
        {
            if (d.Length < 32 || !d.AsSpan(0, 4).SequenceEqual(Mark)) throw new CryptographicException("Not sealed by this program on this machine.");
            using var a = new AesGcm(Key(), 16);
            var o = new byte[d.Length - 32];
            a.Decrypt(d.AsSpan(4, 12), d.AsSpan(32), d.AsSpan(16, 16), o, extra);
            return o;
        }
    }
}

namespace Veraxfer.App
{
    /// <summary>Made by the Windows build by itself (ApplicationConfiguration.Initialize).</summary>
    internal static class ApplicationConfiguration
    {
        public static void Initialize()
        {
            System.Windows.Forms.Host.Start();
            /* A new user here may have no Downloads folder yet; Windows always has one. */
            try { Directory.CreateDirectory(Veraxfer.Engine.Store.AppPaths.DefaultDownloads); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
