// The ground under it all: one Avalonia window for each form, its mouse, its keys and its picture.
#nullable disable
using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Drawing;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using SkiaSharp;
using AWindow = Avalonia.Controls.Window;
using Point = System.Drawing.Point;
using Size = System.Drawing.Size;

namespace System.Windows.Forms;

internal static class Host
{
    public static Point Pointer;
    public static MouseButtons Buttons;
    public static Keys Modifiers;
    /// <summary>Frames around what has the keyboard are shown once the keyboard is used, as in Windows.</summary>
    public static bool KeysUsed;
    public static Control Captured;
    public static readonly List<Form> Open = new(), Modal = new();
    public static bool Painting;
    private static bool _up;

    public static bool OnWindowThread => !_up || Dispatcher.UIThread.CheckAccess();
    public static void Post(Action a) => Dispatcher.UIThread.Post(a, DispatcherPriority.Normal);

    private sealed class Ground : Avalonia.Application { }

    public static void Start()
    {
        if (_up) return;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            Console.Error.WriteLine(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
                ? "VeraXfer: there is no screen here. The commands work without one: veraxfer help"
                : "VeraXfer: this desktop has no XWayland, which the window needs. Install the package xwayland and sign in again.");
            Environment.Exit(1);
        }
        AppBuilder.Configure<Ground>().UseX11().UseSkia().UseHarfBuzz()
            .With(new X11PlatformOptions { WmClass = "veraxfer", RenderingMode = [X11RenderingMode.Software] }).SetupWithoutStarting();
        _up = true;
        Dispatcher.UIThread.UnhandledException += (_, e) => { if (Application.Took(e.Exception)) e.Handled = true; };
    }

    public static void Wait(Func<bool> done, int most = int.MaxValue)
    {
        if (done()) return;
        var frame = new DispatcherFrame();
        var until = Environment.TickCount64 + most;
        var t = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Normal, (_, _) => { if (done() || Environment.TickCount64 > until) frame.Continue = false; });
        t.Start();
        Dispatcher.UIThread.PushFrame(frame);
        t.Stop();
    }
    /// <summary>An answer that comes later, waited for with the windows still alive.</summary>
    public static T Get<T>(Task<T> t, int most, T otherwise)
    {
        Wait(() => t.IsCompleted, most);
        return t.IsCompletedSuccessfully ? t.Result : otherwise;
    }

    /// <summary>Whether this window may be used now, or another one has to be answered first.</summary>
    public static bool May(Form f)
    {
        if (Modal.Count == 0) return true;
        for (var x = f; x != null; x = x.Owner) if (x == Modal[^1]) return true;
        return f.ShownDuring == Modal[^1];
    }

    public static void CursorNow() { foreach (var f in Open) f.CursorNow(); }

    // ---- dragging inside the program ----
    private static IDataObject _dragged;
    private static DragDropEffects _allowed, _effect;
    private static Control _over;
    private static bool _dragging;
    public static bool Dragging => _dragging;
    public static DragDropEffects Drag(Control from, IDataObject data, DragDropEffects allowed)
    {
        if (_dragging) return DragDropEffects.None;
        (_dragging, _dragged, _allowed, _effect, _over, Captured) = (true, data, allowed, DragDropEffects.None, null, null);
        try { Wait(() => !_dragging); } finally { _dragging = false; CursorNow(); }
        return _effect;
    }
    public static Cursor DragCursor => _effect == DragDropEffects.None ? Cursors.No : new Cursor("DragCopy");
    public static void DragMove(Form f, Point p) => DragOver(f, p, _dragged, _allowed, ref _over, ref _effect);
    public static void DragEnd(Form f, Point p, bool drop)
    {
        if (!_dragging) return;
        var (c, d) = (_over, _dragged);
        if (!drop) _effect = DragDropEffects.None;
        _over = null;
        if (c != null)
        {
            if (drop && _effect != DragDropEffects.None) c.Dragged("drop", new DragEventArgs(d, Pointer.X, Pointer.Y, _allowed) { Effect = _effect }); else c.Dragged("leave", null);
        }
        _dragging = false;
    }
    public static void DragOver(Form f, Point p, IDataObject d, DragDropEffects allowed, ref Control over, ref DragDropEffects effect)
    {
        var c = p.X < 0 ? null : f.At(p);
        while (c is { AllowDrop: false }) c = c.Parent;
        if (c != over)
        {
            over?.Dragged("leave", null);
            over = c;
            effect = DragDropEffects.None;
            if (c != null) { var e = new DragEventArgs(d, Pointer.X, Pointer.Y, allowed); c.Dragged("enter", e); effect = e.Effect; }
        }
        if (c == null) return;
        var o = new DragEventArgs(d, Pointer.X, Pointer.Y, allowed) { Effect = effect };
        c.Dragged("over", o);
        effect = o.Effect & allowed;
    }
}

