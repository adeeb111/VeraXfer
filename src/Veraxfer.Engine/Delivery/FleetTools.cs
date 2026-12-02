using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Veraxfer.Engine.Store;

namespace Veraxfer.Engine.Delivery;

// ---- Image check across devices -----------------------------------------------------------------

public enum FleetState { Same, Different, Missing, NotChecked, Error }

public sealed record FleetCheckResult(string Device, string Path, FleetState State, string? Hash, string Note);

/// <summary>
/// Which devices have which file: the same SHA-256 (or SHA-512) as yours, a different one, or none. Read-only:
/// it lists and hashes, it never sends or changes anything. Uses the device's own check command when set.
/// </summary>
public static class FleetCheck
{
    public static readonly TimeSpan PerDevice = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Where to look on a device: a full path as typed (/var/tmp/x, bootflash:x), or a plain name inside the
    /// device's folder.
    /// </summary>
    public static string PathOn(DestinationProfile d, string file) =>
        file.Contains('/') || file.Contains(':') ? file : RemotePath.Combine(d.RemoteFolder, file);

    public static async Task<List<FleetCheckResult>> RunAsync(IReadOnlyList<DestinationProfile> devices, Func<DestinationProfile, IDeliveryTarget> connect,
        string file, string sha256, string? sha512, int atOnce, IProgress<FleetCheckResult>? progress, CancellationToken ct)
    {
        var results = new FleetCheckResult[devices.Count];
        using var gate = new SemaphoreSlim(Math.Clamp(atOnce, 1, 16));
        var tasks = devices.Select(async (d, i) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                results[i] = await CheckOneAsync(d, connect, file, sha256, sha512, ct).ConfigureAwait(false);
                progress?.Report(results[i]);
            }
            finally { gate.Release(); }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.ToList();
    }

    private static async Task<FleetCheckResult> CheckOneAsync(DestinationProfile d, Func<DestinationProfile, IDeliveryTarget> connect,
        string file, string sha256, string? sha512, CancellationToken ct)
    {
        string path;
        try { path = PathOn(d, file); }
        catch (ArgumentException ex) { return new(d.Name, file, FleetState.Error, null, ex.Message); }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(PerDevice);
        try
        {
            await using var target = connect(d);
            await target.PreflightAsync(0, limit.Token).ConfigureAwait(false);
            if (d.DeviceCheckCommand is { Length: > 0 } template && target is IDeviceCheck device)
            {
                var kind = d.DeviceCheckHash;
                var expected = kind == DeviceHash.Sha512 ? sha512 : sha256;
                if (expected == null) return new(d.Name, path, FleetState.NotChecked, null, "Needs the SHA-512 of your file");
                var answer = await device.RunCheckAsync(DeviceCheck.Command(template, path), limit.Token).ConfigureAwait(false);
                var got = DeviceCheck.Extract(answer, kind);
                if (got == null) return new(d.Name, path, FleetState.Missing, null, "No hash in the device's answer (file missing?)");
                return Compare(d, path, got, expected);
            }
            if (!await target.ExistsAsync(path, limit.Token).ConfigureAwait(false)) return new(d.Name, path, FleetState.Missing, null, "Not there");
            var hash = await target.RemoteSha256Async(path, limit.Token).ConfigureAwait(false);
            return hash == null
                ? new(d.Name, path, FleetState.NotChecked, null, "There, but this server can't compute a SHA-256")
                : Compare(d, path, hash.ToLowerInvariant(), sha256);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(d.Name, path, FleetState.Error, null, "No answer within 3 minutes");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            /* Any connection or server error is that device's result; the others carry on. */
            return new(d.Name, path, FleetState.Error, null, ex.Message);
        }
    }

    private static FleetCheckResult Compare(DestinationProfile d, string path, string got, string expected) =>
        string.Equals(got, expected, StringComparison.OrdinalIgnoreCase)
            ? new(d.Name, path, FleetState.Same, got, "Same file")
            : new(d.Name, path, FleetState.Different, got, "A different file");

    public static string Csv(IEnumerable<FleetCheckResult> results, string file, string sha256)
    {
        var sb = new StringBuilder("device,path,result,hash,note,file,expected_sha256\n");
        foreach (var r in results)
            sb.AppendLine(string.Join(",", new[] { r.Device, r.Path, r.State.ToString(), r.Hash ?? "", r.Note, file, sha256 }.Select(DeliveryReport.Cell)));
        return sb.ToString();
    }
}

// ---- Config backups ------------------------------------------------------------------------------

/// <summary>A saved backup job: a group of devices, the command that prints the config, how often.</summary>
public sealed class BackupPlan
{
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public string Command { get; set; } = "";
    public int EveryHours { get; set; } = 24;
    public int Keep { get; set; } = 30;
    public bool Enabled { get; set; } = true;
    public DateTime? LastRun { get; set; }

