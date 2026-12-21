using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Veraxfer.Remote;

/// <summary>What this PC proves itself with: a certificate it made itself. Other PCs remember it from the day you allowed them.</summary>
internal sealed class Identity : IDisposable
{
    public X509Certificate2 Certificate { get; }
    public string Id { get; }

    private Identity(X509Certificate2 c) => (Certificate, Id) = (c, IdOf(c));

    public static string IdOf(X509Certificate c) => Convert.ToHexString(SHA256.HashData(c.GetRawCertData()));

    /// <param name="protect">Encrypts (true) or decrypts (false) for this Windows user.</param>
    public static Identity Load(string path, Func<byte[], bool, byte[]> protect)
    {
        try { if (File.Exists(path)) return new(Open(protect(File.ReadAllBytes(path), false))); }
        /* Copied from another PC or damaged: a new one is made, and the PCs that knew the old one ask again. */
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException) { }
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ask = new CertificateRequest("CN=VeraXfer", key, HashAlgorithmName.SHA256);
        using var made = ask.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
        var pfx = made.Export(X509ContentType.Pfx);
        var temp = path + ".new";
        File.WriteAllBytes(temp, protect(pfx, true));
        File.Move(temp, path, true);
        return new(Open(pfx));
    }

    /* Windows' own TLS can't use a key that only lives in memory, so it is opened from its file form. */
    private static X509Certificate2 Open(byte[] pfx) => new(pfx, (string?)null, X509KeyStorageFlags.UserKeySet);

    public void Dispose() => Certificate.Dispose();
}

/// <summary>
/// The encrypted line between two PCs: TLS from the operating system, nothing of our own. No authority signs these
/// certificates. The first time, the code on both screens proves there is nobody in between; after that, the
/// certificate has to be the very same one.
/// </summary>
internal sealed class SecureLine(NetworkStream under, bool leaveOpen, RemoteCertificateValidationCallback? check = null) : SslStream(under, leaveOpen, check)
{
    public Socket Socket { get; } = under.Socket;
}

/// <summary>Makes those lines, and the code that is compared the first time.</summary>
internal static class Secure
{
    public const int Port = 7444;

    public static async Task<SslStream> AcceptAsync(NetworkStream s, Identity me, CancellationToken ct)
    {
        /* Left open below: whoever took the visitor in also says goodbye, see Web.ServeAsync. */
        var tls = new SecureLine(s, true);
        try { await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = me.Certificate, AllowRenegotiation = false, CertificateRevocationCheckMode = X509RevocationMode.NoCheck }, ct).ConfigureAwait(false); }
        catch
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return Modern(tls);
    }

    /// <param name="expected">The certificate this PC must have, or null when you are just getting to know it.</param>
    public static async Task<(SslStream Line, string Id)> ConnectAsync(string host, int port, string? expected, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        SecureLine? tls = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            await socket.ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
            string? seen = null;
            tls = new SecureLine(new NetworkStream(socket, true), false, (_, c, _, _) =>
            {
                if (c == null) return false;
                seen = Identity.IdOf(c);
                return expected == null || seen == expected;
            });
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "veraxfer", CertificateRevocationCheckMode = X509RevocationMode.NoCheck }, limit.Token).ConfigureAwait(false);
            return (Modern(tls), seen ?? throw new AuthenticationException("No certificate."));
        }
        catch
        {
            if (tls != null) await tls.DisposeAsync().ConfigureAwait(false); else socket.Dispose();
            throw;
        }
    }

    private static SslStream Modern(SslStream s)
    {
#pragma warning disable CA5398 /* Nothing is chosen here: Windows picks the version, and anything older than 1.2 is turned away. */
        if (s.SslProtocol is SslProtocols.Tls12 or SslProtocols.Tls13) return s;
#pragma warning restore CA5398
        s.Dispose();
        throw new AuthenticationException("That PC only offers an outdated encryption.");
    }

    /// <summary>"office-pc", "192.168.1.20", "office-pc:7444" or "[fe80::1]:7444"; null when it is none of these.</summary>
    public static (string Host, int Port)? ReadAddress(string typed)
    {
        typed = typed.Trim();
        if (System.Net.IPAddress.TryParse(typed.Trim('[', ']'), out var whole) && !typed.Contains("]:", StringComparison.Ordinal)) return (whole.ToString(), Port);
        return typed.Length is > 0 and < 260 && Uri.TryCreate("vx://" + typed, UriKind.Absolute, out var u) && u is { UserInfo: "", Query: "", Fragment: "" } && u.AbsolutePath is "" or "/" && u.Host.Length > 0
            ? (u.Host.Trim('[', ']'), u.Port > 0 ? u.Port : Port) : null;
    }

    // ---- the code on both screens ----------------------------------------------------------------

    /* The asking PC first sends only a seal of its random number, gets the other's number, and opens the seal last. So
       neither side, and nobody between them, can pick numbers until the code comes out the way they want: with another
       certificate in the middle the two screens show the same code once in a million tries. */
    public static byte[] Number() => RandomNumberGenerator.GetBytes(32);
    public static string Seal(byte[] mine) => Convert.ToHexString(SHA256.HashData("VeraXfer seal 1"u8.ToArray().Concat(mine).ToArray()));

    public static string Code(string certificate, byte[] asking, byte[] answering)
    {
        var all = Encoding.ASCII.GetBytes("VeraXfer code 1" + certificate).Concat(asking).Concat(answering).ToArray();
        return (BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(all)) % 1_000_000).ToString("000000", System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>Windows' own encryption for this user (DPAPI).</summary>
[SupportedOSPlatform("windows")]
internal static class ForThisUser
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob from, string? about, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob to);
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob from, IntPtr about, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob to);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

    public static byte[] Change(byte[] data, bool protect)
    {
        var from = new Blob { Size = data.Length, Data = Marshal.AllocHGlobal(Math.Max(1, data.Length)) };
        try
        {
            Marshal.Copy(data, 0, from.Data, data.Length);
            /* 1: never ask anything on screen. */
            if (!(protect ? CryptProtectData(ref from, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var to) : CryptUnprotectData(ref from, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out to)))
                throw new CryptographicException("Windows couldn't read or keep the list of PCs.");
            var result = new byte[to.Size];
            Marshal.Copy(to.Data, result, 0, to.Size);
            _ = LocalFree(to.Data);
            return result;
        }
        finally { Marshal.FreeHGlobal(from.Data); }
    }
}
