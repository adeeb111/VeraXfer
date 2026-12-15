using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Veraxfer.Engine.Download;

namespace Veraxfer.Engine.Web;

public sealed record WebFile(string Sha256, long Size, string Type, string? Title = null, string? Url = null, string? Captured = null);
public sealed record MissingFile(string Url, string? From, string Reason, string? Path = null);
public sealed record WebSource(string Url, string? Captured = null, string? Scope = null, string? Quality = null);
public sealed record IndexRef(string Path, string Sha256, long Size);
public sealed record WebVersion(string Id, string At, string Note, IndexRef Index);

/// <summary>Every file of the website by its path, and what could not be captured.</summary>
public sealed class WebIndex
{
    public SortedDictionary<string, WebFile> Files { get; init; } = new(StringComparer.Ordinal);
    public List<MissingFile> Missing { get; init; } = new();
}

public sealed class WebManifest
{
    public string Format { get; init; } = BrickWeb.FormatName;
    public string Version { get; init; } = BrickWeb.FormatVersion;
    public string Name { get; init; } = "";
    public string Start { get; init; } = "";
    public string Created { get; init; } = "";
    public string Modified { get; init; } = "";
    public string Generator { get; init; } = "";
    public string? Note { get; init; }
    public WebSource? Source { get; init; }
    public IndexRef Index { get; init; } = new("", "", 0);
    public List<WebVersion> Versions { get; init; } = new();
}

/// <summary>What changed between two captures of the same website.</summary>
public sealed record WebChanges(int Added, int Changed, int Gone)
{
    public bool Any => Added + Changed + Gone > 0;
}

