using System.Text;
using System.Text.Json;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>
/// Native messaging host for the VeraXfer browser extension. Accepts messages only from
/// the extension's fixed ID, validates every field, and hands the URL to the running app
/// over a local named pipe (starting the app if needed). Registered per user (HKCU): no admin.
/// </summary>
internal static partial class NativeHost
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

    /// <summary>Connected only when a browser's registration points at this copy of VeraXfer (a moved or reinstalled exe is not).</summary>
    public static bool IsRegistered() =>
        RegisteredExe() is { } exe && string.Equals(Path.GetFullPath(exe), ThisApp.Exe is { } me ? Path.GetFullPath(me) : null, StringComparison.OrdinalIgnoreCase);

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
