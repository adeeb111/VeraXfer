// The small types of System.Windows.Forms the app uses: names, choices and what an event carries.
#nullable disable
using System.ComponentModel;
using System.Drawing;

namespace System.Windows.Forms;

public enum AnchorStyles { None = 0, Top = 1, Bottom = 2, Left = 4, Right = 8 }
public enum DockStyle { None, Top, Bottom, Left, Right, Fill }
public enum BorderStyle { None, FixedSingle, Fixed3D }
[Flags] public enum BoundsSpecified { None = 0, X = 1, Y = 2, Location = 3, Width = 4, Height = 8, Size = 12, All = 15 }
public enum AutoSizeMode { GrowAndShrink, GrowOnly }
public enum CheckState { Unchecked, Checked, Indeterminate }
public enum CloseReason { None, WindowsShutDown, MdiFormClosing, UserClosing, TaskManagerClosing, FormOwnerClosing, ApplicationExitCall }
public enum ColumnHeaderStyle { None, Nonclickable, Clickable }
public enum ComboBoxStyle { Simple, DropDown, DropDownList }
[Flags]
public enum ControlStyles
{
    ContainerControl = 1, UserPaint = 2, Opaque = 4, ResizeRedraw = 0x10, FixedWidth = 0x20, FixedHeight = 0x40, StandardClick = 0x100, Selectable = 0x200, UserMouse = 0x400, SupportsTransparentBackColor = 0x800,
    StandardDoubleClick = 0x1000, AllPaintingInWmPaint = 0x2000, CacheText = 0x4000, EnableNotifyMessage = 0x8000, DoubleBuffer = 0x10000, OptimizedDoubleBuffer = 0x20000, UseTextForAccessibility = 0x40000,
}
public enum DateTimePickerFormat { Long = 1, Short = 2, Time = 4, Custom = 8 }
public enum DialogResult { None, OK, Cancel, Abort, Retry, Ignore, Yes, No }
[Flags] public enum DragDropEffects { None = 0, Copy = 1, Move = 2, Link = 4, Scroll = int.MinValue, All = -2147483645 }
public enum DrawMode { Normal, OwnerDrawFixed, OwnerDrawVariable }
public enum FlatStyle { Flat, Popup, Standard, System }
public enum FlowDirection { LeftToRight, TopDown, RightToLeft, BottomUp }
public enum FormBorderStyle { None, FixedSingle, Fixed3D, FixedDialog, Sizable, FixedToolWindow, SizableToolWindow }
public enum FormStartPosition { Manual, CenterScreen, WindowsDefaultLocation, WindowsDefaultBounds, CenterParent }
public enum FormWindowState { Normal, Minimized, Maximized }
public enum HighDpiMode { DpiUnaware, SystemAware, PerMonitor, PerMonitorV2, DpiUnawareGdiScaled }
public enum HorizontalAlignment { Left, Right, Center }
public enum LinkBehavior { SystemDefault, AlwaysUnderline, HoverUnderline, NeverUnderline }
public enum MessageBoxButtons { OK, OKCancel, AbortRetryIgnore, YesNoCancel, YesNo, RetryCancel }
public enum MessageBoxDefaultButton { Button1 = 0, Button2 = 256, Button3 = 512 }
public enum MessageBoxIcon { None = 0, Error = 16, Hand = 16, Stop = 16, Question = 32, Exclamation = 48, Warning = 48, Asterisk = 64, Information = 64 }
[Flags] public enum MouseButtons { None = 0, Left = 0x100000, Right = 0x200000, Middle = 0x400000, XButton1 = 0x800000, XButton2 = 0x1000000 }
public enum Orientation { Horizontal, Vertical }
public enum PowerLineStatus { Offline = 0, Online = 1, Unknown = 255 }
public enum ScrollBars { None, Horizontal, Vertical, Both }
public enum ScrollEventType { SmallDecrement, SmallIncrement, LargeDecrement, LargeIncrement, ThumbPosition, ThumbTrack, First, Last, EndScroll }
public enum SelectionMode { None, One, MultiSimple, MultiExtended }
public enum SizeType { AutoSize, Absolute, Percent }
public enum ToolTipIcon { None, Info, Warning, Error }
public enum UnhandledExceptionMode { Automatic, ThrowException, CatchException }
public enum View { LargeIcon, Details, SmallIcon, List, Tile }
public enum FixedPanel { None, Panel1, Panel2 }

