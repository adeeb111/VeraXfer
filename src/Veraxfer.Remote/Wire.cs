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

    /// <summary>Carries bytes both ways until either side is done.</summary>
    public static async Task JoinAsync(Stream a, Stream b, CancellationToken ct)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ways = new[] { a.CopyToAsync(b, 1 << 17, over.Token), b.CopyToAsync(a, 1 << 17, over.Token) };
        await Task.WhenAny(ways).ConfigureAwait(false);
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
