using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Veraxfer.Remote;

internal interface IClipboard
{
    /// <summary>Another number each time something is copied.</summary>
    uint Version { get; }
    /// <summary>The text or the files copied; nothing when a password manager marked it as not for others.</summary>
    (string? Text, IReadOnlyList<string> Files) Read();
    void SetText(string text);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsClipboard : IClipboard
{
    private const uint UnicodeText = 13, DroppedFiles = 15;
    private static readonly uint[] Private = { RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing"), RegisterClipboardFormatW("Clipboard Viewer Ignore") };

    public uint Version => GetClipboardSequenceNumber();

    private static bool Open(IntPtr owner)
    {
        /* Another program may hold it for a moment. */
        for (var i = 0; i < 10; i++) { if (OpenClipboard(owner)) return true; Thread.Sleep(15); }
        return false;
    }

    public (string? Text, IReadOnlyList<string> Files) Read()
    {
        var none = ((string?)null, (IReadOnlyList<string>)Array.Empty<string>());
        if (Private.Any(f => f != 0 && IsClipboardFormatAvailable(f)) || !Open(IntPtr.Zero)) return none;
        try
        {
            if (IsClipboardFormatAvailable(DroppedFiles) && GetClipboardData(DroppedFiles) is var drop && drop != IntPtr.Zero)
            {
                var files = new List<string>();
                var count = DragQueryFileW(drop, uint.MaxValue, null, 0);
                for (uint i = 0; i < count && i < 50; i++)
                {
                    var name = new char[DragQueryFileW(drop, i, null, 0) + 1];
                    var n = DragQueryFileW(drop, i, name, (uint)name.Length);
                    if (n > 0) files.Add(new string(name, 0, (int)n));
                }
                return (null, files);
            }
            if (!IsClipboardFormatAvailable(UnicodeText)) return none;
            var h = GetClipboardData(UnicodeText);
            if (h == IntPtr.Zero) return none;
            var size = (long)GlobalSize(h);
            if (size is <= 0 or > 2 << 20) return none;
            var p = GlobalLock(h);
            if (p == IntPtr.Zero) return none;
            try
            {
                var text = Marshal.PtrToStringUni(p, (int)(size / 2));
                var end = text.IndexOf('\0', StringComparison.Ordinal);
                return (end >= 0 ? text[..end] : text, Array.Empty<string>());
            }
            finally { _ = GlobalUnlock(h); }
        }
        finally { _ = CloseClipboard(); }
    }

    public void SetText(string text)
    {
        /* Windows wants a window as the owner, and that window must answer messages for as long as it lives. So it lives only
           for this moment, on a thread of its own. */
        var t = new Thread(() =>
        {
            var w = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, -3, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (w == IntPtr.Zero) return;
            try
            {
                if (!Open(w)) return;
                try
                {
                    _ = EmptyClipboard();
                    var chars = (text + "\0").ToCharArray();
                    var h = GlobalAlloc(0x0002, (nuint)(chars.Length * 2));
                    var p = h == IntPtr.Zero ? IntPtr.Zero : GlobalLock(h);
                    if (p == IntPtr.Zero) return;
                    Marshal.Copy(chars, 0, p, chars.Length);
                    _ = GlobalUnlock(h);
                    /* From here the memory is Windows' own. */
                    if (SetClipboardData(UnicodeText, h) == IntPtr.Zero) _ = GlobalFree(h);
                }
                finally { _ = CloseClipboard(); }
            }
            finally { _ = DestroyWindow(w); }
        });
        t.Start();
        t.Join(1000);
    }

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint ex, string kind, string? name, uint style, int x, int y, int w, int h, nint parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFileW(IntPtr drop, uint index, [Out] char[]? name, uint room);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(IntPtr memory);
}
