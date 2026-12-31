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

    /// <summary>
    /// An answer in XML. No DTDs, and not nested deeper than any real answer is: reading the text of a thousand thousand
    /// tags inside each other would take the whole program down.
    /// </summary>
    public static System.Xml.XmlDocument Xml(string text)
    {
        var how = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null };
        using (var look = System.Xml.XmlReader.Create(new StringReader(text), how))
            while (look.Read())
                if (look.Depth > 64) throw new System.Xml.XmlException("The server's answer is nested too deeply.");
        var doc = new System.Xml.XmlDocument { XmlResolver = null };
        using var reader = System.Xml.XmlReader.Create(new StringReader(text), how);
        doc.Load(reader);
        return doc;
    }

    /// <summary>The SHA-256 of a file as it comes back. <paramref name="read"/> hears how far it is, and ends it by throwing.</summary>
    public static async Task<string> Sha256Async(Stream body, Action<long>? read, CancellationToken ct)
    {
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var b = new byte[81920];
        var at = 0L;
        for (int n; (n = await body.ReadAsync(b, ct).ConfigureAwait(false)) > 0; read?.Invoke(at += n)) sha.AppendData(b, 0, n);
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }
}
