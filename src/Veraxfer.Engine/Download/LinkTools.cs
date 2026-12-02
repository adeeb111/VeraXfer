using System.Globalization;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Download;

/// <summary>
/// The list the "Download all links" bookmark copies: a first line saying what it is, then one link per
/// line. Only http(s) links are kept, each once. It only ever fills a list you tick from.
/// </summary>
public static class LinkList
{
    public const string Marker = "VeraXfer links v1";
    public const int MaxLinks = 5000;

    /// <summary>
    /// The bookmark: copies the page's web links under the marker line, then opens veraxfer://links so
    /// VeraXfer reads them. It reads only the links on the page, nothing else.
    /// </summary>
    public const string Bookmark =
        "javascript:(()=>{const u=[...new Set([...document.links].map(a=>a.href).filter(h=>/^https?:/.test(h)))];" +
        "navigator.clipboard.writeText('" + Marker + "\\n'+u.join('\\n')).then(()=>{location.href='veraxfer://links'}," +
        "()=>alert('VeraXfer: allow clipboard access'))})()";

    public static List<Uri>? Parse(string? text)
    {
        if (text == null) return null;
        var lines = text.Replace("\r", "").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != Marker) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<Uri>();
        foreach (var line in lines.Skip(1))
        {
            var t = line.Trim();
            if (t.Length == 0 || t.Length > 4096) continue;
            if (!Uri.TryCreate(t, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)) continue;
            if (seen.Add(u.AbsoluteUri)) list.Add(u);
            if (list.Count >= MaxLinks) break;
        }
        return list;
    }

    /// <summary>The name a link would save as (its last path part).</summary>
    public static string NameOf(Uri u)
    {
        var last = Uri.UnescapeDataString(u.AbsolutePath.TrimEnd('/'));
        var i = last.LastIndexOf('/');
        return i >= 0 ? last[(i + 1)..] : last;
    }

    /// <summary>
    /// Filter words: "pdf zip" keeps .pdf and .zip files; "*.iso" too; anything else must appear in the link.
    /// Empty keeps everything.
    /// </summary>
    public static bool Matches(Uri u, string filter)
    {
        var words = filter.Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return true;
        var ext = Path.GetExtension(NameOf(u)).TrimStart('.');
        foreach (var w in words)
        {
            var word = w.StartsWith("*.", StringComparison.Ordinal) ? w[2..] : w.TrimStart('.');
            if (ext.Length > 0 && ext.Equals(word, StringComparison.OrdinalIgnoreCase)) return true;
            if (u.AbsoluteUri.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Only links that look like files (a name with an extension), for the "files only" switch.</summary>
    public static bool LooksLikeFile(Uri u)
    {
        var ext = Path.GetExtension(NameOf(u));
        return ext.Length is > 1 and <= 8 && !ext.Equals(".html", StringComparison.OrdinalIgnoreCase)
               && !ext.Equals(".htm", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".php", StringComparison.OrdinalIgnoreCase)
               && !ext.Equals(".aspx", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Number ranges in a link: https://x/report_[001-120].pdf is 120 links, keeping the zeros; letters work
/// too ([a-f]). Several ranges multiply. Capped so a typo can't make millions.
/// </summary>
public static partial class UrlPattern
{
    public const int MaxLinks = 10_000;

    /// <summary>The links, or null when there is no range. Throws when the ranges would make too many.</summary>
    public static List<string>? Expand(string pattern)
    {
        var matches = Range().Matches(pattern);
        if (matches.Count == 0) return null;
        var parts = new List<List<string>>();
        long total = 1;
        foreach (Match m in matches)
        {
            var values = Values(m.Groups[1].Value, m.Groups[2].Value);
            total *= values.Count;
            if (total > MaxLinks) throw new ArgumentException($"That makes more than {MaxLinks:N0} links.");
            parts.Add(values);
        }
        var results = new List<string> { "" };
        var at = 0;
        for (var i = 0; i < matches.Count; i++)
        {
            var literal = pattern[at..matches[i].Index];
            results = results.SelectMany(r => parts[i].Select(v => r + literal + v)).ToList();
            at = matches[i].Index + matches[i].Length;
        }
        var tail = pattern[at..];
        return results.Select(r => r + tail).ToList();
    }

    private static List<string> Values(string from, string to)
    {
        if (int.TryParse(from, NumberStyles.None, CultureInfo.InvariantCulture, out var a) && int.TryParse(to, NumberStyles.None, CultureInfo.InvariantCulture, out var b))
        {
            if (b < a) (a, b) = (b, a);
            if ((long)b - a + 1 > MaxLinks) throw new ArgumentException($"That makes more than {MaxLinks:N0} links.");
            /* "001" keeps three digits; "1" doesn't pad. */
            var width = from.Length > 1 && from[0] == '0' ? from.Length : 0;
            return Enumerable.Range(a, b - a + 1).Select(n => n.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0')).ToList();
        }
        if (from.Length == 1 && to.Length == 1 && char.IsAsciiLetter(from[0]) && char.IsAsciiLetter(to[0]) && char.IsLower(from[0]) == char.IsLower(to[0]))
        {
            var (x, y) = from[0] <= to[0] ? (from[0], to[0]) : (to[0], from[0]);
            return Enumerable.Range(x, y - x + 1).Select(c => ((char)c).ToString()).ToList();
        }
        throw new ArgumentException($"[{from}-{to}] isn't a range of numbers or letters.");
    }

    [GeneratedRegex(@"\[([0-9]+|[A-Za-z])-([0-9]+|[A-Za-z])\]")]
    private static partial Regex Range();
}
