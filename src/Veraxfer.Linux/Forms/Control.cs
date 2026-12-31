// The control every other one is made from: where it stands, how it is laid out, painted and spoken to.
#nullable disable
using System.ComponentModel;
using System.Drawing;
using SkiaSharp;

namespace System.Windows.Forms;

public class Control : Component, IWin32Window, ISynchronizeInvoke
{
    private static long _handles = 1000;
    private Rectangle _bounds;
    private bool _visible = true, _enabled = true, _tabStop = true, _autoSize, _handle, _created;
    private DockStyle _dock;
    private AnchorStyles _anchor = AnchorStyles.Top | AnchorStyles.Left;
    private Padding _margin = new(3), _padding;
    private Font _font;
    private Color _back, _fore;
    private Cursor _cursor;
    private string _text = "";
    private Control _parent;
    private int _suspended;
    private bool _layoutAsked, _layingOut;
    private Size _min, _max;
    /* How far each side is from the parent's, from when it was put there: what an anchor holds on to. */
    private (int L, int T, int R, int B) _hold;
    private SKPicture _picture;
    private ControlStyles _styles = ControlStyles.StandardClick | ControlStyles.StandardDoubleClick | ControlStyles.Selectable | ControlStyles.UserPaint;
    private IntPtr _id;

    public Control()
    {
        Controls = CreateControlsInstance();
        _padding = DefaultPadding;
        _margin = DefaultMargin;
        _bounds = new Rectangle(Point.Empty, DefaultSize);
    }
    public Control(string text) : this() => Text = text;

    protected virtual Size DefaultSize => Size.Empty;
    protected virtual Padding DefaultPadding => Padding.Empty;
    protected virtual Padding DefaultMargin => new(3);
    public static Font DefaultFont { get; } = new("Segoe UI", 9f);
    public static Color DefaultBackColor => Color.FromArgb(240, 240, 240);
    public static Color DefaultForeColor => Color.Black;
    public static MouseButtons MouseButtons => Host.Buttons;
    public static Keys ModifierKeys => Host.Modifiers;
    public static Point MousePosition => Host.Pointer;

    // ---- the tree ----
    public ControlCollection Controls { get; }
    protected virtual ControlCollection CreateControlsInstance() => new(this);
    public Control Parent { get => _parent; set { if (_parent == value) return; if (value == null) _parent?.Controls.Remove(this); else value.Controls.Add(this); } }
    public bool HasChildren => Controls.Count > 0;
    public string Name { get; set; } = "";
    public object Tag { get; set; }
    public Form FindForm() { for (var c = this; c != null; c = c._parent) if (c is Form f) return f; return null; }
    public Control TopLevelControl => FindForm();
    public bool Contains(Control c) { for (; c != null; c = c._parent) if (c._parent == this) return true; return false; }
    public void BringToFront() { if (this is Form f) { f.Activate(); return; } _parent?.Controls.SetChildIndex(this, 0); }
    public void SendToBack() => _parent?.Controls.SetChildIndex(this, int.MaxValue);
    public int TabIndex { get; set; } = -1;

    public class ControlCollection(Control owner) : Layout.ArrangedElementCollection
    {
        public Control Owner { get; } = owner;
        public Control this[int i] => List[i];
        public Control this[string name] => List.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        public virtual void Add(Control c)
        {
            if (c == null) return;
            if (c._parent == Owner) { c.BringToFront(); return; }
            c._parent?.Controls.Remove(c);
            List.Add(c);
            c._parent = Owner;
            if (c.TabIndex < 0) c.TabIndex = List.Count - 1;
            c.Hold();
            c.Ambient();
            if (Owner.IsHandleCreated) c.CreateTree();
            c.OnParentChanged(EventArgs.Empty);
            Owner.OnControlAdded(new ControlEventArgs(c));
            Owner.PerformLayout(c, "Parent");
            Owner.Invalidate();
        }
        public virtual void AddRange(params Control[] all)
        {
            Owner.SuspendLayout();
            foreach (var c in all) Add(c);
            Owner.ResumeLayout(true);
        }
        public virtual void Remove(Control c)
        {
            if (c == null || !List.Remove(c)) return;
            Owner.FindForm()?.Forget(c);
            c._parent = null;
            c.OnParentChanged(EventArgs.Empty);
            Owner.OnControlRemoved(new ControlEventArgs(c));
            Owner.PerformLayout(c, "Parent");
            Owner.Invalidate();
        }
        public void RemoveAt(int i) => Remove(List[i]);
        public virtual void Clear() { Owner.SuspendLayout(); while (List.Count > 0) Remove(List[^1]); Owner.ResumeLayout(true); }
        public bool Contains(Control c) => List.Contains(c);
        public int IndexOf(Control c) => List.IndexOf(c);
        public int GetChildIndex(Control c) => List.IndexOf(c);
        public void SetChildIndex(Control c, int i)
        {
            if (!List.Remove(c)) return;
            List.Insert(Math.Clamp(i, 0, List.Count), c);
            Owner.PerformLayout(c, "ChildIndex");
            Owner.Invalidate();
        }
        public new IEnumerator<Control> GetEnumerator() => List.ToList().GetEnumerator();
    }