[Flags]
public enum TextFormatFlags
{
    Default = 0, Top = 0, Left = 0, HorizontalCenter = 1, Right = 2, VerticalCenter = 4, Bottom = 8, WordBreak = 0x10, SingleLine = 0x20, ExpandTabs = 0x40, NoClipping = 0x100, NoPrefix = 0x800,
    TextBoxControl = 0x2000, PathEllipsis = 0x4000, EndEllipsis = 0x8000, ModifyString = 0x10000, WordEllipsis = 0x40000, HidePrefix = 0x100000,
    PreserveGraphicsClipping = 0x1000000, PreserveGraphicsTranslateTransform = 0x2000000, NoPadding = 0x10000000, LeftAndRightPadding = 0x20000000,
}

[Flags]
public enum Keys
{
    None = 0, LButton = 1, RButton = 2, Back = 8, Tab = 9, Enter = 13, Return = 13, ShiftKey = 16, ControlKey = 17, Menu = 18, Pause = 19, CapsLock = 20, Capital = 20, Escape = 27, Space = 32,
    PageUp = 33, Prior = 33, PageDown = 34, Next = 34, End = 35, Home = 36, Left = 37, Up = 38, Right = 39, Down = 40, PrintScreen = 44, Insert = 45, Delete = 46,
    D0 = 48, D1, D2, D3, D4, D5, D6, D7, D8, D9, A = 65, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z, LWin, RWin, Apps,
    NumPad0 = 96, NumPad1, NumPad2, NumPad3, NumPad4, NumPad5, NumPad6, NumPad7, NumPad8, NumPad9, Multiply, Add, Separator, Subtract, Decimal, Divide,
    F1 = 112, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12, F13, F14, F15, F16, F17, F18, F19, F20, F21, F22, F23, F24, NumLock = 144, Scroll = 145,
    LShiftKey = 160, RShiftKey, LControlKey, RControlKey, LMenu, RMenu,
    OemSemicolon = 186, Oem1 = 186, Oemplus = 187, Oemcomma = 188, OemMinus = 189, OemPeriod = 190, OemQuestion = 191, Oem2 = 191, Oemtilde = 192, Oem3 = 192, OemOpenBrackets = 219, Oem4 = 219,
    OemPipe = 220, Oem5 = 220, OemCloseBrackets = 221, Oem6 = 221, OemQuotes = 222, Oem7 = 222, Oem8 = 223, OemBackslash = 226, Oem102 = 226,
    KeyCode = 0xFFFF, Shift = 0x10000, Control = 0x20000, Alt = 0x40000, Modifiers = -65536,
}

public readonly record struct Padding(int Left, int Top, int Right, int Bottom)
{
    public static readonly Padding Empty = default;
    public Padding(int all) : this(all, all, all, all) { }
    public int All => Left == Top && Top == Right && Right == Bottom ? Left : -1;
    public int Horizontal => Left + Right;
    public int Vertical => Top + Bottom;
    public Size Size => new(Horizontal, Vertical);
}

public interface IWin32Window { IntPtr Handle { get; } }
public interface IButtonControl { DialogResult DialogResult { get; set; } void NotifyDefault(bool value); void PerformClick(); }

