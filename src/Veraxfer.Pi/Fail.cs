using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Veraxfer.Engine.Delivery;

namespace Veraxfer.Pi;

/// <summary>A job that didn't work out: a code for the program that called, and one plain sentence for a person.</summary>
internal sealed class Fail(string code, string say, Exception? inner = null) : Exception(say, inner)
{
    public string Code { get; } = code;

    /// <summary>Every code there is, with the exit code of the program. The README lists the same ones; a test compares them.</summary>
    public static readonly IReadOnlyDictionary<string, int> Codes = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["ok"] = 0, ["failed"] = 1, ["bad-job"] = 2, ["unchecked"] = 10, ["cancelled"] = 11,
        ["offline"] = 20, ["connection-lost"] = 21, ["sign-in"] = 22, ["server-key-changed"] = 23, ["certificate"] = 24, ["no-permission"] = 25,
        ["no-space-there"] = 26, ["no-space-here"] = 27, ["damaged"] = 30, ["mismatch"] = 31, ["not-found"] = 32, ["no-folder"] = 33,
        ["exists"] = 34, ["changed"] = 35, ["busy"] = 36, ["secret-file"] = 37, ["server-error"] = 38,
    };

    private const int NoSpace = 28;

    /// <param name="who">The other side, as the job names it.</param>
    /// <param name="connected">Whether it had answered before: then the line dropped, else it was never there.</param>
    public static Fail From(Exception ex, string who, bool connected)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is Fail f) return f;
            var type = e.GetType().FullName ?? "";
            switch (e)
            {
                case NotEnoughSpaceException: return new("no-space-there", $"There isn't enough free space at {who}.", ex);
                case HostKeyRejectedException: return new("server-key-changed", $"{who} shows another key than the first time. It may have been set up again, or something is in between. Nothing was sent.", ex);
                case FileChangedException: return new("changed", "The file changed while it was being sent. Start the job again.", ex);
                case AuthenticationException when connected || e.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("RemoteCertificate", StringComparison.Ordinal):
                    return new("certificate", $"{who} couldn't prove who it is, so nothing was sent. ({e.Message})", ex);
                case AuthenticationException: return new("failed", "Something went wrong that this program doesn't know. The detail says what.", ex);
                case IOException io when (io.HResult & 0xFFFF) == NoSpace: return new("no-space-here", "The disk of this Pi is full.", ex);
                case HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }: return new("certificate", $"{who} couldn't prove who it is, so nothing was sent.", ex);
                case HttpRequestException { StatusCode: { } status }: return Status(status, who, ex);
            }
            if (type is "Renci.SshNet.Common.SshAuthenticationException") return new("sign-in", $"{who} refused the user name, password or key.", ex);
            if (type is "Renci.SshNet.Common.SftpPermissionDeniedException") return new("no-permission", $"{who} doesn't allow that in this folder.", ex);
            if (type is "Renci.SshNet.Common.SftpPathNotFoundException") return new("no-folder", $"The folder isn't there at {who}.", ex);
        }
        /* The engine's own fixed sentences. The tests against real servers hold them to this. */
        var m = ex.Message;
        if (ex is UnauthorizedAccessException)
            return m.Contains("No write permission", StringComparison.Ordinal) ? new("no-permission", $"{who} doesn't let this user write in that folder.", ex)
                : m.Contains("refused", StringComparison.Ordinal) || m.Contains("passphrase", StringComparison.Ordinal) || m.Contains("No password", StringComparison.Ordinal) || m.Contains("No secret key", StringComparison.Ordinal) || m.Contains("key file", StringComparison.Ordinal)
                    ? new("sign-in", $"{who} refused the user name, password or key.", ex)
                    : new("no-permission", "This user may not read or write that file or folder.", ex);
        if (m.Contains("does not exist", StringComparison.Ordinal)) return new("no-folder", $"The folder isn't there at {who}.", ex);
        /* "nas answered 507 InsufficientStorage to PUT /x" (WebDAV), "store answered AccessDenied." (S3) */
        if (m.Contains(" answered ", StringComparison.Ordinal))
        {
            var word = m[(m.IndexOf(" answered ", StringComparison.Ordinal) + 10)..].Split(' ', '.')[0];
            if (int.TryParse(word, out var code)) return Status((HttpStatusCode)code, who, ex);
            return (word.Length <= 64 && word.All(char.IsAsciiLetterOrDigit) ? word : "unknown") switch
            {
                "AccessDenied" or "Forbidden" or "AllAccessDisabled" => new("no-permission", $"{who} doesn't allow that with this key.", ex),
                "NoSuchBucket" => new("no-folder", $"The bucket isn't there at {who}.", ex),
                "NoSuchKey" or "NotFound" => new("not-found", $"The file isn't there at {who}.", ex),
                "XMinioStorageFull" or "InsufficientStorage" => new("no-space-there", $"There isn't enough free space at {who}.", ex),
                "BadDigest" or "XAmzContentChecksumMismatch" => new("damaged", $"The copy arrived damaged at {who} and was refused there.", ex),
                var w => new("server-error", $"{who} answered with an error: {w}.", ex),
            };
        }
        for (var e = ex; e != null; e = e.InnerException)
        {
            var type = e.GetType().FullName ?? "";
            if (e is SocketException or TimeoutException or HttpRequestException or HttpIOException or EndOfStreamException or ObjectDisposedException
                || type is "Renci.SshNet.Common.SshConnectionException" or "Renci.SshNet.Common.SshOperationTimeoutException" or "Renci.SshNet.Common.ProxyException")
                return connected ? new("connection-lost", $"The connection to {who} was lost. Start the same job again to go on.", ex) : Offline(who, ex);
        }
        return new("failed", "Something went wrong that this program doesn't know. The detail says what.", ex);
    }

    public static Fail Offline(string who, Exception? ex = null) => new("offline", $"{who} doesn't answer. It is switched off, asleep or not on this network.", ex);

    public static Fail Status(HttpStatusCode status, string who, Exception? ex = null) => (int)status switch
    {
        401 => new("sign-in", $"{who} refused the sign-in.", ex),
        403 => new("no-permission", $"{who} doesn't allow that with this sign-in.", ex),
        404 or 410 => new("not-found", $"It isn't there at {who}.", ex),
        409 => new("no-folder", $"The folder isn't there at {who}.", ex),
        413 => new("server-error", $"{who} doesn't take a file this large. There is a limit in its settings.", ex),
        507 => new("no-space-there", $"There isn't enough free space at {who}.", ex),
        var n => new("server-error", $"{who} answered with error {n}.", ex),
    };
}