public static class Application
{
    public static event EventHandler ApplicationExit, Idle;
    public static event Threading.ThreadExceptionEventHandler ThreadException;
    public static FormCollection OpenForms { get; } = new();
    public static string ProductVersion => (Reflection.Assembly.GetEntryAssembly() is { } a ? ((Reflection.AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(a, typeof(Reflection.AssemblyInformationalVersionAttribute)))?.InformationalVersion : null) ?? "";
    public static string ExecutablePath => Environment.ProcessPath ?? "";
    public static string StartupPath => AppContext.BaseDirectory;
    public static bool MessageLoop { get; private set; }
    public static void EnableVisualStyles() { }
    public static void SetCompatibleTextRenderingDefault(bool b) { }
    public static bool SetHighDpiMode(HighDpiMode m) => true;
    public static void SetUnhandledExceptionMode(UnhandledExceptionMode m) { }
    public static void DoEvents() => Host.Wait(() => true);
    private static CancellationTokenSource _run;
    public static void Run(Form f)
    {
        Host.Start();
        _run = new CancellationTokenSource();
        f.FormClosed += (_, _) => _run.Cancel();
        f.Show();
        MessageLoop = true;
        if (!_run.IsCancellationRequested) Dispatcher.UIThread.MainLoop(_run.Token);
        MessageLoop = false;
        ApplicationExit?.Invoke(null, EventArgs.Empty);
    }
    public static void Exit() { foreach (var f in Host.Open.ToList()) f.Close(); _run?.Cancel(); }
    /// <summary>A mistake in one click never takes the window down: the app hears of it, and goes on.</summary>
    internal static bool Took(Exception ex)
    {
        if (ex is Reflection.TargetInvocationException { InnerException: { } i }) ex = i;
        if (ThreadException == null) return false;
        ThreadException(null, new Threading.ThreadExceptionEventArgs(ex));
        return true;
    }
    internal static void Rest() => Idle?.Invoke(null, EventArgs.Empty);
}
public sealed class FormCollection : IEnumerable { public int Count => Host.Open.Count; public Form this[int i] => Host.Open[i]; public IEnumerator GetEnumerator() => Host.Open.ToList().GetEnumerator(); }

public class Timer : Component
{
    private readonly DispatcherTimer _t = new(DispatcherPriority.Normal);
    public Timer() => _t.Tick += (_, _) => { try { OnTick(EventArgs.Empty); } catch (Exception ex) when (Application.Took(ex)) { } };
    public Timer(IContainer c) : this() { }
    public int Interval { get => (int)_t.Interval.TotalMilliseconds; set => _t.Interval = TimeSpan.FromMilliseconds(value); }
    public bool Enabled { get => _t.IsEnabled; set { if (value) _t.Start(); else _t.Stop(); } }
    public object Tag { get; set; }
    public event EventHandler Tick;
    public void Start() => _t.Start();
    public void Stop() => _t.Stop();
    protected virtual void OnTick(EventArgs e) => Tick?.Invoke(this, e);
    protected override void Dispose(bool d) { if (d) _t.Stop(); base.Dispose(d); }
}

public sealed class Screen
{
    public Rectangle Bounds { get; private init; }
    public Rectangle WorkingArea { get; private init; }
    public bool Primary { get; private init; }
    private static AWindow _ask;
    private static Screen Of(Avalonia.Platform.Screen s)
    {
        Rectangle R(PixelRect r) => new((int)(r.X / s.Scaling), (int)(r.Y / s.Scaling), (int)(r.Width / s.Scaling), (int)(r.Height / s.Scaling));
        return new Screen { Bounds = R(s.Bounds), WorkingArea = R(s.WorkingArea), Primary = s.IsPrimary };
    }
    public static Screen[] AllScreens { get { Host.Start(); _ask ??= new AWindow(); var l = _ask.Screens.All.Select(Of).ToArray(); return l.Length > 0 ? l : [new Screen { Bounds = new(0, 0, 1280, 800), WorkingArea = new(0, 0, 1280, 800), Primary = true }]; } }
    public static Screen PrimaryScreen => AllScreens.FirstOrDefault(s => s.Primary) ?? AllScreens[0];
    public static Screen FromPoint(Point p) => AllScreens.FirstOrDefault(s => s.Bounds.Contains(p)) ?? PrimaryScreen;
    public static Screen FromControl(Control c) => FromPoint(c.FindForm() is { } f ? new Point(f.Left + f.Width / 2, f.Top + f.Height / 2) : Point.Empty);
    public static Screen FromHandle(IntPtr h) => PrimaryScreen;
    public static Rectangle GetWorkingArea(Control c) => FromControl(c).WorkingArea;
}

public static class Clipboard
{
    private static IClipboard Of => Host.Open.Select(f => f.Win?.Clipboard).FirstOrDefault(c => c != null);
    private static string _own;
    public static string GetText() { var c = Of; return c == null ? _own ?? "" : Host.Get(c.TryGetTextAsync(), 1500, null) ?? ""; }
    public static bool ContainsText() => GetText().Length > 0;
    public static void SetText(string s)
    {
        ArgumentException.ThrowIfNullOrEmpty(s);
        _own = s;
        /* Windows' line ends would show as signs in other programs here. */
        if (Of is { } c) _ = c.SetTextAsync(s.Replace("\r\n", "\n"));
    }
    public static void Clear() { _own = null; if (Of is { } c) _ = c.ClearAsync(); }
    public static bool ContainsFileDropList() => GetFileDropList().Count > 0;
    public static StringCollection GetFileDropList()
    {
        var l = new StringCollection();
        if (Of is not { } c) return l;
        foreach (var f in Host.Get(c.TryGetFilesAsync(), 1500, null) ?? []) if (f.Path is { IsFile: true } p) l.Add(p.LocalPath);
        return l;
    }
    public static void SetDataObject(object o) { if (o is string s) SetText(s); }
    public static void SetDataObject(object o, bool keep) => SetDataObject(o);
}

public class Form : ContainerControl
{
    internal AWindow Win;
    private Surface _surface;
    private Control _focus;
    internal Control Over;
    private Control _pressed;
    private long _pressedAt;
    private Point _pressedOn;
    private int _clicks;
    private bool _loaded, _closing, _gone, _modal, _fromWin, _shownOnce;
    private DispatcherFrame _frame;
    private DialogResult _result;
    private FormWindowState _state;
    private Rectangle _restore;
    private Icon _icon;
    private double _opacity = 1;
    private readonly List<PopupSurface> _pops = new();
    internal Form ShownDuring;