public class PaintEventArgs(Graphics g, Rectangle clip) : EventArgs, IDisposable { public Graphics Graphics { get; } = g; public Rectangle ClipRectangle { get; } = clip; public void Dispose() { } }
public class MouseEventArgs(MouseButtons button, int clicks, int x, int y, int delta) : EventArgs
{
    public MouseButtons Button { get; } = button;
    public int Clicks { get; } = clicks;
    public int X { get; } = x;
    public int Y { get; } = y;
    public int Delta { get; } = delta;
    public Point Location => new(X, Y);
}
public class HandledMouseEventArgs(MouseButtons b, int c, int x, int y, int d) : MouseEventArgs(b, c, x, y, d) { public bool Handled { get; set; } }
public class KeyEventArgs(Keys data) : EventArgs
{
    private bool _suppress;
    public Keys KeyData { get; } = data;
    public Keys KeyCode => KeyData & Keys.KeyCode;
    public Keys Modifiers => KeyData & Keys.Modifiers;
    public int KeyValue => (int)KeyCode;
    public bool Alt => (KeyData & Keys.Alt) != 0;
    public bool Control => (KeyData & Keys.Control) != 0;
    public bool Shift => (KeyData & Keys.Shift) != 0;
    public bool Handled { get; set; }
    public bool SuppressKeyPress { get => _suppress; set { _suppress = value; Handled = value; } }
}
public class KeyPressEventArgs(char c) : EventArgs { public char KeyChar { get; set; } = c; public bool Handled { get; set; } }
public class PreviewKeyDownEventArgs(Keys data) : EventArgs { public Keys KeyData { get; } = data; public Keys KeyCode => KeyData & Keys.KeyCode; public bool IsInputKey { get; set; } }
public class LayoutEventArgs(Control c, string p) : EventArgs { public Control AffectedControl { get; } = c; public string AffectedProperty { get; } = p; }
public class ControlEventArgs(Control c) : EventArgs { public Control Control { get; } = c; }
public class FormClosingEventArgs(CloseReason r, bool cancel) : CancelEventArgs(cancel) { public CloseReason CloseReason { get; } = r; }
public class FormClosedEventArgs(CloseReason r) : EventArgs { public CloseReason CloseReason { get; } = r; }
public class DpiChangedEventArgs(int old, int now) : CancelEventArgs { public int DeviceDpiOld { get; } = old; public int DeviceDpiNew { get; } = now; }
public class DragEventArgs(IDataObject data, int x, int y, DragDropEffects allowed) : EventArgs
{
    public IDataObject Data { get; } = data;
    public int X { get; } = x;
    public int Y { get; } = y;
    public DragDropEffects AllowedEffect { get; } = allowed;
    public DragDropEffects Effect { get; set; }
}
public class ScrollEventArgs(ScrollEventType t, int v) : EventArgs { public ScrollEventType Type { get; } = t; public int NewValue { get; set; } = v; }
public class ItemCheckEventArgs(int i, CheckState now, CheckState was) : EventArgs { public int Index { get; } = i; public CheckState NewValue { get; set; } = now; public CheckState CurrentValue { get; } = was; }
public class ItemCheckedEventArgs(ListViewItem i) : EventArgs { public ListViewItem Item { get; } = i; }
public class ItemDragEventArgs(MouseButtons b, object i) : EventArgs { public MouseButtons Button { get; } = b; public object Item { get; } = i; }
public class ColumnClickEventArgs(int c) : EventArgs { public int Column { get; } = c; }
public class MeasureItemEventArgs(Graphics g, int i, int h) : EventArgs { public Graphics Graphics { get; } = g; public int Index { get; } = i; public int ItemHeight { get; set; } = h; public int ItemWidth { get; set; } }
[Flags] public enum DrawItemState { None = 0, Selected = 1, Focus = 16, HotLight = 64 }
public class DrawItemEventArgs(Graphics g, Font f, Rectangle r, int i, DrawItemState s) : EventArgs
{
    public Graphics Graphics { get; } = g;
    public Font Font { get; } = f;
    public Rectangle Bounds { get; } = r;
    public int Index { get; } = i;
    public DrawItemState State { get; } = s;
    public void DrawBackground() { }
    public void DrawFocusRectangle() { }
}
public class DrawListViewItemEventArgs(Graphics g, ListViewItem i, Rectangle r, int n) : EventArgs
{
    public Graphics Graphics { get; } = g;
    public ListViewItem Item { get; } = i;
    public Rectangle Bounds { get; } = r;
    public int ItemIndex { get; } = n;
    public bool DrawDefault { get; set; }
}
public class DrawListViewSubItemEventArgs(Graphics g, Rectangle r, ListViewItem i, ListViewItem.ListViewSubItem s, int n, int c, ColumnHeader h) : EventArgs
{
    public Graphics Graphics { get; } = g;
    public Rectangle Bounds { get; } = r;
    public ListViewItem Item { get; } = i;
    public ListViewItem.ListViewSubItem SubItem { get; } = s;
    public int ItemIndex { get; } = n;
    public int ColumnIndex { get; } = c;
    public ColumnHeader Header { get; } = h;
    public bool DrawDefault { get; set; }
}
public class DrawListViewColumnHeaderEventArgs(Graphics g, Rectangle r, int c, ColumnHeader h) : EventArgs
{
    public Graphics Graphics { get; } = g;
    public Rectangle Bounds { get; } = r;
    public int ColumnIndex { get; } = c;
    public ColumnHeader Header { get; } = h;
    public bool DrawDefault { get; set; }
}
public class LinkLabelLinkClickedEventArgs(MouseButtons b) : EventArgs { public MouseButtons Button { get; } = b; }
public class ToolStripDropDownClosedEventArgs : EventArgs { }
public class SplitterEventArgs : EventArgs { }

