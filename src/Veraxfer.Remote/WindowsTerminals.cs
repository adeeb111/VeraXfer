using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Veraxfer.Remote;

/// <summary>The terminals of a real Windows PC.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsTerminals
{
    public static Terminals Here() => new((arguments, columns, rows) => new ProgramTerminal(Terminals.Ssh, arguments, columns, rows), t => new SerialTerminal(t.Host, t.Speed), SerialTerminal.Ports);
}

/// <summary>Runs a console program without a window and gives its screen as a stream (ConPTY, Windows 10 1809 and later).</summary>
[SupportedOSPlatform("windows")]
internal sealed class ProgramTerminal : ThreadedTerminal
{
    [StructLayout(LayoutKind.Sequential)] private struct Coord { public short X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size; public IntPtr Reserved, Desktop, Title; public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags; public short Show, Reserved2; public IntPtr Reserved3, In, Out, Error;
        public IntPtr Attributes;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr security, int size);
    [DllImport("kernel32.dll")] private static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr console);
    [DllImport("kernel32.dll")] private static extern int ResizePseudoConsole(IntPtr console, Coord size);
    [DllImport("kernel32.dll")] private static extern void ClosePseudoConsole(IntPtr console);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr what, IntPtr value, IntPtr size, IntPtr before, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string program, StringBuilder command, IntPtr security, IntPtr threadSecurity, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr environment, string? folder, ref StartupInfoEx start, out ProcessInfo made);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetExitCodeProcess(IntPtr h, out int code);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr h);

    private readonly object _lock = new();
    private readonly FileStream _input;
    private IntPtr _console;

    /// <param name="program">Full path. <paramref name="arguments"/> hold no quotes: <see cref="Target"/> lets none through.</param>
    public ProgramTerminal(string program, IReadOnlyList<string> arguments, int columns, int rows)
    {
        if (!File.Exists(program)) throw new TerminalException("Windows' own SSH client isn't installed on that PC. Add \"OpenSSH Client\" under Optional features.");
        if (arguments.Any(a => a.Contains('"', StringComparison.Ordinal) || a.EndsWith('\\'))) throw new TerminalException("That name can't be used.");
        if (!CreatePipe(out var theirIn, out var ourIn, IntPtr.Zero, 0)) throw new Win32Exception();
        if (!CreatePipe(out var ourOut, out var theirOut, IntPtr.Zero, 0)) { theirIn.Dispose(); ourIn.Dispose(); throw new Win32Exception(); }
        var list = IntPtr.Zero;
        try
        {
            var made = CreatePseudoConsole(new Coord { X = (short)columns, Y = (short)rows }, theirIn, theirOut, 0, out _console);
            if (made != 0) throw new TerminalException("This Windows is too old for terminals: it needs Windows 10 version 1809 or later.");
            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            list = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size) || !UpdateProcThreadAttribute(list, 0, 0x20016, _console, IntPtr.Size, IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();
            /* 0x100 with no handles: otherwise the program would get our own pipe to VeraXfer as its input and output. */
            var start = new StartupInfoEx { Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100, Attributes = list };
            var command = new StringBuilder($"\"{program}\"");
            foreach (var a in arguments) command.Append(" \"").Append(a).Append('"');
            if (!CreateProcessW(program, command, IntPtr.Zero, IntPtr.Zero, false, 0x80000, IntPtr.Zero, null, ref start, out var p)) throw new Win32Exception();
            CloseHandle(p.Thread);
            _input = new FileStream(ourIn, FileAccess.Write, 1);
            var reading = new Thread(() => Listen(ourOut)) { IsBackground = true, Name = "terminal" };
            reading.Start();
            new Thread(() =>
            {
                _ = WaitForSingleObject(p.Process, uint.MaxValue);
                if (GetExitCodeProcess(p.Process, out var code)) ExitCode = code;
                CloseHandle(p.Process);
                /* Its last words, then the end. */
                Close();
            }) { IsBackground = true, Name = "terminal end" }.Start();
        }
        catch { Close(); ourIn.Dispose(); ourOut.Dispose(); throw; }
        finally
        {
            theirIn.Dispose();
            theirOut.Dispose();
            if (list != IntPtr.Zero) { DeleteProcThreadAttributeList(list); Marshal.FreeHGlobal(list); }
        }
    }

    private void Listen(SafeFileHandle from)
    {
        using var f = new FileStream(from, FileAccess.Read, 1);
        var b = new byte[16384];
        /* Read to the end even when nobody looks any more: Windows waits for that before it lets the console go. */
        try { while (f.Read(b) is var n and > 0) Put(b[..n]); } catch (IOException) { }
        End();
    }

    private void Close()
    {
        IntPtr c;
        lock (_lock) (c, _console) = (_console, IntPtr.Zero);
        /* Ends the program too, if it still runs. */
        if (c != IntPtr.Zero) ClosePseudoConsole(c);
    }

    public override async Task WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct)
    {
        await _input.WriteAsync(b, ct).ConfigureAwait(false);
        await _input.FlushAsync(ct).ConfigureAwait(false);
    }

    public override void Resize(int columns, int rows)
    {
        lock (_lock) if (_console != IntPtr.Zero) _ = ResizePseudoConsole(_console, new Coord { X = (short)columns, Y = (short)rows });
    }

    public override void Dispose()
    {
        base.Dispose();
        Close();
        _input.Dispose();
    }
}

