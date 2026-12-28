using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Veraxfer.Engine.Delivery;

/// <summary>
/// Saved sites from FileZilla, WinSCP and PuTTY, turned into VeraXfer servers. Host, port, user name,
/// protocol, key file and start folder come across; passwords are never read, even where the other
/// program stored them, so you type them once in VeraXfer.
/// </summary>
public static class SiteImport
{
    public const int MaxSites = 500;

    /// <summary>FileZilla's sitemanager.xml (folders of sites are flattened; the folder name prefixes the site name).</summary>
    public static List<DestinationProfile> FromFileZilla(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 20_000_000 };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        var doc = XDocument.Load(reader);
        var list = new List<DestinationProfile>();
        foreach (var server in doc.Descendants("Server").Take(MaxSites))
        {
            var host = (string?)server.Element("Host") ?? "";
            if (host.Length == 0) continue;
            var group = server.Ancestors("Folder").Select(f => f.Nodes().OfType<XText>().FirstOrDefault()?.Value.Trim()).Where(s => !string.IsNullOrEmpty(s)).Reverse().ToList();
            var name = (string?)server.Element("Name") ?? host;
            var proto = (int?)server.Element("Protocol") ?? 0;
            /* FileZilla's FTP (0, 6), SFTP (1) and FTPS (3, 4) only: its cloud and web kinds are not FTP and are left out. */
            if (proto is not (0 or 1 or 3 or 4 or 6)) continue;
            var p = new DestinationProfile
            {
                Name = string.Join(" / ", group.Append(name.Trim())).Replace(';', ' '),
                Host = host.Trim(),
                Username = ((string?)server.Element("User") ?? "").Trim(),
                Protocol = proto switch { 1 => DeliveryProtocol.Sftp, 3 or 4 => DeliveryProtocol.Ftps, _ => DeliveryProtocol.Ftp },
                RemoteFolder = FileZillaPath((string?)server.Element("RemoteDir")) ?? "/",
            };
            p.Port = (int?)server.Element("Port") is int port and > 0 and <= 65535 ? port : Default(p.Protocol);
            var keyFile = (string?)server.Element("Keyfile");
            if ((int?)server.Element("Logontype") == 5 && !string.IsNullOrWhiteSpace(keyFile)) { p.Auth = AuthMethod.PrivateKey; p.KeyPath = LocalKey(keyFile.Trim()); }
            list.Add(p);
        }
        return list;
    }

    /// <summary>
    /// FileZilla writes a start folder as "type prefix-length [prefix] length segment ...", e.g. "1 0 4 home 3 bob" is /home/bob.
    /// Segments are length-prefixed, so names with spaces survive. Anything malformed gives null (start at /).
    /// </summary>
    public static string? FileZillaPath(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded)) return null;
        var s = encoded;
        var at = 0;
        bool Number(out int n)
        {
            n = 0;
            var start = at;
            while (at < s.Length && char.IsAsciiDigit(s[at])) at++;
            if (at == start || !int.TryParse(s.AsSpan(start, at - start), NumberStyles.None, CultureInfo.InvariantCulture, out n)) return false;
            if (at < s.Length && s[at] == ' ') at++;
            return true;
        }
        if (!Number(out _) || !Number(out var prefixLen)) return null;
        if (prefixLen > 0) { if (at + prefixLen > s.Length) return null; at += prefixLen; if (at < s.Length && s[at] == ' ') at++; }
        var parts = new List<string>();
        while (at < s.Length)
        {
            if (!Number(out var len) || len <= 0 || at + len > s.Length) return null;
            parts.Add(s.Substring(at, len));
            at += len;
            if (at < s.Length && s[at] == ' ') at++;
        }
        try { return parts.Aggregate("/", RemotePath.Combine); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>WinSCP.ini: one [Sessions\name] section per site. Values and names are URL-encoded.</summary>
    public static List<DestinationProfile> FromWinScpIni(string ini)
    {
        var list = new List<DestinationProfile>();
        string? section = null;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Flush()
        {
            if (section != null && FromWinScp(section, values) is { } p) list.Add(p);
            values.Clear();
        }
        foreach (var raw in ini.Split('\n').Take(200_000))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                Flush();
                var head = line[1..^1];
                section = head.StartsWith(@"Sessions\", StringComparison.OrdinalIgnoreCase) ? Uri.UnescapeDataString(head[9..]) : null;
                if (list.Count >= MaxSites) break;
                continue;
            }
            var eq = line.IndexOf('=');
            /* Password values are skipped by name; they are never kept, even in memory. */
            if (section != null && eq > 0 && !line[..eq].Contains("Password", StringComparison.OrdinalIgnoreCase)) values[line[..eq]] = line[(eq + 1)..];
        }
        Flush();
        return list;
    }

    /// <summary>One WinSCP site from its values (the registry and WinSCP.ini hold the same names).</summary>
    public static DestinationProfile? FromWinScp(string name, IReadOnlyDictionary<string, string> v)
    {
        string Get(string key) => v.TryGetValue(key, out var s) ? Uri.UnescapeDataString(s).Trim() : "";
        var host = Get("HostName");
        if (host.Length == 0 || name.Equals("Default Settings", StringComparison.OrdinalIgnoreCase)) return null;
        /* FSProtocol: 0 SCP, 1 SFTP with SCP fallback, 2 SFTP, 5 FTP, 6 WebDAV, 7 S3. Ftps: 0 none, 1 implicit, 2 or 3 explicit. */
        var fs = int.TryParse(Get("FSProtocol"), out var f) ? f : 1;
        var ftps = int.TryParse(Get("Ftps"), out var t) ? t : 0;
        var p = new DestinationProfile
        {
            Name = name.Replace('/', ' ').Replace(';', ' ').Trim(),
            Host = host,
            Username = Get("UserName"),
            Protocol = fs switch
            {
                0 => DeliveryProtocol.Scp,
                5 => ftps > 0 ? DeliveryProtocol.Ftps : DeliveryProtocol.Ftp,
                6 => DeliveryProtocol.WebDav,
                7 => DeliveryProtocol.S3,
                _ => DeliveryProtocol.Sftp,
            },
            RemoteFolder = Get("RemoteDirectory") is { Length: > 0 } dir && dir.StartsWith('/') && !dir.Any(char.IsControl) ? dir : "/",
        };
        p.Port = int.TryParse(Get("PortNumber"), out var port) && port is > 0 and <= 65535 ? port : Default(p.Protocol);
        var key = Get("PublicKeyFile");
        if (key.Length > 0) { p.Auth = AuthMethod.PrivateKey; p.KeyPath = LocalKey(key); }
        return p;
    }

    /// <summary>One PuTTY saved session (from the registry). Only SSH sessions become SFTP servers.</summary>
    public static DestinationProfile? FromPutty(string name, IReadOnlyDictionary<string, string> v)
    {
        string Get(string key) => v.TryGetValue(key, out var s) ? s.Trim() : "";
        var host = Get("HostName");
        if (host.Length == 0 || !Get("Protocol").Equals("ssh", StringComparison.OrdinalIgnoreCase)) return null;
        /* PuTTY allows user@host in the host field. */
        var user = Get("UserName");
        var at = host.LastIndexOf('@');
        if (at > 0) { if (user.Length == 0) user = host[..at]; host = host[(at + 1)..]; }
        var p = new DestinationProfile
        {
            Name = Uri.UnescapeDataString(name).Replace('/', ' ').Replace(';', ' ').Trim(),
            Host = host,
            Username = user,
            Protocol = DeliveryProtocol.Sftp,
            Port = int.TryParse(Get("PortNumber"), out var port) && port is > 0 and <= 65535 ? port : 22,
        };
        var key = Get("PublicKeyFile");
        if (key.Length > 0) { p.Auth = AuthMethod.PrivateKey; p.KeyPath = LocalKey(key); }
        return p;
    }

    /// <summary>
    /// Imported sites whose names clash with servers you already have get " (2)", " (3)" ...; a site
    /// that matches an existing server exactly (same protocol, host, port and user) is skipped.
    /// </summary>
    public static List<DestinationProfile> Merge(IReadOnlyList<DestinationProfile> existing, IEnumerable<DestinationProfile> incoming)
    {
        var names = existing.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var same = existing.Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<DestinationProfile>();
        foreach (var p in incoming)
        {
            /* A host or user that could pass for a command-line option, or holds spaces or control characters, is left out. */
            if (!Plain(p.Host) || (p.Username.Length > 0 && !Plain(p.Username)) || p.Host.Contains('/')) continue;
            if (!same.Add(Key(p))) continue;
            var baseName = string.IsNullOrWhiteSpace(p.Name) ? p.Host : p.Name;
            var name = baseName;
            for (var n = 2; names.Contains(name); n++) name = $"{baseName} ({n})";
            p.Name = name;
            names.Add(name);
            added.Add(p);
        }
        return added;
    }

    private static bool Plain(string s) => s.Length > 0 && !s.StartsWith('-') && !s.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));

    private static string Key(DestinationProfile p) => $"{p.Protocol}|{p.Host}|{p.Port}|{p.Username}";

    private static int Default(DeliveryProtocol p) => p switch
    {
        DeliveryProtocol.Ftp or DeliveryProtocol.Ftps => 21,
        DeliveryProtocol.WebDav or DeliveryProtocol.S3 => 443,
        _ => 22,
    };

    /// <summary>A key file on another computer is not brought in: opening it would sign in there with this Windows account.</summary>
    private static string? LocalKey(string path) => TerminalCommand.IsNetworkPath(path) ? null : path;
}