    public Form() { Host.Start(); StartHidden(); SetStyle(ControlStyles.Selectable, false); }
    protected override Size DefaultSize => new(300, 300);

    // ---- what it is ----
    public FormBorderStyle FormBorderStyle { get; set; } = FormBorderStyle.Sizable;
    public FormStartPosition StartPosition { get; set; } = FormStartPosition.WindowsDefaultLocation;
    public override string Text { get => base.Text; set { base.Text = value; if (Win != null) Win.Title = value; } }
    public Icon Icon { get => _icon; set { _icon = value; Badge(); } }
    public bool ShowIcon { get; set; } = true;
    public bool MaximizeBox { get; set; } = true;
    public bool MinimizeBox { get; set; } = true;
    public bool ControlBox { get; set; } = true;
    public bool ShowInTaskbar { get; set; } = true;
    public bool TopMost { get; set { field = value; if (Win != null) Win.Topmost = value; } }
    public bool KeyPreview { get; set; }
    public bool HelpButton { get; set; }
    public SizeGripStyle SizeGripStyle { get; set; }
    public AutoScaleMode AutoScaleMode { get; set; }
    public SizeF AutoScaleDimensions { get; set; }
    public new AutoSizeMode AutoSizeMode { get; set; } = AutoSizeMode.GrowOnly;
    public double Opacity { get => _opacity; set { _opacity = Math.Clamp(value, 0, 1); if (Win != null) Win.Opacity = _opacity; } }
    public Form Owner { get; set; }
    public Form[] OwnedForms => Host.Open.Where(f => f.Owner == this).ToArray();
    public bool Modal => _modal;
    public IButtonControl AcceptButton { get; set; }
    public IButtonControl CancelButton { get; set; }
    public bool TopLevel { get; set; } = true;
    /// <summary>Shown without taking the keyboard from the window in use.</summary>
    protected virtual bool ShowWithoutActivation => false;
    public static Form ActiveForm => Host.Open.FirstOrDefault(f => f.ActiveNow) ?? Host.Open.LastOrDefault();
    public DialogResult DialogResult { get => _result; set { _result = value; if (_modal && value != DialogResult.None) Host.Post(Check); } }
    public FormWindowState WindowState
    {
        get => _state;
        set
        {
            if (_state == value) return;
            if (_state == FormWindowState.Normal) _restore = Bounds;
            _state = value;
            if (Win != null) Win.WindowState = value switch { FormWindowState.Maximized => Avalonia.Controls.WindowState.Maximized, FormWindowState.Minimized => Avalonia.Controls.WindowState.Minimized, _ => Avalonia.Controls.WindowState.Normal };
            OnResize(EventArgs.Empty);
        }
    }
    public Rectangle RestoreBounds => _state == FormWindowState.Normal ? Bounds : _restore;
    public Rectangle DesktopBounds { get => Bounds; set => Bounds = value; }
    public void SetDesktopLocation(int x, int y) => Location = new Point(x, y);

    // ---- opening ----
    private void Make()
    {
        if (Win != null) return;
        _surface = new Surface(this);
        Win = new AWindow
        {
            Title = Text, Content = _surface, ShowInTaskbar = ShowInTaskbar, Topmost = TopMost, Opacity = _opacity,
            ShowActivated = !ShowWithoutActivation, CanResize = FormBorderStyle is FormBorderStyle.Sizable or FormBorderStyle.SizableToolWindow, CanMaximize = MaximizeBox && FormBorderStyle is FormBorderStyle.Sizable, CanMinimize = MinimizeBox,
            WindowDecorations = FormBorderStyle == FormBorderStyle.None ? WindowDecorations.None : WindowDecorations.Full, WindowStartupLocation = WindowStartupLocation.Manual,
            Template = new Avalonia.Controls.Templates.FuncControlTemplate<AWindow>((w, _) => new Avalonia.Controls.Presenters.ContentPresenter { Name = "PART_ContentPresenter", [!Avalonia.Controls.Presenters.ContentPresenter.ContentProperty] = w[!ContentControl.ContentProperty] }),
        };
        Win.Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromRgb(BackColor.R, BackColor.G, BackColor.B));
        Badge();
        Win.Closing += (_, e) => { if (_gone) return; e.Cancel = true; if (Host.May(this)) CloseNow(e.CloseReason == WindowCloseReason.OSShutdown ? CloseReason.WindowsShutDown : CloseReason.UserClosing); else Host.Modal[^1].Activate(); };
        Win.Activated += (_, _) => Active(true);
        Win.Deactivated += (_, _) => Active(false);
        Win.PositionChanged += (_, e) => { if (_state != FormWindowState.Normal || _placing) return; _fromWin = true; Location = new Point((int)Math.Round(e.Point.X / Win.DesktopScaling), (int)Math.Round(e.Point.Y / Win.DesktopScaling)); _fromWin = false; };
        Win.Resized += (_, e) => { _fromWin = true; Size = new Size((int)Math.Round(e.ClientSize.Width), (int)Math.Round(e.ClientSize.Height)); _fromWin = false; };
        Win.PropertyChanged += (_, e) =>
        {
            if (e.Property != AWindow.WindowStateProperty) return;
            var s = Win.WindowState switch { Avalonia.Controls.WindowState.Minimized => FormWindowState.Minimized, Avalonia.Controls.WindowState.Maximized or Avalonia.Controls.WindowState.FullScreen => FormWindowState.Maximized, _ => FormWindowState.Normal };
            if (s == _state) return;
            if (_state == FormWindowState.Normal) _restore = Bounds;
            _state = s;
            OnResize(EventArgs.Empty);
        };
        SizeLimits();
    }
    private bool _placing;
    private void Badge() { if (Win != null && _icon?.Png() is { } b) Win.Icon = new WindowIcon(new IO.MemoryStream(b)); }
    private void SizeLimits()
    {
        if (Win == null) return;
        (Win.MinWidth, Win.MinHeight) = (MinimumSize.Width, MinimumSize.Height);
        if (MaximumSize.Width > 0) Win.MaxWidth = MaximumSize.Width;
        if (MaximumSize.Height > 0) Win.MaxHeight = MaximumSize.Height;
    }
    public override Size MinimumSize { get => base.MinimumSize; set { base.MinimumSize = value; SizeLimits(); } }
    public override Size MaximumSize { get => base.MaximumSize; set { base.MaximumSize = value; SizeLimits(); } }
    protected override void SetBoundsCore(int x, int y, int w, int h, BoundsSpecified s)
    {
        base.SetBoundsCore(x, y, w, h, s);
        if (Win == null || _fromWin) return;
        if ((s & BoundsSpecified.Size) != 0 && (Win.Width != Width || Win.Height != Height)) { Win.Width = Width; Win.Height = Height; }
        if ((s & BoundsSpecified.Location) != 0) Win.Position = new PixelPoint((int)(Left * Win.DesktopScaling), (int)(Top * Win.DesktopScaling));
    }
    internal override void Moved() => Dirty();

