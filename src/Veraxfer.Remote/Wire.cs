using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

namespace Veraxfer.Remote;

/// <summary>Small messages over a WebSocket.</summary>
internal static class Wire
{
    public static Task SayAsync(WebSocket ws, object what, CancellationToken ct) => ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(what), WebSocketMessageType.Text, true, ct);

    /// <summary>One short message, or null when the other side left or says something else.</summary>
    public static async Task<JsonElement?> HearAsync(WebSocket ws, CancellationToken ct)
    {
        var b = new byte[4096];
        var n = 0;
        while (true)
        {
            var m = await ws.ReceiveAsync(b.AsMemory(n), ct).ConfigureAwait(false);
            n += m.Count;
            if (m.MessageType != WebSocketMessageType.Text || (!m.EndOfMessage && n == b.Length)) return null;
            if (!m.EndOfMessage) continue;
            using var d = JsonDocument.Parse(b.AsMemory(0, n));
            return d.RootElement.ValueKind == JsonValueKind.Object ? d.RootElement.Clone() : null;
        }
    }

    public static string Text(JsonElement? o, string k) => o is { } e && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    public static bool Yes(JsonElement? o, string k) => o is { } e && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;

    private static Socket? SocketOf(Stream s) => s switch { SecureLine l => l.Socket, NetworkStream n => n.Socket, _ => null };

    /// <summary>"That was all from me": the other side still gets everything that is on its way, and may go on talking.</summary>
    private static void EndSending(Socket? s)
    {
        try { s?.Shutdown(SocketShutdown.Send); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
    }

    /// <summary>
    /// A proper goodbye. Closing a connection with something still unread makes the system throw away what it was still
    /// sending, so the other side would miss the end. At most two seconds: nobody can hold a place by not leaving.
    /// </summary>
    public static async Task LeaveAsync(Socket s)
    {
        EndSending(s);
        using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var b = new byte[1 << 16];
        try { while (await s.ReceiveAsync(b, soon.Token).ConfigureAwait(false) > 0) { } }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    /// <summary>Carries bytes both ways until both sides are done; one that only listens on gets half a minute.</summary>
    public static async Task JoinAsync(Stream a, Stream b, CancellationToken ct)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ways = new[] { a.CopyToAsync(b, 1 << 17, over.Token), b.CopyToAsync(a, 1 << 17, over.Token) };
        var first = await Task.WhenAny(ways).ConfigureAwait(false);
        if (first.IsCompletedSuccessfully)
        {
            EndSending(SocketOf(first == ways[0] ? b : a));
            await Task.WhenAny(Task.WhenAll(ways), Task.Delay(TimeSpan.FromSeconds(30), ct)).ConfigureAwait(false);
        }
        await over.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(ways).ConfigureAwait(false); } catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <param name="why">Words to show, 120 bytes at most.</param>
    public static async Task CloseAsync(WebSocket ws, string why)
    {
        using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived) await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, why, soon.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
    }
}
