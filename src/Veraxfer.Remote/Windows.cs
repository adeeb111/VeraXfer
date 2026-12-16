using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

/* Windows' own libraries come from System32 only, never from beside the program (CA5392). */
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Veraxfer.Remote;

/// <summary>The main screen, copied with GDI: works on every PC, with any graphics card, without administrator rights.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsScreen : IScreen, IDisposable
{
    private IntPtr _memory, _bitmap, _old, _bits;
    private int _w, _h;

    public static void UseRealPixels() => _ = SetProcessDpiAwarenessContext(-4);

    public (double X, double Y) Pointer =>
        GetCursorPos(out var p) && _w > 0 ? (Math.Clamp((double)p.X / _w, 0, 1), Math.Clamp((double)p.Y / _h, 0, 1)) : (0, 0);

    public bool Grab(ref byte[] pixels, out int width, out int height)
    {
        (width, height) = (GetSystemMetrics(0), GetSystemMetrics(1));
        if (width <= 0 || height <= 0 || width > 16_384 || height > 16_384) return false;
        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return false;
        try
        {
            if (width != _w || height != _h || _bitmap == IntPtr.Zero) Make(screen, width, height);
            /* SRCCOPY with CAPTUREBLT, so see-through windows (menus, tips) are in the picture. */
            if (!BitBlt(_memory, 0, 0, width, height, screen, 0, 0, 0x00CC0020 | 0x40000000)) return false;
            _ = GdiFlush();
            var n = width * height * 4;
            if (pixels.Length != n) pixels = new byte[n];
            Marshal.Copy(_bits, pixels, 0, n);
            return true;
        }
        finally { _ = ReleaseDC(IntPtr.Zero, screen); }
    }

    private void Make(IntPtr screen, int w, int h)
    {
        Free();
        _memory = CreateCompatibleDC(screen);
        /* A negative height: the top row first. */
        var about = new BitmapInfo { Size = 40, Width = w, Height = -h, Planes = 1, Bits = 32 };
        _bitmap = CreateDIBSection(screen, ref about, 0, out _bits, IntPtr.Zero, 0);
        if (_memory == IntPtr.Zero || _bitmap == IntPtr.Zero) { Free(); throw new Win32Exception("Windows gave no room for a picture of the screen."); }
        _old = SelectObject(_memory, _bitmap);
        (_w, _h) = (w, h);
    }

    private void Free()
    {
        if (_memory != IntPtr.Zero && _old != IntPtr.Zero) _ = SelectObject(_memory, _old);
        if (_bitmap != IntPtr.Zero) _ = DeleteObject(_bitmap);
        if (_memory != IntPtr.Zero) _ = DeleteDC(_memory);
        _memory = _bitmap = _old = _bits = IntPtr.Zero;
    }

    public void Dispose() => Free();

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height;
        public short Planes, Bits;
        public int Compression, ImageSize, XPerMeter, YPerMeter, Used, Important, Colors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetProcessDpiAwarenessContext(nint value);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr to, int x, int y, int w, int h, IntPtr from, int fromX, int fromY, uint how);
}

internal interface IInput
{
    void Move(double x, double y);
    void Button(int button, bool down);
    void Wheel(int across, int down);
    void Key(string code, bool down);
    void Type(string text);
}