    // ---- where it stands ----
    public Rectangle Bounds { get => _bounds; set => SetBounds(value.X, value.Y, value.Width, value.Height, BoundsSpecified.All); }
    public Point Location { get => _bounds.Location; set => SetBounds(value.X, value.Y, 0, 0, BoundsSpecified.Location); }
    public Size Size { get => _bounds.Size; set => SetBounds(0, 0, value.Width, value.Height, BoundsSpecified.Size); }
    public int Left { get => _bounds.X; set => SetBounds(value, 0, 0, 0, BoundsSpecified.X); }
    public int Top { get => _bounds.Y; set => SetBounds(0, value, 0, 0, BoundsSpecified.Y); }
    public int Width { get => _bounds.Width; set => SetBounds(0, 0, value, 0, BoundsSpecified.Width); }
    public int Height { get => _bounds.Height; set => SetBounds(0, 0, 0, value, BoundsSpecified.Height); }
    public int Right => _bounds.Right;
    public int Bottom => _bounds.Bottom;
    public Size ClientSize { get => ClientRectangle.Size; set => SetClientSizeCore(value.Width, value.Height); }
    protected virtual void SetClientSizeCore(int w, int h) => Size = new Size(w + _bounds.Width - ClientRectangle.Width, h + _bounds.Height - ClientRectangle.Height);
    public virtual Rectangle ClientRectangle => new(Point.Empty, _bounds.Size);
    public virtual Rectangle DisplayRectangle { get { var c = ClientRectangle; return new Rectangle(c.X + _padding.Left, c.Y + _padding.Top, Math.Max(0, c.Width - _padding.Horizontal), Math.Max(0, c.Height - _padding.Vertical)); } }
    public virtual Size MinimumSize { get => _min; set { _min = value; if (Fit(_bounds.Size) != _bounds.Size) Size = _bounds.Size; Asked(); } }
    public virtual Size MaximumSize { get => _max; set { _max = value; if (Fit(_bounds.Size) != _bounds.Size) Size = _bounds.Size; Asked(); } }
    private Size Fit(Size s) => new(Math.Max(_min.Width, _max.Width > 0 ? Math.Min(s.Width, _max.Width) : s.Width), Math.Max(_min.Height, _max.Height > 0 ? Math.Min(s.Height, _max.Height) : s.Height));
    public void SetBounds(int x, int y, int w, int h) => SetBounds(x, y, w, h, BoundsSpecified.All);
    public void SetBounds(int x, int y, int w, int h, BoundsSpecified s)
    {
        if ((s & BoundsSpecified.X) == 0) x = _bounds.X;
        if ((s & BoundsSpecified.Y) == 0) y = _bounds.Y;
        if ((s & BoundsSpecified.Width) == 0) w = _bounds.Width;
        if ((s & BoundsSpecified.Height) == 0) h = _bounds.Height;
        SetBoundsCore(x, y, w, h, s);
        if (!_byLayout) { Hold(); if (_dock != DockStyle.None || _autoSize) _parent?.PerformLayout(this, "Bounds"); else if (_parent is { AutoSize: true } or ScrollableControl { AutoScroll: true } or FlowLayoutPanel or TableLayoutPanel) _parent.PerformLayout(this, "Bounds"); }
    }
    private bool _byLayout;
    /// <summary>Put there by the parent's layout: that isn't a new place to hold on to.</summary>
    internal void Place(int x, int y, int w, int h)
    {
        if (_bounds == new Rectangle(x, y, w, h)) return;
        _byLayout = true;
        try { SetBoundsCore(x, y, w, h, BoundsSpecified.None); } finally { _byLayout = false; }
    }
    internal void Place(Rectangle r) => Place(r.X, r.Y, r.Width, r.Height);

    protected virtual void SetBoundsCore(int x, int y, int w, int h, BoundsSpecified s)
    {
        var size = Fit(new Size(Math.Max(0, w), Math.Max(0, h)));
        var now = new Rectangle(new Point(x, y), size);
        if (now == _bounds) return;
        var old = _bounds;
        _bounds = now;
        if (old.Location != now.Location) { OnMove(EventArgs.Empty); OnLocationChanged(EventArgs.Empty); }
        if (old.Size != now.Size)
        {
            Invalidate();
            /* What it holds is placed first: who listens for the new size finds everything where it belongs. */
            PerformLayout(this, "Bounds");
            OnResize(EventArgs.Empty);
            OnSizeChanged(EventArgs.Empty);
            OnClientSizeChanged(EventArgs.Empty);
        }
        Moved();
    }
    internal virtual void Moved() => FindForm()?.Dirty();

    private void Hold()
    {
        if (_parent == null) return;
        var p = _parent.DisplayRectangle;
        _hold = (_bounds.Left - p.Left, _bounds.Top - p.Top, p.Right - _bounds.Right, p.Bottom - _bounds.Bottom);
    }

