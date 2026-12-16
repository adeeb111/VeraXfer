using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Veraxfer.Engine.Web;

internal enum RefUse { Page, Asset, Address }

/// <summary>One address written in a page or style sheet: where it stands in its text, and what it leads to.</summary>
internal sealed record WebRef(int At, int Length, string Text, Uri Url, RefUse Use, WebKind Kind);

/// <summary>
/// Finds the addresses in a page and can write new ones in their place. Everything else in the page stays exactly as the
/// website sent it, so nothing is lost or tidied on the way to the editor.
/// </summary>
internal sealed partial class WebPage
{
    /// <summary>One attribute (or the inside of a style element) and the addresses in its decoded value.</summary>
    private sealed record Slot(int At, int Length, string Value, List<WebRef> Refs, bool Attribute, (int At, int Length)? Vouch);

    private readonly string _html;
    private readonly Uri _page;
    private Uri _base;
    private bool _hasBase;
    /// <summary>Inside noscript: "please turn on JavaScript" is not the page's text.</summary>
    private bool _quiet;
    private static readonly System.Buffers.SearchValues<char> NameEnds = System.Buffers.SearchValues.Create("= \t\r\n\f");
    private readonly List<Slot> _slots = new();
    private readonly List<(int At, int Length, string Text)> _edits = new();

    public string Title { get; private set; } = "";
    public bool HasScripts { get; private set; }
    /// <summary>Letters a visitor would see without scripts: next to none means the page builds itself with them.</summary>
    public int TextLength { get; private set; }
    public IEnumerable<WebRef> Refs => _slots.SelectMany(s => s.Refs);

    public WebPage(string html, Uri page)
    {
        _html = html;
        _page = _base = page;
        Read();
    }

    // ---- reading -------------------------------------------------------------------------------

    private readonly record struct Attr(string Name, int At, int End, int ValueAt, int ValueEnd, string Value);