    protected override void SetVisibleCore(bool v)
    {
        if (v == Shown_) return;
        if (!v) { Win?.Hide(); Host.Open.Remove(this); base.SetVisibleCore(false); return; }
        if (IsDisposed) throw new ObjectDisposedException(GetType().Name);
        Host.Start();
        Make();
        CreateControl();
        if (!Host.Open.Contains(this)) Host.Open.Add(this);
        ShownDuring = Host.Modal.LastOrDefault(f => f != this);
        base.SetVisibleCore(true);
        if (AutoSize) Size = GetPreferredSize(Size.Empty) is var p && AutoSizeMode == AutoSizeMode.GrowOnly ? new Size(Math.Max(p.Width, Width), Math.Max(p.Height, Height)) : p;
        PerformLayout();
        Place();
        if (!_loaded) { _loaded = true; OnLoad(EventArgs.Empty); if (_gone || IsDisposed) return; PerformLayout(); }
        var at = Win.Position;
        _placing = true;
        Win.Width = Width;
        Win.Height = Height;
        if (_state == FormWindowState.Maximized) Win.WindowState = Avalonia.Controls.WindowState.Maximized; else if (_state == FormWindowState.Minimized) Win.WindowState = Avalonia.Controls.WindowState.Minimized;
        var owner = Owner is { Win.IsVisible: true } o ? o.Win : null;
        if (owner != null) Win.Show(owner); else Win.Show();
        if (StartPosition != FormStartPosition.WindowsDefaultLocation) Win.Position = at;
        _placing = false;
        if (_modal) Win.Activate();
        _surface.Focus();
        if (_focus == null || !_focus.Visible) { if (ActiveKept is { Visible: true, Enabled: true } k) SetFocus(k); else SelectNextControl(null, true, true, true, false); }
        if (!_shownOnce) { _shownOnce = true; Host.Post(() => { if (!IsDisposed && Shown_) OnShown(EventArgs.Empty); }); }
    }
    private void Place()
    {
        if (StartPosition == FormStartPosition.Manual) { Win.Position = new PixelPoint((int)(Left * Scale), (int)(Top * Scale)); return; }
        if (StartPosition == FormStartPosition.WindowsDefaultLocation) return;
        var on = StartPosition == FormStartPosition.CenterParent && (Owner ?? (ActiveForm != this ? ActiveForm : null)) is { } p ? p.Bounds : Screen.PrimaryScreen.WorkingArea;
        var room = Screen.FromPoint(new Point(on.X + on.Width / 2, on.Y + on.Height / 2)).WorkingArea;
        if (Height > room.Height - 36) Height = Math.Max(200, room.Height - 36);
        if (Width > room.Width) Width = room.Width;
        Location = new Point(Math.Clamp(on.X + (on.Width - Width) / 2, room.X, Math.Max(room.X, room.Right - Width)), Math.Clamp(on.Y + (on.Height - Height) / 2, room.Y, Math.Max(room.Y, room.Bottom - Height - 36)));
        Win.Position = new PixelPoint((int)(Left * Scale), (int)(Top * Scale));
    }
    private new double Scale => Win.DesktopScaling;
    public void Show(IWin32Window owner) { Owner = (owner as Control)?.FindForm(); Show(); }
    public DialogResult ShowDialog() => ShowDialog(null);
    public DialogResult ShowDialog(IWin32Window owner)
    {
        Owner = (owner as Control)?.FindForm() ?? Owner ?? (ActiveForm is { } a && a != this ? a : null);
        if (Host.Captured != null) Host.Captured = null;
        _result = DialogResult.None;
        _modal = true;
        _gone = false;
        Host.Modal.Add(this);
        _frame = new DispatcherFrame();
        foreach (var f in Host.Open) f.UnpopAll();
        try
        {
            Show();
            if (_result != DialogResult.None) Host.Post(Check);
            if (!_gone && !IsDisposed) Dispatcher.UIThread.PushFrame(_frame);
        }
        finally
        {
            _modal = false;
            Host.Modal.Remove(this);
            Visible = false;
            Dismiss();
            if (Host.Modal.Count > 0) Host.Post(Host.Modal[^1].Check);
            (Owner is { Shown_: true } o ? o : Host.Open.LastOrDefault())?.Activate();
        }
        return _result;
    }
    /// <summary>An answer was given. It counts once the click that gave it is over, and no question of its own is still open.</summary>
    private void Check() { if (_modal && _result != DialogResult.None && Host.Modal.Count > 0 && Host.Modal[^1] == this) CloseNow(CloseReason.None); }
    private void Dismiss() { if (Win == null) return; _gone = true; var w = Win; Win = null; w.Close(); }

