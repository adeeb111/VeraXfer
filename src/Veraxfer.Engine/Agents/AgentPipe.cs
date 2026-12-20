using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Veraxfer.Engine.Agents;

/// <summary>
/// The line between <c>VeraXfer.exe --mcp</c> (started by an AI app) and the open VeraXfer window: a named pipe only you can
/// open, on this PC only (never over the network), one request and one answer per connection.
/// A request is <c>{"list":true}</c> or <c>{"call":"tool","args":{...}}</c>; the answer is <c>{"tools":[...]}</c> or <c>{"ok":true,"text":"..."}</c>.
/// </summary>
public static class AgentPipe
{
    /// <summary>Per Windows session, like the window itself.</summary>
    public static string Name(int session) => "VeraXfer.Agents.v1." + session.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The longest request taken (a call names a few addresses and paths).</summary>
    public const int MaxRequest = 64 * 1024;
    /// <summary>Calls taken at once; more wait for a free place.</summary>
    public const int AtOnce = 4;

    /// <summary>Serves until cancelled. A broken connection or a bad request ends only that connection.</summary>
    public static async Task ServeAsync(string name, AgentDesk desk, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = Create(name);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var connected = server;
                server = null;
                _ = Task.Run(() => ServeOneAsync(connected, desk, ct), ct);
            }
            catch (OperationCanceledException) { server?.Dispose(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                server?.Dispose();
                try { await Task.Delay(ex is IOException ? 500 : 5000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private static NamedPipeServerStream Create(string name)
    {
        if (!OperatingSystem.IsWindows())
            return new NamedPipeServerStream(name, PipeDirection.InOut, AtOnce, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        /* You only, and never from another PC: a pipe is reachable over the network unless refused. */
        var me = WindowsIdentity.GetCurrent().User!;
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(me, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        security.SetOwner(me);
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, AtOnce, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    private static async Task ServeOneAsync(NamedPipeServerStream pipe, AgentDesk desk, CancellationToken ct)
    {
        await using var _ = pipe;
        try
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
            read.CancelAfter(TimeSpan.FromSeconds(10));
            var line = await ReadLineAsync(pipe, MaxRequest, read.Token).ConfigureAwait(false);
            if (line == null) return;
            var answer = await AnswerAsync(line, desk, ct).ConfigureAwait(false);
            var bytes = Encoding.UTF8.GetBytes(answer.ToJsonString() + "\n");
            await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>One request's answer. Never throws for what was sent.</summary>
    public static async Task<JsonObject> AnswerAsync(string line, AgentDesk desk, CancellationToken ct)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (JsonException) { return Text(false, "VeraXfer couldn't read that request."); }
        using (doc)
        {
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return Text(false, "VeraXfer couldn't read that request.");
            if (r.TryGetProperty("list", out _))
                return new JsonObject { ["tools"] = new JsonArray(desk.Allowed().Select(t => (JsonNode?)new JsonObject
                {
                    ["name"] = t.Name, ["description"] = t.Description, ["acts"] = t.Needs == AgentLevel.Act, ["inputSchema"] = t.Input.DeepClone(),
                }).ToArray()) };
            if (r.TryGetProperty("call", out var call) && call.ValueKind == JsonValueKind.String)
            {
                var args = r.TryGetProperty("args", out var a) ? a.Clone() : default;
                var result = await desk.CallAsync(call.GetString()!, args, ct).ConfigureAwait(false);
                return Text(result.Ok, result.Text);
            }
            return Text(false, "VeraXfer couldn't read that request.");
        }
    }

    private static JsonObject Text(bool ok, string text) => new() { ["ok"] = ok, ["text"] = text };

    /// <summary>One line, at most <paramref name="max"/> bytes; null if the other side closed first or sent too much.</summary>
    public static async Task<string?> ReadLineAsync(Stream s, int max, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var one = new byte[4096];
        while (true)
        {
            var n = await s.ReadAsync(one, ct).ConfigureAwait(false);
            if (n == 0) return null;
            var end = Array.IndexOf(one, (byte)'\n', 0, n);
            buffer.Write(one, 0, end >= 0 ? end : n);
            if (buffer.Length > max) return null;
            if (end >= 0) return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimEnd('\r');
        }
    }

    /// <summary>Sends one request to the open VeraXfer and gives its answer; null when VeraXfer isn't open (or didn't answer in time).</summary>
    public static async Task<JsonObject?> AskAsync(string name, JsonObject request, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(2000, ct).ConfigureAwait(false);
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"), ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(timeout);
            var line = await ReadLineAsync(pipe, 8 * 1024 * 1024, wait.Token).ConfigureAwait(false);
            return line == null ? null : JsonNode.Parse(line) as JsonObject;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or JsonException) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }
}
