namespace Veraxfer.Delivery;

/// <summary>Answers from a server, read only up to a size: a server that never stops talking can't fill this PC's memory.</summary>
internal static class Capped
{
    /// <summary>A short reply, such as one that starts an upload.</summary>
    public const int Small = 1 << 20;
    /// <summary>A folder listing.</summary>
    public const int Listing = 20_000_000;

    /// <summary>The body as UTF-8 text. Longer than <paramref name="most"/> bytes is refused, not cut.</summary>
    public static async Task<string> TextAsync(HttpContent content, int most, CancellationToken ct)
    {
        if (content.Headers.ContentLength > most) throw new InvalidDataException("The server's answer is too large.");
        await using var s = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var b = new byte[81920];
        while (await s.ReadAsync(b, ct).ConfigureAwait(false) is var n and > 0)
        {
            if (ms.Length + n > most) throw new InvalidDataException("The server's answer is too large.");
            ms.Write(b, 0, n);
        }
        var all = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        /* A byte order mark is not part of the text. */
        return System.Text.Encoding.UTF8.GetString(all.StartsWith("\uFEFF"u8) ? all[3..] : all);
    }
}
