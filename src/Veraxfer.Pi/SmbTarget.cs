using System.Net;
using System.Security.Cryptography;
using SMBLibrary;
using SMBLibrary.Client;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Download;

namespace Veraxfer.Pi;

/// <summary>
/// A Windows share (SMB 2 and 3) spoken to directly, as a normal user: nothing is mounted. The folder is "/share/folder".
/// The server can't work out a SHA-256, so the file is read back and compared.
/// </summary>
internal sealed class SmbTarget(DestinationProfile profile, string? domain, string password) : IDeliveryTarget, IParallelUpload, IPieceWriter
{
    private SMB2Client? _client;
    private ISMBFileStore? _share;
    private object? _piece;
    private string _piecePath = "";

    public DestinationProfile Profile { get; } = profile;
    /// <summary>The share decides, and doesn't tell: not claimed.</summary>
    public bool Encrypted => false;
    public RateLimiter? UploadLimiter { get; init; }
    public RateLimiter? DownloadLimiter { get; init; }

    private string Share => Profile.RemoteFolder.TrimStart('/').Split('/')[0];

    /// <summary>The library waits on this thread. Cancelled, the job goes on ending while that call runs out by itself.</summary>
    private static Task<T> Io<T>(Func<T> work, CancellationToken ct) => Task.Run(work, CancellationToken.None).WaitAsync(ct);
    private static Task Io(Action work, CancellationToken ct) => Task.Run(work, CancellationToken.None).WaitAsync(ct);

    private string Inside(string remotePath)
    {
        RemotePath.CheckText(remotePath, "path");
        var parts = remotePath.TrimStart('/').Split('/').Skip(1).Where(p => p.Length > 0).ToArray();
        foreach (var p in parts)
            if (p is "." or ".." || p.IndexOfAny(['<', '>', ':', '"', '|', '?', '*', '\\']) >= 0 || p.EndsWith('.') || p.EndsWith(' '))
                throw new Fail("bad-job", $"Windows doesn't allow the name {RemotePath.Printable(p)}.");
        return string.Join('\\', parts);
    }

    private Exception Said(NTStatus s, string doing)
    {
        var who = Profile.Name;
        return s switch
        {
            NTStatus.STATUS_LOGON_FAILURE or NTStatus.STATUS_WRONG_PASSWORD or NTStatus.STATUS_ACCOUNT_DISABLED or NTStatus.STATUS_ACCOUNT_LOCKED_OUT or NTStatus.STATUS_ACCOUNT_RESTRICTION
                or NTStatus.STATUS_ACCOUNT_EXPIRED or NTStatus.STATUS_PASSWORD_EXPIRED or NTStatus.STATUS_PASSWORD_MUST_CHANGE or NTStatus.STATUS_LOGON_TYPE_NOT_GRANTED
                => new Fail("sign-in", $"{who} refused the user name or password."),
            NTStatus.STATUS_ACCESS_DENIED or NTStatus.STATUS_MEDIA_WRITE_PROTECTED => new Fail("no-permission", $"{who} doesn't let this user {doing} there."),
            NTStatus.STATUS_BAD_NETWORK_NAME => new Fail("no-folder", $"{who} has no share with that name."),
            NTStatus.STATUS_OBJECT_PATH_NOT_FOUND or NTStatus.STATUS_NOT_A_DIRECTORY => new Fail("no-folder", $"The folder isn't there at {who}."),
            NTStatus.STATUS_OBJECT_NAME_NOT_FOUND or NTStatus.STATUS_NO_SUCH_FILE => new Fail("not-found", $"The file isn't there at {who}."),
            NTStatus.STATUS_SHARING_VIOLATION or NTStatus.STATUS_FILE_LOCK_CONFLICT => new Fail("busy", $"Another program has the file open at {who}. Try again later."),
            NTStatus.STATUS_DISK_FULL => new Fail("no-space-there", $"There isn't enough free space at {who}."),
            /* What the library answers when no answer came. */
            NTStatus.STATUS_INVALID_SMB or NTStatus.STATUS_IO_TIMEOUT or NTStatus.STATUS_USER_SESSION_DELETED => new Fail("connection-lost", $"The connection to {who} was lost. Start the same job again to go on."),
            _ => new Fail("server-error", $"{who} couldn't {doing}: {s}."),
        };
    }