/// <summary>A console cable: a serial port, 8 data bits, no parity, 1 stop bit, no flow control, as routers have it.</summary>
[SupportedOSPlatform("windows")]
internal sealed class SerialTerminal : ThreadedTerminal
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb { public int Size, Speed; public uint Flags; public ushort Reserved, XonLimit, XoffLimit; public byte Bits, Parity, StopBits; public sbyte Xon, Xoff, Error, Eof, Event; public ushort Reserved1; }
    [StructLayout(LayoutKind.Sequential)] private struct Timeouts { public uint Interval, ReadEach, ReadAll, WriteEach, WriteAll; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint how, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCommState(SafeFileHandle h, ref Dcb d);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetCommState(SafeFileHandle h, ref Dcb d);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetCommTimeouts(SafeFileHandle h, ref Timeouts t);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ReadFile(SafeFileHandle h, byte[] b, int size, out int got, IntPtr none);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool WriteFile(SafeFileHandle h, byte[] b, int size, out int put, IntPtr none);

    private readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> _toSend = new();

    public static IReadOnlyList<string> Ports()
    {
        using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey("HARDWARE\\DEVICEMAP\\SERIALCOMM");
        return k?.GetValueNames().Select(n => k.GetValue(n) as string ?? "").Where(n => n.StartsWith("COM", StringComparison.Ordinal)).OrderBy(n => n.Length).ThenBy(n => n, StringComparer.Ordinal).ToList() ?? new List<string>();
    }

    public SerialTerminal(string port, int speed)
    {
        var h = CreateFileW("\\\\.\\" + port, 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h.IsInvalid)
        {
            var e = Marshal.GetLastWin32Error();
            h.Dispose();
            throw new TerminalException(e == 5 ? $"{port} is in use by another program on that PC." : $"{port} isn't there. Is the console cable plugged in?");
        }
        var d = new Dcb { Size = Marshal.SizeOf<Dcb>() };
        /* Reads come back as soon as there is something, or after 20 ms with nothing. */
        var t = new Timeouts { Interval = uint.MaxValue, ReadEach = uint.MaxValue, ReadAll = 20, WriteAll = 2000 };
        var ready = GetCommState(h, ref d);
        /* 0x1011: binary, with "PC ready" and "request to send" raised; everything else off. */
        (d.Speed, d.Flags, d.Bits, d.Parity, d.StopBits) = (speed, 0x1011, 8, 0, 0);
        if (!ready || !SetCommState(h, ref d) || !SetCommTimeouts(h, ref t)) { h.Dispose(); throw new TerminalException($"{port} doesn't accept {speed} bits per second."); }
        new Thread(() => Run(h)) { IsBackground = true, Name = "console cable" }.Start();
    }

    /* One thread for both ways: on a port opened like this, a waiting read would hold up every write. */
    private void Run(SafeFileHandle h)
    {
        using (h)
        {
            var b = new byte[4096];
            while (!Over)
            {
                while (_toSend.TryDequeue(out var s)) if (!WriteFile(h, s, s.Length, out _, IntPtr.Zero)) { End(); return; }
                if (!ReadFile(h, b, b.Length, out var n, IntPtr.Zero)) break;
                if (n > 0) Put(b[..n]);
            }
        }
        End();
    }

    public override Task WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct) { _toSend.Enqueue(b.ToArray()); return Task.CompletedTask; }
}