public delegate void PaintEventHandler(object sender, PaintEventArgs e);
public delegate void MouseEventHandler(object sender, MouseEventArgs e);
public delegate void KeyEventHandler(object sender, KeyEventArgs e);
public delegate void KeyPressEventHandler(object sender, KeyPressEventArgs e);
public delegate void PreviewKeyDownEventHandler(object sender, PreviewKeyDownEventArgs e);
public delegate void LayoutEventHandler(object sender, LayoutEventArgs e);
public delegate void ControlEventHandler(object sender, ControlEventArgs e);
public delegate void FormClosingEventHandler(object sender, FormClosingEventArgs e);
public delegate void FormClosedEventHandler(object sender, FormClosedEventArgs e);
public delegate void DragEventHandler(object sender, DragEventArgs e);
public delegate void ScrollEventHandler(object sender, ScrollEventArgs e);
public delegate void ItemCheckEventHandler(object sender, ItemCheckEventArgs e);
public delegate void ItemCheckedEventHandler(object sender, ItemCheckedEventArgs e);
public delegate void ItemDragEventHandler(object sender, ItemDragEventArgs e);
public delegate void ColumnClickEventHandler(object sender, ColumnClickEventArgs e);
public delegate void MeasureItemEventHandler(object sender, MeasureItemEventArgs e);
public delegate void DrawItemEventHandler(object sender, DrawItemEventArgs e);
public delegate void DrawListViewItemEventHandler(object sender, DrawListViewItemEventArgs e);
public delegate void DrawListViewSubItemEventHandler(object sender, DrawListViewSubItemEventArgs e);
public delegate void DrawListViewColumnHeaderEventHandler(object sender, DrawListViewColumnHeaderEventArgs e);
public delegate void LinkLabelLinkClickedEventHandler(object sender, LinkLabelLinkClickedEventArgs e);
public delegate void ToolStripDropDownClosedEventHandler(object sender, ToolStripDropDownClosedEventArgs e);
public delegate void SplitterEventHandler(object sender, SplitterEventArgs e);

/* Window messages: nothing here sends any, the types are only there for code that listens. */
public struct Message { public int Msg { get; set; } public IntPtr HWnd { get; set; } public IntPtr WParam { get; set; } public IntPtr LParam { get; set; } public IntPtr Result { get; set; } }
public class CreateParams { public int Style { get; set; } public int ExStyle { get; set; } public int ClassStyle { get; set; } }
public class NativeWindow { public IntPtr Handle { get; private set; } public virtual void CreateHandle(CreateParams c) => Handle = 1; public virtual void DestroyHandle() => Handle = 0; protected virtual void WndProc(ref Message m) { } }

public sealed class Cursor : IDisposable
{
    internal readonly string Kind;
    internal Cursor(string kind) => Kind = kind;
    public static Point Position => Host.Pointer;
    public void Dispose() { }
}
public static class Cursors
{
    public static Cursor Default { get; } = new("Arrow");
    public static Cursor Arrow => Default;
    public static Cursor Hand { get; } = new("Hand");
    public static Cursor IBeam { get; } = new("Ibeam");
    public static Cursor WaitCursor { get; } = new("Wait");
    public static Cursor VSplit { get; } = new("SizeWestEast");
    public static Cursor HSplit { get; } = new("SizeNorthSouth");
    public static Cursor SizeWE => VSplit;
    public static Cursor SizeNS => HSplit;
    public static Cursor SizeAll { get; } = new("SizeAll");
    public static Cursor Cross { get; } = new("Cross");
    public static Cursor No { get; } = new("No");
}

