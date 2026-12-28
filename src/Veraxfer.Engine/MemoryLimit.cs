using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Veraxfer.Engine;

/// <summary>
/// A ceiling on the memory another process may take, kept by Windows itself (a job object): past it, that process is refused
/// more memory, whatever it does. Processes it starts from then on count too. It cannot be taken off again, and it stays as
/// long as the process runs, also after this object is gone.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MemoryLimit : IDisposable
{
    private const int ExtendedLimitInformation = 9;
    private const uint LimitJobMemory = 0x200;
    private const uint SetQuota = 0x0100, Terminate = 0x0001;

    private IntPtr _job;

    /// <summary>What the process and the ones it starts may take together, in bytes.</summary>
    public long Bytes { get; }

    private MemoryLimit(IntPtr job, long bytes) { _job = job; Bytes = bytes; }

    /// <summary>Puts the limit on a running process. Throws <see cref="Win32Exception"/> when Windows refuses: then there is no limit.</summary>
    public static MemoryLimit On(int processId, long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception();
        var process = IntPtr.Zero;
        try
        {
            var info = new ExtendedLimit { Basic = { LimitFlags = LimitJobMemory }, JobMemoryLimit = checked((nuint)bytes) };
            if (!SetInformationJobObject(job, ExtendedLimitInformation, ref info, Marshal.SizeOf<ExtendedLimit>())) throw new Win32Exception();
            process = OpenProcess(SetQuota | Terminate, false, processId);
            if (process == IntPtr.Zero) throw new Win32Exception();
            if (!AssignProcessToJobObject(job, process)) throw new Win32Exception();
            var made = new MemoryLimit(job, bytes);
            job = IntPtr.Zero;
            return made;
        }
        finally
        {
            if (process != IntPtr.Zero) CloseHandle(process);
            if (job != IntPtr.Zero) CloseHandle(job);
        }
    }

    /// <summary>The most it has taken or asked for so far, in bytes (a request Windows refused counts too); 0 when that can't be read.</summary>
    public long Peak
    {
        get
        {
            if (_job == IntPtr.Zero) return 0;
            var info = new ExtendedLimit();
            return QueryInformationJobObject(_job, ExtendedLimitInformation, ref info, Marshal.SizeOf<ExtendedLimit>(), IntPtr.Zero) ? (long)info.PeakJobMemoryUsed : 0;
        }
    }

    public void Dispose()
    {
        if (_job == IntPtr.Zero) return;
        CloseHandle(_job);
        _job = IntPtr.Zero;
        GC.SuppressFinalize(this);
    }

    ~MemoryLimit() { if (_job != IntPtr.Zero) CloseHandle(_job); }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimit
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimit
    {
        public BasicLimit Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int kind, ref ExtendedLimit info, int size);
    [DllImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(IntPtr job, int kind, ref ExtendedLimit info, int size, IntPtr needed);
    [DllImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int id);
    [DllImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
