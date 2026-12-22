using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Veraxfer.Engine.Store;

/// <summary>The result of checking a receipt. <see cref="Valid"/> is false for any doubt.</summary>
public sealed record ReceiptCheck(bool Valid, string Message, string? KeyId = null, string? FileName = null, string? Sha256 = null);

/// <summary>
/// Signed receipts. A receipt is the History record as JSON plus an ECDSA P-256 signature (ES256)
/// over it, made with a key kept on this PC. Anyone with the receipt can check that nothing in it
/// changed since it was signed; comparing the key ID with the sender's shared key shows who signed it.
///
/// What is signed is the receipt object written compactly (property order kept, no spaces), so a
/// file whose spacing or line endings changed still checks, while any changed value does not.
/// </summary>
public static class Receipts
{
    public const string Algorithm = "ES256";
    public const string PublicKeyPrefix = "vxpub1:";
    /// <summary>A receipt is small; anything larger is refused before parsing.</summary>
    public const int MaxBytes = 1_000_000;
    /// <summary>PBKDF2 rounds for an exported key file (the same strength as the master password).</summary>
    public const int ExportIterations = 600_000;

    public static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>The public key as one line to share: <c>vxpub1:</c> + base64 of the SubjectPublicKeyInfo.</summary>
    public static string PublicKeyText(ECDsa key) => PublicKeyPrefix + Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    /// <summary>Short ID to read out or compare by eye: the first 80 bits of the key's SHA-256, as 5 groups of 4.</summary>
    public static string KeyId(ECDsa key) => KeyId(key.ExportSubjectPublicKeyInfo());

    private static string KeyId(byte[] spki)
    {
        var hex = Convert.ToHexString(SHA256.HashData(spki))[..20];
        return string.Join("-", Enumerable.Range(0, 5).Select(i => hex.Substring(i * 4, 4)));
    }

    /// <summary>The signed receipt for one History record, as indented JSON.</summary>
    public static string Sign(TransferRecord record, ECDsa key) => SignPayload(HistoryStore.Receipt(record), key);