// ---- accessibility: kept so the app's descriptions compile; a screen reader on Linux isn't connected yet ----
public enum AccessibleRole { Default = -1, None = 0, TitleBar, MenuBar, ScrollBar, Grip, Sound, Cursor, Caret, Alert, Window, Client, MenuPopup, MenuItem, ToolTip, Application, Document, Pane, Chart, Dialog, Border, Grouping, Separator, ToolBar, StatusBar, Table, ColumnHeader, RowHeader, Column, Row, Cell, Link, HelpBalloon, Character, List, ListItem, Outline, OutlineItem, PageTab, PropertyPage, Indicator, Graphic, StaticText, Text, PushButton, CheckButton, RadioButton, ComboBox, DropList, ProgressBar, Dial, HotkeyField, Slider, SpinButton, Diagram, Animation, Equation, ButtonDropDown, ButtonMenu, ButtonDropDownGrid, WhiteSpace, PageTabList, Clock, SplitButton, IpAddress, OutlineButton }
[Flags] public enum AccessibleStates { None = 0, Unavailable = 1, Selected = 2, Focused = 4, Pressed = 8, Checked = 16, ReadOnly = 64, HotTracked = 128, Default = 256, Expanded = 512, Collapsed = 1024, Busy = 2048, Invisible = 32768, Offscreen = 65536, Focusable = 1048576, Selectable = 2097152 }
public enum AccessibleEvents { SystemAlert = 2, Focus = 0x8005, Selection = 0x8006, StateChange = 0x800A, NameChange = 0x800C, ValueChange = 0x800E, Reorder = 0x8004, Create = 0x8000, Destroy = 0x8001 }
[Flags] public enum AccessibleSelection { None = 0, TakeFocus = 1, TakeSelection = 2, ExtendSelection = 4, AddSelection = 8, RemoveSelection = 16 }
public enum AccessibleNavigation { Up = 1, Down, Left, Right, Next, Previous, FirstChild, LastChild }
public class AccessibleObject
{
    public virtual string Name { get; set; }
    public virtual string Value { get; set; }
    public virtual string Description => null;
    public virtual string DefaultAction => null;
    public virtual string Help => null;
    public virtual string KeyboardShortcut => null;
    public virtual AccessibleRole Role => AccessibleRole.None;
    public virtual AccessibleStates State => AccessibleStates.None;
    public virtual Rectangle Bounds => Rectangle.Empty;
    public virtual AccessibleObject Parent => null;
    public virtual int GetChildCount() => 0;
    public virtual AccessibleObject GetChild(int i) => null;
    public virtual AccessibleObject GetFocused() => null;
    public virtual AccessibleObject GetSelected() => null;
    public virtual AccessibleObject HitTest(int x, int y) => null;
    public virtual AccessibleObject Navigate(AccessibleNavigation n) => null;
    public virtual void DoDefaultAction() { }
    public virtual void Select(AccessibleSelection f) { }
}

// ---- what is on the clipboard or being dragged ----
public static class DataFormats { public static readonly string FileDrop = "FileDrop", Text = "Text", UnicodeText = "UnicodeText"; }
public interface IDataObject { object GetData(string format); object GetData(Type t); bool GetDataPresent(string format); bool GetDataPresent(Type t); string[] GetFormats(); void SetData(string format, object data); void SetData(object data); }
public class DataObject : IDataObject
{
    private readonly Dictionary<string, object> _all = new(StringComparer.Ordinal);
    public DataObject() { }
    public DataObject(object data) => SetData(data);
    public DataObject(string format, object data) => SetData(format, data);
    public object GetData(string f) => _all.GetValueOrDefault(f) ?? (f == DataFormats.UnicodeText ? _all.GetValueOrDefault(DataFormats.Text) : f == DataFormats.Text ? _all.GetValueOrDefault(DataFormats.UnicodeText) : null);
    public object GetData(Type t) => _all.Values.FirstOrDefault(t.IsInstanceOfType);
    public bool GetDataPresent(string f) => GetData(f) != null;
    public bool GetDataPresent(Type t) => GetData(t) != null;
    public string[] GetFormats() => _all.Keys.ToArray();
    public void SetData(string f, object data) => _all[f] = data;
    public void SetData(object data) => _all[data is string ? DataFormats.UnicodeText : data.GetType().FullName!] = data;
}

