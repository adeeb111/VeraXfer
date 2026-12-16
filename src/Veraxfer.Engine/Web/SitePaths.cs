using System.Security.Cryptography;
using System.Text;

namespace Veraxfer.Engine.Web;

public enum WebKind { Page, Image, Style, Font, Document, Video, Audio, Other }

/// <summary>What a web file is, by its type and its name.</summary>
internal static class WebTypes
{
    private static readonly Dictionary<string, string> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        ["html"] = "text/html", ["htm"] = "text/html", ["xhtml"] = "application/xhtml+xml",
        ["css"] = "text/css", ["js"] = "text/javascript", ["mjs"] = "text/javascript", ["json"] = "application/json", ["wasm"] = "application/wasm",
        ["png"] = "image/png", ["jpg"] = "image/jpeg", ["jpeg"] = "image/jpeg", ["gif"] = "image/gif", ["webp"] = "image/webp", ["avif"] = "image/avif",
        ["svg"] = "image/svg+xml", ["ico"] = "image/x-icon", ["bmp"] = "image/bmp",
        ["woff2"] = "font/woff2", ["woff"] = "font/woff", ["ttf"] = "font/ttf", ["otf"] = "font/otf", ["eot"] = "application/vnd.ms-fontobject",
        ["mp4"] = "video/mp4", ["m4v"] = "video/mp4", ["webm"] = "video/webm", ["ogv"] = "video/ogg", ["mov"] = "video/quicktime", ["vtt"] = "text/vtt",
        ["mp3"] = "audio/mpeg", ["m4a"] = "audio/mp4", ["ogg"] = "audio/ogg", ["oga"] = "audio/ogg", ["wav"] = "audio/wav", ["flac"] = "audio/flac",
        ["pdf"] = "application/pdf", ["txt"] = "text/plain", ["csv"] = "text/csv", ["rtf"] = "application/rtf", ["epub"] = "application/epub+zip", ["ics"] = "text/calendar",
        ["doc"] = "application/msword", ["xls"] = "application/vnd.ms-excel", ["ppt"] = "application/vnd.ms-powerpoint",
        ["docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ["xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ["pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ["odt"] = "application/vnd.oasis.opendocument.text", ["ods"] = "application/vnd.oasis.opendocument.spreadsheet", ["odp"] = "application/vnd.oasis.opendocument.presentation",
    };

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/javascript"] = "text/javascript", ["application/x-javascript"] = "text/javascript", ["text/ecmascript"] = "text/javascript",
        ["image/jpg"] = "image/jpeg", ["image/vnd.microsoft.icon"] = "image/x-icon", ["image/ico"] = "image/x-icon",
        ["application/font-woff"] = "font/woff", ["application/x-font-woff"] = "font/woff", ["application/font-woff2"] = "font/woff2", ["application/x-font-woff2"] = "font/woff2",
        ["application/x-font-ttf"] = "font/ttf", ["application/x-font-truetype"] = "font/ttf", ["font/sfnt"] = "font/ttf", ["application/x-font-opentype"] = "font/otf",
        ["application/vnd.ms-opentype"] = "font/otf", ["audio/mp3"] = "audio/mpeg", ["audio/x-wav"] = "audio/wav", ["audio/x-m4a"] = "audio/mp4", ["application/x-pdf"] = "application/pdf",
    };

    public static string ExtensionOf(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        return dot > 0 && name.Length - dot is > 1 and <= 6 ? name[(dot + 1)..].ToLowerInvariant() : "";
    }

    public static string? FromName(string path) => ByExtension.GetValueOrDefault(ExtensionOf(path));

    /// <summary>The type to keep: what the server said, or what the name says when the server didn't really say.</summary>
    public static string Settle(string? said, string path)
    {
        var t = (said ?? "").Split(';')[0].Trim().ToLowerInvariant();
        t = Aliases.GetValueOrDefault(t, t);
        if (t.Length is 0 or > 100 || !t.Contains('/', StringComparison.Ordinal) || t is "application/octet-stream" or "binary/octet-stream" or "text/plain" or "application/x-download")
            t = FromName(path) is { } byName && byName is not ("text/html" or "application/xhtml+xml") ? byName : t.Contains('/', StringComparison.Ordinal) ? t : "application/octet-stream";
        return t;
    }

    public static bool IsHtml(string type) => type is "text/html" or "application/xhtml+xml";

    public static WebKind KindOf(string type) =>
        IsHtml(type) ? WebKind.Page
        : type.StartsWith("image/", StringComparison.Ordinal) ? WebKind.Image
        : type is "text/css" or "text/javascript" or "application/json" or "application/wasm" ? WebKind.Style
        : type.StartsWith("font/", StringComparison.Ordinal) || type == "application/vnd.ms-fontobject" ? WebKind.Font
        : type.StartsWith("video/", StringComparison.Ordinal) || type == "text/vtt" ? WebKind.Video
        : type.StartsWith("audio/", StringComparison.Ordinal) ? WebKind.Audio
        : type is "application/pdf" or "application/rtf" or "application/epub+zip" or "application/msword" or "text/plain" or "text/csv" or "text/calendar"
          || type.StartsWith("application/vnd.openxml", StringComparison.Ordinal) || type.StartsWith("application/vnd.oasis", StringComparison.Ordinal)
          || type.StartsWith("application/vnd.ms-", StringComparison.Ordinal) ? WebKind.Document
        : WebKind.Other;

