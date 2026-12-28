using System.Runtime.InteropServices;
using System.Text;

namespace Veraxfer.App;

/// <summary>
/// Where other programs (browsers, AI apps) find this VeraXfer. Installed from the Microsoft Store, its folder is named after the
/// version and changes with every update, so they are given the name Windows keeps for it instead.
/// </summary>
internal static class ThisApp
{
    private static readonly string? Family = ReadFamily();

    public static bool FromStore => Family != null;

    public static string? Exe => ExeFor(Family, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.ProcessPath);

    internal static string? ExeFor(string? family, string localAppData, string? running) =>
        family == null ? running : Path.Combine(localAppData, "Microsoft", "WindowsApps", family, "VeraXfer.exe");

    private static string? ReadFamily()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var length = 0;
        /* 122: there is a name, and it needs this much room. Anything else: not from a package. */
        if (GetCurrentPackageFamilyName(ref length, null) != 122 || length < 2) return null;
        var name = new StringBuilder(length);
        return GetCurrentPackageFamilyName(ref length, name) == 0 ? name.ToString() : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetCurrentPackageFamilyName(ref int length, StringBuilder? name);
}
