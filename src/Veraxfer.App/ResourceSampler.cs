using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Veraxfer.App;

/// <summary>One reading of what VeraXfer and the whole PC are using.</summary>
internal readonly record struct ResourceReading(
    double AppCpu, double AppCpuOneCore, double PcCpu, long AppMemory, double PcMemoryUsed, long PcMemoryTotal);

/// <summary>
/// Measures CPU and memory once per call: VeraXfer's own (from the process) and the PC's (from Windows).
/// CPU is the share of all cores since the previous call; the first call reads 0.
/// </summary>
internal sealed class ResourceSampler : IDisposable
{
    private readonly Process _self = Process.GetCurrentProcess();
    private TimeSpan _lastApp;
    private long _lastIdle, _lastKernel, _lastUser;
    private readonly Stopwatch _wall = new();

    public void Dispose() => _self.Dispose();

    public ResourceReading Sample()
    {
        _self.Refresh();
        var app = _self.TotalProcessorTime;
        var elapsed = _wall.Elapsed.TotalSeconds;
        var cores = Environment.ProcessorCount;
        double appCpu = 0, oneCore = 0, pcCpu = 0;
        if (_wall.IsRunning && elapsed > 0)
        {
            var used = (app - _lastApp).TotalSeconds;
            oneCore = used / elapsed;
            appCpu = Math.Clamp(oneCore / cores, 0, 1);
        }
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            var i = idle.Value - _lastIdle;
            var total = kernel.Value - _lastKernel + (user.Value - _lastUser);
            /* Kernel time includes idle time. */
            if (_wall.IsRunning && total > 0) pcCpu = Math.Clamp(1 - (double)i / total, 0, 1);
            (_lastIdle, _lastKernel, _lastUser) = (idle.Value, kernel.Value, user.Value);
        }
        _lastApp = app;
        _wall.Restart();

        var mem = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        var pcUsed = 0.0;
        long pcTotal = 0;
        if (GlobalMemoryStatusEx(ref mem)) { pcUsed = mem.MemoryLoad / 100.0; pcTotal = (long)mem.TotalPhys; }
        return new ResourceReading(appCpu, oneCore, pcCpu, _self.WorkingSet64, pcUsed, pcTotal);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low, High;
        public long Value => ((long)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