    // ---- closing ----
    public void Close() { if (!IsDisposed) CloseNow(CloseReason.UserClosing); }
    private void CloseNow(CloseReason why)
    {
        if (_closing || _gone) return;
        _closing = true;
        try
        {
            var e = new FormClosingEventArgs(why, false);
            OnFormClosing(e);
            if (e.Cancel) { _result = DialogResult.None; return; }
            foreach (var f in OwnedForms) if (f != this && !f._modal) f.Close();
            _gone = true;
            if (_modal)
            {
                if (_result == DialogResult.None) _result = DialogResult.Cancel;
                OnFormClosed(new FormClosedEventArgs(why));
                _frame.Continue = false;
                return;
            }
            OnFormClosed(new FormClosedEventArgs(why));
            Dispose();
        }
        finally { _closing = false; }
    }
    protected override void Dispose(bool d)
    {
        if (d && !IsDisposed)
        {
            Host.Open.Remove(this);
            foreach (var p in _pops.ToList()) p.Dispose();
            _pops.Clear();
            Dismiss();
        }
        base.Dispose(d);
    }

    // ---- active ----
    internal bool ActiveNow;
    public void Activate() { if (Win == null) return; if (_state == FormWindowState.Minimized) WindowState = FormWindowState.Normal; Win.Activate(); _surface?.Focus(); }
    private void Active(bool on)
    {
        if (ActiveNow == on) return;
        if (on && !Host.May(this)) { Host.Post(() => { if (Host.Modal.Count > 0) Host.Modal[^1].Activate(); }); return; }
        ActiveNow = on;
        if (!on) { UnpopAll(); if (Host.Captured?.FindForm() == this) Host.Captured = null; }
        try { _focus?.FormFocus(on); if (on) { OnActivated(EventArgs.Empty); AnyActive?.Invoke(this, EventArgs.Empty); } else OnDeactivate(EventArgs.Empty); }
        catch (Exception ex) when (Application.Took(ex)) { }
    }
    internal static event EventHandler AnyActive;
    internal Control Focus_ => _focus;
    internal void SetFocus(Control c)
    {
        if (_focus == c) return;
        var was = _focus;
        _focus = c;
        ActiveKept = c;
        if (ActiveNow) was?.FocusWent();
        if (_focus != c) return;
        if (ActiveNow) c?.FocusCame();
        for (var p = c?.Parent; p != null; p = p.Parent) if (p is ScrollableControl { AutoScroll: true } s) s.ScrollControlIntoView(c);
        Dirty();
    }
    /// <summary>This control goes away or is hidden: nothing may still point at it.</summary>
    internal void Forget(Control c)
    {
        bool In(Control x) => x != null && (x == c || c.Contains(x));
        if (In(_focus)) { var was = _focus; _focus = null; if (ActiveNow) was.FocusWent(); }
        if (In(Over)) Over = null;
        if (In(_pressed)) _pressed = null;
        if (In(Host.Captured)) Host.Captured = null;
    }

    // ---- over the content ----
    internal void Popup(PopupSurface s, Control by, Point p, int up)
    {
        if (s.Hint_) foreach (var h in _pops.Where(x => x.Hint_).ToList()) Unpop(h);
        else if (s.Above == null) UnpopAll();
        if (by != null) { var o = by.InForm(); p = new Point(p.X + o.X - 4, p.Y + o.Y - 3); }
        s.On = this;
        var room = ClientSize;
        if (s.Height > room.Height) s.Height = room.Height;
        if (p.Y + s.Height > room.Height) p.Y = up > 0 && p.Y - up - s.Height + 8 >= 0 ? p.Y - up - s.Height + 8 : Math.Max(0, room.Height - s.Height);
        p.X = Math.Clamp(p.X, 0, Math.Max(0, room.Width - s.Width));
        s.Location = p;
        _pops.Add(s);
        Dirty();
    }
    internal void Unpop(PopupSurface s)
    {
        var i = _pops.IndexOf(s);
        if (i < 0) return;
        foreach (var x in _pops.Where(x => x.Above == s).ToList()) Unpop(x);
        _pops.Remove(s);
        if (Over == s) Over = null;
        if (Host.Captured == s) Host.Captured = null;
        s.On = null;
        Dirty();
        s.Gone?.Invoke();
        s.Dispose();
    }
    internal void UnpopAll() { while (_pops.Count > 0) Unpop(_pops[0]); }
    private PopupSurface PopAt(Point p) => _pops.LastOrDefault(s => !s.Hint_ && s.Bounds.Contains(p));
    private bool Busy => _pops.Any(p => !p.Hint_);

