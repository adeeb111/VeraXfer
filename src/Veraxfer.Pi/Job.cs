using System.Text.Json;
using System.Text.Json.Serialization;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.Pi;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Place
{
    public string Type { get; init; } = "";
    /// <summary>What a person calls it, for the sentences.</summary>
    public string? Name { get; init; }
    public string Host { get; init; } = "";
    public int? Port { get; init; }
    public string User { get; init; } = "";
    public string? Domain { get; init; }
    public string? Share { get; init; }
    public string? Bucket { get; init; }
    public string Folder { get; init; } = "";
    /// <summary>Only in a job that comes in on stdin or in a file nobody else can open.</summary>
    public string? Password { get; init; }
    public string? PasswordFile { get; init; }
    public string? KeyFile { get; init; }

    [JsonIgnore] public string Who => string.IsNullOrWhiteSpace(Name) ? Host : Name;
    [JsonIgnore] public int PortOrUsual => Port ?? Type switch { "sftp" => 22, "smb" => 445, _ => 443 };
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Keep
{
    public int Daily { get; init; }
    public int PerMonth { get; init; }
    /// <summary>How many months back; none given keeps every month.</summary>
    public int? Months { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GitHubFile
{
    public string Repo { get; init; } = "";
    /// <summary>"latest" or none given: the newest full release.</summary>
    public string? Tag { get; init; }
    public string? File { get; init; }
    public long? Asset { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Job
{
    /// <summary>send: the file or folder. fetch: where the file goes. check: the file here.</summary>
    public string? Path { get; init; }
    public Place? To { get; init; }
    /// <summary>check: the file is at the other end, under this name in the place's folder.</summary>
    public Place? At { get; init; }
    public string? Name { get; init; }
    public string? Set { get; init; }
    public Keep? Keep { get; init; }
    public string? Url { get; init; }
    public GitHubFile? Github { get; init; }
    public string? Token { get; init; }
    public string? TokenFile { get; init; }
    public string? Sha256 { get; init; }
    public bool Overwrite { get; init; }
    /// <summary>The most it may use, in megabits per second.</summary>
    public double? LimitMbps { get; init; }

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false, RespectNullableAnnotations = true };

    public static Job Parse(string text)
    {
        try { return JsonSerializer.Deserialize<Job>(text, Options) ?? throw new Fail("bad-job", "The job is empty."); }
        /* Never the text itself: a password may be in it. */
        catch (JsonException ex) { throw new Fail("bad-job", $"The job isn't understood{(ex.Path is { Length: > 1 } p ? $" at {p[2..]}" : "")}. See the README for what may be in it."); }
    }

    private static Fail Bad(string say) => new("bad-job", say);

    public string FilePath => Path is { Length: > 0 } p && System.IO.Path.IsPathFullyQualified(p) && !p.Any(char.IsControl) ? System.IO.Path.GetFullPath(p) : throw Bad("\"path\" must be a full path, starting with /.");
    public string? Expected => Sha256 == null ? null : Sha256.Trim() is { Length: 64 } s && s.All(Uri.IsHexDigit) ? s.ToLowerInvariant() : throw Bad("\"sha256\" must be 64 hexadecimal characters.");

    public static void Check(Place p)
    {
        if (p.Type is not ("sftp" or "smb" or "webdav" or "s3")) throw Bad("\"type\" must be sftp, smb, webdav or s3.");
        if (p.Host.Length == 0 || Uri.CheckHostName(p.Host) == UriHostNameType.Unknown) throw Bad("\"host\" must be a name or an address, without http:// or a path.");
        if (p.Port is < 1 or > 65535) throw Bad("\"port\" must be from 1 to 65535.");
        if (p.User.Length == 0) throw Bad("\"user\" is missing.");
        if (p.Type == "smb" && (p.Share is not { Length: > 0 } s || s.IndexOfAny(['/', '\\']) >= 0)) throw Bad("\"share\" must be the name of the share.");
        if (p.Type == "smb" && p.Port is not (null or 445)) throw Bad("A Windows share always uses port 445.");
        if (p.Type == "s3" && (p.Bucket is not { Length: > 0 } b || b.Contains('/'))) throw Bad("\"bucket\" must be the name of the bucket.");
        if (p.Type != "smb" && (p.Share ?? p.Domain) != null || p.Type != "s3" && p.Bucket != null || p.Type != "sftp" && p.KeyFile != null) throw Bad($"A setting doesn't belong to {p.Type}.");
        if (p.Type == "sftp" && p.Folder.Length == 0) throw Bad("\"folder\" is missing.");
        if ((p.Folder + p.Share + p.Bucket + p.User + p.Domain + p.Name).Any(char.IsControl) || p.Folder.Split('/', '\\').Contains("..")) throw Bad("\"folder\" can't be used.");
        if (p.Password != null && p.PasswordFile != null) throw Bad("Give \"password\" or \"passwordFile\", not both.");
        if (p.KeyFile == null && (p.Password ?? p.PasswordFile) == null) throw Bad("There is no password or key for the sign-in.");
    }

    public static DestinationProfile Profile(Place p)
    {
        Check(p);
        var folder = p.Folder.Replace('\\', '/').Trim('/');
        return new DestinationProfile
        {
            Name = p.Who, Host = p.Host, Port = p.PortOrUsual, Username = p.User,
            Protocol = p.Type switch { "sftp" => DeliveryProtocol.Sftp, "webdav" => DeliveryProtocol.WebDav, "s3" => DeliveryProtocol.S3, _ => DeliveryProtocol.Share },
            Auth = p.KeyFile != null ? AuthMethod.PrivateKey : AuthMethod.Password, KeyPath = p.KeyFile,
            /* SFTP: a folder without a leading / is under the user's own folder there, as in every SFTP program. */
            RemoteFolder = p.Type switch
            {
                "sftp" => p.Folder.Length > 1 ? p.Folder.TrimEnd('/') : p.Folder,
                "smb" => "/" + p.Share + (folder.Length > 0 ? "/" + folder : ""),
                "s3" => "/" + p.Bucket + (folder.Length > 0 ? "/" + folder : ""),
                _ => "/" + folder,
            },
        };
    }
}

/// <summary>Passwords, keys and tokens: from a file only this user can open, or from the job on stdin.</summary>
internal static class Secret
{
    public static string? Read(string? given, string? file, Out o, string what)
    {
        var s = file == null ? given : FromFile(file, what);
        o.Hide(s);
        return s;
    }

    public static string FromFile(string path, string what)
    {
        var text = LocalFile.PrivateText(path, what).TrimEnd('\r', '\n');
        /* One line, so a key or another private file named here by mistake never goes out as a password. */
        return text.Length is > 0 and < 10_000 && !text.Any(char.IsControl) ? text : throw new Fail("secret-file", $"The file with the {what} must hold just that, on one line.");
    }
}

/// <summary>The one secret of the one place this job goes to.</summary>
internal sealed class OneSecret(string? secret) : ISecretStore
{
    public string? Get(string key) => secret;
    public void Set(string key, string? value) { }
}
