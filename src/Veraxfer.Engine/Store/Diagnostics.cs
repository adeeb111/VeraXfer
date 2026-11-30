using System.Text;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Store;

/// <summary>
/// A diagnostic report to send to whoever helps: what happened and when, with anything private taken
/// out. Addresses lose their query (where tokens live), your user folder, private IP addresses,
/// e-mail addresses and long token-like strings are replaced. Passwords are never in the record.
/// </summary>
public static partial class Diagnostics
{
    [GeneratedRegex(@"https?://[^\s""'<>)]+", RegexOptions.IgnoreCase)]
    private static partial Regex Url();

    [GeneratedRegex(@"\b(10\.\d{1,3}\.\d{1,3}\.\d{1,3}|192\.168\.\d{1,3}\.\d{1,3}|172\.(1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}|169\.254\.\d{1,3}\.\d{1,3}|100\.(6[4-9]|[7-9]\d|1[01]\d|12[0-7])\.\d{1,3}\.\d{1,3})\b")]
    private static partial Regex PrivateV4();

    /* Also the short forms with "::" (fe80::1); a time like 10:15:22 has no "::" and fewer than 4 colons, so it stays. */
    [GeneratedRegex(@"(?<![\w:])[0-9a-fA-F]{0,4}(?::[0-9a-fA-F]{0,4}){2,7}(?![\w:])")]
    private static partial Regex V6();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    [GeneratedRegex(@"\b[A-Za-z0-9+/_=-]{40,}\b")]
    private static partial Regex Token();

    /// <summary>The same text with private details replaced. A SHA-256 (64 hex) is kept: it identifies the file, not you.</summary>
    public static string Redact(string text)
    {
        var t = Url().Replace(text, m => Uri.TryCreate(m.Value, UriKind.Absolute, out var u) ? TransferRecord.Redact(u) : "<address>");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 3) t = t.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        t = Email().Replace(t, "<e-mail>");
        t = PrivateV4().Replace(t, "<private IP>");
        t = V6().Replace(t, m => m.Value.Any(Uri.IsHexDigit) && (m.Value.Contains("::", StringComparison.Ordinal) || m.Value.Count(c => c == ':') >= 4) ? "<IPv6>" : m.Value);
        t = Token().Replace(t, m => m.Value.Length == 64 && m.Value.All(Uri.IsHexDigit) ? m.Value : "<token>");
        return t;
    }

    public static string Report(TransferRecord r, string appVersion)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"VeraXfer {appVersion} diagnostic report · {Environment.OSVersion.VersionString}");
        sb.AppendLine("Private details (your folder, private IPs, e-mail addresses, tokens, address queries) are removed.");
        sb.AppendLine();
        void Line(string label, string? value) { if (!string.IsNullOrEmpty(value)) sb.AppendLine($"{label,-14}{Redact(value)}"); }
        Line("File", r.FileName);
        Line("Source", r.Source);
        Line("Result", r.State);
        Line("Error", r.Error);
        Line("Size", r.Received is { } got && got < r.Size ? $"{got:N0} of {r.Size:N0} bytes" : $"{r.Size:N0} bytes");
        Line("Check", r.Verification);
        Line("Proof", r.Proof);
        Line("Transport", r.Transport);
        Line("Doctor", r.Doctor);
        Line("Links", string.Join(", ", r.LinksUsed));
        Line("Started", r.Started.ToString("yyyy-MM-dd HH:mm:ss"));
        Line("Finished", r.Finished.ToString("yyyy-MM-dd HH:mm:ss"));
        foreach (var d in r.Deliveries)
            Line("Delivery", $"{d.Destination}: {d.Outcome} · {d.Protocol} · check {d.Verification} · {d.Attempts} attempt(s)");

        if (r.Speeds is { Count: > 0 } speeds)
        {
            sb.AppendLine();
            sb.AppendLine($"Speed: average {speeds.Average(s => s.Bps) * 8 / 1e6:0.0} Mbps, peak {speeds.Max(s => s.Bps) * 8 / 1e6:0.0} Mbps, " +
                          $"most connections {speeds.Max(s => s.Connections)}, {speeds.Count} samples");
        }
        if (r.Timeline is { Count: > 0 } events)
        {
            sb.AppendLine();
            sb.AppendLine("Timeline");
            foreach (var e in events) sb.AppendLine($"{e.At:HH:mm:ss}  {e.Kind,-8} {Redact(e.Text)}");
        }
        return sb.ToString();
    }
}