    // ---- mouse ----
    private static Point In(Control c, Point p) { var o = c is PopupSurface ? c.Location : c.InForm(); return new Point(p.X - o.X, p.Y - o.Y); }
    internal void PointerAt(Point p) => Host.Pointer = new Point(Left + p.X, Top + p.Y);
    internal void MouseMove_(Point p)
    {
        PointerAt(p);
        if (!Host.May(this)) return;
        if (Host.Dragging) { Host.DragMove(this, p); CursorNow(); return; }
        var held = Host.Captured ?? _pressed;
        var c = held ?? (ClientRectangle.Contains(p) ? (Control)PopAt(p) ?? (Busy ? this : At(p)) : null);
        SetOver(held != null && held.FindForm() == this && !new Rectangle(Point.Empty, held.Size).Contains(In(held, p)) && held is ButtonBase ? null : c);
        if (c != null) { var q = In(c, p); c.Mouse("move", new MouseEventArgs(Host.Buttons, 0, q.X, q.Y, 0)); }
        CursorNow();
    }
    private void SetOver(Control c)
    {
        if (Over == c) return;
        var was = Over;
        Over = c;
        was?.Mouse("leave", null);
        c?.Mouse("enter", null);
    }
    internal void MouseGone() { if (Host.Captured == null && _pressed == null) SetOver(null); }
    internal void CursorNow()
    {
        if (_surface == null) return;
        var k = (Host.Dragging ? Host.DragCursor : Over?.Cursor ?? Cursors.Default).Kind;
        if (k == _kind) return;
        _kind = k;
        _surface.Cursor = new Avalonia.Input.Cursor(Enum.Parse<StandardCursorType>(k));
    }
    private string _kind = "";
    internal void MouseDown_(Point p, MouseButtons b)
    {
        PointerAt(p);
        Host.KeysUsed = false;
        if (!Host.May(this)) { Host.Modal[^1].Activate(); return; }
        foreach (var h in _pops.Where(x => x.Hint_).ToList()) Unpop(h);
        Control c = PopAt(p);
        /* A click beside an open menu only closes it. */
        if (c == null && Busy) { UnpopAll(); return; }
        c ??= Host.Captured ?? At(p);
        var near = Math.Abs(p.X - _pressedOn.X) < 5 && Math.Abs(p.Y - _pressedOn.Y) < 5;
        _clicks = near && _last == c && Environment.TickCount64 - _pressedAt < SystemInformation.DoubleClickTime && _clicks == 1 ? 2 : 1;
        (_pressed, _last, _pressedAt, _pressedOn) = (c, c, Environment.TickCount64, p);
        SetOver(c);
        if (c.TakesClick) c.Focus();
        var q = In(c, p);
        c.Mouse("down", new MouseEventArgs(b, _clicks, q.X, q.Y, 0));
    }
    private Control _last;
    internal void MouseUp_(Point p, MouseButtons b)
    {
        PointerAt(p);
        if (Host.Dragging) { Host.DragEnd(this, p, true); _pressed = null; return; }
        if (!Host.May(this)) { _pressed = null; return; }
        var c = Host.Captured ?? _pressed;
        var down = _pressed;
        _pressed = null;
        if (c == null) return;
        var q = In(c, p);
        var e = new MouseEventArgs(b, _clicks, q.X, q.Y, 0);
        if (down == c && new Rectangle(Point.Empty, c.Size).Contains(q)) c.Mouse(_clicks == 2 && c.Doubles ? "double" : "click", e);
        if (!c.IsDisposed) c.Mouse("up", e);
        if (b == MouseButtons.Right && !c.IsDisposed && c is not PopupSurface)
            for (var m = c; m != null; m = m.Parent) if (m.ContextMenuStrip is { } menu) { menu.Show(c, q); break; }
        if (!IsDisposed && Shown_) MouseMove_(p);
    }
    internal void Wheel_(Point p, int d)
    {
        if (!Host.May(this)) return;
        var c = (Control)PopAt(p) ?? (Busy ? null : At(p));
        if (c == null) return;
        foreach (var h in _pops.Where(x => x.Hint_).ToList()) Unpop(h);
        var q = In(c, p);
        c.Mouse("wheel", new HandledMouseEventArgs(Host.Buttons, 0, q.X, q.Y, d));
        if (!IsDisposed && Shown_) MouseMove_(p);
    }

    // ---- keys. True: nothing more is to be done with it, also no letter written ----
    internal bool KeyDown_(Keys k)
    {
        Host.Modifiers = k & Keys.Modifiers;
        if (!Host.May(this)) return true;
        if (Host.Dragging) { if ((k & Keys.KeyCode) == Keys.Escape) Host.DragEnd(this, Point.Empty, false); return true; }
        if ((k & Keys.KeyCode) is Keys.Tab or Keys.Menu && !Host.KeysUsed) { Host.KeysUsed = true; Refresh(); }
        if (_pops.LastOrDefault(p => !p.Hint_ && p.Above == null) is { } pop && (pop.Key(k & Keys.KeyCode) || pop is MenuSurface)) return true;
        var c = _focus ?? this;
        try
        {
            if (c.Command(k)) return true;
            if (!c.Wants(k) && c.Dialog(k)) return true;
            var e = new KeyEventArgs(k);
            if (KeyPreview && c != this) { OnKeyDown(e); if (e.SuppressKeyPress) return true; }
            c.Key(e);
            if (e.SuppressKeyPress) return true;
            var ch = (k & Keys.KeyCode) switch { Keys.Enter => '\r', Keys.Back => '\b', Keys.Escape => '\x1b', Keys.Tab => '\t', _ => (k & (Keys.Control | Keys.Alt)) == Keys.Control && (k & Keys.KeyCode) is >= Keys.A and <= Keys.Z ? (char)((k & Keys.KeyCode) - Keys.A + 1) : '\0' };
            if (ch == '\0') return false;
            Letters_(ch.ToString());
            return true;
        }
        catch (Exception ex) when (Application.Took(ex)) { return true; }
    }
    internal void KeyUp_(Keys k) { Host.Modifiers = k & Keys.Modifiers; if (Host.May(this)) try { (_focus ?? this).KeyGone(new KeyEventArgs(k)); } catch (Exception ex) when (Application.Took(ex)) { } }
    internal void Letters_(string s)
    {
        if (!Host.May(this) || _pops.Any(p => p is MenuSurface)) return;
        try { foreach (var x in s) { var c = _focus ?? this; c.Letter(new KeyPressEventArgs(x)); } }
        catch (Exception ex) when (Application.Took(ex)) { }
    }
    protected override bool ProcessDialogKey(Keys k)
    {
        switch (k & ~Keys.Shift)
        {
            case Keys.Tab: return SelectNextControl(_focus, (k & Keys.Shift) == 0, true, true, true);
            case Keys.Escape when CancelButton != null: CancelButton.PerformClick(); return true;
            case Keys.Enter:
                if (_focus is Button b) { b.PerformClick(); return true; }
                if (_focus is LinkLabel) return false;
                if (AcceptButton is { } a) { a.PerformClick(); return true; }
                return false;
        }
        return false;
    }
    protected override bool ProcessCmdKey(ref Message m, Keys k) => false;

