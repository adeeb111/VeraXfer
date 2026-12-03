using System.Text.Json;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.Engine.Store;

/// <summary>
/// Recipes and the servers they use, as a file to share or move to another PC. Never holds a
/// password, passphrase, key file path or host key: the other PC asks for those and checks the
/// server's key itself. Importing never turns on a riskier option (plain FTP, older SSH algorithms).
/// </summary>
public static class RecipeBundle
{
    public const string Format = "veraxfer-recipes-1";
    public const long MaxBytes = 2_000_000;

    private sealed class Bundle
    {
        /* No default: a file without the format line is not a recipe file. */
        public string? Format { get; set; }
        public List<Recipe> Recipes { get; set; } = new();
        public List<DestinationProfile> Servers { get; set; } = new();
    }

    public static string Export(Settings settings, IEnumerable<Recipe> recipes)
    {
        var list = recipes.ToList();
        var names = list.SelectMany(r => r.Destinations).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bundle = new Bundle
        {
            Format = Format,
            Recipes = list,
            Servers = settings.Destinations.Where(d => names.Contains(d.Name)).Select(Clean).ToList(),
        };
        return JsonSerializer.Serialize(bundle, JsonFile.Options);
    }

    /// <summary>Adds what is new; anything with a name already here is kept as it is and reported.</summary>
    public static (int Recipes, int Servers) Import(Settings settings, string json, List<string> notes)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxBytes) throw new InvalidDataException("The file is too large to be a recipe file.");
        Bundle? bundle;
        try { bundle = JsonSerializer.Deserialize<Bundle>(json, new JsonSerializerOptions(JsonFile.Options) { PropertyNameCaseInsensitive = true, MaxDepth = 16 }); }
        catch (JsonException ex) { throw new InvalidDataException($"Not a recipe file ({ex.Message}).", ex); }
        if (bundle?.Format != Format) throw new InvalidDataException("Not a VeraXfer recipe file.");

        var servers = 0;
        /* Names that mean a different machine here than in the file: recipes from the file never send there. */
        var elsewhere = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in bundle.Servers)
        {
            if (!Valid(s, out var problem)) { notes.Add($"Server skipped: {problem}"); continue; }
            if (settings.Destinations.FirstOrDefault(d => string.Equals(d.Name, s.Name, StringComparison.OrdinalIgnoreCase)) is { } mine)
            {
                if (!string.Equals(mine.Host.Trim(), s.Host.Trim(), StringComparison.OrdinalIgnoreCase) || mine.Port != s.Port
                    || !string.Equals(mine.Username, s.Username, StringComparison.Ordinal))
                {
                    elsewhere.Add(s.Name);
                    notes.Add($"Server {s.Name} here is a different machine ({mine.Host}) from the one in the file ({s.Host}): kept as it is, and the imported recipes won't send to it.");
                }
                else notes.Add($"Server {s.Name} already exists here, kept as it is.");
                continue;
            }
            var clean = Clean(s);
            settings.Destinations.Add(clean);
            servers++;
            if (clean.Auth == AuthMethod.PrivateKey) notes.Add($"Server {s.Name}: choose its key file under Destinations › Edit.");
        }
        var recipes = 0;
        foreach (var r in bundle.Recipes)
        {
            var name = r.Name?.Trim() ?? "";
            if (name.Length is 0 or > 60 || name.Any(char.IsControl)) { notes.Add("A recipe with an unusable name was skipped."); continue; }
            if (settings.Recipes.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                notes.Add($"Recipe {name} already exists here, kept as it is.");
                continue;
            }
            /* A folder from another PC may not exist here: then the folder chosen when adding is used. */
            var folder = string.IsNullOrWhiteSpace(r.Folder) || !Directory.Exists(r.Folder) ? null : r.Folder;
            if (folder == null && !string.IsNullOrWhiteSpace(r.Folder)) notes.Add($"Recipe {name}: the folder {r.Folder} does not exist here, so it uses the folder chosen when adding.");
            /* A file from someone else never points downloads at a place where Windows runs or loads what it finds. */
            if (folder != null && SystemFolder(folder))
            {
                notes.Add($"Recipe {name}: the folder {folder} is a Windows or startup folder, so it uses the folder chosen when adding.");
                folder = null;
            }
            var dropped = (r.Destinations ?? new()).Where(elsewhere.Contains).ToList();
            if (dropped.Count > 0) notes.Add($"Recipe {name}: won't send to {string.Join(", ", dropped)} (a different machine here).");
            settings.Recipes.Add(new Recipe
            {
                Name = name, Folder = folder, RequireSha256 = r.RequireSha256, KeepBackup = r.KeepBackup,
                Destinations = (r.Destinations ?? new()).Where(n => !string.IsNullOrWhiteSpace(n) && !n.Any(char.IsControl) && !elsewhere.Contains(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList(),
            });
            recipes++;
        }
        return (recipes, servers);
    }

    private static bool SystemFolder(string folder)
    {
        var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var special in new[] { Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup, Environment.SpecialFolder.Windows,
                     Environment.SpecialFolder.System, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            var root = Environment.GetFolderPath(special);
            if (root.Length > 0 && full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>A copy with nothing PC-specific and no risky opt-in.</summary>
    private static DestinationProfile Clean(DestinationProfile d) => new()
    {
        Name = d.Name.Trim(), Protocol = d.Protocol, Host = d.Host.Trim(), Port = d.Port, Username = d.Username, Auth = d.Auth,
        RemoteFolder = d.RemoteFolder, JumpHost = d.JumpHost, JumpPort = d.JumpPort, JumpUser = d.JumpUser,
        MinimumCheck = d.MinimumCheck, KeepBackup = d.KeepBackup, AllowRemoteHashCommand = d.AllowRemoteHashCommand,
        KeyPath = null, LinkId = null, RememberSecret = false, PlainFtpAccepted = false, AllowLegacySsh = false,
    };

    private static bool Valid(DestinationProfile d, out string problem)
    {
        problem = "";
        static bool Bad(string? s, int max) => s == null || s.Length > max || s.Any(char.IsControl);
        if (Bad(d.Name, 60) || d.Name.Trim().Length == 0) { problem = "it has no usable name"; return false; }
        if (Bad(d.Host, 255) || d.Host.Trim().Length == 0 || d.Host.Contains(' ')) { problem = $"{d.Name} has no usable server address"; return false; }
        if (d.Port is < 1 or > 65535 || d.JumpPort is < 1 or > 65535) { problem = $"{d.Name} has a port outside 1-65535"; return false; }
        if (Bad(d.Username, 128) || Bad(d.RemoteFolder, 1024) || !d.RemoteFolder.StartsWith('/')) { problem = $"{d.Name} has an unusable user name or folder"; return false; }
        if ((d.JumpHost != null && Bad(d.JumpHost, 255)) || (d.JumpUser != null && Bad(d.JumpUser, 128))) { problem = $"{d.Name} has an unusable jump host"; return false; }
        if (!Enum.IsDefined(d.Protocol) || !Enum.IsDefined(d.Auth) || !Enum.IsDefined(d.MinimumCheck)) { problem = $"{d.Name} has an unknown setting"; return false; }
        return true;
    }
}
