using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Veraxfer.Pi;

/// <summary>Linux itself: a low priority, files opened without being led astray, and a folder's list written to the card.</summary>
internal static class Posix
{
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)] private static extern long Call(long number, long a, long b, long c);
    [DllImport("libc", EntryPoint = "open", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)] private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "fsync"), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)] private static extern int Fsync(int fd);
    [DllImport("libc", EntryPoint = "close"), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)] private static extern int Close(int fd);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)] private static extern int Statx(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] into);
    [DllImport("libc", EntryPoint = "geteuid"), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)] private static extern uint Me();

    public sealed record Seen(bool IsFile, bool Mine, uint Names);

    /// <summary>What is at a path. .NET takes a pipe for an ordinary file, so this asks Linux. Null: nothing is there.</summary>
    public static Seen? Look(string path, bool followLinks)
    {
        /* struct statx is the same on every kind of processor: links at 16, owner at 20, kind and mode at 28. */
        var b = new byte[256];
        if (Statx(-100, path, followLinks ? 0 : 0x100, 0x7ff, b) != 0) return null;
        return new Seen((BitConverter.ToUInt16(b, 28) & 0xF000) == 0x8000, BitConverter.ToUInt32(b, 20) == Me(), BitConverter.ToUInt32(b, 16));
    }

    /// <summary>Opens for reading (or also writing). Without followLinks a link at the end is refused. A pipe doesn't hold it up.</summary>
    public static SafeFileHandle OpenFile(string path, bool followLinks, bool write = false)
    {
        const int ReadWrite = 2, NonBlock = 0x800, CloseOnExec = 0x80000;
        var noFollow = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm ? 0x8000 : 0x20000;
        var fd = Open(path, NonBlock | CloseOnExec | (write ? ReadWrite : 0) | (followLinks ? 0 : noFollow));
        if (fd >= 0) return new SafeFileHandle(fd, true);
        throw Marshal.GetLastPInvokeError() switch
        {
            2 or 20 => new FileNotFoundException("The file isn't there.", path),
            1 or 13 => new UnauthorizedAccessException($"Access to the path '{path}' is denied."),
            40 => new Fail("changed", "The folder changed while it was being sent. Start the job again."),
            var e => new IOException($"The file can't be opened (error {e})."),
        };
    }

    /// <summary>Everything else on the Pi goes first: the processor, and the card.</summary>
    public static void StepBack()
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            using var me = Process.GetCurrentProcess();
            if (me.PriorityClass is ProcessPriorityClass.Normal) me.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (System.ComponentModel.Win32Exception) { }
        /* ioprio_set(this process, best effort, lowest). "Idle" could wait for ever on a busy card. */
        var number = RuntimeInformation.ProcessArchitecture switch { Architecture.Arm64 => 30, Architecture.X64 => 251, _ => 0 };
        if (number > 0) _ = Call(number, 1, 0, (2 << 13) | 7);
    }

    /// <summary>So the new name is still there after a power cut.</summary>
    public static void SyncFolder(string folder)
    {
        if (!OperatingSystem.IsLinux()) return;
        var fd = Open(folder, 0);
        if (fd < 0) return;
        _ = Fsync(fd);
        _ = Close(fd);
    }
}
