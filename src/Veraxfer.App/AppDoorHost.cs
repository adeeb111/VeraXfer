using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Agents;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>
/// AppDoor (MindBot's appdoor/native, appdoor.dll beside VeraXfer.exe): the one door for AI agents. AppDoor carries the
/// connection, its settings, the one yes card and the record; VeraXfer gives it what agents may do and does it.
/// <list type="bullet">
/// <item>The abilities: Ask's page makes them with MindBot's <c>abilitiesOf</c> from <see cref="AgentCatalog"/> (a look P0, an act
/// P2 with AppDoor's card), with ask and status. They are kept in the data folder with the catalog's hash, so the page is opened
/// hidden only when the catalog changed.</item>
/// <item>A call AppDoor lets through: VeraXfer's own commands run here through <see cref="AgentDesk"/>, after AppDoor asked the
/// person for an act, and only while AppDoor still lets it commit. Ask and status go to Ask's page.</item>
/// <item>Settings, AI apps and agents (Off, Look only, Look and act) is AppDoor's switch for agents on this PC.</item>
/// </list>
/// agent --stdio--> VeraXfer.exe --mcp (AppDoor's helper) --> AppDoor in VeraXfer --> AgentDesk / Ask's page
/// </summary>
internal static class AppDoorHost
{
    private const string AppId = "veraxfer";
    /// <summary>The longest a call waits for Ask's page.</summary>
    private static readonly TimeSpan PageLimit = TimeSpan.FromMinutes(5);

    private static readonly object Gate = new();
    private static AppDoorSdk.Door? _door;
    private static string _why = "it hasn't opened yet", _openKey = "";
    private static JobManager? _manager;
    private static Func<Func<object?>, Task<object?>>? _onWindow;
    private static Action<JsonObject>? _toPage;
    private static AgentLevel? _synced;
    private static int _resolver;

    private static string DllPath => Path.Combine(AppContext.BaseDirectory, "appdoor.dll");
    private static string SettingsFile => Path.Combine(AppPaths.Root, "appdoor-settings.json");
    private static string ManifestFile => Path.Combine(AppPaths.Root, "appdoor-manifest.json");

    /// <summary>appdoor.dll from beside VeraXfer.exe, by its whole path, never from anywhere Windows would look.</summary>
    private static bool Load()
    {
        if (!File.Exists(DllPath)) return false;
        if (Interlocked.Exchange(ref _resolver, 1) == 0)
            NativeLibrary.SetDllImportResolver(typeof(AppDoorSdk.Door).Assembly, (name, _, _) =>
                name == "appdoor" && NativeLibrary.TryLoad(DllPath, out var h) ? h : IntPtr.Zero);
        return true;
    }

    /// <summary>
    /// VeraXfer.exe --mcp, started by an AI app: AppDoor's helper, which passes the agent's messages to the open VeraXfer.
    /// VeraXfer is opened first when it isn't running; the helper finds it once it is.
    /// </summary>
    public static int Helper()
    {
        if (!Load()) { Console.Error.WriteLine("VeraXfer: AI apps need appdoor.dll beside VeraXfer.exe."); return 1; }
        if (!Program.IsRunning()) Program.OpenWindow(minimized: true);
        try { return AppDoorSdk.Door.Helper(AppId, "VeraXfer"); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Console.Error.WriteLine("VeraXfer: appdoor.dll couldn't be loaded: " + ex.Message);
            return 1;
        }
    }