/// <summary>Mouse and keyboard, through the same door any program uses. Windows keeps it out of administrator windows.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsInput : IInput
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Mouse { public int X, Y, Data; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Keyboard { public ushort Key, Scan; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Explicit)]
    internal struct Either { [FieldOffset(0)] public Mouse Mouse; [FieldOffset(0)] public Keyboard Keyboard; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Input { public uint Type; public Either What; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);

    private static void Send(params Input[] inputs) => _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
    private static Input M(uint flags, int x = 0, int y = 0, int data = 0) => new() { Type = 0, What = new Either { Mouse = new Mouse { X = x, Y = y, Data = data, Flags = flags } } };
    private static Input K(ushort scan, uint flags) => new() { Type = 1, What = new Either { Keyboard = new Keyboard { Scan = scan, Flags = flags } } };

    /* MOVE | ABSOLUTE: 0 to 65535 across the main screen. */
    public void Move(double x, double y) => Send(M(0x8001, (int)(Math.Clamp(x, 0, 1) * 65535), (int)(Math.Clamp(y, 0, 1) * 65535)));

    public void Button(int button, bool down) => Send(M(button switch { 1 => down ? 0x20u : 0x40u, 2 => down ? 0x08u : 0x10u, _ => down ? 0x02u : 0x04u }));

    public void Wheel(int across, int down)
    {
        if (down != 0) Send(M(0x0800, data: -down));
        if (across != 0) Send(M(0x1000, data: across));
    }

    public void Key(string code, bool down)
    {
        if (Keys.Scan(code) is not { } k) return;
        Send(K((ushort)(k & 0xff), 0x0008u | (k > 0xff ? 0x0001u : 0) | (down ? 0 : 0x0002u)));
    }

    public void Type(string text)
    {
        foreach (var c in text)
        {
            if (c == '\n') { Key("Enter", true); Key("Enter", false); }
            else if (c >= ' ') Send(K(c, 0x0004), K(c, 0x0006));
        }
    }
}

/// <summary>A browser names keys by their place on the keyboard; Windows by a scan code. 0x100 marks the extended ones.</summary>
internal static class Keys
{
    private static readonly Dictionary<string, int> Codes = Make();

    public static int? Scan(string code) => Codes.TryGetValue(code, out var k) ? k : null;

    private static Dictionary<string, int> Make()
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        void Row(int from, params string[] names) { for (var i = 0; i < names.Length; i++) d[names[i]] = from + i; }
        Row(0x01, "Escape", "Digit1", "Digit2", "Digit3", "Digit4", "Digit5", "Digit6", "Digit7", "Digit8", "Digit9", "Digit0", "Minus", "Equal", "Backspace", "Tab");
        Row(0x10, "KeyQ", "KeyW", "KeyE", "KeyR", "KeyT", "KeyY", "KeyU", "KeyI", "KeyO", "KeyP", "BracketLeft", "BracketRight", "Enter", "ControlLeft",
            "KeyA", "KeyS", "KeyD", "KeyF", "KeyG", "KeyH", "KeyJ", "KeyK", "KeyL", "Semicolon", "Quote", "Backquote", "ShiftLeft", "Backslash",
            "KeyZ", "KeyX", "KeyC", "KeyV", "KeyB", "KeyN", "KeyM", "Comma", "Period", "Slash", "ShiftRight", "NumpadMultiply", "AltLeft", "Space", "CapsLock",
            "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10");
        Row(0x46, "ScrollLock", "Numpad7", "Numpad8", "Numpad9", "NumpadSubtract", "Numpad4", "Numpad5", "Numpad6", "NumpadAdd", "Numpad1", "Numpad2", "Numpad3", "Numpad0", "NumpadDecimal");
        d["IntlBackslash"] = 0x56;
        d["F11"] = 0x57;
        d["F12"] = 0x58;
        foreach (var (name, k) in new[]
                 {
                     ("NumpadEnter", 0x1c), ("ControlRight", 0x1d), ("NumpadDivide", 0x35), ("PrintScreen", 0x37), ("AltRight", 0x38), ("NumLock", 0x45), ("Home", 0x47), ("ArrowUp", 0x48),
                     ("PageUp", 0x49), ("ArrowLeft", 0x4b), ("ArrowRight", 0x4d), ("End", 0x4f), ("ArrowDown", 0x50), ("PageDown", 0x51), ("Insert", 0x52), ("Delete", 0x53),
                     ("MetaLeft", 0x5b), ("MetaRight", 0x5c), ("ContextMenu", 0x5d),
                 }) d[name] = 0x100 | k;
        return d;
    }
}

/// <summary>Keeps the PC awake while somebody is connected.</summary>
[SupportedOSPlatform("windows")]
internal static class Awake
{
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint state);
    /// <summary>System and display needed now; called again every half minute, so it ends by itself.</summary>
    public static void Nudge() => _ = SetThreadExecutionState(0x3);
}