    public virtual DockStyle Dock { get => _dock; set { if (_dock == value) return; _dock = value; if (value != DockStyle.None) _anchor = AnchorStyles.Top | AnchorStyles.Left; _parent?.PerformLayout(this, "Dock"); OnDockChanged(EventArgs.Empty); } }
    protected virtual void OnDockChanged(EventArgs e) { }
    public virtual AnchorStyles Anchor { get => _anchor; set { _anchor = value; _dock = DockStyle.None; Hold(); _parent?.PerformLayout(this, "Anchor"); } }
    public Padding Margin { get => _margin; set { _margin = value; Asked(); } }
    public Padding Padding { get => _padding; set { if (_padding == value) return; _padding = value; OnPaddingChanged(EventArgs.Empty); PerformLayout(this, "Padding"); Asked(); Invalidate(); } }
    protected virtual void OnPaddingChanged(EventArgs e) { }
    public virtual bool AutoSize { get => _autoSize; set { if (_autoSize == value) return; _autoSize = value; Asked(); } }
    public virtual bool AutoScrollOffsetUsed => false;
    public int LogicalToDeviceUnits(int v) => v;
    public Size LogicalToDeviceUnits(Size v) => v;
    /// <summary>Always 100%: the screen's own scale is put on top when the window is drawn, so letters stay sharp.</summary>
    public int DeviceDpi => 96;

    public Size PreferredSize => GetPreferredSize(Size.Empty);
    public virtual Size GetPreferredSize(Size room)
    {
        if (Controls.Count == 0) return Fit(_autoSize ? new Size(Padding.Horizontal, Padding.Vertical) : _bounds.Size);
        int w = 0, h = 0;
        foreach (var c in Controls)
        {
            if (!c._visible) continue;
            if (c.Dock is DockStyle.Top or DockStyle.Bottom) { h += c.Height; w = Math.Max(w, c.AutoSize ? c.GetPreferredSize(Size.Empty).Width : 0); }
            else if (c.Dock is DockStyle.Left or DockStyle.Right) { w += c.Width; h = Math.Max(h, c.AutoSize ? c.GetPreferredSize(Size.Empty).Height : 0); }
            else if (c.Dock == DockStyle.Fill) { var p = c.GetPreferredSize(room); w = Math.Max(w, p.Width); h = Math.Max(h, p.Height); }
            else { w = Math.Max(w, c.Right + c.Margin.Right - DisplayRectangle.X); h = Math.Max(h, c.Bottom + c.Margin.Bottom - DisplayRectangle.Y); }
        }
        return Fit(new Size(w + Padding.Horizontal, h + Padding.Vertical));
    }
    /// <summary>Its wish may be another now: whoever places it looks again.</summary>
    internal void Asked()
    {
        if (_autoSize && (_parent == null || _dock == DockStyle.None) && this is not Form) Wish();
        _parent?.PerformLayout(this, "PreferredSize");
    }
    private void Wish()
    {
        if (_parent is FlowLayoutPanel or TableLayoutPanel) return;
        var p = GetPreferredSize(new Size(_max.Width, 0));
        if (this is Panel { AutoSizeMode: AutoSizeMode.GrowOnly }) p = new Size(Math.Max(p.Width, _bounds.Width), Math.Max(p.Height, _bounds.Height));
        if (p != _bounds.Size) { var x = _bounds.X; Place(x, _bounds.Y, p.Width, p.Height); Hold(); }
    }