    // ---- picture ----
    private bool _dirty;
    internal void Dirty()
    {
        if (_surface == null || _dirty) return;
        _dirty = true;
        if (Host.Painting || !Host.OnWindowThread) Host.Post(() => { _dirty = false; _surface?.InvalidateVisual(); });
        else { _surface.InvalidateVisual(); }
    }
    internal SKPicture Record()
    {
        _dirty = false;
        Host.Painting = true;
        try
        {
            using var rec = new SKPictureRecorder();
            var k = rec.BeginRecording(new SKRect(0, 0, Width, Height));
            Draw(k);
            foreach (var p in _pops) { var n = k.Save(); k.Translate(p.Left, p.Top); p.Draw(k); k.RestoreToCount(n); }
            return rec.EndRecording();
        }
        finally { Host.Painting = false; }
    }
    /// <summary>What the window shows now, as a PNG: for looking at a change without a screen.</summary>
    internal byte[] Picture(float scale = 1)
    {
        using var pic = Record();
        using var s = SKSurface.Create(new SKImageInfo((int)(Width * scale), (int)(Height * scale)));
        s.Canvas.Scale(scale);
        s.Canvas.DrawPicture(pic);
        using var i = s.Snapshot();
        using var d = i.Encode(SKEncodedImageFormat.Png, 100);
        return d.ToArray();
    }

    // ---- what happened ----
    public event EventHandler Load, Shown, Activated, Deactivate;
    public event FormClosingEventHandler FormClosing;
    public event FormClosedEventHandler FormClosed;
    protected virtual void OnLoad(EventArgs e) => Load?.Invoke(this, e);
    protected virtual void OnShown(EventArgs e) => Shown?.Invoke(this, e);
    protected virtual void OnActivated(EventArgs e) => Activated?.Invoke(this, e);
    protected virtual void OnDeactivate(EventArgs e) => Deactivate?.Invoke(this, e);
    protected virtual void OnFormClosing(FormClosingEventArgs e) => FormClosing?.Invoke(this, e);
    protected virtual void OnFormClosed(FormClosedEventArgs e) => FormClosed?.Invoke(this, e);
    protected virtual void OnDpiChanged(DpiChangedEventArgs e) { }
}
public enum SizeGripStyle { Auto, Show, Hide }
public enum AutoScaleMode { None, Font, Dpi, Inherit }