    /// <summary>The ending a file of this type should have, or null when any will do.</summary>
    public static string? EndingFor(string type, string path)
    {
        if (type == "application/octet-stream") return null;
        var has = FromName(path);
        if (has == type || (IsHtml(type) && has != null && IsHtml(has))) return null;
        foreach (var (ext, t) in ByExtension) if (t == type) return ext;
        return null;
    }
}

/// <summary>
/// Gives every captured address a path inside the website that Windows, macOS and Linux can all hold. The path depends only
/// on the address (and, when two would clash, on their order), so the next capture of the website uses the same ones.
/// </summary>
internal sealed class SitePaths(Func<string, bool> isSiteHost)
{
    private readonly HashSet<string> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);
    private static readonly string[] Dynamic = { "php", "asp", "aspx", "jsp", "jspx", "cgi", "pl", "cfm", "do", "action", "shtml" };

    internal static string Short(string text, int bytes = 4) => BrickWeb.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..(bytes * 2)];

    public string Assign(Uri url, string type)
    {
        var path = Plain(url, type);
        if (!Free(path))
        {
            var dot = path.LastIndexOf('.');
            var stem = dot > path.LastIndexOf('/') ? path[..dot] : path;
            path = $"{stem}-{Short(url.AbsoluteUri)}{path[stem.Length..]}";
            if (!Free(path)) path = $"more/{Short(url.AbsoluteUri, 16)}{path[path.LastIndexOf('.')..]}";
        }
        var key = path.ToLowerInvariant();
        _files.Add(key);
        for (var i = key.IndexOf('/'); i > 0; i = key.IndexOf('/', i + 1)) _folders.Add(key[..i]);
        return path;
    }

    private bool Free(string path)
    {
        var key = path.ToLowerInvariant();
        if (!BrickWeb.PathOk(path) || _files.Contains(key) || _folders.Contains(key)) return false;
        for (var i = key.IndexOf('/'); i > 0; i = key.IndexOf('/', i + 1)) if (_files.Contains(key[..i])) return false;
        return true;
    }

    private string Plain(Uri url, string type)
    {
        var html = WebTypes.IsHtml(type);
        var raw = url.AbsolutePath;
        var parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => Clean(Uri.UnescapeDataString(p))).ToList();
        if (raw.EndsWith('/') || parts.Count == 0) parts.Add("index");
        if (!isSiteHost(url.Host)) parts.InsertRange(0, new[] { "external", Clean(url.IdnHost + (url.IsDefaultPort ? "" : "-" + url.Port)) });

        var name = parts[^1];
        var ext = WebTypes.ExtensionOf(name);
        if (html && Dynamic.Contains(ext)) { name = name[..^(ext.Length + 1)]; ext = ""; }
        var stem = ext.Length > 0 ? name[..^(ext.Length + 1)] : name;
        var ending = ext.Length > 0 ? name[stem.Length..] : "";
        if (WebTypes.EndingFor(type, name) is { } right) { stem = name; ending = "." + right; }
        /* A ?query becomes part of the name: readable when it can be (never a token or a session in it), always with a
           few letters of its hash. */
        if (url.Query.Length > 1)
        {
            var said = new string(Uri.UnescapeDataString(new Uri(SiteCapture.Safe(url)).Query.TrimStart('?')).Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
            stem += (said.Length is > 0 and <= 40 ? "-" + said : "") + "-" + Short(url.Query);
        }
        if (stem.Length > 90) stem = Cut(stem, 80) + "-" + Short(stem);
        parts[^1] = Clean(stem + ending);

        /* Very deep or long addresses: Windows still has to hold the path inside somebody's folder. */
        if (parts.Count > 12 || parts.Sum(p => p.Length + 1) > 200) return $"more/{Short(url.AbsoluteUri, 8)}-{Cut(Clean(stem), 60).TrimEnd('-', ' ', '.')}{ending}";
        return string.Join('/', parts);
    }

    private static string Cut(string s, int most)
    {
        if (s.Length <= most) return s;
        return s[..(char.IsHighSurrogate(s[most - 1]) ? most - 1 : most)];
    }

    internal static string Clean(string part)
    {
        var b = new StringBuilder(part.Length);
        for (var i = 0; i < part.Length; i++)
        {
            var c = part[i];
            if (char.IsHighSurrogate(c) && i + 1 < part.Length && char.IsLowSurrogate(part[i + 1])) { b.Append(c).Append(part[++i]); continue; }
            b.Append(c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '%' or '#' || char.IsControl(c) || char.IsSurrogate(c) ? '-' : c);
        }
        var s = b.ToString().Normalize(NormalizationForm.FormC).TrimEnd(' ', '.');
        if (s.Length > 110) s = Cut(s, 100).TrimEnd(' ', '.') + "-" + Short(part);
        if (s.Length == 0) return "_";
        return s[0] == '.' || BrickWeb.IsDevice(s) ? "_" + s : s;
    }

    /// <summary>The address to write in one file of the website so that it leads to another.</summary>
    public static string Relative(string from, string to)
    {
        var a = from.Split('/');
        var b = to.Split('/');
        var same = 0;
        while (same < a.Length - 1 && same < b.Length - 1 && a[same] == b[same]) same++;
        return string.Concat(Enumerable.Repeat("../", a.Length - 1 - same)) + string.Join('/', b.Skip(same).Select(Uri.EscapeDataString));
    }
}