    // ---- laying out what is inside ----
    public void SuspendLayout() => _suspended++;
    public void ResumeLayout() => ResumeLayout(true);
    public void ResumeLayout(bool now)
    {
        if (_suspended > 0) _suspended--;
        if (_suspended == 0 && now && _layoutAsked) PerformLayout();
        else if (_suspended == 0 && !now) { _layoutAsked = false; foreach (var c in Controls) c.Hold(); }
    }
    public void PerformLayout() => PerformLayout(null, null);
    public void PerformLayout(Control c, string p)
    {
        if (_suspended > 0) { _layoutAsked = true; return; }
        if (_layingOut) { _layoutAsked = true; return; }
        _layingOut = true;
        try
        {
            /* A layout that asks for another gets it, but never without end. */
            for (var i = 0; i < 4; i++)
            {
                _layoutAsked = false;
                OnLayout(new LayoutEventArgs(c, p));
                if (!_layoutAsked) break;
            }
            _layoutAsked = false;
        }
        finally { _layingOut = false; }
        if (_autoSize && Controls.Count > 0 && p != "Bounds") Asked();
    }
    protected virtual void OnLayout(LayoutEventArgs e)
    {
        Layout?.Invoke(this, e);
        Arrange();
    }
    internal virtual void Arrange()
    {
        var room = DisplayRectangle;
        var all = room;
        for (var i = Controls.Count - 1; i >= 0; i--)
        {
            var c = Controls[i];
            if (c._dock == DockStyle.None || !c._visible) continue;
            var size = c._bounds.Size;
            if (c._autoSize && c._dock != DockStyle.Fill)
            {
                var p = c.GetPreferredSize(c._dock is DockStyle.Top or DockStyle.Bottom ? new Size(room.Width, 0) : new Size(0, room.Height));
                size = p;
            }
            switch (c._dock)
            {
                case DockStyle.Top: c.Place(room.X, room.Y, room.Width, size.Height); room = new Rectangle(room.X, room.Y + c.Height, room.Width, Math.Max(0, room.Height - c.Height)); break;
                case DockStyle.Bottom: c.Place(room.X, room.Bottom - c.Fit(size).Height, room.Width, size.Height); room.Height = Math.Max(0, room.Height - c.Height); break;
                case DockStyle.Left: c.Place(room.X, room.Y, size.Width, room.Height); room = new Rectangle(room.X + c.Width, room.Y, Math.Max(0, room.Width - c.Width), room.Height); break;
                case DockStyle.Right: c.Place(room.Right - c.Fit(size).Width, room.Y, size.Width, room.Height); room.Width = Math.Max(0, room.Width - c.Width); break;
                default: c.Place(room); break;
            }
        }
        foreach (var c in Controls)
        {
            if (c._dock != DockStyle.None) continue;
            if (c._autoSize) c.Wish();
            var a = c._anchor;
            if (a == (AnchorStyles.Top | AnchorStyles.Left)) continue;
            int x = c.Left, y = c.Top, w = c.Width, h = c.Height;
            bool l = (a & AnchorStyles.Left) != 0, r = (a & AnchorStyles.Right) != 0, t = (a & AnchorStyles.Top) != 0, b = (a & AnchorStyles.Bottom) != 0;
            if (l && r) { x = all.X + c._hold.L; w = all.Width - c._hold.L - c._hold.R; } else if (r) x = all.Right - c._hold.R - w; else if (!l) x = all.X + c._hold.L + (all.Width - (c._hold.L + w + c._hold.R)) / 2;
            if (t && b) { y = all.Y + c._hold.T; h = all.Height - c._hold.T - c._hold.B; } else if (b) y = all.Bottom - c._hold.B - h; else if (!t) y = all.Y + c._hold.T + (all.Height - (c._hold.T + h + c._hold.B)) / 2;
            c.Place(x, y, Math.Max(0, w), Math.Max(0, h));
        }
    }

    // ---- how it looks ----
    public virtual Font Font { get => _font ?? _parent?.Font ?? DefaultFont; set { if (_font == value) return; _font = value; FontNow(); } }
    private void FontNow() { OnFontChanged(EventArgs.Empty); Asked(); Invalidate(); foreach (var c in Controls) if (c._font == null) c.FontNow(); }
    public virtual Color BackColor { get => _back != Color.Empty ? _back : _parent?.BackColor ?? DefaultBackColor; set { if (_back == value) return; _back = value; OnBackColorChanged(EventArgs.Empty); InvalidateAll(); } }
    public virtual Color ForeColor { get => _fore != Color.Empty ? _fore : _parent?.ForeColor ?? DefaultForeColor; set { if (_fore == value) return; _fore = value; OnForeColorChanged(EventArgs.Empty); InvalidateAll(); } }
    internal bool HasBack => _back != Color.Empty;
    public virtual Cursor Cursor { get => _cursor ?? _parent?.Cursor ?? Cursors.Default; set { _cursor = value; Host.CursorNow(); } }
    private void Ambient() { if (_font == null) FontNow(); InvalidateAll(); }
    public virtual string Text { get => _text; set { value ??= ""; if (_text == value) return; _text = value; OnTextChanged(EventArgs.Empty); Invalidate(); Asked(); } }
    public ContextMenuStrip ContextMenuStrip { get; set; }
    protected bool DoubleBuffered { get; set; }
    protected bool ResizeRedraw { get; set; }
    protected void SetStyle(ControlStyles s, bool on) => _styles = on ? _styles | s : _styles & ~s;
    protected bool GetStyle(ControlStyles s) => (_styles & s) == s;
    protected void UpdateStyles() { }
    public string AccessibleName { get; set; }
    public string AccessibleDescription { get; set; }
    public string AccessibleDefaultActionDescription { get; set; }
    public AccessibleRole AccessibleRole { get; set; } = AccessibleRole.Default;
    public AccessibleObject AccessibilityObject => _accessible ??= CreateAccessibilityInstance();
    private AccessibleObject _accessible;
    protected virtual AccessibleObject CreateAccessibilityInstance() => new ControlAccessibleObject(this);
    protected void AccessibilityNotifyClients(AccessibleEvents e, int child) { }
    public class ControlAccessibleObject(Control owner) : AccessibleObject
    {
        public Control Owner { get; } = owner;
        public override string Name { get => Owner.AccessibleName ?? Owner.Text; set => Owner.AccessibleName = value; }
        public override AccessibleRole Role => Owner.AccessibleRole;
        public override Rectangle Bounds => Owner.RectangleToScreen(Owner.ClientRectangle);
        public void NotifyClients(AccessibleEvents e) { }
        public void NotifyClients(AccessibleEvents e, int child) { }
    }

