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
            /* The caller going away (Ctrl+C, a closed AI app) stops its call: a question still waiting for your yes closes. */
            using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watching = WatchAsync(pipe, call);
            try
            {
                var answer = await AnswerAsync(line, desk, call.Token).ConfigureAwait(false);
                if (call.IsCancellationRequested) return;
                var bytes = Encoding.UTF8.GetBytes(answer.ToJsonString() + "\n");
                await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
                await pipe.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                await call.CancelAsync().ConfigureAwait(false);
                await watching.ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        /* Nothing a request does ends the server: an unexpected error closes this connection only. */
        catch (Exception) { }
    }

    /// <summary>Cancels <paramref name="gone"/> when the caller closes its end; a caller sends nothing more after its request.</summary>
    private static async Task WatchAsync(Stream pipe, CancellationTokenSource gone)
    {
        var one = new byte[1];
        try
        {
            while (await pipe.ReadAsync(one, gone.Token).ConfigureAwait(false) > 0) { }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        try { await gone.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>One request's answer. Never throws (unless cancelled while listing).</summary>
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
                try
                {
                    var result = await desk.CallAsync(call.GetString()!, args, ct).ConfigureAwait(false);
                    return Text(result.Ok, result.Text);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Text(false, "stopped"); }
                /* the desk turns every error it expects into text; anything else is still an answer, never a dropped line */
                catch (Exception ex) { return Text(false, "VeraXfer couldn't do it: " + ex.Message); }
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

    /// <summary>
    /// Sends one request to the open VeraXfer. Says whether it never got there (not running, or every place taken) or was
    /// sent and not answered: a request that was sent may have been done, so it is never sent again.
    /// </summary>
    public static async Task<PipeReply> SendAsync(string name, JsonObject request, TimeSpan timeout, CancellationToken ct)
    {
        await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, OperatingSystem.IsWindows() ? PipeOptions.Asynchronous : PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(2000, ct).ConfigureAwait(false);
            if (OperatingSystem.IsWindows()) EnsureMine(pipe);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return new PipeReply(Exists(name) ? PipeOutcome.Busy : PipeOutcome.NotRunning);
        }
        try
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"), ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(timeout);
            var line = await ReadLineAsync(pipe, 8 * 1024 * 1024, wait.Token).ConfigureAwait(false);
            return line != null && JsonNode.Parse(line) is JsonObject answer ? new PipeReply(PipeOutcome.Answered, answer) : new PipeReply(PipeOutcome.NoAnswer);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new PipeReply(PipeOutcome.NoAnswer); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new PipeReply(PipeOutcome.NoAnswer); }
    }

    /// <summary>
    /// Nothing is said to a pipe another user made. CurrentUserOnly asks the same, but compares with the owner new things
    /// get, which is the Administrators group in a program run as administrator: from there it refused VeraXfer's own pipe.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void EnsureMine(NamedPipeClientStream pipe)
    {
        using var me = WindowsIdentity.GetCurrent();
        if (pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || owner != me.User)
            throw new UnauthorizedAccessException("That pipe belongs to another user.");
    }

    /// <summary>Whether VeraXfer's pipe is there (it is while VeraXfer runs, even with every place taken).</summary>
    private static bool Exists(string name)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return Directory.EnumerateFiles(@"\\.\pipe\").Any(p => string.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }
}

/// <summary>How a request to the open VeraXfer went.</summary>
public enum PipeOutcome
{
    Answered,
    /// <summary>Nothing listens: VeraXfer isn't running. The request wasn't sent.</summary>
    NotRunning,
    /// <summary>VeraXfer runs, but every place for a call is taken. The request wasn't sent.</summary>
    Busy,
    /// <summary>Sent, but no answer came (in time): it may have been done.</summary>
    NoAnswer,
}

public readonly record struct PipeReply(PipeOutcome Outcome, JsonObject? Answer = null)
{
    /// <summary>The request reached VeraXfer (or may have): it must not be sent again.</summary>
    public bool Sent => Outcome is PipeOutcome.Answered or PipeOutcome.NoAnswer;
}
