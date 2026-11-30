using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Veraxfer.Engine.Store;

namespace Veraxfer.App;

/// <summary>
/// The Windows code signature (Authenticode) of a program or installer: whether Windows accepts it
/// (chain and revocation checked) and who signed it. Read-only: nothing is run or installed.
/// </summary>
internal static class CodeSignature
{
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint TrustENoSignature = 0x800B0100;
    private const uint TrustESubjectFormUnknown = 0x800B0003;
    private const uint TrustEProviderUnknown = 0x800B0001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref WinTrustData data);

    /// <summary>Null when the file isn't a signable kind (a zip, a PDF): there is nothing to compare.</summary>
    public static SignatureInfo? Read(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path)) return null;
        var fileInfo = new WinTrustFileInfo { cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(), pcwszFilePath = path };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(fileInfo, filePtr, false);
            var data = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2,              /* WTD_UI_NONE */
                fdwRevocationChecks = 1,     /* WTD_REVOKE_WHOLECHAIN */
                dwUnionChoice = 1,           /* WTD_CHOICE_FILE */
                pFile = filePtr,
                dwStateAction = 1,           /* WTD_STATEACTION_VERIFY */
                dwProvFlags = 0x80,          /* WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT */
            };
            var result = WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, ref data);
            data.dwStateAction = 2;          /* WTD_STATEACTION_CLOSE */
            _ = WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, ref data);
            if (result is TrustESubjectFormUnknown or TrustEProviderUnknown) return null;
            if (result == TrustENoSignature) return new SignatureInfo("Unsigned", null, null, null);
            string? subject = null, issuer = null, thumb = null;
            try
            {
#pragma warning disable SYSLIB0057
                /* Only reads who signed it; Windows' verdict above decides whether that signature is good. */
                using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
                subject = cert.GetNameInfo(X509NameType.SimpleName, false);
                issuer = cert.GetNameInfo(X509NameType.SimpleName, true);
                thumb = cert.Thumbprint;
            }
            catch (System.Security.Cryptography.CryptographicException) { }
            return new SignatureInfo(result == 0 ? "Valid" : "Invalid", subject, issuer, thumb);
        }
        finally
        {
            Marshal.DestroyStructure<WinTrustFileInfo>(filePtr);
            Marshal.FreeHGlobal(filePtr);
        }
    }
}