public sealed class PowerStatus
{
    public PowerLineStatus PowerLineStatus
    {
        get
        {
            try
            {
                foreach (var d in IO.Directory.GetDirectories("/sys/class/power_supply"))
                    if (IO.File.Exists(d + "/type") && IO.File.ReadAllText(d + "/type").Trim() is "Mains" or "USB" && IO.File.Exists(d + "/online") && IO.File.ReadAllText(d + "/online").Trim() == "1") return PowerLineStatus.Online;
                return IO.Directory.GetDirectories("/sys/class/power_supply", "BAT*").Length > 0 ? PowerLineStatus.Offline : PowerLineStatus.Unknown;
            }
            catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException) { return PowerLineStatus.Unknown; }
        }
    }
}
public static class SystemInformation { public static PowerStatus PowerStatus { get; } = new(); public static int VerticalScrollBarWidth => 14; public static int HorizontalScrollBarHeight => 14; public static int DoubleClickTime => 500; public static Size DragSize => new(5, 5); public static int MouseWheelScrollLines => 3; public static bool HighContrast => false; public static bool TerminalServerSession => false; }

public static class ControlPaint
{
    public static Color Light(Color c, float p = 0.5f) => Mix(c, Color.White, p);
    public static Color Dark(Color c, float p = 0.5f) => Mix(c, Color.Black, p);
    private static Color Mix(Color a, Color b, float p) => Color.FromArgb(a.A, (int)(a.R + (b.R - a.R) * p), (int)(a.G + (b.G - a.G) * p), (int)(a.B + (b.B - a.B) * p));
}

/// <summary>Text as Windows' own controls write it, with their small margins.</summary>
public static class TextRenderer
{
    private const TextFormatFlags Wraps = TextFormatFlags.WordBreak;
    private static (float Left, float Right) Pad(Font f, TextFormatFlags t) => (t & TextFormatFlags.NoPadding) != 0 ? (0, 0) : (MathF.Ceiling(f.GetHeight() / 6), MathF.Ceiling(MathF.Ceiling(f.GetHeight() / 6) * ((t & TextFormatFlags.LeftAndRightPadding) != 0 ? 2.5f : 1.5f)));

    private static string Prefix(string s, TextFormatFlags t) => (t & TextFormatFlags.NoPrefix) != 0 || !s.Contains('&') ? s : s.Replace("&&", "\u0001").Replace("&", "").Replace('\u0001', '&');

    public static Size MeasureText(string s, Font f) => MeasureText(s, f, Size.Empty, TextFormatFlags.Default);
    public static Size MeasureText(string s, Font f, Size room) => MeasureText(s, f, room, TextFormatFlags.Default);
    public static Size MeasureText(Graphics g, string s, Font f) => MeasureText(s, f);
    public static Size MeasureText(Graphics g, string s, Font f, Size room) => MeasureText(s, f, room);
    public static Size MeasureText(Graphics g, string s, Font f, Size room, TextFormatFlags t) => MeasureText(s, f, room, t);
    public static Size MeasureText(string s, Font f, Size room, TextFormatFlags t)
    {
        if (string.IsNullOrEmpty(s)) return Size.Empty;
        f ??= Control.DefaultFont;
        s = Prefix(s, t);
        var (l, r) = Pad(f, t);
        var lines = Lines(s, f, (t & Wraps) != 0 && room.Width is > 0 and < 100_000 ? room.Width - l - r : float.MaxValue, t);
        return new Size((int)Math.Ceiling(lines.Max(x => Letters.Width(x, f)) + l + r), (int)Math.Ceiling(lines.Count * f.GetHeight()));
    }

