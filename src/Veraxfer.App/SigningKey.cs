using System.Security.Cryptography;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>
/// This PC's receipt-signing key. Created on first use and kept encrypted for this Windows user
/// (DPAPI). It can be exported to a password-protected key file and imported on another PC, so
/// work and home sign with the same identity.
/// </summary>
internal static class SigningKey
{
    private static readonly byte[] Entropy = "VeraXfer receipt signing key v1"u8.ToArray();
    private static readonly object Lock = new();
    private static ECDsa? _key;

    public static bool Exists => _key != null || File.Exists(AppPaths.SigningKey);

    /// <summary>The key, created and saved the first time. Throws CryptographicException if the saved key cannot be read.</summary>
    public static ECDsa Get()
    {
        lock (Lock)
        {
            if (_key != null) return _key;
            if (File.Exists(AppPaths.SigningKey))
            {
                var pkcs8 = ProtectedData.Unprotect(File.ReadAllBytes(AppPaths.SigningKey), Entropy, DataProtectionScope.CurrentUser);
                try
                {
                    var key = ECDsa.Create();
                    key.ImportPkcs8PrivateKey(pkcs8, out _);
                    return _key = key;
                }
                finally { CryptographicOperations.ZeroMemory(pkcs8); }
            }
            var created = Receipts.NewKey();
            Save(created);
            return _key = created;
        }
    }

    /// <summary>Replaces this PC's key with one from a key file. Receipts signed before keep checking against the old key.</summary>
    public static void Replace(ECDsa key)
    {
        lock (Lock)
        {
            Save(key);
            _key?.Dispose();
            _key = key;
        }
    }

    private static void Save(ECDsa key)
    {
        var pkcs8 = key.ExportPkcs8PrivateKey();
        try { SafeFile.WriteAllBytesAtomic(AppPaths.SigningKey, ProtectedData.Protect(pkcs8, Entropy, DataProtectionScope.CurrentUser), keepBackup: true); }
        finally { CryptographicOperations.ZeroMemory(pkcs8); }
    }
}