    private void Must(NTStatus s, string doing) { if (s != NTStatus.STATUS_SUCCESS) throw Said(s, doing); }

    /// <summary>
    /// Every message signed with a key that only comes from the password: whoever sits in between can't change a byte, and
    /// a false server can't say "it arrived". Every Windows and Samba can do it. The library has no setting for it.
    /// </summary>
    private static readonly System.Reflection.FieldInfo Signing = typeof(SMB2Client).GetField("m_signingRequired", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
        ?? throw new MissingFieldException("SMB2Client", "m_signingRequired");
    /// <summary>A minute for each answer instead of 5 seconds: a disk that has to spin up first is no lost connection. A dead line is noticed by the watch over it.</summary>
    private static readonly System.Reflection.FieldInfo Patience = typeof(SMB2Client).GetField("m_responseTimeoutInMilliseconds", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
        ?? throw new MissingFieldException("SMB2Client", "m_responseTimeoutInMilliseconds");
    internal static void SignAlways(SMB2Client client) => Signing.SetValue(client, true);

    private ISMBFileStore Open()
    {
        if (_share != null) return _share;
        var client = new SMB2Client();
        _client = client;
        var address = IPAddress.TryParse(Profile.Host, out var ip) ? ip : Dns.GetHostAddresses(Profile.Host).OrderBy(a => a.AddressFamily).FirstOrDefault() ?? throw Fail.Offline(Profile.Name);
        if (!client.Connect(address, SMBTransportType.DirectTCPTransport)) throw Fail.Offline(Profile.Name);
        SignAlways(client);
        Patience.SetValue(client, 60_000);
        Must(client.Login(domain ?? "", Profile.Username, password), "sign in");
        /* Let in as a guest, or by somebody who doesn't know the password either: then nothing it says can be believed. */
        if (Signing.GetValue(client) is not true) throw new Fail("sign-in", $"{Profile.Name} let us in without proving who it is (as a guest). Use a user with a password there.");
        var share = client.TreeConnect(Share, out var status);
        Must(status, "open the share");
        return _share = share;
    }

    /// <summary>After a cut the server may think for minutes that the first connection still has the file open. One job at a time is seen to here.</summary>
    private const ShareAccess Shared = ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete;

    private object Create(string path, AccessMask access, CreateDisposition how, CreateOptions options, string doing)
    {
        var status = Open().CreateFile(out var handle, out _, path, access, SMBLibrary.FileAttributes.Normal, Shared, how, options | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT, null);
        Must(status, doing);
        return handle;
    }

    private const AccessMask Reading = AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE, Writing = AccessMask.GENERIC_WRITE | AccessMask.SYNCHRONIZE;

    private T With<T>(string path, AccessMask access, CreateDisposition how, CreateOptions options, string doing, Func<object, T> work)
    {
        var h = Create(path, access, how, options, doing);
        try { return work(h); }
        finally { Open().CloseFile(h); }
    }

    private FileNetworkOpenInformation? Info(string remotePath)
    {
        var status = Open().CreateFile(out var h, out _, Inside(remotePath), (AccessMask)FileAccessMask.FILE_READ_ATTRIBUTES | AccessMask.SYNCHRONIZE, 0, ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete,
            CreateDisposition.FILE_OPEN, CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT, null);
        if (status is NTStatus.STATUS_OBJECT_NAME_NOT_FOUND or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND or NTStatus.STATUS_NO_SUCH_FILE) return null;
        Must(status, "look at the file");
        try
        {
            Must(Open().GetFileInformation(out var i, h, FileInformationClass.FileNetworkOpenInformation), "look at the file");
            return (FileNetworkOpenInformation)i;
        }
        finally { Open().CloseFile(h); }
    }

    public Task<DestinationCapabilities> PreflightAsync(long neededBytes, CancellationToken ct) => Io(() =>
    {
        if (Info(Profile.RemoteFolder) is not { IsDirectory: true }) throw new Fail("no-folder", $"The folder isn't there at {Profile.Name}.");
        var probe = Inside(RemotePath.Combine(Profile.RemoteFolder, $".vx-probe-{Guid.NewGuid():N}"));
        With(probe, Writing | AccessMask.DELETE, CreateDisposition.FILE_CREATE, CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_DELETE_ON_CLOSE, "write", h =>
        {
            Must(Open().WriteFile(out _, h, 0, "ok"u8.ToArray()), "write");
            return true;
        });
        long? free = null;
        if (Open().GetFileSystemInformation(out var fs, FileSystemInformationClass.FileFsFullSizeInformation) == NTStatus.STATUS_SUCCESS && fs is FileFsFullSizeInformation f)
            free = f.CallerAvailableAllocationUnits * f.SectorsPerAllocationUnit * f.BytesPerSector;
        return new DestinationCapabilities(Resume: false, RemoteHashMethod.ReadBackCompare, AtomicReplace: true, free, "", "Windows file sharing (SMB)");
    }, ct);

    public Task<bool> ExistsAsync(string remotePath, CancellationToken ct) => Io(() => Info(remotePath) != null, ct);
    public Task<long?> RemoteSizeAsync(string remotePath, CancellationToken ct) => Io(() => Info(remotePath)?.EndOfFile, ct);

    public Task<DateTime?> RemoteModifiedAsync(string remotePath, CancellationToken ct) => Io(() => Info(remotePath)?.LastWriteTime, ct);

    /// <summary>Every block of the file, in order.</summary>
    private void Blocks(string remotePath, long from, Action<byte[]> block, CancellationToken ct) =>
        With(Inside(remotePath), Reading, CreateDisposition.FILE_OPEN, CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SEQUENTIAL_ONLY, "read the file", h =>
        {
            var most = (int)Math.Min(Open().MaxReadSize, 1 << 20);
            for (var at = from; ;)
            {
                ct.ThrowIfCancellationRequested();
                var status = Open().ReadFile(out var data, h, at, most);
                if (status == NTStatus.STATUS_END_OF_FILE || status == NTStatus.STATUS_SUCCESS && data.Length == 0) return true;
                Must(status, "read the file");
                DownloadLimiter?.WaitAsync(data.Length, ct).AsTask().GetAwaiter().GetResult();
                block(data);
                at += data.Length;
            }
        });

    /// <summary>How far reading back is, for the progress line.</summary>
    public Action<long>? ReadBack { get; set; }

    public Task<string?> RemoteSha256Async(string remotePath, CancellationToken ct) => Io<string?>(() =>
    {
        if (Info(remotePath) == null) return null;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var at = 0L;
        Blocks(remotePath, 0, d => { sha.AppendData(d); ReadBack?.Invoke(at += d.Length); }, ct);
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }, ct);

    private void Write(object handle, long at, ReadOnlySpan<byte> data)
    {
        var most = (int)Math.Min(Open().MaxWriteSize, 1 << 20);
        for (var i = 0; i < data.Length;)
        {
            var part = data.Slice(i, Math.Min(most, data.Length - i)).ToArray();
            Must(Open().WriteFile(out var n, handle, at + i, part), "write");
            if (n <= 0) throw new Fail("server-error", $"{Profile.Name} took nothing.");
            i += n;
        }
    }

    public Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct) => Io(() =>
        With(Inside(remotePath), Writing, CreateDisposition.FILE_OVERWRITE_IF, CreateOptions.FILE_NON_DIRECTORY_FILE, "write", h =>
        {
            using var file = File.OpenRead(localPath);
            var b = new byte[1 << 20];
            var at = 0L;
            for (int n; (n = file.Read(b)) > 0; at += n, progress?.Report(at))
            {
                ct.ThrowIfCancellationRequested();
                UploadLimiter?.WaitAsync(n, ct).AsTask().GetAwaiter().GetResult();
                Write(h, at, b.AsSpan(0, n));
            }
            Must(Open().FlushFileBuffers(h), "write");
            return true;
        }), ct);

    // ---- a big file piece by piece, so it can go on where it stopped ----

    public bool WantsParallel(long size) => size >= 8L << 20;
    public long PieceSize(long size) => Math.Max(2L << 20, (size + 4095) / 4096);
    public int MaxConnections => 1;

    public Task BeginAsync(string remotePath, long size, UploadRecord record, bool resume, CancellationToken ct) => Io(() =>
    {
        _piecePath = Inside(remotePath);
        _piece = Create(_piecePath, Writing, resume ? CreateDisposition.FILE_OPEN : CreateDisposition.FILE_OVERWRITE_IF, CreateOptions.FILE_NON_DIRECTORY_FILE, "write");
    }, ct);

    public Task<IPieceWriter> OpenWriterAsync(CancellationToken ct) => Task.FromResult<IPieceWriter>(this);

    public Task<string?> WriteAsync(string remotePath, int index, long offset, ReadOnlyMemory<byte> data, string sha256Base64, CancellationToken ct) => Io<string?>(() =>
    {
        Write(_piece!, offset, data.Span);
        return null;
    }, ct);

    public Task FinishAsync(string remotePath, UploadRecord record, CancellationToken ct) => Io(() =>
    {
        Must(Open().FlushFileBuffers(_piece), "write");
        Open().CloseFile(_piece);
        _piece = null;
    }, ct);

    public Task AbortAsync(string remotePath, UploadRecord record, CancellationToken ct) => Task.CompletedTask;

    public Task CopyAsync(string from, string to, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>A rename on the server that takes the old file's place in one step.</summary>
    public Task<bool> PublishAsync(string stagedPath, string finalPath, CancellationToken ct) => Io(() =>
        With(Inside(stagedPath), AccessMask.DELETE | AccessMask.SYNCHRONIZE, CreateDisposition.FILE_OPEN, CreateOptions.FILE_NON_DIRECTORY_FILE, "rename", h =>
        {
            Must(Open().SetFileInformation(h, new FileRenameInformationType2 { ReplaceIfExists = true, FileName = Inside(finalPath) }), "give the file its name");
            return true;
        }), ct);

    public Task DeleteAsync(string remotePath, CancellationToken ct) => Io(() =>
    {
        if (Info(remotePath) == null) return;
        With(Inside(remotePath), AccessMask.DELETE | AccessMask.SYNCHRONIZE, CreateDisposition.FILE_OPEN, CreateOptions.FILE_NON_DIRECTORY_FILE, "delete", h =>
        {
            Must(Open().SetFileInformation(h, new FileDispositionInformation { DeletePending = true }), "delete");
            return true;
        });
    }, ct);

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string folder, CancellationToken ct) => Io<IReadOnlyList<RemoteEntry>>(() =>
        With(Inside(folder), (AccessMask)DirectoryAccessMask.FILE_LIST_DIRECTORY | AccessMask.SYNCHRONIZE, CreateDisposition.FILE_OPEN, CreateOptions.FILE_DIRECTORY_FILE, "read the folder", h =>
        {
            var status = Open().QueryDirectory(out var found, h, "*", FileInformationClass.FileDirectoryInformation);
            if (status is not (NTStatus.STATUS_SUCCESS or NTStatus.STATUS_NO_MORE_FILES)) throw Said(status, "read the folder");
            return found.OfType<FileDirectoryInformation>().Where(f => f.FileName is not ("." or "..") && !f.FileName.Any(char.IsControl) && f.FileName.IndexOfAny(['/', '\\']) < 0)
                .Select(f => new RemoteEntry(f.FileName, RemotePath.Combine(folder, f.FileName), f.FileAttributes.HasFlag(SMBLibrary.FileAttributes.Directory), f.EndOfFile, f.LastWriteTime,
                    IsLink: f.FileAttributes.HasFlag(SMBLibrary.FileAttributes.ReparsePoint))).ToList();
        }), ct);

    public Task CreateFolderAsync(string remotePath, CancellationToken ct) => Io(() =>
        With(Inside(remotePath), (AccessMask)DirectoryAccessMask.FILE_LIST_DIRECTORY | AccessMask.SYNCHRONIZE, CreateDisposition.FILE_OPEN_IF, CreateOptions.FILE_DIRECTORY_FILE, "make a folder", _ => true), ct);

    public Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, long resumeFrom = 0) => throw new NotSupportedException();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>At the end of the job, with a moment's patience: a line that is dead isn't waited for.</summary>
    public void Close()
    {
        try
        {
            Task.Run(() =>
            {
                if (_piece != null) _share?.CloseFile(_piece);
                _share?.Disconnect();
                _client?.Logoff();
                _client?.Disconnect();
            }).Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException) { }
    }
}