    private static List<string> Lines(string s, Font f, float room, TextFormatFlags t)
    {
        if ((t & TextFormatFlags.SingleLine) != 0) return [s.Replace("\r", "").Replace('\n', ' ')];
        return room == float.MaxValue ? s.Replace("\r", "").Split('\n').ToList() : Letters.Break(s, f, Math.Max(1, room));
    }

    public static void DrawText(Graphics g, string s, Font f, Point p, Color c) => DrawText(g, s, f, new Rectangle(p, new Size(100_000, 100_000)), c, TextFormatFlags.Default);
    public static void DrawText(Graphics g, string s, Font f, Point p, Color c, TextFormatFlags t) => DrawText(g, s, f, new Rectangle(p, new Size(100_000, 100_000)), c, t);
    public static void DrawText(Graphics g, string s, Font f, Rectangle r, Color c) => DrawText(g, s, f, r, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    public static void DrawText(Graphics g, string s, Font f, Rectangle r, Color c, Color back, TextFormatFlags t) { using (var b = new SolidBrush(back)) g.FillRectangle(b, r); DrawText(g, s, f, r, c, t); }
    public static void DrawText(Graphics g, string s, Font f, Rectangle r, Color c, TextFormatFlags t)
    {
        if (string.IsNullOrEmpty(s) || c.A == 0) return;
        f ??= Control.DefaultFont;
        s = Prefix(s, t);
        var (l, rr) = Pad(f, t);
        float h = f.GetHeight(), room = r.Width - l - rr;
        var lines = Lines(s, f, (t & Wraps) != 0 ? room : float.MaxValue, t);
        if ((t & (TextFormatFlags.EndEllipsis | TextFormatFlags.WordEllipsis | TextFormatFlags.PathEllipsis)) != 0)
        {
            /* What doesn't fit in height goes too, its last line with the dots. */
            var fit = Math.Max(1, (int)((r.Height + 1) / h));
            if ((t & Wraps) != 0 && lines.Count > fit) { var rest = string.Join(" ", lines.Skip(fit - 1)); lines = lines.Take(fit - 1).Append(rest).ToList(); }
            for (var i = 0; i < lines.Count; i++)
                if (Letters.Width(lines[i], f) > room + 0.75f) lines[i] = (t & TextFormatFlags.PathEllipsis) != 0 ? Middle(lines[i], f, room) : Letters.Cut(lines[i], f, Math.Max(1, room), StringTrimming.EllipsisCharacter);
        }
        /* Windows centres and lowers only a single line unless told to break words; several lines start at the top there, but the app never relies on that. */
        var y = (float)r.Y;
        if ((t & TextFormatFlags.VerticalCenter) != 0) y += (r.Height - lines.Count * h) / 2; else if ((t & TextFormatFlags.Bottom) != 0) y += r.Height - lines.Count * h;
        var clip = (t & TextFormatFlags.NoClipping) == 0 && r.Width < 100_000 && (lines.Count * h > r.Height + 1 || lines.Any(x => Letters.Width(x, f) > room + 1));
        var st = clip ? g.Save() : null;
        if (clip) g.IntersectClip(r);
        using var b2 = new SolidBrush(c);
        foreach (var line in lines)
        {
            var w = (t & (TextFormatFlags.HorizontalCenter | TextFormatFlags.Right)) == 0 ? 0 : Letters.Width(line, f);
            g.Text(line, f, b2, (t & TextFormatFlags.HorizontalCenter) != 0 ? r.X + l + (room - w) / 2 : (t & TextFormatFlags.Right) != 0 ? r.Right - rr - w : r.X + l, y);
            y += h;
        }
        if (st != null) g.Restore(st);
    }

    private static string Middle(string s, Font f, float room)
    {
        var at = Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\'));
        var end = at > 0 ? s[at..] : s[(s.Length / 2)..];
        if (Letters.Width("…" + end, f) > room) return Letters.Cut(s, f, Math.Max(1, room), StringTrimming.EllipsisCharacter);
        var n = at > 0 ? at : s.Length / 2;
        while (n > 0 && Letters.Width(s[..n] + "…" + end, f) > room) n--;
        return s[..n] + "…" + end;
    }
}
