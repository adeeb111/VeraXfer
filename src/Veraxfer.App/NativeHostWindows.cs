using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/* How Windows' browsers are told about the host, and how the app is started from it. The Linux app has its own: src/Veraxfer.Linux/NativeHostLinux.cs. */
internal static partial class NativeHost
{
    /// <summary>
    /// Starts the app so it outlives this host. Firefox runs its native hosts in a job that is closed
    /// (with every process in it) when the host exits, so the app leaves that job; and it inherits none
    /// of the host's handles (the browser's message pipes). Falls back to a plain start where the job
    /// does not allow leaving it.
    /// </summary>
    private static void StartOutsideBrowser(string exe)
    {
        var si = new StartupInfo { cb = System.Runtime.InteropServices.Marshal.SizeOf<StartupInfo>() };
        var cmd = new StringBuilder("\"" + exe + "\"");
        foreach (var flags in new[] { CreateBreakawayFromJob | CreateNewProcessGroup, CreateNewProcessGroup })
        {
            if (CreateProcess(exe, cmd, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out var pi))
            {
                CloseHandle(pi.hProcess);
                CloseHandle(pi.hThread);
                return;
            }
        }
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false });
    }

    private const uint CreateBreakawayFromJob = 0x01000000, CreateNewProcessGroup = 0x00000200;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true, EntryPoint = "CreateProcessW")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr pa, IntPtr ta,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] bool inherit,
        uint flags, IntPtr env, string? dir, ref StartupInfo si, out ProcessInformation pi);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr h);

    /// <summary>Writes the host manifest and registers it for Chrome and Edge under HKCU.</summary>
    public static string Register()
    {
        var exe = ThisApp.Exe ?? throw new InvalidOperationException("Cannot find the VeraXfer exe path.");
        var manifestPath = Path.Combine(AppPaths.Root, "native-host.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            name = HostName,
            description = "VeraXfer download handoff",
            path = exe,
            type = "stdio",
            allowed_origins = new[] { $"chrome-extension://{ExtensionId}/" },
        }, new JsonSerializerOptions { WriteIndented = true }));

        foreach (var key in new[] { @"Software\Google\Chrome\NativeMessagingHosts\" + HostName,
                                    @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName })
        {
            using var k = Registry.CurrentUser.CreateSubKey(key);
            k.SetValue("", manifestPath);
        }

        /* Firefox reads its own manifest, which names the extension by ID instead of by origin. */
        var firefoxManifest = Path.Combine(AppPaths.Root, "native-host-firefox.json");
        File.WriteAllText(firefoxManifest, JsonSerializer.Serialize(new
        {
            name = HostName,
            description = "VeraXfer download handoff",
            path = exe,
            type = "stdio",
            allowed_extensions = new[] { FirefoxId },
        }, new JsonSerializerOptions { WriteIndented = true }));
        using (var ff = Registry.CurrentUser.CreateSubKey(@"Software\Mozilla\NativeMessagingHosts\" + HostName)) ff.SetValue("", firefoxManifest);

        /* From the Store, Windows has the link type from the package. */
        if (!ThisApp.FromStore) RegisterLinkType(exe);
        KeepExtension();
        return manifestPath;
    }

    /// <summary>
    /// veraxfer:// for this Windows user: the "Download all links" bookmark opens it. It only ever opens a
    /// list of links for you to tick; it never starts a download on its own.
    /// </summary>
    private static void RegisterLinkType(string exe)
    {
        using var root = Registry.CurrentUser.CreateSubKey(@"Software\Classes\veraxfer");
        root.SetValue("", "URL:VeraXfer links");
        root.SetValue("URL Protocol", "");
        using (var icon = root.CreateSubKey("DefaultIcon")) icon.SetValue("", $"\"{exe}\",0");
        using var cmd = root.CreateSubKey(@"shell\open\command");
        cmd.SetValue("", $"\"{exe}\" \"%1\"");
    }

    /// <summary>
    /// What company policy blocks, read from the browsers' policy keys: user-installed helpers turned off,
    /// this helper or this extension on a block list and not on an allow list. Empty when nothing blocks it.
    /// </summary>
    public static List<string> PolicyProblems()
    {
        var problems = new List<string>();
        foreach (var (name, key) in new[] { ("Chrome", @"Software\Policies\Google\Chrome"), ("Edge", @"Software\Policies\Microsoft\Edge") })
        {
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                using var k = hive.OpenSubKey(key);
                if (k == null) continue;
                if (k.GetValue("NativeMessagingUserLevelHosts") is int user && user == 0)
                    problems.Add($"{name}: your organisation turned off helpers installed without admin, so the extension can't reach VeraXfer. Ask IT to allow com.veraxfer.host.");
                if (Listed(k, "NativeMessagingBlocklist", HostName) && !Listed(k, "NativeMessagingAllowlist", HostName, wildcard: false))
                    problems.Add($"{name}: your organisation blocks browser helpers like VeraXfer's.");
                if (Listed(k, "ExtensionInstallBlocklist", ExtensionId) && !Listed(k, "ExtensionInstallAllowlist", ExtensionId, wildcard: false))
                    problems.Add($"{name}: your organisation blocks installing extensions like VeraXfer's.");
            }
        }
        return problems.Distinct().ToList();
    }

    private static bool Listed(RegistryKey policy, string list, string id, bool wildcard = true)
    {
        using var k = policy.OpenSubKey(list);
        if (k == null) return false;
        return k.GetValueNames().Select(n => k.GetValue(n) as string).Any(v => v == id || (wildcard && v == "*"));
    }

    /// <summary>The exe the browsers were told to start, or null when none is registered.</summary>
    private static string? RegisteredExe()
    {
        foreach (var browser in new[] { @"Software\Google\Chrome", @"Software\Microsoft\Edge" })
        {
            using var k = Registry.CurrentUser.OpenSubKey(browser + @"\NativeMessagingHosts\" + HostName);
            if (k?.GetValue("") is not string manifest || !File.Exists(manifest)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                if (doc.RootElement.TryGetProperty("path", out var path) && path.GetString() is { Length: > 0 } exe) return exe;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return null;
    }
}