    /// <summary>Any JSON object (a deployment report, say) signed the same way as a receipt, so verify-receipt checks it too.</summary>
    public static string SignPayload(string payloadJson, ECDsa key)
    {
        using var payload = JsonDocument.Parse(payloadJson);
        if (payload.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("Only a JSON object can be signed.");
        var signature = key.SignData(Canonical(payload.RootElement), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WritePropertyName("receipt");
            payload.RootElement.WriteTo(w);
            w.WriteStartObject("signature");
            w.WriteString("algorithm", Algorithm);
            w.WriteString("keyId", KeyId(key));
            w.WriteString("publicKey", PublicKeyText(key));
            w.WriteString("value", Convert.ToBase64String(signature));
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>
    /// Checks a receipt. With <paramref name="trusted"/> (a shared public key or a key ID) the
    /// receipt must also be signed by that key; without it, a good signature is reported with the
    /// key ID so the reader can compare it.
    /// </summary>
    public static ReceiptCheck Verify(string json, string? trusted = null)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes) return new(false, "This file is too large to be a receipt.");
        /* A readable (HTML) passport carries the signed receipt inside it. */
        if (Embedded(json) is not { } inner) return VerifyData(json, trusted);
        if (inner.Length == 0) return new(false, "This page carries more than one receipt, so it can't be checked.");
        var check = VerifyData(inner, trusted);
        if (!check.Valid) return check;
        /* The signature covers the data inside the page, not the table people read. A File Passport is rebuilt from
           that data and must match the page exactly; any other page is reported as its data only. */
        if (inner.Contains("\"Kind\": \"Deployment\"", StringComparison.Ordinal) || inner.Contains("\"Kind\":\"Deployment\"", StringComparison.Ordinal))
            return check with { Message = check.Message + " Only the signed data is checked: trust the file, hash and devices veraxfer shows, not the page around them." };
        if (inner.Contains("\"Kind\": \"Flow\"", StringComparison.Ordinal) || inner.Contains("\"Kind\":\"Flow\"", StringComparison.Ordinal))
            return check with { Message = check.Message + " Only the signed data is checked: trust what veraxfer shows, not the page around it." };
        string rebuilt;
        try { rebuilt = PassportHtml(inner); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { rebuilt = ""; }
        return rebuilt.Trim() == json.Trim()
            ? check
            : new(false, "The page was changed after signing: what it shows may not be what was signed. The signed data inside is intact.", check.KeyId, check.FileName, check.Sha256);
    }

    private static ReceiptCheck VerifyData(string json, string? trusted)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 }); }
        catch (JsonException) { return new(false, "This is not a receipt: the file is not valid JSON."); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("receipt", out var receipt) || receipt.ValueKind != JsonValueKind.Object)
                return new(false, "This is not a signed receipt.");
            var fileName = Text(receipt, "FileName");
            var sha = Text(receipt, "Sha256");
            if (!root.TryGetProperty("signature", out var sig) || sig.ValueKind != JsonValueKind.Object)
                return new(false, "This receipt is not signed.", null, fileName, sha);
            if (Text(sig, "algorithm") != Algorithm)
                return new(false, $"Unknown signature type '{Text(sig, "algorithm")}'.", null, fileName, sha);

            if (!TryReadPublicKey(Text(sig, "publicKey"), out var spki))
                return new(false, "The receipt's public key is not readable.", null, fileName, sha);
            byte[] value;
            try { value = Convert.FromBase64String(Text(sig, "value") ?? ""); }
            catch (FormatException) { return new(false, "The signature is not readable.", null, fileName, sha); }

            using var key = ECDsa.Create();
            try
            {
                key.ImportSubjectPublicKeyInfo(spki, out _);
                if (key.KeySize != 256) return new(false, "The receipt's key is not a P-256 key.", null, fileName, sha);
            }
            catch (CryptographicException) { return new(false, "The receipt's public key is not readable.", null, fileName, sha); }

            var id = KeyId(spki);
            if (!key.VerifyData(Canonical(receipt), value, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                return new(false, "Changed after signing: the signature does not match the receipt.", id, fileName, sha);

            if (trusted == null)
                return new(true, $"Signature is good. Signed by key {id}: compare it with the sender's key.", id, fileName, sha);
            if (!Matches(trusted, spki, id))
                return new(false, $"Signed, but by a different key ({id}).", id, fileName, sha);
            return new(true, $"Signature is good and the key ({id}) is the one you gave.", id, fileName, sha);
        }
    }

    private const string EmbedStart = "<script type=\"application/json\" id=\"vx-receipt\">";

    private static string? Embedded(string text)
    {
        var start = text.IndexOf(EmbedStart, StringComparison.Ordinal);
        if (start < 0) return null;
        /* Exactly one: a page carrying a second receipt could show one and be checked against the other. */
        if (text.IndexOf(EmbedStart, start + EmbedStart.Length, StringComparison.Ordinal) >= 0) return "";
        start += EmbedStart.Length;
        var end = text.IndexOf("</script>", start, StringComparison.Ordinal);
        return end < 0 ? null : text[start..end];
    }

    /// <summary>
    /// The File Passport: the signed receipt as a page anyone can read, with the signed JSON inside
    /// it, so the same file can still be checked with veraxfer verify-receipt.
    /// </summary>
    public static string PassportHtml(string signedJson)
    {
        using var doc = JsonDocument.Parse(signedJson);
        var r = doc.RootElement.GetProperty("receipt");
        var sig = doc.RootElement.GetProperty("signature");
        string E(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
        string V(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
            _ => "",
        } : "";
        string Size(string raw) => long.TryParse(raw, out var b)
            ? b >= 1_000_000_000 ? $"{b / 1e9:0.00} GB" : b >= 1_000_000 ? $"{b / 1e6:0.0} MB" : $"{b:N0} bytes" : raw;
        string Duration(string raw) => int.TryParse(raw, out var sec) ? (sec >= 60 ? $"{sec / 60}m {sec % 60}s" : $"{sec}s") : raw;
        var outcome = V(r, "outcome");
        var ok = outcome is "Completed";
        var rows = new List<(string, string)>
        {
            ("File", V(r, "FileName")),
            ("Size", Size(V(r, "Size"))),
            ("Transport", V(r, "Transport")),
            ("SHA-256", V(r, "Sha256")),
            ("Check", V(r, "Verification")),
            ("What it proves", V(r, "Proof")),
            ("Recipe", V(r, "Recipe")),
            ("Duration", Duration(V(r, "durationSeconds"))),
            ("Finished", V(r, "finished").Replace('T', ' ')),
        };
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.Append("<title>File Passport · ").Append(E(V(r, "FileName"))).Append("</title><style>");
        sb.Append("body{font:15px/1.5 'Segoe UI',system-ui,sans-serif;color:#0f172a;background:#f8fafc;margin:0;padding:32px}");
        sb.Append(".card{max-width:760px;margin:auto;background:#fff;border:1px solid #e2e8f0;border-radius:14px;padding:28px 32px}");
        sb.Append("h1{font-size:22px;margin:0 0 4px}.state{display:inline-block;font-size:13px;padding:2px 10px;border-radius:99px;margin-bottom:18px}");
        sb.Append(".ok{background:#dcfce7;color:#166534}.bad{background:#fee2e2;color:#991b1b}");
        sb.Append("table{border-collapse:collapse;width:100%}td{padding:7px 0;border-top:1px solid #f1f5f9;vertical-align:top}td:first-child{color:#64748b;width:150px}");
        sb.Append("code{font:13px ui-monospace,Consolas,monospace;word-break:break-all}h2{font-size:15px;margin:24px 0 6px}.muted{color:#64748b;font-size:13px}");
        sb.Append("</style></head><body><div class=\"card\"><h1>File Passport</h1>");
        sb.Append("<span class=\"state ").Append(ok ? "ok" : "bad").Append("\">").Append(E(outcome)).Append("</span><table>");
        foreach (var (label, value) in rows.Where(x => x.Item2.Length > 0))
            sb.Append("<tr><td>").Append(E(label)).Append("</td><td>").Append(label == "SHA-256" ? "<code>" + E(value) + "</code>" : E(value)).Append("</td></tr>");
        sb.Append("</table>");
        if (r.TryGetProperty("deliveries", out var deliveries) && deliveries.ValueKind == JsonValueKind.Array && deliveries.GetArrayLength() > 0)
        {
            sb.Append("<h2>Delivered to</h2><table>");
            foreach (var d in deliveries.EnumerateArray())
            {
                var detail = $"{V(d, "Outcome")} · {V(d, "Protocol")} · check: {V(d, "Verification")}";
                if (V(d, "Attempts") is { Length: > 0 } a && a != "1" && a != "0") detail += $" · {a} attempts";
                sb.Append("<tr><td>").Append(E(V(d, "Destination"))).Append("</td><td>").Append(E(detail))
                  .Append("<br><code>").Append(E(V(d, "RemotePath"))).Append("</code>");
                if (V(d, "HostKey") is { Length: > 0 } hk) sb.Append("<br><span class=\"muted\">Server key ").Append(E(hk)).Append("</span>");
                sb.Append("</td></tr>");
            }
            sb.Append("</table>");
        }
        sb.Append("<h2>Signature</h2><p class=\"muted\">Signed by key <code>").Append(E(V(sig, "keyId")))
          .Append("</code>. Check this file with <code>veraxfer verify-receipt</code>; compare the key ID with the sender's.</p>");
        sb.Append("</div>").Append(EmbedStart)
          .Append(signedJson.Replace("</", "<\\/", StringComparison.Ordinal))
          .Append("</script></body></html>");
        return sb.ToString();
    }

    /// <summary>A key file for another PC: the private key, encrypted with a password (PKCS#8, AES-256, PBKDF2-SHA256).</summary>
    public static string Export(ECDsa key, string password) =>
        key.ExportEncryptedPkcs8PrivateKeyPem(password,
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, ExportIterations));

    /// <summary>Reads a key file made by <see cref="Export"/>. Throws CryptographicException for a wrong password or a bad file.</summary>
    public static ECDsa Import(string pem, string password)
    {
        if (pem.Length > 64_000) throw new CryptographicException("This is not a VeraXfer key file.");
        var key = ECDsa.Create();
        try
        {
            key.ImportFromEncryptedPem(pem, password);
            if (key.KeySize != 256) throw new CryptographicException("This is not a P-256 key.");
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private static bool TryReadPublicKey(string? text, out byte[] spki)
    {
        spki = Array.Empty<byte>();
        var t = text?.Trim() ?? "";
        if (t.StartsWith(PublicKeyPrefix, StringComparison.Ordinal)) t = t[PublicKeyPrefix.Length..];
        if (t.Length == 0 || t.Length > 4000) return false;
        try { spki = Convert.FromBase64String(t); return true; }
        catch (FormatException) { return false; }
    }

    /// <summary>A shared public key (vxpub1:...) or a key ID, spaces, dashes and case ignored.</summary>
    private static bool Matches(string trusted, byte[] spki, string id)
    {
        var t = trusted.Trim();
        if (t.StartsWith(PublicKeyPrefix, StringComparison.Ordinal))
            return TryReadPublicKey(t, out var given) && CryptographicOperations.FixedTimeEquals(given, spki);
        static string Plain(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        var p = Plain(t);
        return p.Length >= 16 && Plain(id).StartsWith(p, StringComparison.Ordinal);
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static byte[] Canonical(JsonElement e)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) e.WriteTo(w);
        return ms.ToArray();
    }
}
