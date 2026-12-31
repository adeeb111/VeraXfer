using Microsoft.Win32.SafeHandles;

namespace Veraxfer.Pi;

/// <summary>
/// One file on this machine, opened once and read only through that: whoever swaps the name for a link meanwhile changes
/// nothing. Pipes, devices and folders are refused, because reading one may never end.
/// </summary>
internal sealed class LocalFile : IDisposable
{
    private readonly SafeFileHandle _h;
    /// <summary>Always this very file, whatever its name leads to by now.</summary>
    public string Path { get; }
    /// <summary>Where it really is, links followed.</summary>
    public string RealPath { get; }

    private LocalFile(SafeFileHandle h, string path, string real) => (_h, Path, RealPath) = (h, path, real);

    public long Size => RandomAccess.GetLength(_h);
    public DateTime Modified => File.GetLastWriteTimeUtc(_h);
    public void Dispose() => _h.Dispose();

    /// <param name="exactly">Not through any link: the file must really be at that path. For what is found inside a folder.</param>
    public static LocalFile Open(string path, bool exactly = false)
    {
        if (!OperatingSystem.IsLinux()) return new LocalFile(File.OpenHandle(path), path, path);
        var h = Posix.OpenFile(path, followLinks: !exactly) ;
        try
        {
            var at = $"/proc/self/fd/{h.DangerousGetHandle()}";
            if (Posix.Look(at, followLinks: true) is not { IsFile: true }) throw new Fail("bad-job", "That isn't an ordinary file.");
            var real = File.ResolveLinkTarget(at, false)?.FullName ?? "";
            if (exactly && real != path) throw new Fail("changed", "The folder changed while it was being sent. Start the job again.");
            return new LocalFile(h, at, real);
        }
        catch { h.Dispose(); throw; }
    }

    /// <summary>The whole text of a small file that nobody but this user may open.</summary>
    public static string PrivateText(string path, string what)
    {
        if (!System.IO.Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new Fail("secret-file", $"The file with the {what} isn't there.");
        try
        {
            using var f = Open(path);
            if (!OperatingSystem.IsWindows())
            {
                if ((File.GetUnixFileMode(f._h) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) != 0) throw new Fail("secret-file", $"Other users can open the file with the {what}. Make it private first: chmod 600.");
                if (Posix.Look(f.Path, followLinks: true) is { Mine: false }) throw new Fail("secret-file", $"The file with the {what} belongs to another user.");
            }
            if (f.Size > 1 << 20) throw new Fail("secret-file", $"The file with the {what} is too large.");
            return File.ReadAllText(f.Path);
        }
        catch (UnauthorizedAccessException) { throw new Fail("secret-file", $"The file with the {what} belongs to another user."); }
        catch (Fail f) when (f.Code == "bad-job") { throw new Fail("secret-file", $"The {what} must be in an ordinary file."); }
    }
}