    public void Invalidate() { _picture?.Dispose(); _picture = null; for (var p = this; p != null; p = p._parent) if (p is Form f) { f.Dirty(); break; } else if (p is PopupSurface s) { s.On?.Dirty(); break; } }
    public void Invalidate(bool all) { if (all) InvalidateAll(); else Invalidate(); }
    public void Invalidate(Rectangle r) => Invalidate();
    public void Invalidate(Region r) => Invalidate();
    private void InvalidateAll() { Invalidate(); foreach (var c in Controls) c.InvalidateAll(); }
    public virtual void Refresh() => InvalidateAll();
    public void Update() { }
    public Graphics CreateGraphics() => Graphics.Nowhere();

    /// <summary>This control and what is in it, on the window's picture. Only what changed is drawn anew; the rest is played back.</summary>
    internal void Draw(SKCanvas k)
    {
        if (!_visible || _bounds.Width <= 0 || _bounds.Height <= 0) return;
        if (_picture == null)
        {
            using var rec = new SKPictureRecorder();
            var on = rec.BeginRecording(new SKRect(0, 0, _bounds.Width, _bounds.Height));
            using (var g = new Graphics(on))
            {
                var e = new PaintEventArgs(g, ClientRectangle);
                try
                {
                    if (!GetStyle(ControlStyles.Opaque)) OnPaintBackground(e);
                    OnPaint(e);
                }
                catch (Exception ex) when (Application.Took(ex)) { }
            }
            _picture = rec.EndRecording();
        }
        var n = k.Save();
        k.ClipRect(new SKRect(0, 0, _bounds.Width, _bounds.Height));
        k.DrawPicture(_picture);
        for (var i = Controls.Count - 1; i >= 0; i--)
        {
            var c = Controls[i];
            if (!c._visible || c is Form || k.QuickReject(new SKRect(c.Left, c.Top, c.Right, c.Bottom))) continue;
            var m = k.Save();
            k.Translate(c.Left, c.Top);
            c.Draw(k);
            k.RestoreToCount(m);
        }
        DrawOver(k);
        k.RestoreToCount(n);
    }
    /// <summary>What stands above the children too: scroll bars.</summary>
    internal virtual void DrawOver(SKCanvas k) { }
    protected virtual void OnPaintBackground(PaintEventArgs e) { var b = BackColor; if (b.A > 0) e.Graphics.Clear(b); }
    protected virtual void OnPaint(PaintEventArgs e) => Paint?.Invoke(this, e);
    protected void InvokePaint(Control c, PaintEventArgs e) => c.OnPaint(e);
    protected void InvokePaintBackground(Control c, PaintEventArgs e) => c.OnPaintBackground(e);

    // ---- seen, usable ----
    public bool Visible
    {
        get { for (var c = this; c != null; c = c._parent) if (!c._visible) return false; return true; }
        set => SetVisibleCore(value);
    }
    internal bool Shown_ => _visible;
    internal void StartHidden() => _visible = false;
    protected virtual void SetVisibleCore(bool v)
    {
        if (_visible == v) return;
        _visible = v;
        if (!v) FindForm()?.Forget(this);
        SeenNow();
        _parent?.PerformLayout(this, "Visible");
        _parent?.Invalidate();
    }
    private void SeenNow() { OnVisibleChanged(EventArgs.Empty); foreach (var c in Controls) if (c._visible) c.SeenNow(); }
    public void Show() => Visible = true;
    public void Hide() => Visible = false;
    public bool Enabled
    {
        get { for (var c = this; c != null; c = c._parent) if (!c._enabled) return false; return true; }
        set { if (_enabled == value) return; _enabled = value; UsableNow(); if (!value && ContainsFocus) FindForm()?.SelectNextControl(this, true, true, true, true); }
    }
    private void UsableNow() { OnEnabledChanged(EventArgs.Empty); Invalidate(); foreach (var c in Controls) c.UsableNow(); }

    // ---- made, gone ----
    public IntPtr Handle { get { if (!_handle) CreateControl(); return _id; } }
    public bool IsHandleCreated => _handle;
    public bool Created => _created;
    public bool RecreatingHandle => false;
    public bool IsDisposed { get; private set; }
    public bool Disposing { get; private set; }
    public void CreateControl() => CreateTree();
    internal void CreateTree()
    {
        if (!_handle)
        {
            _handle = true;
            _id = (IntPtr)Interlocked.Increment(ref _handles);
            OnHandleCreated(EventArgs.Empty);
        }
        foreach (var c in Controls) if (c is not Form) c.CreateTree();
        if (!_created) { _created = true; OnCreateControl(); }
    }
    protected virtual void OnCreateControl() { }
    protected override void Dispose(bool disposing)
    {
        if (IsDisposed) return;
        if (disposing)
        {
            Disposing = true;
            foreach (var c in Controls) c.Dispose();
            _parent?.Controls.Remove(this);
            _picture?.Dispose();
            _picture = null;
            if (_handle) { _handle = false; OnHandleDestroyed(EventArgs.Empty); }
        }
        IsDisposed = true;
        Disposing = false;
        base.Dispose(disposing);
    }

