using System.Drawing;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Veraxfer.App.Controls;
using Veraxfer.Delivery;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
namespace Veraxfer.App;

/// <summary>Links handed over by the browser connector and by a second VeraXfer start.</summary>
internal sealed partial class MainForm
{
    // ---- browser handoff pipe ----------------------------------------------------------

    /// <summary>Largest hand-off accepted: a URL plus its cookies fits easily.</summary>
    /* Room for the largest message the browser helper sends (every field at its limit, JSON-escaped), so nothing it was
       told "ok" for is dropped here. */
    internal const int MaxHandoffBytes = 256 * 1024;

    /// <summary>
    /// Accepts hand-offs from the browser connector and from a second VeraXfer start. Several
    /// connections can wait at once, so one client that connects and never sends cannot block
    /// the others; each gets 5 seconds and 64 KB.
    /// </summary>
    private async Task PipeServerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(Program.PipeName, PipeDirection.In, Program.PipeInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct);
                var connected = server;
                server = null;
                _ = Task.Run(() => ServeHandoffAsync(connected, ct), ct);
            }
            catch (OperationCanceledException) { server?.Dispose(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                /* All instances busy, or the pipe name was briefly not ours: wait and listen again, never give up for good. */
                server?.Dispose();
                try { await Task.Delay(ex is IOException ? 500 : 5000, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ServeHandoffAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        await using var _ = server;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[MaxHandoffBytes + 1];
        var total = 0;
        try
        {
            while (total < buffer.Length)
            {
                var read = await server.ReadAsync(buffer.AsMemory(total), timeout.Token);
                if (read == 0) break;
                total += read;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (IOException) { return; }
        /* Too big or cut off: ignored, never partly acted on. */
        if (total > MaxHandoffBytes) return;
        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(buffer, 0, total); }
        catch (DecoderFallbackException) { return; }
        HandleHandoff(text);
    }

    /// <summary>Read on the pipe's thread; everything it does happens on the window's thread.</summary>
    private void HandleHandoff(string text)
    {
        var nl = text.IndexOf('\n');
        var kind = nl < 0 ? text.Trim() : text[..nl].Trim();
        var body = nl < 0 ? "" : text[(nl + 1)..];
        switch (kind)
        {
            case "show":
                Ui.Post(this, () => { if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal; Activate(); });
                break;
            case "url":
                Ui.Post(this, () => QueueUrl(body.Trim(), null, null, null));
                break;
            case "links":
                Ui.Post(this, ShowLinksFromClipboard);
                break;
            case "json":
                string? url, referrer, cookie, agent, name;
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var r = doc.RootElement;
                    if (r.ValueKind != JsonValueKind.Object) throw new JsonException("Not a JSON object.");
                    string? S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    (url, referrer, cookie, agent, name) = (S("url"), S("referrer"), S("cookie"), S("userAgent"), S("filename"));
                }
                catch (JsonException ex)
                {
                    /* Never acted on; noted (without its contents, which can hold cookies) so a broken browser helper can be found. */
                    Program.Log(new InvalidDataException("A link from the browser was not readable and was ignored: " + ex.Message));
                    return;
                }
                Ui.Post(this, () => QueueUrl(url ?? "", referrer, cookie, agent, name));
                break;
            default:
                Program.Log(new InvalidDataException("A hand-off of an unknown kind was ignored."));
                break;
        }
    }

}