    private static string Version =>
        typeof(AppDoorHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";

    /// <summary>The catalog and the VeraXfer it belongs to: abilities made from another one are made again.</summary>
    private static string KeyNow() =>
        Version + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AgentCatalog.Commands().ToJsonString())), 0, 12);

    /// <summary>What Ask's page gives abilitiesOf: VeraXfer's version and its commands.</summary>
    public static JsonObject CatalogForPage() => new() { ["version"] = Version, ["commands"] = AgentCatalog.Commands() };

    /// <summary>
    /// In the running VeraXfer, once its window is up. <paramref name="toPage"/> posts a message to Ask's page, opening it
    /// hidden if it isn't open.
    /// </summary>
    public static void Start(JobManager manager, Func<Func<object?>, Task<object?>> onWindow, Action<JsonObject> toPage)
    {
        (_manager, _onWindow, _toPage) = (manager, onWindow, toPage);
        Open();
    }

    /// <summary>Nothing is made or opened while AI apps are off: Ask's page stays closed until somebody wants it.</summary>
    private static void Open()
    {
        if (_manager is not { } manager || _toPage is not { } toPage) return;
        if (manager.Settings.Agents.Level == AgentLevel.Off) { lock (Gate) if (_door == null) _why = "it starts when you save"; return; }
        _ = Task.Run(() =>
        {
            if (!Load()) { _why = "appdoor.dll isn't beside VeraXfer.exe"; return; }
            var key = KeyNow();
            string? json = null;
            try
            {
                if (File.Exists(ManifestFile) && JsonNode.Parse(File.ReadAllText(ManifestFile)) is JsonObject kept
                    && kept["key"]?.GetValue<string>() == key && kept["manifest"] is JsonValue m && m.TryGetValue<string>(out var s)) json = s;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { AppLog("the kept abilities: " + ex.Message); }
            if (json != null && AgentCatalog.Wrong(json) == null) { OpenWith(json, key); return; }
            /* none for this catalog: Ask's page makes them as it opens (hidden, and closed again when quiet) */
            _why = "its abilities are being made";
            toPage(new JsonObject { ["t"] = "agents-make" });
        });
    }

    /// <summary>The page's abilities ('agents-manifest'): kept, and the door opened again when they changed.</summary>
    public static void Manifest(string json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > 4_000_000) return;
        if (AgentCatalog.Wrong(json) is { } wrong)
        {
            lock (Gate) if (_door == null) _why = "its abilities don't fit this VeraXfer";
            AppLog("abilities not used: " + wrong);
            return;
        }
        _ = Task.Run(() =>
        {
            var key = KeyNow();
            lock (Gate) if (_door != null && _openKey == key) return;
            try
            {
                Directory.CreateDirectory(AppPaths.Root);
                File.WriteAllText(ManifestFile, new JsonObject { ["key"] = key, ["manifest"] = json }.ToJsonString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog("the abilities weren't kept: " + ex.Message); }
            if (Load()) OpenWith(json, key);
        });
    }

    private static void OpenWith(string json, string key)
    {
        lock (Gate)
        {
            if (_door != null && _openKey == key) return;
            try
            {
                _door?.Dispose();
                _door = null;
                var first = !File.Exists(SettingsFile);
                var door = AppDoorSdk.Door.OpenOn(json, SettingsFile, Work, _ => AppDoorSdk.Said.CantAsk);
                /* AI apps on other PCs: off, and when someone turns them on, looks only with no personal data */
                if (first) door.Set("{\"remote\":{\"on\":false,\"max_level\":\"P0\",\"personal\":false}}");
                _door = door;
                _openKey = key;
                _why = "";
                _synced = null;
                AppLog("open");
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                _why = ex.Message;
                AppLog("not open: " + ex.Message);
            }
        }
        Fit();
    }

    /// <summary>Whether AppDoor is open, and if not, why.</summary>
    public static string? NotOpen { get { lock (Gate) return _door == null ? _why : null; } }

    /// <summary>Settings' AI apps and agents, passed to AppDoor: off, looks only, or looks and acts with AppDoor's card for each act.</summary>
    public static void Sync()
    {
        if (NotOpen != null) Open();
        Fit();
    }

    private static void Fit()
    {
        AppDoorSdk.Door? door;
        lock (Gate) door = _door;
        if (door == null || _manager == null) return;
        var level = _manager.Settings.Agents.Level;
        if (_synced == level) return;
        var folder = _manager.Settings.DefaultFolder;
        var s = level == AgentLevel.Off
            ? new JsonObject { ["on"] = false }
            : new JsonObject
            {
                ["on"] = true,
                ["max_level"] = level == AgentLevel.Act ? "P2" : "P0",
                ["personal"] = true,
                ["groups"] = new JsonObject { ["*"] = true },
                ["tools"] = new JsonObject { ["*"] = "featured" },
                /* a file an agent names (send, verify) is held to the download folder */
                ["scopes"] = new JsonObject { ["folder"] = new JsonArray(folder) },
            };
        try { door.Set(s.ToJsonString()); _synced = level; }
        catch (ArgumentException ex) { AppLog("settings: " + ex.Message); }
    }

    public static void Close()
    {
        lock (Gate) { _door?.Dispose(); _door = null; _why = "VeraXfer is closing"; }
        foreach (var p in Pending.Values) p.Done.TrySetResult((false, "VeraXfer is closing."));
    }

    // ---- one call AppDoor let through ------------------------------------------------------------------------------------

    private sealed class Waiting
    {
        public readonly TaskCompletionSource<(bool Ok, string Result)> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, Waiting> Pending = new();
    private static long _nextId;

    /// <summary>On AppDoor's own thread. Throws to say it failed: the message is the agent's answer.</summary>
    private static string Work(AppDoorSdk.Door.Call c)
    {
        var tool = c.Tool;
        if (tool.IndexOf('#') is var hash and >= 0) tool = tool[..hash];
        if (c.Checking)
        {
            /* AppDoor looks at the work after an act: VeraXfer's answer said whether it was done; nothing runs again */
            var result = JsonNode.Parse(string.IsNullOrEmpty(c.ArgsJson) ? "{}" : c.ArgsJson)?["result"];
            var done = result is JsonObject o && o["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var b) && b;
            return new JsonObject { ["verified"] = done, ["evidence"] = done ? "VeraXfer said it was done." : "", ["reason"] = done ? "" : "VeraXfer did not say it was done." }.ToJsonString();
        }
        if (_manager is not { } manager || _onWindow is not { } onWindow) throw new InvalidOperationException("VeraXfer is still starting. Try again in a moment.");
        if (AgentCatalog.ArgsFor(tool, c.ArgsJson) is { } args)
        {
            var t = AgentDesk.Tools.First(x => x.Name == tool);
            if (c.Preview) return new JsonObject { ["would"] = t.Name, ["args"] = JsonNode.Parse(args.GetRawText()) }.ToJsonString();
            /* an act runs only while AppDoor still lets it: the person said yes on its card, and nobody stopped agents since */
            if (t.Needs == AgentLevel.Act && !c.MayCommit) throw new InvalidOperationException("Not done: agents were stopped, or the call ended.");
            /* AppDoor asked already; VeraXfer asks no second time. Settings' level is checked again here, as well as by AppDoor. */
            var desk = new AgentDesk(manager, onWindow, (_, _) => Task.FromResult(true), new AgentAccess { Level = manager.Settings.Agents.Level, AskFirst = false });
            var r = desk.CallAsync(tool, args, CancellationToken.None).GetAwaiter().GetResult();
            if (!r.Ok) throw new InvalidOperationException(r.Text);
            return r.Text;
        }
        if (tool is "ask" or "status") return ToPage(tool, c.ArgsJson);
        throw new InvalidOperationException("VeraXfer has no such ability.");
    }

    /// <summary>Ask and status, answered by Ask's page (MindBot's agentCalls).</summary>
    private static string ToPage(string tool, string argsJson)
    {
        if (_toPage is not { } post) throw new InvalidOperationException("VeraXfer is still starting. Try again in a moment.");
        var id = Interlocked.Increment(ref _nextId);
        var w = new Waiting();
        Pending[id] = w;
        try
        {
            JsonNode? args;
            try { args = JsonNode.Parse(string.IsNullOrEmpty(argsJson) ? "{}" : argsJson); }
            catch (JsonException) { args = new JsonObject(); }
            post(new JsonObject { ["t"] = "agent-call", ["id"] = id, ["tool"] = tool, ["args"] = args });
            if (!w.Done.Task.Wait(PageLimit)) throw new InvalidOperationException("Ask didn't answer in time.");
            var (ok, result) = w.Done.Task.Result;
            if (!ok) throw new InvalidOperationException(string.IsNullOrEmpty(result) ? "It failed." : result);
            return result;
        }
        finally { Pending.TryRemove(id, out _); }
    }

    /// <summary>The page's answer ('agent-answer'), or why there is none.</summary>
    public static void Answered(long id, bool ok, string result)
    {
        if (Pending.TryGetValue(id, out var w)) w.Done.TrySetResult((ok, result));
    }

    /// <summary>The page is gone: every call waiting for it is told.</summary>
    public static void PageGone(string said)
    {
        foreach (var w in Pending.Values) w.Done.TrySetResult((false, said));
    }

    /// <summary>What to paste into an AI app's MCP settings: this program, started with --mcp.</summary>
    public static string SetupText() =>
        new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["veraxfer"] = new JsonObject { ["command"] = ThisApp.Exe ?? "VeraXfer.exe", ["args"] = new JsonArray("--mcp") },
            },
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    private static void AppLog(string line) => Ask.AskLog.Write("appdoor: " + line.ToString(CultureInfo.InvariantCulture));
}