    public bool Due(DateTime now) => Enabled && EveryHours > 0 && (LastRun == null || now - LastRun.Value >= TimeSpan.FromHours(EveryHours));
}

public sealed record BackupPreset(string Name, string Command);

public enum BackupOutcome { Saved, Unchanged, Failed }

public sealed record BackupResult(string Device, BackupOutcome Outcome, string Note, string? File = null);

public sealed record BackupFile(string Path, DateTime Taken, long Size);

/// <summary>
/// Config backups: runs the command that prints a device's configuration over SSH and keeps a copy on this PC
/// when it changed. Lines that change on every read (timestamps, "last changed by") are ignored when deciding
/// whether it changed, but kept in the copy.
/// </summary>
public static class ConfigBackup
{
    public const int MaxBytes = 32 * 1024 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    public static readonly BackupPreset[] Presets =
    {
        new("Nokia SR OS", "admin show configuration"),
        new("Juniper Junos", "show configuration | display set"),
        new("Cisco IOS / IOS-XE / NX-OS", "show running-config"),
        new("Arista EOS", "show running-config"),
        new("Nokia SR Linux", "info flat from running"),
    };

    /* Lines whose content changes with every read, by prefix (after trimming). */
    private static readonly string[] Volatile =
    {
        "# Generated", "# Finished", "# Last modified", "## Last commit:", "## Last changed:",
        "! Last configuration change", "! NVRAM config last updated", "! Time:", "Building configuration", "Current configuration :",
    };

    public static string Folder(string device) => Path.Combine(AppPaths.Root, "backups", SafeName(device));