/// <summary>The one thing in an Avalonia window: the form's picture, and what is done to it.</summary>
internal sealed class Surface : Avalonia.Controls.Control
{
    private readonly Form _f;
    public Surface(Form f)
    {
        _f = f;
        Focusable = true;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) => Outside(e, false));
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => { if (_fx == null) return; Host.DragOver(_f, new Point(-1, -1), _fx, DragDropEffects.Copy, ref _over, ref _effect); _fx = null; });
        AddHandler(DragDrop.DropEvent, (_, e) => Outside(e, true));
    }
    private sealed class Picture(SKPicture p, Rect r) : ICustomDrawOperation
    {
        public Rect Bounds => r;
        public void Dispose() => p.Dispose();
        public bool Equals(ICustomDrawOperation o) => ReferenceEquals(o, this);
        public bool HitTest(Avalonia.Point q) => true;
        public void Render(Avalonia.Media.ImmediateDrawingContext c) { if (c.TryGetFeature<ISkiaSharpApiLeaseFeature>() is { } f) using (var l = f.Lease()) l.SkCanvas.DrawPicture(p); }
    }
    public override void Render(Avalonia.Media.DrawingContext c) { if (Bounds.Width >= 1 && Bounds.Height >= 1) c.Custom(new Picture(_f.Record(), new Rect(Bounds.Size))); }

    private static Point P(PointerEventArgs e, Visual v) { var p = e.GetPosition(v); return new Point((int)Math.Floor(p.X), (int)Math.Floor(p.Y)); }
    private static MouseButtons B(PointerPointProperties p) => (p.IsLeftButtonPressed ? MouseButtons.Left : 0) | (p.IsRightButtonPressed ? MouseButtons.Right : 0) | (p.IsMiddleButtonPressed ? MouseButtons.Middle : 0) | (p.IsXButton1Pressed ? MouseButtons.XButton1 : 0) | (p.IsXButton2Pressed ? MouseButtons.XButton2 : 0);
    private static Keys M(KeyModifiers m) => ((m & KeyModifiers.Shift) != 0 ? Keys.Shift : 0) | ((m & KeyModifiers.Control) != 0 ? Keys.Control : 0) | ((m & KeyModifiers.Alt) != 0 ? Keys.Alt : 0);
    protected override void OnPointerMoved(PointerEventArgs e) { Host.Modifiers = M(e.KeyModifiers); Host.Buttons = B(e.GetCurrentPoint(this).Properties); _f.MouseMove_(P(e, this)); }
    protected override void OnPointerExited(PointerEventArgs e) => _f.MouseGone();
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        var q = e.GetCurrentPoint(this).Properties;
        Host.Modifiers = M(e.KeyModifiers);
        Host.Buttons = B(q);
        _f.MouseDown_(P(e, this), q.PointerUpdateKind switch { PointerUpdateKind.RightButtonPressed => MouseButtons.Right, PointerUpdateKind.MiddleButtonPressed => MouseButtons.Middle, PointerUpdateKind.XButton1Pressed => MouseButtons.XButton1, PointerUpdateKind.XButton2Pressed => MouseButtons.XButton2, _ => MouseButtons.Left });
        e.Handled = true;
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        Host.Buttons = B(e.GetCurrentPoint(this).Properties);
        _f.MouseUp_(P(e, this), e.InitialPressMouseButton switch { MouseButton.Right => MouseButtons.Right, MouseButton.Middle => MouseButtons.Middle, MouseButton.XButton1 => MouseButtons.XButton1, MouseButton.XButton2 => MouseButtons.XButton2, _ => MouseButtons.Left });
    }
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e) { Host.Modifiers = M(e.KeyModifiers); _f.Wheel_(P(e, this), (int)Math.Round((e.Delta.Y != 0 ? e.Delta.Y : e.Delta.X) * 120)); e.Handled = true; }
    protected override void OnKeyDown(Avalonia.Input.KeyEventArgs e) => e.Handled = _f.KeyDown_(K(e.Key) | M(e.KeyModifiers));
    protected override void OnKeyUp(Avalonia.Input.KeyEventArgs e) => _f.KeyUp_(K(e.Key) | M(e.KeyModifiers));
    protected override void OnTextInput(TextInputEventArgs e) { var s = new string((e.Text ?? "").Where(c => !char.IsControl(c)).ToArray()); if (s.Length > 0) _f.Letters_(s); e.Handled = true; }

    private static Keys K(Key k) => k switch
    {
        >= Key.A and <= Key.Z => Keys.A + (k - Key.A), >= Key.D0 and <= Key.D9 => Keys.D0 + (k - Key.D0), >= Key.NumPad0 and <= Key.NumPad9 => Keys.NumPad0 + (k - Key.NumPad0), >= Key.F1 and <= Key.F24 => Keys.F1 + (k - Key.F1),
        Key.Back => Keys.Back, Key.Tab => Keys.Tab, Key.Enter => Keys.Enter, Key.Escape => Keys.Escape, Key.Space => Keys.Space, Key.PageUp => Keys.PageUp, Key.PageDown => Keys.PageDown, Key.End => Keys.End, Key.Home => Keys.Home,
        Key.Left => Keys.Left, Key.Up => Keys.Up, Key.Right => Keys.Right, Key.Down => Keys.Down, Key.Insert => Keys.Insert, Key.Delete => Keys.Delete, Key.Pause => Keys.Pause, Key.CapsLock => Keys.CapsLock, Key.PrintScreen => Keys.PrintScreen,
        Key.LeftShift or Key.RightShift => Keys.ShiftKey, Key.LeftCtrl or Key.RightCtrl => Keys.ControlKey, Key.LeftAlt or Key.RightAlt => Keys.Menu, Key.LWin => Keys.LWin, Key.RWin => Keys.RWin, Key.Apps => Keys.Apps,
        Key.Multiply => Keys.Multiply, Key.Add => Keys.Add, Key.Subtract => Keys.Subtract, Key.Decimal => Keys.Decimal, Key.Divide => Keys.Divide,
        Key.OemPlus => Keys.Oemplus, Key.OemMinus => Keys.OemMinus, Key.OemComma => Keys.Oemcomma, Key.OemPeriod => Keys.OemPeriod, Key.OemSemicolon => Keys.OemSemicolon, Key.OemQuestion => Keys.OemQuestion, Key.OemTilde => Keys.Oemtilde,
        Key.OemOpenBrackets => Keys.OemOpenBrackets, Key.OemCloseBrackets => Keys.OemCloseBrackets, Key.OemPipe => Keys.OemPipe, Key.OemQuotes => Keys.OemQuotes, Key.OemBackslash => Keys.OemBackslash, _ => Keys.None,
    };

    // ---- files and links from other programs ----
    private DataObject _fx;
    private Control _over;
    private DragDropEffects _effect;
    private void Outside(Avalonia.Input.DragEventArgs e, bool drop)
    {
        if (!Host.May(_f)) { e.DragEffects = Avalonia.Input.DragDropEffects.None; return; }
        if (_fx == null)
        {
            _fx = new DataObject();
            if (e.DataTransfer.TryGetFiles() is { Length: > 0 } files) _fx.SetData(DataFormats.FileDrop, files.Select(f => f.Path is { IsFile: true } p ? p.LocalPath : null).Where(p => p != null).ToArray());
            else if (e.DataTransfer.TryGetText() is { Length: > 0 } t) _fx.SetData(DataFormats.UnicodeText, t);
        }
        var q = e.GetPosition(this);
        var at = new Point((int)q.X, (int)q.Y);
        _f.PointerAt(at);
        Host.DragOver(_f, at, _fx, DragDropEffects.Copy | DragDropEffects.Link | DragDropEffects.Move, ref _over, ref _effect);
        e.DragEffects = _effect == 0 ? Avalonia.Input.DragDropEffects.None : Avalonia.Input.DragDropEffects.Copy;
        e.Handled = true;
        if (!drop) return;
        var (c, d, x) = (_over, _fx, _effect);
        (_over, _fx) = (null, null);
        if (c != null) Host.Post(() => { try { if (x != 0) c.Dragged("drop", new DragEventArgs(d, Host.Pointer.X, Host.Pointer.Y, x) { Effect = x }); else c.Dragged("leave", null); } catch (Exception ex) when (Application.Took(ex)) { } });
    }
}