    // ---- from another thread ----
    public bool InvokeRequired => !Host.OnWindowThread;
    private void Alive() { if (IsDisposed) throw new ObjectDisposedException(GetType().Name); if (!FormMade()) throw new InvalidOperationException("The window isn't made yet."); }
    private bool FormMade() { for (var c = this; c != null; c = c._parent) if (c._handle) return true; return false; }
    public IAsyncResult BeginInvoke(Delegate d, params object[] args)
    {
        Alive();
        var done = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        Host.Post(() => { try { done.SetResult(d.DynamicInvoke(args)); } catch (Reflection.TargetInvocationException ex) { done.SetException(ex.InnerException!); if (!Application.Took(ex.InnerException)) throw; } });
        return done.Task;
    }
    public IAsyncResult BeginInvoke(Delegate d) => BeginInvoke(d, (object[])null);
    public IAsyncResult BeginInvoke(Action a) => BeginInvoke((Delegate)a, (object[])null);
    public object EndInvoke(IAsyncResult r) => ((Task<object>)r).GetAwaiter().GetResult();
    public object Invoke(Delegate d, params object[] args)
    {
        if (!InvokeRequired) { try { return d.DynamicInvoke(args); } catch (Reflection.TargetInvocationException ex) { Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException!).Throw(); throw; } }
        Alive();
        var done = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        Host.Post(() => { try { done.SetResult(d.DynamicInvoke(args)); } catch (Reflection.TargetInvocationException ex) { done.SetException(ex.InnerException!); } });
        return done.Task.GetAwaiter().GetResult();
    }
    public object Invoke(Delegate d) => Invoke(d, (object[])null);
    public void Invoke(Action a) => Invoke((Delegate)a, (object[])null);
    public T Invoke<T>(Func<T> f) => (T)Invoke((Delegate)f, (object[])null);

    // ---- places on the screen ----
    internal Point InForm() { var p = Point.Empty; for (var c = this; c != null && c is not Form; c = c._parent) p.Offset(c._bounds.Location); return p; }
    public Point PointToScreen(Point p) { var o = InForm(); var f = FindForm(); return new Point(p.X + o.X + (f?.Left ?? 0), p.Y + o.Y + (f?.Top ?? 0)); }
    public Point PointToClient(Point p) { var o = PointToScreen(Point.Empty); return new Point(p.X - o.X, p.Y - o.Y); }
    public Rectangle RectangleToScreen(Rectangle r) => new(PointToScreen(r.Location), r.Size);
    public Rectangle RectangleToClient(Rectangle r) => new(PointToClient(r.Location), r.Size);
    public Control GetChildAtPoint(Point p) => Controls.List.FirstOrDefault(c => c._visible && c._bounds.Contains(p));

    // ---- keyboard ----
    public bool TabStop { get => _tabStop; set => _tabStop = value; }
    public bool CausesValidation { get; set; } = true;
    public bool CanSelect => GetStyle(ControlStyles.Selectable) && Enabled && Visible;
    public bool CanFocus => IsHandleCreated && Visible && Enabled;
    public virtual bool Focused => FindForm() is { } f && f.ActiveNow && f.Focus_ == this;
    public bool ContainsFocus => FindForm() is { } f && f.ActiveNow && f.Focus_ is { } a && (a == this || Contains(a));
    public bool ShowFocusCues => Host.KeysUsed;
    public bool Focus() { if (this is Form g) { g.Activate(); return true; } var f = FindForm(); if (f == null || !Visible || !Enabled) return false; f.SetFocus(this); return Focused; }
    public void Select() => Focus();
    protected virtual void Select(bool directed, bool forward) => Focus();
    public bool SelectNextControl(Control from, bool forward, bool tabStopOnly, bool nested, bool wrap)
    {
        var all = new List<Control>();
        void Walk(Control c)
        {
            foreach (var x in c.Controls.List.OrderBy(x => x.TabIndex))
            {
                if (!x._visible || !x._enabled) continue;
                if ((x.TabStop || !tabStopOnly) && x.Takes && x is not RadioButton { Checked: false }) all.Add(x);
                if (nested) Walk(x);
            }
        }
        Walk(this);
        if (all.Count == 0) return false;
        var i = from == null ? -1 : all.IndexOf(from);
        if (i < 0 && from != null) i = all.FindIndex(from.Contains) is var k and >= 0 ? k - 1 : -1;
        i += forward ? 1 : i < 0 ? all.Count : -1;
        if (i < 0 || i >= all.Count) { if (!wrap) return false; i = i < 0 ? all.Count - 1 : 0; }
        return all[i].Focus();
    }
    /// <summary>Takes the keyboard when it is clicked or reached with Tab.</summary>
    internal virtual bool Takes => GetStyle(ControlStyles.Selectable) && this is not (Label or Panel or FlowLayoutPanel or TableLayoutPanel or SplitContainer) && (Controls.Count == 0 || this is ScrollableControl == false);
    /// <summary>A click gives it the keyboard by itself, as Windows' own controls do.</summary>
    internal virtual bool TakesClick => GetStyle(ControlStyles.UserMouse | ControlStyles.Selectable) && Takes;
    internal bool Doubles => GetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick);
    protected virtual bool IsInputKey(Keys k) => false;
    protected virtual bool IsInputChar(char c) => true;
    protected virtual bool ProcessCmdKey(ref Message m, Keys k) => _parent?.ProcessCmdKey(ref m, k) ?? false;
    protected virtual bool ProcessDialogKey(Keys k) => _parent?.ProcessDialogKey(k) ?? false;
    internal bool Command(Keys k) { var m = new Message { Msg = 0x100, HWnd = _id }; return ProcessCmdKey(ref m, k); }
    internal bool Dialog(Keys k) => ProcessDialogKey(k);
    internal bool Wants(Keys k) { var e = new PreviewKeyDownEventArgs(k); PreviewKeyDown?.Invoke(this, e); return e.IsInputKey || IsInputKey(k); }
    internal void Key(KeyEventArgs e) => OnKeyDown(e);
    internal void KeyGone(KeyEventArgs e) => OnKeyUp(e);
    internal void Letter(KeyPressEventArgs e) => OnKeyPress(e);

    // ---- mouse ----
    public bool Capture { get => Host.Captured == this; set { if (value) Host.Captured = this; else if (Host.Captured == this) { Host.Captured = null; OnMouseCaptureChanged(EventArgs.Empty); } } }
    public bool AllowDrop { get; set; }
    public DragDropEffects DoDragDrop(object data, DragDropEffects allowed) => Host.Drag(this, data as IDataObject ?? new DataObject(data), allowed);
    internal void Mouse(string what, MouseEventArgs e)
    {
        try
        {
            switch (what)
            {
                case "enter": OnMouseEnter(EventArgs.Empty); break;
                case "leave": OnMouseLeave(EventArgs.Empty); break;
                case "hover": OnMouseHover(EventArgs.Empty); break;
                case "move": OnMouseMove(e); break;
                case "down": OnMouseDown(e); break;
                case "up": OnMouseUp(e); break;
                case "wheel": OnMouseWheel(e); break;
                case "click": if (GetStyle(ControlStyles.StandardClick)) { OnClick(e); OnMouseClick(e); } break;
                case "double": if (GetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick)) { OnDoubleClick(e); OnMouseDoubleClick(e); } break;
            }
        }
        catch (Exception ex) when (Application.Took(ex)) { }
    }
    internal void Dragged(string what, DragEventArgs e) { switch (what) { case "enter": OnDragEnter(e); break; case "over": OnDragOver(e); break; case "leave": OnDragLeave(EventArgs.Empty); break; default: OnDragDrop(e); break; } }
    /// <summary>The control under that place, seen from this one's corner. One that is off lets its parent have the mouse.</summary>
    internal Control At(Point p)
    {
        if (OverChildren(p)) return this;
        foreach (var c in Controls.List)
            if (c._visible && c is not Form && c._bounds.Contains(p))
                return c._enabled ? c.At(new Point(p.X - c.Left, p.Y - c.Top)) : this;
        return this;
    }
    internal virtual bool OverChildren(Point p) => false;

    protected virtual void WndProc(ref Message m) { }
    protected virtual void OnNotifyMessage(Message m) { }

    // ---- what happened, for whoever listens ----
    public event EventHandler Click, DoubleClick, TextChanged, SizeChanged, Resize, Move, LocationChanged, VisibleChanged, EnabledChanged, GotFocus, LostFocus, Enter, Leave, ParentChanged, FontChanged, BackColorChanged, ForeColorChanged, HandleCreated, HandleDestroyed, MouseEnter, MouseLeave, MouseHover, MouseCaptureChanged, ClientSizeChanged, DragLeave, DpiChangedAfterParent, Validated;
    public event CancelEventHandler Validating;
    public event PaintEventHandler Paint;
    public event LayoutEventHandler Layout;
    public event ControlEventHandler ControlAdded, ControlRemoved;
    public event MouseEventHandler MouseDown, MouseUp, MouseMove, MouseWheel, MouseClick, MouseDoubleClick;
    public event KeyEventHandler KeyDown, KeyUp;
    public event KeyPressEventHandler KeyPress;
    public event PreviewKeyDownEventHandler PreviewKeyDown;
    public event DragEventHandler DragEnter, DragOver, DragDrop;
    protected virtual void OnClick(EventArgs e) => Click?.Invoke(this, e);
    protected virtual void OnDoubleClick(EventArgs e) => DoubleClick?.Invoke(this, e);
    protected virtual void OnTextChanged(EventArgs e) => TextChanged?.Invoke(this, e);
    protected virtual void OnSizeChanged(EventArgs e) => SizeChanged?.Invoke(this, e);
    protected virtual void OnClientSizeChanged(EventArgs e) => ClientSizeChanged?.Invoke(this, e);
    protected virtual void OnResize(EventArgs e) => Resize?.Invoke(this, e);
    protected virtual void OnMove(EventArgs e) => Move?.Invoke(this, e);
    protected virtual void OnLocationChanged(EventArgs e) => LocationChanged?.Invoke(this, e);
    protected virtual void OnVisibleChanged(EventArgs e) => VisibleChanged?.Invoke(this, e);
    protected virtual void OnEnabledChanged(EventArgs e) => EnabledChanged?.Invoke(this, e);
    protected virtual void OnGotFocus(EventArgs e) => GotFocus?.Invoke(this, e);
    protected virtual void OnLostFocus(EventArgs e) => LostFocus?.Invoke(this, e);
    protected virtual void OnEnter(EventArgs e) => Enter?.Invoke(this, e);
    protected virtual void OnLeave(EventArgs e) { Leave?.Invoke(this, e); Validating?.Invoke(this, new CancelEventArgs()); Validated?.Invoke(this, e); }
    protected virtual void OnParentChanged(EventArgs e) => ParentChanged?.Invoke(this, e);
    protected virtual void OnFontChanged(EventArgs e) => FontChanged?.Invoke(this, e);
    protected virtual void OnBackColorChanged(EventArgs e) => BackColorChanged?.Invoke(this, e);
    protected virtual void OnForeColorChanged(EventArgs e) => ForeColorChanged?.Invoke(this, e);
    protected virtual void OnHandleCreated(EventArgs e) => HandleCreated?.Invoke(this, e);
    protected virtual void OnHandleDestroyed(EventArgs e) => HandleDestroyed?.Invoke(this, e);
    protected virtual void OnMouseEnter(EventArgs e) => MouseEnter?.Invoke(this, e);
    protected virtual void OnMouseLeave(EventArgs e) => MouseLeave?.Invoke(this, e);
    protected virtual void OnMouseHover(EventArgs e) => MouseHover?.Invoke(this, e);
    protected virtual void OnMouseCaptureChanged(EventArgs e) => MouseCaptureChanged?.Invoke(this, e);
    protected virtual void OnMouseMove(MouseEventArgs e) => MouseMove?.Invoke(this, e);
    protected virtual void OnMouseDown(MouseEventArgs e) => MouseDown?.Invoke(this, e);
    protected virtual void OnMouseUp(MouseEventArgs e) => MouseUp?.Invoke(this, e);
    protected virtual void OnMouseWheel(MouseEventArgs e) { MouseWheel?.Invoke(this, e); if (e is HandledMouseEventArgs { Handled: true }) return; Pass(e); }
    private void Pass(MouseEventArgs e) { if (this is not ScrollableControl { AutoScroll: true } && _parent is { } p && MouseWheel == null) p.OnMouseWheel(e); }
    protected virtual void OnMouseClick(MouseEventArgs e) => MouseClick?.Invoke(this, e);
    protected virtual void OnMouseDoubleClick(MouseEventArgs e) => MouseDoubleClick?.Invoke(this, e);
    protected virtual void OnKeyDown(KeyEventArgs e) => KeyDown?.Invoke(this, e);
    protected virtual void OnKeyUp(KeyEventArgs e) => KeyUp?.Invoke(this, e);
    protected virtual void OnKeyPress(KeyPressEventArgs e) => KeyPress?.Invoke(this, e);
    protected virtual void OnControlAdded(ControlEventArgs e) => ControlAdded?.Invoke(this, e);
    protected virtual void OnControlRemoved(ControlEventArgs e) => ControlRemoved?.Invoke(this, e);
    protected virtual void OnDragEnter(DragEventArgs e) => DragEnter?.Invoke(this, e);
    protected virtual void OnDragOver(DragEventArgs e) => DragOver?.Invoke(this, e);
    protected virtual void OnDragLeave(EventArgs e) => DragLeave?.Invoke(this, e);
    protected virtual void OnDragDrop(DragEventArgs e) => DragDrop?.Invoke(this, e);
    protected virtual void OnDpiChangedAfterParent(EventArgs e) => DpiChangedAfterParent?.Invoke(this, e);
    internal void FocusCame() { OnEnter(EventArgs.Empty); OnGotFocus(EventArgs.Empty); }
    internal void FocusWent(bool leave = true) { OnLostFocus(EventArgs.Empty); if (leave) OnLeave(EventArgs.Empty); }
    internal void FormFocus(bool on) { if (on) OnGotFocus(EventArgs.Empty); else OnLostFocus(EventArgs.Empty); }
}
