using System.Text.Json;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>Linux browsers look for the host in a folder of their own, one file for each host. No registry, no admin.</summary>
internal static partial class NativeHost
{
    private static string Config => Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x && Path.IsPathRooted(x) ? x : Path.Combine(Home, ".config");
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static string FileFor(string browser) => Path.Combine(Config, browser, "NativeMessagingHosts", HostName + ".json");
    private static readonly string[] Browsers = ["google-chrome", "chromium", "microsoft-edge", "BraveSoftware/Brave-Browser", "vivaldi"];
    private static string Firefox => Path.Combine(Home, ".mozilla", "native-messaging-hosts", HostName + ".json");

    /// <summary>In a session of its own, so it stays when the browser closes this host.</summary>
    private static void StartOutsideBrowser(string exe) => Shell.Run("setsid", "--fork", exe)?.Dispose();

    public static string Register()
    {
        var exe = ThisApp.Exe ?? throw new InvalidOperationException("Cannot find the VeraXfer program.");
        var o = new JsonSerializerOptions { WriteIndented = true };
        var chrome = JsonSerializer.Serialize(new { name = HostName, description = "VeraXfer download handoff", path = exe, type = "stdio", allowed_origins = new[] { $"chrome-extension://{ExtensionId}/" } }, o);
        var firefox = JsonSerializer.Serialize(new { name = HostName, description = "VeraXfer download handoff", path = exe, type = "stdio", allowed_extensions = new[] { FirefoxId } }, o);
        /* Browsers that were never opened here get no folder; Chrome's is always written, as the one that says "connected". */
        foreach (var b in Browsers.Where(b => b == Browsers[0] || Directory.Exists(Path.Combine(Config, b)))) Write(FileFor(b), chrome);
        Write(Firefox, firefox);
        RegisterLinkType(exe);
        KeepExtension();
        return FileFor(Browsers[0]);
    }
    private static void Write(string file, string text) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); SafeFile.WriteAllBytesAtomic(file, System.Text.Encoding.UTF8.GetBytes(text)); }

    /// <summary>veraxfer:// for this user: it only ever opens a list of links to tick.</summary>
    private static void RegisterLinkType(string exe)
    {
        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        var quoted = "\"" + exe.Replace("\\", "\\\\\\\\", StringComparison.Ordinal).Replace("\"", "\\\\\"", StringComparison.Ordinal).Replace("$", "\\\\$", StringComparison.Ordinal).Replace("`", "\\\\`", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal) + "\"";
        Write(Path.Combine(data, "applications", "veraxfer-links.desktop"), $"[Desktop Entry]\nType=Application\nName=VeraXfer links\nExec={quoted} %u\nNoDisplay=true\nMimeType=x-scheme-handler/veraxfer;\n");
        Shell.Run("xdg-mime", "default", "veraxfer-links.desktop", "x-scheme-handler/veraxfer")?.Dispose();
    }

    /// <summary>What the organisation's browser rules block. Empty when nothing does.</summary>
    public static List<string> PolicyProblems()
    {
        var problems = new List<string>();
        foreach (var (name, folder) in new[] { ("Chrome", "/etc/opt/chrome/policies/managed"), ("Chromium", "/etc/chromium/policies/managed"), ("Edge", "/etc/opt/edge/policies/managed") })
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var f in Directory.EnumerateFiles(folder, "*.json"))
                try
                {
                    using var d = JsonDocument.Parse(File.ReadAllText(f));
                    bool Has(string list, string id, bool all) => d.RootElement.TryGetProperty(list, out var l) && l.ValueKind == JsonValueKind.Array && l.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && (v.GetString() == id || all && v.GetString() == "*"));
                    if (d.RootElement.TryGetProperty("NativeMessagingUserLevelHosts", out var u) && u.ValueKind == JsonValueKind.False) problems.Add($"{name}: your organisation turned off helpers installed without admin, so the extension can't reach VeraXfer. Ask IT to allow com.veraxfer.host.");
                    if (Has("NativeMessagingBlocklist", HostName, true) && !Has("NativeMessagingAllowlist", HostName, false)) problems.Add($"{name}: your organisation blocks browser helpers like VeraXfer's.");
                    if (Has("ExtensionInstallBlocklist", ExtensionId, true) && !Has("ExtensionInstallAllowlist", ExtensionId, false)) problems.Add($"{name}: your organisation blocks installing extensions like VeraXfer's.");
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException) { }
        }
        return problems.Distinct().ToList();
    }

    private static string? RegisteredExe()
    {
        foreach (var file in Browsers.Select(FileFor).Where(File.Exists))
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.TryGetProperty("path", out var path) && path.GetString() is { Length: > 0 } exe) return exe;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException) { }
        return null;
    }
}
