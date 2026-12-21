using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using Veraxfer.Engine.Agents;

namespace Veraxfer.App;

/// <summary>
/// <c>VeraXfer.exe --mcp</c>, started by an AI app. It speaks MCP over stdin and stdout and passes each call to the open
/// VeraXfer window, which decides (Settings, AI apps and agents) and asks you. When VeraXfer isn't open it is opened.
/// </summary>
internal static class McpHost
{
    private static string Pipe => AgentPipe.Name(Process.GetCurrentProcess().SessionId);

    /// <summary>The longest one call may take: a wait (5 minutes) or your answer (1 minute), with room to spare.</summary>
    private static readonly TimeSpan CallLimit = TimeSpan.FromMinutes(7);

    public static int Run()
    {
        var version = typeof(McpHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
        var server = new McpServer((request, ct) => AgentPipe.SendAsync(Pipe, request, CallLimit, ct), version, OpenAsync);
        using var input = Console.OpenStandardInput();
        using var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = false, NewLine = "\n" };
        try { server.RunAsync(input, output, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (IOException) { }
        return 0;
    }

    /// <summary>Opens VeraXfer (this same program) and waits up to 20 seconds for it to answer (or to be busy answering others).</summary>
    private static async Task<bool> OpenAsync(CancellationToken ct)
    {
        if (Environment.ProcessPath is not { } exe) return false;
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            if ((await AgentPipe.SendAsync(Pipe, new JsonObject { ["list"] = true }, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false)).Outcome != PipeOutcome.NotRunning) return true;
        }
        return false;
    }

    /// <summary>What to paste into an AI app's MCP settings: this program, started with --mcp.</summary>
    public static string SetupText() =>
        new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["veraxfer"] = new JsonObject { ["command"] = Environment.ProcessPath ?? "VeraXfer.exe", ["args"] = new JsonArray("--mcp") },
            },
        }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
}
