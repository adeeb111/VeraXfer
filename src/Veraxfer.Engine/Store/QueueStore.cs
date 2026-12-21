namespace Veraxfer.Engine.Store;

/// <summary>
/// One unfinished transfer as saved between runs, so the list survives closing VeraXfer or a restart.
/// Never holds cookies, sign-in headers or passwords: a download that needed them comes back
/// paused, and the browser (or you) sends them again.
/// </summary>
public sealed class SavedJob
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = "";
    public string State { get; set; } = "";
    public DateTime Added { get; set; }

    /* Downloads */
    public string? Url { get; set; }
    public string? OutputFolder { get; set; }
    public string? FileName { get; set; }
    public string? ExpectedSha256 { get; set; }
    public string? ExpectedSha256Source { get; set; }
    public bool AutoFindHash { get; set; }
    public List<string>? PinnedLinks { get; set; }
    public int MaxConnectionsPerLink { get; set; } = 8;
    public bool RequireSha256 { get; set; }
    public bool? KeepBackup { get; set; }
    public string? Recipe { get; set; }
    public List<string>? Mirrors { get; set; }
    public bool WaitForSchedule { get; set; }
    public string? Referrer { get; set; }
    public string? UserAgent { get; set; }
    /// <summary>It had cookies or a sign-in that were deliberately not saved.</summary>
    public bool NeededSession { get; set; }

    /* Uploads and fetches from a server */
    public string? LocalPath { get; set; }
    public string? RemoteServer { get; set; }
    public string? RemoteSource { get; set; }
    /// <summary>Server name → its folder, for each delivery.</summary>
    public Dictionary<string, string>? Folders { get; set; }

    /* Deliveries: by server name; those already done are not repeated. */
    public List<string> DeliverTo { get; set; } = new();
    public List<string> Delivered { get; set; } = new();
    /// <summary>Name and folder on the server for Explorer uploads ("keep both", a subfolder).</summary>
    public string? RemoteName { get; set; }
    public string? RemoteFolder { get; set; }
    /// <summary>Servers whose after-delivery command was approved for this job (asked once, kept across a restart).</summary>
    public List<string>? RunAfter { get; set; }
    /// <summary>
    /// RunAfter is the decision for each server as it stood (every save writes it now). Older saves fall
    /// back to a server's "run without asking", except for a finished download, which may not have earned it.
    /// </summary>
    public bool RunAfterKept { get; set; }
    public int MaxAtOnce { get; set; }
    public int TryFirst { get; set; }
    public Guid? Batch { get; set; }
    public string? BatchName { get; set; }
}

public static class QueueStore
{
    /// <summary>Tests point this at their own folder (the data folder is shared by the whole test run).</summary>
    internal static string? PathOverride { get; set; }

    public static string PathName => PathOverride ?? Path.Combine(AppPaths.Root, "queue.json");

    public static List<SavedJob> Load() => JsonFile.LoadOr(PathName, () => new List<SavedJob>());

    public static void Save(List<SavedJob> jobs) => JsonFile.Save(PathName, jobs);

    /// <summary>
    /// Set by the app to encrypt for this Windows user. Addresses that carry a password (user:password@) or a
    /// query (where signed download tokens live) are saved encrypted, never readable in queue.json.
    /// </summary>
    public static Func<string, string>? Protect { get; set; }
    public static Func<string, string?>? Unprotect { get; set; }
    private const string Sealed = "sealed:";

    public static string Hide(string url) =>
        Protect != null && Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.UserInfo.Length > 0 || u.Query.Length > 1) ? Sealed + Protect(url) : url;

    /// <summary>The address as it was; null when it was sealed and can't be opened here (another Windows account).</summary>
    public static string? Reveal(string? saved)
    {
        if (saved == null || !saved.StartsWith(Sealed, StringComparison.Ordinal)) return saved;
        try { return Unprotect?.Invoke(saved[Sealed.Length..]); }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException) { return null; }
    }
}
