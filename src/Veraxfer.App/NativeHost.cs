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
    private const int MaxMessage = 64 * 1024;

    public static int Run(string callerOrigin)
    {
        if (!string.Equals(callerOrigin.TrimEnd('/'), $"chrome-extension://{ExtensionId}", StringComparison.OrdinalIgnoreCase))
            return 1; /* not our extension */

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

            if (Program.TrySend("json\n" + payload)) return new { ok = true };

            // App not running: start it, then retry for up to 10 s.
            var exe = Environment.ProcessPath;
            if (exe != null) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false });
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

    /// <summary>Writes the host manifest and registers it for Chrome and Edge under HKCU.</summary>
    public static string Register()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot find the VeraXfer exe path.");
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
        return manifestPath;
    }

    public static bool IsRegistered()
    {
        /* Connected if either browser is (Register writes both). */
        foreach (var browser in new[] { @"Software\Google\Chrome", @"Software\Microsoft\Edge" })
        {
            using var k = Registry.CurrentUser.OpenSubKey(browser + @"\NativeMessagingHosts\" + HostName);
            if (k?.GetValue("") is string p && File.Exists(p)) return true;
        }
        return false;
    }
}
