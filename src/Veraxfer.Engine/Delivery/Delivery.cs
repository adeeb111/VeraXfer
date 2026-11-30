namespace Veraxfer.Engine.Delivery;

/// <summary>
/// Transactional delivery contracts. Implementations (SFTP, SCP, FTP/FTPS) arrive in
/// milestone M4; SSH.NET and FluentFTP are added then. The order of steps is fixed:
/// a file is published only after it has been verified at the destination.
/// </summary>
public enum DeliveryStep { Preflight, SkipIfPresent, Stage, VerifyRemote, Backup, Publish, Record }

public enum RemoteHashMethod { None, SshExecSha256, FtpHashCommand, ReadBackCompare }

/// <summary>What a destination can actually do, discovered at preflight, never assumed.</summary>
public sealed record DestinationCapabilities(
    bool Resume,
    RemoteHashMethod HashMethod,
    bool AtomicReplace,
    bool FreeSpaceCheck,
    bool HostKeyVerified);

public sealed record DestinationProfile(
    string Name,
    string Protocol,          // sftp | scp | ftp | ftps
    string Host,
    int Port,
    string RemoteFolder,
    string? JumpHost,
    string? LinkId,           // per-destination link, e.g. internal servers over Ethernet
    string MinimumVerification = "Verified");

public sealed record PreflightResult(bool Ok, DestinationCapabilities? Capabilities, string Message);

public interface IDeliveryTarget
{
    DestinationProfile Profile { get; }

    /// <summary>Connectivity, authentication, strict host key, permissions, free space, capabilities.</summary>
    Task<PreflightResult> PreflightAsync(CancellationToken ct);

    Task<bool> AlreadyHasAsync(string remoteName, string sha256, CancellationToken ct);

    /// <summary>Uploads under an unpredictable job-specific temporary name.</summary>
    Task<string> StageAsync(string localPath, IProgress<long> progress, CancellationToken ct);

    Task<string?> RemoteSha256Async(string remotePath, CancellationToken ct);

    /// <summary>Copies the current file aside; the original stays at its name.</summary>
    Task BackupAsync(string remoteName, CancellationToken ct);

    /// <summary>Atomic overwrite rename where supported (posix-rename@openssh.com).</summary>
    Task PublishAsync(string stagedPath, string remoteName, CancellationToken ct);
}
