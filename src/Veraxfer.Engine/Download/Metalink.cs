using System.Xml;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.Engine.Download;

/// <summary>One file in a Metalink: its name, size, SHA-256 and the addresses it can come from (best first).</summary>
public sealed record MetalinkFile(string Name, long? Size, string? Sha256, IReadOnlyList<Uri> Urls);

/// <summary>
/// Metalink files (.meta4, RFC 5854, and the older .metalink v3): a list of files, each with its hash
/// and mirrors. Read with DTDs and external entities off, size-capped, http(s) addresses only.
/// </summary>
public static class Metalink
{
    public const long MaxBytes = 5_000_000;
    public const int MaxFiles = 10_000;
    public const int MaxUrlsPerFile = 50;

    public static bool IsMetalink(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".meta4" or ".metalink";

    public static IReadOnlyList<MetalinkFile> Parse(string xml, List<string>? skipped = null)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(xml) > MaxBytes) throw new InvalidDataException("The Metalink is larger than 5 MB.");
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, MaxCharactersInDocument = MaxBytes };
        var doc = new XmlDocument { XmlResolver = null };
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            doc.Load(reader);
        }
        catch (XmlException ex) { throw new InvalidDataException($"Not a valid Metalink ({ex.Message}).", ex); }

        var result = new List<MetalinkFile>();
        /* Namespaces differ between v3 and v4; match on local names. */
        var files = doc.SelectNodes("//*[local-name()='file']");
        if (files == null) return result;
        var number = 0;
        foreach (XmlElement file in files)
        {
            number++;
            if (result.Count >= MaxFiles) throw new InvalidDataException($"The Metalink lists more than {MaxFiles} files.");
            var name = Path.GetFileName(file.GetAttribute("name").Replace('\\', '/').Split('/').LastOrDefault() ?? "");
            long? size = long.TryParse(Child(file, "size")?.InnerText.Trim(), out var n) && n >= 0 ? n : null;

            string? sha = null;
            foreach (XmlElement h in file.SelectNodes(".//*[local-name()='hash']")!.OfType<XmlElement>())
            {
                if (h.ParentNode?.LocalName == "pieces") continue;
                if (h.GetAttribute("type").Replace("-", "").Equals("sha256", StringComparison.OrdinalIgnoreCase)
                    && Sha256Text.TryParse(h.InnerText, out var hex)) sha = hex;
            }

            var urls = file.SelectNodes(".//*[local-name()='url']")!.OfType<XmlElement>()
                .Select(u => (Text: u.InnerText.Trim(), Priority: int.TryParse(u.GetAttribute("priority"), out var p) ? p
                    /* v3 uses "preference" 100 = best; v4 "priority" 1 = best. */
                    : int.TryParse(u.GetAttribute("preference"), out var pref) ? 1000 - pref : 999999))
                .OrderBy(u => u.Priority)
                .Select(u => Uri.TryCreate(u.Text, UriKind.Absolute, out var uri) ? uri : null)
                .Where(u => u != null && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp))
                .Cast<Uri>().Distinct().Take(MaxUrlsPerFile).ToList();

            if (urls.Count == 0) { skipped?.Add($"File {number}: no http or https address"); continue; }
            if (name.Length == 0 || name.Any(char.IsControl)) name = "";
            result.Add(new MetalinkFile(name, size, sha, urls));
        }
        return result;
    }

    private static XmlElement? Child(XmlElement parent, string localName) =>
        parent.ChildNodes.OfType<XmlElement>().FirstOrDefault(e => e.LocalName == localName);
}