    private void Read()
    {
        var i = 0;
        var n = _html.Length;
        var title = false;
        int metaCharset = -1, metaEnd = 0, afterHead = -1, afterDoctype = 0;
        while (i < n)
        {
            var lt = _html.IndexOf('<', i);
            if (lt < 0) { CountText(i, n); break; }
            CountText(i, lt);
            if (lt + 1 >= n) break;
            if (string.CompareOrdinal(_html, lt, "<!--", 0, 4) == 0)
            {
                var close = string.CompareOrdinal(_html, lt + 4, ">", 0, 1) == 0 ? lt + 4 : _html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                i = close < 0 ? n : _html[close] == '>' ? close + 1 : close + 3;
                continue;
            }
            var c = _html[lt + 1];
            if (c is '!' or '?')
            {
                var close = _html.IndexOf('>', lt);
                i = close < 0 ? n : close + 1;
                if (_html.AsSpan(lt).StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase)) afterDoctype = i;
                continue;
            }
            var ends = c == '/';
            var at = ends ? lt + 2 : lt + 1;
            if (at >= n || !char.IsAsciiLetter(_html[at])) { i = lt + 1; continue; }
            var name = ReadName(ref at);
            var attrs = ReadAttributes(ref at);
            i = at;
            if (name == "noscript") _quiet = !ends;
            if (ends) continue;
            if (name == "head" && afterHead < 0) afterHead = at;
            if (name == "meta")
            {
                foreach (var a in attrs)
                {
                    if (a.Name == "charset" && metaCharset < 0) (metaCharset, metaEnd) = (a.ValueAt, a.ValueEnd);
                    if (a.Name == "content" && metaCharset < 0 && a.Value.IndexOf("charset=", StringComparison.OrdinalIgnoreCase) is var q and >= 0
                        && attrs.Any(x => x.Name == "http-equiv" && x.Value.Equals("content-type", StringComparison.OrdinalIgnoreCase)) && a.Value.Length == a.ValueEnd - a.ValueAt)
                        (metaCharset, metaEnd) = (a.ValueAt + q + 8, a.ValueEnd);
                }
            }
            Tag(name, attrs, lt + 1 + name.Length);

            if (name is "script" or "style" or "title" or "textarea" or "xmp" or "iframe" or "noembed" or "noframes")
            {
                var close = EndOf(name, at);
                if (name == "style") Add(at, close - at, _html[at..close], CssRefs(_html[at..close], Resolve), false);
                if (name == "title" && !title) { title = true; Title = Squeeze(WebUtility.HtmlDecode(_html[at..close])); }
                i = close;
            }
        }
        /* The website's own answer said which letters it uses; a file on its own has to say so itself. */
        if (metaCharset >= 0 && !_html.AsSpan(metaCharset, metaEnd - metaCharset).Trim().Equals("utf-8", StringComparison.OrdinalIgnoreCase)) _edits.Add((metaCharset, metaEnd - metaCharset, "utf-8"));
        else if (metaCharset < 0) _edits.Add((afterHead >= 0 ? afterHead : afterDoctype, 0, "<meta charset=\"utf-8\">"));
    }

    private void CountText(int from, int to)
    {
        if (_quiet) return;
        for (var k = from; k < to; k++) if (char.IsLetterOrDigit(_html[k])) TextLength++;
    }

    private static string Squeeze(string s)
    {
        s = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return s.Length <= 300 ? s : s[..(char.IsHighSurrogate(s[298]) ? 298 : 299)] + "…";
    }

    private static bool Space(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';

    private string ReadName(ref int at)
    {
        var from = at;
        while (at < _html.Length && !Space(_html[at]) && _html[at] is not ('/' or '>')) at++;
        return _html[from..at].ToLowerInvariant();
    }

    /// <summary>Attributes up to the end of the tag, read the way browsers do.</summary>
    private List<Attr> ReadAttributes(ref int at)
    {
        var list = new List<Attr>();
        var n = _html.Length;
        while (at < n)
        {
            while (at < n && (Space(_html[at]) || _html[at] == '/')) at++;
            if (at >= n) break;
            if (_html[at] == '>') { at++; break; }
            var from = at;
            at++;
            while (at < n && !Space(_html[at]) && _html[at] is not ('/' or '>' or '=')) at++;
            var name = _html[from..at].ToLowerInvariant();
            var after = at;
            while (after < n && Space(_html[after])) after++;
            int v = at, end = at;
            if (after < n && _html[after] == '=')
            {
                at = after + 1;
                while (at < n && Space(_html[at])) at++;
                if (at < n && _html[at] is '"' or '\'')
                {
                    var quote = _html[at];
                    v = at + 1;
                    end = _html.IndexOf(quote, v);
                    if (end < 0) end = n;
                    at = Math.Min(n, end + 1);
                }
                else
                {
                    v = at;
                    while (at < n && !Space(_html[at]) && _html[at] != '>') at++;
                    end = at;
                }
            }
            /* (no real tag has hundreds; one made to has no need of them all) */
            if (list.Count < 300 && !list.Any(a => a.Name == name)) list.Add(new Attr(name, from, at, v, end, WebUtility.HtmlDecode(_html[v..end])));
        }
        return list;
    }

    private int EndOf(string name, int from)
    {
        for (var i = from; (i = _html.IndexOf("</", i, StringComparison.Ordinal)) >= 0; i += 2)
        {
            var after = i + 2 + name.Length;
            if (after <= _html.Length && _html.AsSpan(i + 2, name.Length).Equals(name, StringComparison.OrdinalIgnoreCase)
                && (after == _html.Length || Space(_html[after]) || _html[after] is '/' or '>')) return i;
        }
        return _html.Length;
    }

    private Uri? Resolve(string text) => Resolve(_base, text);

    internal static Uri? Resolve(Uri from, string text)
    {
        text = text.Trim().Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal).Replace("\t", "", StringComparison.Ordinal);
        if (text.Length is 0 or > 8000) return null;
        /* Anything with a scheme of its own other than http(s) (mailto:, data:, javascript:…) is not fetched. */
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0 && text.AsSpan(0, colon).IndexOfAny("/?#") < 0 && char.IsAsciiLetter(text[0]) && text[..colon].ToLowerInvariant() is not ("http" or "https")) return null;
        return Uri.TryCreate(from, text, out var u) && u.Scheme is "http" or "https" && u.Host.Length > 0 && u.UserInfo.Length == 0 ? u : null;
    }

    private void Add(int at, int length, string value, List<WebRef> refs, bool attribute, (int, int)? vouch = null)
    {
        if (refs.Count > 0) _slots.Add(new Slot(at, length, value, refs, attribute, vouch));
    }

    private void Tag(string name, List<Attr> attrs, int afterName)
    {
        Attr? Get(string key) { foreach (var a in attrs) if (a.Name == key) return a; return null; }

        void One(string key, RefUse use, WebKind kind, (int, int)? vouch = null)
        {
            if (Get(key) is not { } a) return;
            /* A place on the same page stays as it is written, unless <base> moves where it starts from. */
            if (a.Value.TrimStart().StartsWith('#') && !_hasBase) return;
            if (Resolve(a.Value) is { } u) Add(a.At, a.End - a.At, a.Value, new() { new WebRef(0, a.Value.Length, a.Value, u, use, kind) }, true, vouch);
        }
        void Set(string key)
        {
            if (Get(key) is { } a) Add(a.At, a.End - a.At, a.Value, SrcSet(a.Value), true);
        }

        switch (name)
        {
            case "base":
                if (Get("href") is { } b && !_hasBase)
                {
                    _hasBase = true;
                    if (Resolve(_page, b.Value) is { } to) _base = to;
                    /* Every address is written from its own page now, so nothing may move them again. */
                    _edits.Add((b.At, b.End - b.At, ""));
                }
                return;
            case "a" or "area":
                One("href", RefUse.Page, WebKind.Page);
                return;
            case "iframe" or "frame":
                One("src", RefUse.Page, WebKind.Page);
                return;
            case "form":
                One("action", RefUse.Address, WebKind.Page);
                return;
            case "link":
            {
                var rel = (Get("rel")?.Value ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                (int, int)? vouch = Get("integrity") is { } v ? (v.At, v.End - v.At) : null;
                if (rel.Contains("stylesheet")) One("href", RefUse.Asset, WebKind.Style, vouch);
                else if (rel.Contains("modulepreload")) One("href", RefUse.Asset, WebKind.Style);
                else if (rel.Any(r => r is "icon" or "apple-touch-icon" or "apple-touch-icon-precomposed" or "mask-icon")) One("href", RefUse.Asset, WebKind.Image);
                else if (rel.Contains("preload"))
                    One("href", RefUse.Asset, (Get("as")?.Value ?? "").ToLowerInvariant() switch { "font" => WebKind.Font, "image" => WebKind.Image, "video" => WebKind.Video, "audio" => WebKind.Audio, _ => WebKind.Style });
                else One("href", RefUse.Address, WebKind.Other);
                return;
            }
            case "script":
                HasScripts = true;
                One("src", RefUse.Asset, WebKind.Style);
                return;
            case "img":
                One("src", RefUse.Asset, WebKind.Image);
                Set("srcset");
                One("data-src", RefUse.Asset, WebKind.Image);
                Set("data-srcset");
                /* A picture its script would put in later is put in now: scripts are off when the file is looked at. */
                if (Get("data-src") is { } late && Resolve(late.Value) is { } lazy && (Get("src") is not { } src || src.Value.Trim().Length == 0 || src.Value.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase)))
                {
                    var had = Get("src");
                    Add(had?.At ?? afterName, had is { } h ? h.End - h.At : 0, late.Value, new() { new WebRef(0, late.Value.Length, late.Value, lazy, RefUse.Asset, WebKind.Image) }, true);
                }
                break;
            case "source":
                One("src", RefUse.Asset, ByName(Get("src")?.Value, WebKind.Video));
                Set("srcset");
                Set("data-srcset");
                break;
            case "video":
                One("src", RefUse.Asset, WebKind.Video);
                One("poster", RefUse.Asset, WebKind.Image);
                break;
            case "audio":
                One("src", RefUse.Asset, WebKind.Audio);
                break;
            case "track":
                One("src", RefUse.Asset, WebKind.Video);
                break;
            case "input":
                One("src", RefUse.Asset, WebKind.Image);
                break;
            case "embed":
                One("src", RefUse.Asset, ByName(Get("src")?.Value, WebKind.Document));
                break;
            case "object":
                One("data", RefUse.Asset, ByName(Get("data")?.Value, WebKind.Document));
                break;
            case "image" or "use" or "feimage":
                One("href", RefUse.Asset, WebKind.Image);
                One("xlink:href", RefUse.Asset, WebKind.Image);
                break;
            case "body" or "table" or "td" or "th" or "tr":
                One("background", RefUse.Asset, WebKind.Image);
                break;
            case "meta" when (Get("http-equiv")?.Value ?? "").Trim().Equals("refresh", StringComparison.OrdinalIgnoreCase) && Get("content") is { } content:
            {
                var m = Refresh().Match(content.Value);
                if (m.Success && Resolve(m.Groups[1].Value) is { } to)
                    Add(content.At, content.End - content.At, content.Value, new() { new WebRef(m.Groups[1].Index, m.Groups[1].Length, m.Groups[1].Value, to, RefUse.Page, WebKind.Page) }, true);
                break;
            }
        }
        if (Get("style") is { } st) Add(st.At, st.End - st.At, st.Value, CssRefs(st.Value, Resolve), true);
    }

    private static WebKind ByName(string? address, WebKind otherwise) =>
        address != null && WebTypes.FromName(address.Split('?', '#')[0]) is { } t ? WebTypes.KindOf(t) : otherwise;

    [GeneratedRegex(@"^\s*[0-9.]+\s*[;,]\s*url\s*=\s*['""]?([^'""]+?)['""]?\s*$", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex Refresh();

    private List<WebRef> SrcSet(string value)
    {
        var refs = new List<WebRef>();
        var i = 0;
        while (i < value.Length)
        {
            while (i < value.Length && (Space(value[i]) || value[i] == ',')) i++;
            var from = i;
            while (i < value.Length && !Space(value[i])) i++;
            var end = i;
            while (end > from && value[end - 1] == ',') end--;
            if (end > from && Resolve(value[from..end]) is { } u) refs.Add(new WebRef(from, end - from, value[from..end], u, RefUse.Asset, WebKind.Image));
            if (end < i) continue;
            var deep = 0;
            while (i < value.Length && (deep > 0 || value[i] != ',')) { if (value[i] == '(') deep++; else if (value[i] == ')') deep--; i++; }
        }
        return refs;
    }

    // ---- style sheets --------------------------------------------------------------------------

    /* Comments and plain strings are matched first, so an address inside one is never taken for a real one. */
    [GeneratedRegex(@"/\*(?:[^*]|\*+[^*/])*\*+/|@import\s+""([^""\n]*)""|@import\s+'([^'\n]*)'|url\(\s*""((?:[^""\\\n]|\\.)*)""\s*\)|url\(\s*'((?:[^'\\\n]|\\.)*)'\s*\)|url\(\s*((?:[^'""()\s\\]|\\.)+)\s*\)|""(?:[^""\\\n]|\\.)*""|'(?:[^'\\\n]|\\.)*'",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex CssParts();
    [GeneratedRegex(@"\\(?:([0-9a-f]{1,6})\s?|(.))", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex CssEscape();

    internal static List<WebRef> CssRefs(string css, Func<string, Uri?> resolve)
    {
        var refs = new List<WebRef>();
        if (!css.Contains("url(", StringComparison.OrdinalIgnoreCase) && !css.Contains("@import", StringComparison.OrdinalIgnoreCase)) return refs;
        foreach (Match m in CssParts().Matches(css))
        {
            for (var g = 1; g <= 5; g++)
            {
                var v = m.Groups[g];
                if (!v.Success || v.Length == 0) continue;
                var text = v.Value.Contains('\\', StringComparison.Ordinal)
                    ? CssEscape().Replace(v.Value, e => e.Groups[2].Success ? e.Groups[2].Value
                        : Rune.TryCreate(Convert.ToInt32(e.Groups[1].Value, 16), out var r) ? r.ToString() : "")
                    : v.Value;
                if (text.StartsWith('#') || resolve(text) is not { } u) continue;
                var before = css.AsSpan(Math.Max(0, m.Index - 60), m.Index - Math.Max(0, m.Index - 60));
                var rule = before[(before.LastIndexOfAny(";{}") + 1)..].Trim();
                if (rule.StartsWith("@namespace", StringComparison.OrdinalIgnoreCase)) continue;
                var sheet = g <= 2 || rule.StartsWith("@import", StringComparison.OrdinalIgnoreCase);
                refs.Add(new WebRef(v.Index, v.Length, text, u, RefUse.Asset, sheet ? WebKind.Style : ByName(text, WebKind.Image)));
            }
        }
        return refs;
    }

    // ---- writing -------------------------------------------------------------------------------

    /// <summary>The page with each address replaced by what <paramref name="to"/> gives (null leaves it as it is written).</summary>
    public string Write(Func<WebRef, string?> to, Func<WebRef, bool> contentChanged)
    {
        var edits = new List<(int At, int Length, string Text)>(_edits);
        foreach (var s in _slots)
        {
            var value = Splice(s.Value, s.Refs, to);
            if (s.Vouch is { } v && contentChanged(s.Refs[0])) edits.Add((v.At, v.Length, ""));
            if (!s.Attribute) { if (value != s.Value) edits.Add((s.At, s.Length, value)); continue; }
            if (s.Length == 0) { edits.Add((s.At, 0, $" src=\"{Escape(value)}\"")); continue; }
            if (value == s.Value && !Late(s)) continue;
            var name = _html[s.At..(s.At + s.Length)];
            name = name[..name.AsSpan().IndexOfAny(NameEnds)];
            edits.Add((s.At, s.Length, $"{name}=\"{Escape(value)}\""));
        }
        var b = new StringBuilder(_html.Length + 1024);
        var at = 0;
        /* Two edits can meet on one place (a picture's empty src and its later one): the last one counts. */
        foreach (var e in edits.Select((e, i) => (e, i)).OrderBy(x => x.e.At).ThenBy(x => x.i).GroupBy(x => (x.e.At, x.e.Length)).Select(g => g.Last().e))
        {
            if (e.At < at) continue;
            b.Append(_html, at, e.At - at).Append(e.Text);
            at = e.At + e.Length;
        }
        return b.Append(_html, at, _html.Length - at).ToString();
    }

    /// <summary>The slot holds another attribute's address (a lazy picture's), so it is written even when that address stays.</summary>
    private bool Late(Slot s) => !WebUtility.HtmlDecode(_html.Substring(s.At, s.Length)).Contains(s.Value, StringComparison.Ordinal);

    private static string Escape(string v) =>
        v.Replace("&", "&amp;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal);

    internal static string Splice(string text, List<WebRef> refs, Func<WebRef, string?> to)
    {
        var b = new StringBuilder(text.Length + 256);
        var at = 0;
        foreach (var r in refs)
        {
            if (to(r) is not { } now || now == r.Text) continue;
            b.Append(text, at, r.At - at).Append(now);
            at = r.At + r.Length;
        }
        return at == 0 ? text : b.Append(text, at, text.Length - at).ToString();
    }
}

/// <summary>The letters of a page or style sheet, whichever encoding the website used.</summary>
internal static partial class WebText
{
    static WebText() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [GeneratedRegex(@"<meta[^>]{0,400}?charset\s*=\s*[""']?\s*([A-Za-z0-9_:.-]+)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex Meta();
    [GeneratedRegex(@"^@charset ""([A-Za-z0-9_:.-]+)"";")]
    private static partial Regex Css();

    public static string Read(byte[] b, string? said, bool css = false)
    {
        if (b.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
        if (b.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
        if (b.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
        var head = Encoding.Latin1.GetString(b, 0, Math.Min(b.Length, 4096));
        var named = Find(said) ?? Find((css ? Css() : Meta()).Match(head) is { Success: true } m ? m.Groups[1].Value : null);
        if (named != null) return named.GetString(b);
        try { return new UTF8Encoding(false, true).GetString(b); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(1252).GetString(b); }
    }

    private static Encoding? Find(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim('"', '\'', ' ').ToLowerInvariant();
        /* As browsers do: these names mean Windows-1252, and a page read as bytes can't really be UTF-16. */
        if (name is "iso-8859-1" or "latin1" or "us-ascii" or "ascii") name = "windows-1252";
        if (name.StartsWith("utf-16", StringComparison.Ordinal) || name.StartsWith("utf-7", StringComparison.Ordinal)) name = "utf-8";
        try { return Encoding.GetEncoding(name); }
        catch (ArgumentException) { return null; }
    }
}
