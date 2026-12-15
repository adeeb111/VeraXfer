using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Veraxfer.Engine.Web;

/// <summary>What a website asks of programs that read it: its robots.txt rules, and the sitemaps it names.</summary>
internal sealed class Robots
{
    private readonly List<(Regex Path, int Length, bool Allow)> _rules = new();
    public List<string> Sitemaps { get; } = new();

    public static Robots Parse(string text)
    {
        var r = new Robots();
        var groups = new List<(List<string> Agents, List<(string, bool)> Rules)>();
        var naming = false;
        foreach (var line in text.Split('\n').Take(20_000))
        {
            var l = line.Split('#')[0];
            var colon = l.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0) continue;
            var key = l[..colon].Trim().ToLowerInvariant();
            var value = l[(colon + 1)..].Trim();
            if (key == "sitemap") { if (r.Sitemaps.Count < 20) r.Sitemaps.Add(value); continue; }
            if (key == "user-agent")
            {
                if (!naming) groups.Add((new(), new()));
                naming = true;
                groups[^1].Agents.Add(value.ToLowerInvariant());
                continue;
            }
            if (key is not ("allow" or "disallow")) continue;
            naming = false;
            if (groups.Count > 0 && value.Length is > 0 and < 2000) groups[^1].Rules.Add((value, key == "allow"));
        }
        /* Rules written for VeraXfer win over the ones for everybody. */
        var mine = groups.Where(g => g.Agents.Contains("veraxfer")).ToList();
        foreach (var (path, allow) in (mine.Count > 0 ? mine : groups.Where(g => g.Agents.Contains("*"))).SelectMany(g => g.Rules).Take(5000))
        {
            var end = path.EndsWith('$');
            var pattern = "^" + string.Join(".*", (end ? path[..^1] : path).Split('*').Select(Regex.Escape)) + (end ? "$" : "");
            r._rules.Add((new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.Singleline), path.Length, allow));
        }
        return r;
    }

    /// <summary>The longest rule that fits decides; on a tie, the one that allows.</summary>
    public bool Allows(Uri url)
    {
        var best = -1;
        var allowed = true;
        foreach (var (path, length, allow) in _rules)
            if ((length > best || (length == best && allow)) && path.IsMatch(url.PathAndQuery)) (best, allowed) = (length, allow);
        return allowed;
    }

    /// <summary>The addresses in a sitemap: pages, or further sitemaps. Nothing outside the file is ever read.</summary>
    public static (List<string> Pages, List<string> Maps) ReadSitemap(byte[] b)
    {
        var pages = new List<string>();
        var maps = new List<string>();
        try
        {
            if (b.Length > 2 && b[0] == 0x1f && b[1] == 0x8b)
            {
                using var gz = new System.IO.Compression.GZipStream(new MemoryStream(b), System.IO.Compression.CompressionMode.Decompress);
                using var plain = new MemoryStream();
                var buffer = new byte[1 << 16];
                int n;
                while ((n = gz.Read(buffer)) > 0 && plain.Length < 60 << 20) plain.Write(buffer, 0, n);
                b = plain.ToArray();
            }
            if (b.AsSpan().TrimStart(" \t\r\n"u8) is var s && !s.IsEmpty && s[0] != '<' && s[0] != 0xef)
            {
                pages.AddRange(Encoding.UTF8.GetString(b).Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("http", StringComparison.OrdinalIgnoreCase)).Take(50_000));
                return (pages, maps);
            }
            using var x = XmlReader.Create(new MemoryStream(b), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 60 << 20 });
            var index = false;
            while (x.Read() && pages.Count + maps.Count < 50_000)
            {
                if (x.NodeType != XmlNodeType.Element) continue;
                if (x.LocalName == "sitemap") index = true;
                else if (x.LocalName == "url") index = false;
                else if (x.LocalName == "loc" && x.Prefix.Length == 0 && x.Read() && x.NodeType is XmlNodeType.Text or XmlNodeType.CDATA) (index ? maps : pages).Add(x.Value.Trim());
            }
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or IOException) { }
        return (pages, maps);
    }
}
