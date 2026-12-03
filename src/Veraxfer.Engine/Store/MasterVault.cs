using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Veraxfer.Engine.Store;

/// <summary>
/// The optional master password layer for saved passwords. The master password is stretched
/// with PBKDF2-HMAC-SHA256 (600,000 rounds, a random salt per vault) into a 256-bit key, and the
/// saved passwords are sealed with AES-256-GCM, which also detects a wrong master password or a
/// changed file. The app adds Windows DPAPI on top, so the file needs both your Windows sign-in
/// and the master password. The master password itself is never stored anywhere.
/// </summary>
public static class MasterVault
{
    public const int Iterations = 600_000;
    private const int SaltBytes = 16, NonceBytes = 12, TagBytes = 16, KeyBytes = 32;

    /// <summary>What is written inside the DPAPI layer when a master password is set.</summary>
    public sealed class Envelope
    {
        public int Version { get; set; } = 2;
        public int Iterations { get; set; } = MasterVault.Iterations;
        public string Salt { get; set; } = "";
        public string Nonce { get; set; } = "";
        public string Tag { get; set; } = "";
        public string Data { get; set; } = "";
        /// <summary>Which names have a saved secret (names only, never values), so a locked vault isn't opened just to find nothing.</summary>
        public List<string>? Keys { get; set; }
    }

    public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(SaltBytes);

    /// <summary>Always the full 600,000 rounds: the count is fixed in code, never read from the file.</summary>
    public static byte[] DeriveKey(string masterPassword, byte[] salt)
    {
        if (string.IsNullOrEmpty(masterPassword)) throw new ArgumentException("The master password is empty.", nameof(masterPassword));
        return Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(masterPassword), salt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
    }

    public static Envelope Seal(byte[] key, byte[] salt, IReadOnlyDictionary<string, string> secrets)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(secrets);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagBytes];
        using (var gcm = new AesGcm(key, TagBytes)) gcm.Encrypt(nonce, plain, cipher, tag);
        CryptographicOperations.ZeroMemory(plain);
        return new Envelope
        {
            Keys = secrets.Keys.ToList(),
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Tag = Convert.ToBase64String(tag),
            Data = Convert.ToBase64String(cipher),
        };
    }

    /// <summary>The saved passwords, or null when the key is wrong (or the file was changed).</summary>
    public static Dictionary<string, string>? Open(byte[] key, Envelope envelope)
    {
        try
        {
            var cipher = Convert.FromBase64String(envelope.Data);
            var plain = new byte[cipher.Length];
            using (var gcm = new AesGcm(key, TagBytes))
                gcm.Decrypt(Convert.FromBase64String(envelope.Nonce), cipher, Convert.FromBase64String(envelope.Tag), plain);
            try { return JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? new(); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException) { return null; }
    }

    /// <summary>True when the bytes are a master-password envelope rather than the plain saved list.</summary>
    public static bool TryRead(byte[] json, out Envelope? envelope)
    {
        envelope = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("Version", out var v) || v.GetInt32() != 2)
                return false;
            envelope = doc.RootElement.Deserialize<Envelope>();
            /* A vault from a future version with different rounds is not opened with the wrong count. */
            return envelope != null && envelope.Iterations == Iterations;
        }
        catch (JsonException) { return false; }
    }
}