/// <summary>
/// The .brickweb format, version 1 (PDFBrick's docs/brickweb-1.md is the shared description). The manifest vouches for the
/// index by hash, the index vouches for every content by hash, and each content is kept once under its own hash.
/// </summary>
public static partial class BrickWeb
{
    public const string FormatName = "brickweb";
    public const string FormatVersion = "1.0";
    public const string MimeType = "application/vnd.brickweb+zip";
    public const string Extension = ".brickweb";
    public const int MaxVersions = 10;
    internal const long MaxManifest = 1L << 20, MaxIndex = 64L << 20;
    internal const string Assets = "assets/sha256/";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [GeneratedRegex(@"^(con|prn|aux|nul|conin\$|conout\$|clock\$|com[0-9¹²³]|lpt[0-9¹²³])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Device();
    [GeneratedRegex(@"^[0-9a-f]{64}\z")]
    internal static partial Regex Hash();
    [GeneratedRegex(@"^1\.[0-9]+\z")]
    private static partial Regex Readable();
    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,40}\z")]
    private static partial Regex VersionId();

    internal static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    internal static bool IsDevice(string part) => Device().IsMatch(part.Split('.')[0].Trim());

    /// <summary>A path inside a website that every system can hold: folders and a name, nothing hidden, nothing that leads out.</summary>
    public static bool PathOk(string p)
    {
        if (p.Length is 0 or > 400) return false;
        try { if (!p.IsNormalized()) return false; }
        catch (ArgumentException) { return false; }
        var parts = p.Split('/');
        return parts.Length <= 16 && parts.All(s => s.Length > 0 && s[0] != '.' && s[^1] is not (' ' or '.')
            && !s.Any(c => c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or < ' ' or '\u007f') && !IsDevice(s));
    }

    internal static byte[] Bytes(WebManifest m) => JsonSerializer.SerializeToUtf8Bytes(m, Json);
    internal static byte[] Bytes(WebIndex i) => JsonSerializer.SerializeToUtf8Bytes(i, Json);

    private static JsonElement Parse(byte[] b, string what)
    {
        try
        {
            /* Strict UTF-8 first: the JSON reader only looks at a string's bytes when it is asked for. */
            _ = BrickZip.Utf8.GetCharCount(b);
            using var d = JsonDocument.Parse(b);
            if (d.RootElement.ValueKind == JsonValueKind.Object) return d.RootElement.Clone();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { }
        throw new BrickWebException("json", what);
    }

    private static string? Str(JsonElement o, string key, int most = 2000)
    {
        if (!o.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String) return null;
        try { return v.GetString() is { } s && s.Length <= most ? s : null; }
        catch (InvalidOperationException) { return null; }
    }

    private static long? Num(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : null;

    private static IndexRef ReadRef(JsonElement o, Func<string, bool> pathOk)
    {
        if (o.TryGetProperty("index", out var r) && r.ValueKind == JsonValueKind.Object && Str(r, "path") is { } path && pathOk(path)
            && Str(r, "sha256") is { } sha && Hash().IsMatch(sha) && Num(r, "size") is { } size and <= MaxIndex)
            return new IndexRef(path, sha, size);
        throw new BrickWebException("manifest", "index");
    }

    internal static WebManifest ReadManifest(byte[] b)
    {
        var v = Parse(b, "manifest.json");
        if (Str(v, "format") != FormatName || Str(v, "version", 20) is not { } version) throw new BrickWebException("manifest", "format");
        /* A later 1.x only adds; another first number is a format this one cannot read. */
        if (!Readable().IsMatch(version)) throw new BrickWebException("newer", version);
        if (Str(v, "name", 200) is not { } name || Str(v, "start", 400) is not { } start || !PathOk(start)) throw new BrickWebException("manifest", "start");
        var versions = new List<WebVersion>();
        if (v.TryGetProperty("versions", out var list) && list.ValueKind != JsonValueKind.Null)
        {
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 1000) throw new BrickWebException("manifest", "versions");
            foreach (var x in list.EnumerateArray())
            {
                if (x.ValueKind != JsonValueKind.Object || Str(x, "id", 40) is not { } id || !VersionId().IsMatch(id) || versions.Any(o => o.Id == id))
                    throw new BrickWebException("manifest", "versions");
                versions.Add(new WebVersion(id, Str(x, "at") ?? "", Str(x, "note") ?? "",
                    ReadRef(x, p => p.StartsWith("versions/", StringComparison.Ordinal) && p.EndsWith(".json", StringComparison.Ordinal) && VersionId().IsMatch(p[9..^5]))));
            }
        }
        WebSource? source = null;
        if (v.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.Object && Str(s, "url") is { } url)
            source = new WebSource(url, Str(s, "captured"), Str(s, "scope"), Str(s, "quality"));
        return new WebManifest
        {
            Version = version, Name = name, Start = start, Created = Str(v, "created") ?? "", Modified = Str(v, "modified") ?? "",
            Generator = Str(v, "generator") ?? "", Note = Str(v, "note"), Source = source, Versions = versions, Index = ReadRef(v, p => p == "index.json"),
        };
    }

    internal static WebIndex ReadIndex(byte[] b, Dictionary<string, BrickPart> parts)
    {
        var v = Parse(b, "index.json");
        if (!v.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object) throw new BrickWebException("index", "files");
        var index = new WebIndex();
        var folded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in files.EnumerateObject())
        {
            var p = f.Name;
            if (!PathOk(p)) throw new BrickWebException("path", p);
            /* About.html and about.html are one file on Windows. */
            if (!folded.Add(p.ToLowerInvariant())) throw new BrickWebException("twice", p);
            var o = f.Value;
            if (o.ValueKind != JsonValueKind.Object || Str(o, "sha256") is not { } sha || !Hash().IsMatch(sha) || Num(o, "size") is not { } size || Str(o, "type", 200) is not { } type)
                throw new BrickWebException("index", p);
            if (!parts.TryGetValue(Assets + sha, out var part)) throw new BrickWebException("absent", p);
            if (part.Size != size) throw new BrickWebException("size", p);
            index.Files[p] = new WebFile(sha, size, type.ToLowerInvariant(), Str(o, "title"), Str(o, "url", 8000), Str(o, "captured", 40));
        }
        /* A name that is also a folder (a, a/b) cannot be put on a disk. */
        foreach (var k in folded)
            for (var i = k.IndexOf('/'); i > 0; i = k.IndexOf('/', i + 1))
                if (folded.Contains(k[..i])) throw new BrickWebException("path", k);
        if (v.TryGetProperty("missing", out var missing) && missing.ValueKind == JsonValueKind.Array)
            foreach (var m in missing.EnumerateArray().Take(100_000))
                if (m.ValueKind == JsonValueKind.Object && Str(m, "url", 8000) is { } url)
                    index.Missing.Add(new MissingFile(url, Str(m, "from", 400), Str(m, "reason", 400) ?? "", Str(m, "path", 400)));
        return index;
    }

    public static WebChanges Compare(WebIndex before, WebIndex now) => new(
        now.Files.Keys.Count(p => !before.Files.ContainsKey(p)),
        now.Files.Count(f => before.Files.TryGetValue(f.Key, out var was) && was.Sha256 != f.Value.Sha256),
        before.Files.Keys.Count(p => !now.Files.ContainsKey(p)));

    /// <summary>
    /// Writes a website as one file. <paramref name="contentOf"/> gives the local file holding a hash. With
    /// <paramref name="was"/>, what that file holds now becomes an earlier version and its contents are carried over; the
    /// first version and the latest nine are kept.
    /// </summary>
    internal static async Task WriteAsync(string path, WebManifest head, WebIndex index, Func<string, string> contentOf, BrickWebFile? was, CancellationToken ct)
    {
        if (!index.Files.ContainsKey(head.Start)) throw new BrickWebException("manifest", "start");
        foreach (var p in index.Files.Keys) if (!PathOk(p)) throw new BrickWebException("path", p);
        var indexBytes = Bytes(index);
        if (indexBytes.Length > MaxIndex) throw new IOException("This website has too many files for one .brickweb file.");

        var versions = new List<WebVersion>();
        var uses = index.Files.Values.Select(f => f.Sha256).ToHashSet(StringComparer.Ordinal);
        if (was != null)
        {
            var id = (was.Manifest.Versions.Select(v => int.TryParse(v.Id, out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            versions.AddRange(was.Manifest.Versions);
            versions.Add(new WebVersion(id, was.Manifest.Modified.Length > 0 ? was.Manifest.Modified : was.Manifest.Created,
                was.Manifest.Note ?? (was.Manifest.Versions.Count == 0 ? "original" : ""), was.Manifest.Index with { Path = $"versions/{id}.json" }));
            if (versions.Count > MaxVersions) versions = versions.Take(1).Concat(versions.TakeLast(MaxVersions - 1)).ToList();
            foreach (var v in versions)
                foreach (var f in (v.Id == id ? was.Index : await was.VersionAsync(v, ct).ConfigureAwait(false)).Files.Values) uses.Add(f.Sha256);
        }
        var manifest = new WebManifest
        {
            Name = head.Name, Start = head.Start, Created = was?.Manifest.Created ?? head.Created, Modified = head.Modified, Generator = head.Generator,
            Note = head.Note, Source = head.Source, Versions = versions,
            Index = new IndexRef("index.json", Hex(SHA256.HashData(indexBytes)), indexBytes.Length),
        };

        await using var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16, true);
        var z = new BrickZipWriter(output);
        await z.AddAsync("mimetype", System.Text.Encoding.ASCII.GetBytes(MimeType), false, ct).ConfigureAwait(false);
        await z.AddAsync("manifest.json", Bytes(manifest), true, ct).ConfigureAwait(false);
        await z.AddAsync("index.json", indexBytes, true, ct).ConfigureAwait(false);
        if (was != null)
            foreach (var v in versions)
                await z.CarryAsync(v.Index.Path, was.File, was.Parts[v == versions[^1] ? "index.json" : v.Index.Path], ct).ConfigureAwait(false);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in index.Files.Values) types.TryAdd(f.Sha256, f.Type);
        foreach (var sha in uses.Order(StringComparer.Ordinal))
        {
            if (was != null && was.Parts.TryGetValue(Assets + sha, out var held)) await z.CarryAsync(held.Name, was.File, held, ct).ConfigureAwait(false);
            else await z.AddFileAsync(Assets + sha, contentOf(sha), types[sha], ct).ConfigureAwait(false);
        }
        /* Folders a later 1.x may add are carried over, though not read here. */
        if (was != null)
            foreach (var p in was.Parts.Values.Where(p => p.Name.StartsWith("snapshots/", StringComparison.Ordinal) || p.Name.StartsWith("search/", StringComparison.Ordinal)
                                                           || p.Name.StartsWith("integrity/", StringComparison.Ordinal)).OrderBy(p => p.At))
                await z.CarryAsync(p.Name, was.File, p, ct).ConfigureAwait(false);
        await z.EndAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>An open .brickweb file. Its directory, manifest and index are checked when it opens, its contents as they are read.</summary>
public sealed class BrickWebFile : IDisposable
{
    internal FileStream File { get; }
    internal Dictionary<string, BrickPart> Parts { get; }
    public WebManifest Manifest { get; }
    public WebIndex Index { get; }

    private BrickWebFile(FileStream file, Dictionary<string, BrickPart> parts, WebManifest manifest, WebIndex index) =>
        (File, Parts, Manifest, Index) = (file, parts, manifest, index);

    public static async Task<BrickWebFile> OpenAsync(string path, CancellationToken ct = default)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true);
        try
        {
            var parts = BrickZip.ReadDirectory(file);
            if (!parts.TryGetValue("manifest.json", out var m) || m.Size > BrickWeb.MaxManifest) throw new BrickWebException("manifest");
            var manifest = BrickWeb.ReadManifest(await WholeAsync(file, m, ct).ConfigureAwait(false));
            var index = await IndexOfAsync(file, parts, manifest.Index, ct).ConfigureAwait(false);
            if (!index.Files.ContainsKey(manifest.Start)) throw new BrickWebException("manifest", "start");
            return new BrickWebFile(file, parts, manifest, index);
        }
        catch { await file.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private static async Task<byte[]> WholeAsync(FileStream file, BrickPart p, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await BrickZip.CopyAsync(file, p, ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static async Task<WebIndex> IndexOfAsync(FileStream file, Dictionary<string, BrickPart> parts, IndexRef r, CancellationToken ct)
    {
        if (!parts.TryGetValue(r.Path, out var p) || p.Size != r.Size) throw new BrickWebException("index", r.Path);
        var b = await WholeAsync(file, p, ct).ConfigureAwait(false);
        if (BrickWeb.Hex(SHA256.HashData(b)) != r.Sha256) throw new BrickWebException("changed", r.Path);
        return BrickWeb.ReadIndex(b, parts);
    }

    public Task<WebIndex> VersionAsync(WebVersion v, CancellationToken ct = default) => IndexOfAsync(File, Parts, v.Index, ct);

    /// <summary>Copies a file's contents out and compares them with their hash. Throws "changed" when they differ.</summary>
    public async Task CopyAsync(WebFile f, Stream to, CancellationToken ct = default)
    {
        using var sha = SHA256.Create();
        await using (var hashed = new CryptoStream(to, sha, CryptoStreamMode.Write, leaveOpen: true))
            await BrickZip.CopyAsync(File, Parts[BrickWeb.Assets + f.Sha256], hashed, ct).ConfigureAwait(false);
        if (BrickWeb.Hex(sha.Hash!) != f.Sha256) throw new BrickWebException("changed");
    }

    /// <summary>Reads every content and compares it with its hash; gives the paths of those that are not what they should be.</summary>
    public async Task<List<string>> VerifyAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var bad = new List<string>();
        long all = Math.Max(1, Index.Files.Values.DistinctBy(f => f.Sha256).Sum(f => f.Size)), done = 0;
        foreach (var group in Index.Files.GroupBy(f => f.Value.Sha256, StringComparer.Ordinal))
        {
            try { await CopyAsync(group.First().Value, Stream.Null, ct).ConfigureAwait(false); }
            catch (BrickWebException) { bad.AddRange(group.Select(f => f.Key)); }
            done += group.First().Value.Size;
            progress?.Report((double)done / all);
        }
        return bad;
    }

    /// <summary>
    /// Writes the website as ordinary files into a new or empty folder, each checked as it is written. It is built beside
    /// the folder first, so a damaged file never leaves half a website behind.
    /// </summary>
    public async Task ExtractAsync(string folder, CancellationToken ct = default)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        LocalFiles.EnsureNotLink(folder);
        if (System.IO.File.Exists(folder) || (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()))
            throw new IOException($"{folder} is not empty. Choose a new or empty folder.");
        var work = folder + ".veraxfer-part";
        if (Directory.Exists(work) || System.IO.File.Exists(work)) throw new IOException($"{work} is in the way. Remove it and try again.");
        Directory.CreateDirectory(work);
        try
        {
            foreach (var (path, f) in Index.Files)
            {
                var to = Path.Combine(work, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                await using (var s = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, true))
                    await CopyAsync(f, s, ct).ConfigureAwait(false);
                if (Uri.TryCreate(f.Url, UriKind.Absolute, out var from)) MarkOfTheWeb.Apply(to, from, null);
            }
            if (Directory.Exists(folder)) Directory.Delete(folder);
            Directory.Move(work, folder);
        }
        catch
        {
            Undo(work);
            throw;
        }
    }

    /// <summary>Takes away what a failed extraction wrote: this website's own files by name, then their folders once empty.</summary>
    private void Undo(string work)
    {
        try
        {
            var folders = new HashSet<string>(StringComparer.Ordinal) { work };
            foreach (var path in Index.Files.Keys)
            {
                var file = Path.Combine(work, path.Replace('/', Path.DirectorySeparatorChar));
                System.IO.File.Delete(file);
                for (var d = Path.GetDirectoryName(file)!; d.Length > work.Length; d = Path.GetDirectoryName(d)!) folders.Add(d);
            }
            foreach (var d in folders.OrderByDescending(d => d.Length))
                if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose() => File.Dispose();
}