    public static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) || c is '/' or '\\' or ':' ? '_' : c).ToArray()).Trim(' ', '.');
        return s.Length == 0 ? "device" : s.Length > 80 ? s[..80] : s;
    }

    public static void CheckCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) throw new ArgumentException("Type the command that prints the configuration.");
        if (command.Any(char.IsControl)) throw new ArgumentException("The command must be one line.");
    }

    /// <summary>The config without lines that change on every read, for deciding whether it changed.</summary>
    public static string Normalize(string config) =>
        string.Join("\n", config.Replace("\r", "").Split('\n')
            .Where(l => !Volatile.Any(v => l.TrimStart().StartsWith(v, StringComparison.OrdinalIgnoreCase)))
            .Select(l => l.TrimEnd()));

    public static List<BackupFile> List(string device)
    {
        var folder = Folder(device);
        if (!Directory.Exists(folder)) return new();
        return new DirectoryInfo(folder).EnumerateFiles("*.txt")
            .Select(f => new BackupFile(f.FullName, f.LastWriteTime, f.Length))
            .OrderByDescending(f => f.Path, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Saves the config when it differs from the newest copy; keeps the newest <paramref name="keep"/> copies.</summary>
    public static BackupResult Store(string device, string config, int keep, DateTime now)
    {
        if (config.Length > MaxBytes) return new(device, BackupOutcome.Failed, "The answer was larger than 32 MB; not kept.");
        if (string.IsNullOrWhiteSpace(config)) return new(device, BackupOutcome.Failed, "The device printed nothing.");
        var existing = List(device);
        if (existing.Count > 0 && Normalize(File.ReadAllText(existing[0].Path)) == Normalize(config))
            return new(device, BackupOutcome.Unchanged, "No change since " + existing[0].Taken.ToString("g", CultureInfo.CurrentCulture), existing[0].Path);
        var folder = Folder(device);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt");
        for (var n = 2; File.Exists(file); n++) file = Path.Combine(folder, now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + $"-{n}.txt");
        File.WriteAllText(file, config);
        foreach (var old in List(device).Skip(Math.Max(1, keep)))
        {
            try { File.Delete(old.Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return new(device, BackupOutcome.Saved, existing.Count == 0 ? "First copy" : "Changed", file);
    }

    public static async Task<BackupResult> TakeAsync(DestinationProfile d, Func<DestinationProfile, IDeliveryTarget> connect, string command, int keep, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        try
        {
            CheckCommand(command);
            await using var target = connect(d);
            if (target is not IDeviceCheck shell) return new(d.Name, BackupOutcome.Failed, "Needs an SSH (SFTP or SCP) server.");
            await target.PreflightAsync(0, limit.Token).ConfigureAwait(false);
            var output = await shell.RunCheckAsync(command, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            if (output == null) return new(d.Name, BackupOutcome.Failed, "The command failed, or the device doesn't allow commands over SSH this way.");
            return Store(d.Name, output, keep, DateTime.Now);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(d.Name, BackupOutcome.Failed, "No answer within 3 minutes."); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            /* Any connection or server error is that device's result; the others carry on. */
            return new(d.Name, BackupOutcome.Failed, ex.Message);
        }
    }
}

/// <summary>A line diff (longest common subsequence), for comparing two config copies. Big files fall back to a plain list.</summary>
public static class LineDiff
{
    public const int MaxCells = 25_000_000;

    public enum Kind { Same, Added, Removed }

    public static List<(Kind Kind, string Text)> Compare(string before, string after)
    {
        var a = before.Replace("\r", "").Split('\n');
        var b = after.Replace("\r", "").Split('\n');
        /* Same start and end are cut off first, so a small change in a big file stays cheap. */
        var start = 0;
        while (start < a.Length && start < b.Length && a[start] == b[start]) start++;
        var endA = a.Length;
        var endB = b.Length;
        while (endA > start && endB > start && a[endA - 1] == b[endB - 1]) { endA--; endB--; }
        var result = a.Take(start).Select(l => (Kind.Same, l)).ToList();
        var n = endA - start;
        var m = endB - start;
        if ((long)n * m > MaxCells)
        {
            result.AddRange(a.Skip(start).Take(n).Select(l => (Kind.Removed, l)));
            result.AddRange(b.Skip(start).Take(m).Select(l => (Kind.Added, l)));
        }
        else
        {
            var lcs = new int[n + 1, m + 1];
            for (var i = n - 1; i >= 0; i--)
                for (var j = m - 1; j >= 0; j--)
                    lcs[i, j] = a[start + i] == b[start + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            int x = 0, y = 0;
            while (x < n && y < m)
            {
                if (a[start + x] == b[start + y]) { result.Add((Kind.Same, a[start + x])); x++; y++; }
                else if (lcs[x + 1, y] >= lcs[x, y + 1]) { result.Add((Kind.Removed, a[start + x])); x++; }
                else { result.Add((Kind.Added, b[start + y])); y++; }
            }
            while (x < n) result.Add((Kind.Removed, a[start + x++]));
            while (y < m) result.Add((Kind.Added, b[start + y++]));
        }
        result.AddRange(a.Skip(endA).Select(l => (Kind.Same, l)));
        return result;
    }
}

// ---- Lab server and ZTP --------------------------------------------------------------------------

/// <summary>What to put in a DHCP server so devices booting with ZTP fetch a file from the lab server.</summary>
public static class ZtpHints
{
    public static string Option66(IPAddress server) => server.ToString();

    /// <summary>Option 67: the bare name for TFTP, the full address for HTTP.</summary>
    public static string Option67(IPAddress server, string file, bool http, int httpPort) =>
        http ? $"http://{server}:{httpPort.ToString(CultureInfo.InvariantCulture)}/{Uri.EscapeDataString(file)}" : file;

    /// <summary>The same as lines for an ISC dhcpd or Kea config, to copy.</summary>
    public static string DhcpdLines(IPAddress server, string file, bool http, int httpPort) =>
        $"option tftp-server-name \"{Option66(server)}\";\noption bootfile-name \"{Option67(server, file, http, httpPort)}\";";
}

// ---- Device import -------------------------------------------------------------------------------

/// <summary>
/// Devices from a containerlab lab (its topology-data.json, or the .clab.yml) or a CSV, as servers in a group.
/// Only names, addresses and kinds are read; never passwords.
/// </summary>
public static class DeviceImport
{
    public const int MaxDevices = 500;

    /// <summary>containerlab's clab-&lt;lab&gt;/topology-data.json, which has the addresses containerlab gave out.</summary>
    public static List<DestinationProfile> FromTopologyData(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var list = new List<DestinationProfile>();
        if (!doc.RootElement.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Object) return list;
        foreach (var node in nodes.EnumerateObject().Take(MaxDevices))
        {
            var v = node.Value;
            string? Get(string name) => v.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            var host = Get("mgmt-ipv4-address") is { Length: > 0 } v4 ? v4 : Get("mgmt-ipv6-address");
            if (string.IsNullOrEmpty(host)) continue;
            list.Add(Device(Get("shortname") ?? node.Name, host, Get("kind") ?? ""));
        }
        return list;
    }

    /// <summary>
    /// A .clab.yml: the nodes under topology › nodes with a fixed mgmt-ipv4 (or mgmt_ipv4). Nodes without one
    /// get their address only when the lab runs, so they are skipped; use topology-data.json for those.
    /// </summary>
    public static List<DestinationProfile> FromClabYaml(string yaml)
    {
        var list = new List<DestinationProfile>();
        var lines = yaml.Replace("\r", "").Split('\n');
        int? nodesIndent = null, nodeIndent = null;
        string? name = null, kind = null, host = null, defaultKind = null;
        var inTopology = false;
        void Flush()
        {
            if (name != null && host != null && list.Count < MaxDevices) list.Add(Device(name, host, kind ?? defaultKind ?? ""));
            name = kind = host = null;
        }
        foreach (var raw in lines)
        {
            var hash = raw.IndexOf(" #", StringComparison.Ordinal);
            var line = (hash >= 0 ? raw[..hash] : raw).TrimEnd();
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith('#') || line.TrimStart().StartsWith('-')) continue;
            var indent = line.Length - line.TrimStart().Length;
            var text = line.Trim();
            if (indent == 0)
            {
                Flush();
                inTopology = text == "topology:";
                nodesIndent = nodeIndent = null;
                continue;
            }
            if (!inTopology) continue;
            if (nodesIndent == null)
            {
                if (text == "nodes:") nodesIndent = indent;
                else if (text.StartsWith("kind:", StringComparison.Ordinal)) defaultKind ??= Value(text);
                continue;
            }
            if (indent <= nodesIndent)
            {
                /* Left the nodes block (links:, defaults: ...). */
                Flush();
                nodesIndent = nodeIndent = null;
                if (text.StartsWith("kind:", StringComparison.Ordinal)) defaultKind ??= Value(text);
                continue;
            }
            if (nodeIndent == null || indent <= nodeIndent)
            {
                Flush();
                nodeIndent = indent;
                if (text.EndsWith(':')) name = text.TrimEnd(':').Trim().Trim('"', '\'');
                continue;
            }
            if (text.StartsWith("kind:", StringComparison.Ordinal)) kind = Value(text);
            else if (text.StartsWith("mgmt-ipv4:", StringComparison.Ordinal) || text.StartsWith("mgmt_ipv4:", StringComparison.Ordinal)) host = Value(text);
        }
        Flush();
        return list;
    }

    private static string Value(string text) => text[(text.IndexOf(':') + 1)..].Trim().Trim('"', '\'');

    /// <summary>CSV with a header: name,host[,port][,user][,kind][,folder]. Only the first two are needed.</summary>
    public static List<DestinationProfile> FromCsv(string csv)
    {
        var lines = csv.Replace("\r", "").Split('\n').Where(l => l.Trim().Length > 0).ToList();
        if (lines.Count < 2) return new();
        var header = lines[0].Split(',').Select(h => h.Trim().ToLowerInvariant()).ToList();
        int Col(string n) => header.IndexOf(n);
        var list = new List<DestinationProfile>();
        foreach (var line in lines.Skip(1).Take(MaxDevices))
        {
            var cells = line.Split(',').Select(c => c.Trim().Trim('"')).ToList();
            string? Cell(string n) => Col(n) is var i and >= 0 && i < cells.Count && cells[i].Length > 0 ? cells[i] : null;
            if (Cell("host") is not { } host) continue;
            var d = Device(Cell("name") ?? host, host, Cell("kind") ?? "");
            if (Cell("port") is { } port && int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536) d.Port = p;
            if (Cell("user") is { } user) d.Username = user;
            if (Cell("folder") is { } folder) d.RemoteFolder = folder;
            list.Add(d);
        }
        return list;
    }

    /// <summary>A server for one device, with the folder, user and check command its kind usually has.</summary>
    public static DestinationProfile Device(string name, string host, string kind)
    {
        var k = kind.ToLowerInvariant();
        var d = new DestinationProfile { Name = name.Trim(), Host = host.Trim(), Port = 22, Protocol = DeliveryProtocol.Sftp, Username = "admin" };
        if (k.Contains("juniper") || k.Contains("vjunos") || k.Contains("vmx") || k.Contains("vsrx") || k.Contains("crpd"))
        {
            d.RemoteFolder = "/var/tmp";
            d.DeviceCheckCommand = "file checksum sha-256 {path}";
        }
        else if (k.Contains("cisco") || k.Contains("csr") || k.Contains("xrv") || k.Contains("c8000") || k.Contains("cat9kv"))
        {
            d.RemoteFolder = "/";
            d.DeviceCheckCommand = "verify /sha512 {path}";
            d.DeviceCheckHash = DeviceHash.Sha512;
        }
        else if (k.Contains("sros") || k.Contains("vr-sros"))
        {
            d.RemoteFolder = "cf3:/";
            /* SR OS has no SHA-256 command; the delivery reads the file back to check it. */
            d.AllowRemoteHashCommand = false;
        }
        else if (k is "linux" or "srl" or "nokia_srlinux" || k.Contains("linux") || k.Contains("srl"))
        {
            d.RemoteFolder = "/tmp";
            d.Username = k.Contains("srl") ? "admin" : "root";
        }
        return d;
    }
}
