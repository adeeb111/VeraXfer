using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>
/// Native messaging host for the VeraXfer browser extension. Accepts messages only from
/// the extension's fixed ID, validates every field, and hands the URL to the running app
/// over a local named pipe (starting the app if needed). Registered per user (HKCU): no admin.
/// </summary>
internal static class NativeHost
{
    public const string HostName = "com.veraxfer.host";
    public const string ExtensionId = "pabnimplkjkiilemmkjobhgdonpnckkg";
    /// <summary>The Firefox build's ID (browser_specific_settings.gecko.id in manifest.firefox.json).</summary>
    public const string FirefoxId = "veraxfer@adeeb111.github.io";
    private const int MaxMessage = 64 * 1024;

    /// <summary>Chrome and Edge pass the caller's origin; Firefox passes the manifest path and the extension's ID.</summary>
    public static bool IsOurCaller(string[] args) =>
        (args.Length > 0 && string.Equals(args[0].TrimEnd('/'), $"chrome-extension://{ExtensionId}", StringComparison.OrdinalIgnoreCase))
        || (args.Length > 1 && string.Equals(args[1], FirefoxId, StringComparison.Ordinal));

    public static int Run(string[] args)
    {
        if (!IsOurCaller(args)) return 1; /* not our extension */

        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        while (true)
        {
            var message = Read(stdin);
            if (message == null) return 0;
            var reply = Handle(message);
            Write(stdout, reply);
        }
    }

    private static object Handle(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "ping") return new { ok = true };
            if (type != "download") return new { ok = false, error = "unknown message" };

            var url = root.GetProperty("url").GetString();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                return new { ok = false, error = "bad url" };
            string? Str(string name, int max) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Length <= max ? v.GetString() : null;

            var payload = JsonSerializer.Serialize(new
            {
                url = uri.ToString(),
                referrer = Str("referrer", 4096),
                filename = Str("filename", 512),
                cookie = Str("cookie", 16384),
                userAgent = Str("userAgent", 512),
            });

            /* Never "ok" for a message the app would refuse as too large. */
            if (Encoding.UTF8.GetByteCount(payload) + 5 > MainForm.MaxHandoffBytes) return new { ok = false, error = "too large" };
            if (Program.TrySend("json\n" + payload)) return new { ok = true };

            // App not running: start it, then retry for up to 10 s.
            var exe = Environment.ProcessPath;
            if (exe != null) StartOutsideBrowser(exe);
            for (var i = 0; i < 20; i++)
            {
                Thread.Sleep(500);
                if (Program.TrySend("json\n" + payload)) return new { ok = true };
            }
            return new { ok = false, error = "app did not start" };
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new { ok = false, error = "bad message" };
        }
    }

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

    private static string? Read(Stream s)
    {
        var len = new byte[4];
        if (s.Read(len, 0, 4) < 4) return null;
        var n = BitConverter.ToInt32(len, 0);
        if (n <= 0 || n > MaxMessage) return null;
        var buf = new byte[n];
        var got = 0;
        while (got < n)
        {
            var r = s.Read(buf, got, n - got);
            if (r <= 0) return null;
            got += r;
        }
        return Encoding.UTF8.GetString(buf);
    }

    private static void Write(Stream s, object reply)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply));
        s.Write(BitConverter.GetBytes(bytes.Length), 0, 4);
        s.Write(bytes, 0, bytes.Length);
        s.Flush();
    }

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

    /// <summary>The folder to pick in the browser's "Load unpacked".</summary>
    public static string ExtensionFolder => ThisApp.FromStore
        ? Path.Combine(AppPaths.Root, "browser-extension")
        : Path.Combine(AppContext.BaseDirectory, "browser-extension");

    /// <summary>Windows closes the folder of a Store app to people, so the extension gets a copy they can pick, and it follows updates.</summary>
    private static void KeepExtension()
    {
        if (!ThisApp.FromStore) return;
        var from = Path.Combine(AppContext.BaseDirectory, "browser-extension");
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(ExtensionFolder, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, overwrite: true);
        }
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

    /// <summary>Connected only when a browser's registration points at this copy of VeraXfer (a moved or reinstalled exe is not).</summary>
    public static bool IsRegistered() =>
        RegisteredExe() is { } exe && string.Equals(Path.GetFullPath(exe), ThisApp.Exe is { } me ? Path.GetFullPath(me) : null, StringComparison.OrdinalIgnoreCase);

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

    /// <summary>
    /// At start: when the browser connection was turned on from another copy of VeraXfer (the portable zip, then
    /// the installer), it is pointed at this one, so links from the browser keep arriving.
    /// </summary>
    public static void RepairIfMoved()
    {
        if (RegisteredExe() is null) return;
        try { if (IsRegistered()) KeepExtension(); else Register(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { }
    }
}
