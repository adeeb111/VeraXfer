// Menus, hints and the lists that drop down: shown over the window they belong to.
#nullable disable
using System.Collections;
using System.ComponentModel;
using System.Drawing;

namespace System.Windows.Forms;

/// <summary>Something shown above a window's content until a click elsewhere or Esc.</summary>
internal abstract class PopupSurface : Control
{
    public Form On;
    public Action Gone;
    public PopupSurface Above;
    protected PopupSurface() { SetStyle(ControlStyles.Selectable, false); BackColor = Color.White; }
    public virtual bool Hint_ => false;
    public abstract bool Key(Keys k);
    public void Close() => On?.Unpop(this);
    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected void Frame(Graphics g)
    {
        for (var i = 0; i < 4; i++) Look.Box(g, new RectangleF(4 - i, 5 - i, Width - 8 + 2 * i, Height - 9 + 2 * i), 9 + i, Color.FromArgb(9, 15, 23, 42), Color.Empty);
        Look.Box(g, new RectangleF(4.5f, 3.5f, Width - 9, Height - 9), 8, Color.White, Color.FromArgb(214, 219, 230));
    }
}

internal sealed class PopupList : PopupSurface
{
    private readonly List<string> _items;
    private readonly Action<int> _pick;
    private readonly Rows _rows;
    private int _at;
    private const int Pad = 8;
    public PopupList(List<string> items, int at, Font f, int width, int most, Action<int> pick)
    {
        (_items, _at, _pick, Font) = (items, at, pick, f);
        var h = Row;
        _rows = new Rows(this, () => _items.Count * Row, () => Height - 2 * Pad, Invalidate);
        var wide = items.Count == 0 ? 0 : items.Take(400).Max(i => TextRenderer.MeasureText(i, f).Width) + 24;
        Size = new Size(Math.Max(width, Math.Min(wide, 640)) + 8, Math.Min(items.Count, Math.Max(1, most)) * h + 2 * Pad);
        if (at >= 0) _rows.To(at * h - Height / 3);
    }
    private int Row => Font.Height + 9;
    private Rectangle Inner => new(Pad, Pad, Width - 2 * Pad, Height - 2 * Pad);
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Frame(g);
        g.IntersectClip(Inner);
        for (var i = _rows.At / Row; i < _items.Count && i * Row - _rows.At < Height; i++)
        {
            var r = new Rectangle(Pad, Pad + i * Row - _rows.At, Inner.Width - (_rows.Needed ? Rows.Bar : 0), Row);
            if (i == _at) Look.Box(g, new RectangleF(r.X, r.Y, r.Width, r.Height), 5, Look.Chosen, Color.Empty);
            TextRenderer.DrawText(g, _items[i], Font, new Rectangle(r.X + 3, r.Y, r.Width - 6, r.Height), Look.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }
        _rows.Paint(g, Inner);
    }
    private int Under(Point p) { var i = (p.Y - Pad + _rows.At) / Row; return Inner.Contains(p) && i >= 0 && i < _items.Count ? i : -1; }
    protected override void OnMouseMove(MouseEventArgs e) { if (_rows.Move(e, Inner)) return; if (Under(e.Location) is var i and >= 0 && i != _at) { _at = i; Invalidate(); } }
    protected override void OnMouseDown(MouseEventArgs e) => _rows.Down(e, Inner);
    protected override void OnMouseUp(MouseEventArgs e) { if (_rows.Up()) return; if (Under(e.Location) is var i and >= 0) { Close(); _pick(i); } }
    protected override void OnMouseWheel(MouseEventArgs e) => _rows.Wheel(e, 3 * Row);
    public override bool Key(Keys k)
    {
        switch (k)
        {
            case Keys.Escape: Close(); return true;
            case Keys.Enter: case Keys.Tab: Close(); if (_at >= 0) _pick(_at); return true;
            case Keys.Up: _at = Math.Max(0, _at - 1); break;
            case Keys.Down: _at = Math.Min(_items.Count - 1, _at + 1); break;
            case Keys.Home: _at = 0; break;
            case Keys.End: _at = _items.Count - 1; break;
            case Keys.PageUp: _at = Math.Max(0, _at - 8); break;
            case Keys.PageDown: _at = Math.Min(_items.Count - 1, _at + 8); break;
            default: return false;
        }
        if (_at * Row < _rows.At) _rows.To(_at * Row); else if ((_at + 1) * Row > _rows.At + Inner.Height) _rows.To((_at + 1) * Row - Inner.Height);
        Invalidate();
        return true;
    }
}

internal sealed class HintBox : PopupSurface
{
    public HintBox(string text, Font f)
    {
        (Text, Font) = (text, f);
        var s = TextRenderer.MeasureText(text, f, new Size(360, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        Size = new Size(s.Width + 22, s.Height + 22);
    }
    public override bool Hint_ => true;
    public override bool Key(Keys k) => false;
    protected override void OnPaint(PaintEventArgs e) { Frame(e.Graphics); TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(11, 9, Width - 20, Height - 18), Look.Ink, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix); }
}

public class ToolTip : Component
{
    private readonly Dictionary<Control, string> _text = new();
    private Timer _wait;
    private HintBox _open;
    public ToolTip() { }
    public ToolTip(IContainer c) { }
    public int AutoPopDelay { get; set; } = 8000;
    public int InitialDelay { get; set; } = 500;
    public int ReshowDelay { get; set; } = 100;
    public int AutomaticDelay { get; set; } = 500;
    public bool ShowAlways { get; set; }
    public bool Active { get; set; } = true;
    public string GetToolTip(Control c) => _text.GetValueOrDefault(c, "");
    public void SetToolTip(Control c, string text)
    {
        var had = _text.ContainsKey(c);
        if (string.IsNullOrEmpty(text))
        {
            if (!had) return;
            _text.Remove(c);
            c.MouseEnter -= Over;
            c.MouseLeave -= Left;
            c.MouseDown -= Pressed;
            Hide(c);
            return;
        }
        if (had && _text[c] == text) return;
        _text[c] = text;
        if (!had) { c.MouseEnter += Over; c.MouseLeave += Left; c.MouseDown += Pressed; }
        else if (_open != null) { Hide(c); Later(c); }
        else if (c.FindForm() is { } f && f.Over == c) Later(c);
    }
    private void Over(object s, EventArgs e) => Later((Control)s);
    private void Later(Control c)
    {
        _wait?.Dispose();
        _wait = new Timer { Interval = Math.Max(50, InitialDelay) };
        _wait.Tick += (_, _) => { _wait.Dispose(); _wait = null; if (Active && _text.TryGetValue(c, out var t) && c.Visible && c.FindForm() is { } f) { var p = f.PointToClient(Cursor.Position); Put(t, f, new Point(p.X + 2, p.Y + 18), 24); } };
        _wait.Start();
    }
    private void Put(string t, Form f, Point p, int up)
    {
        _open?.Close();
        _open = new HintBox(t, f.Font) { };
        _open.Gone = () => _open = null;
        f.Popup(_open, null, p, up);
        var mine = _open;
        var end = new Timer { Interval = AutoPopDelay };
        end.Tick += (_, _) => { end.Dispose(); mine.Close(); };
        end.Start();
    }
    private void Left(object s, EventArgs e) => Hide((Control)s);
    private void Pressed(object s, MouseEventArgs e) => Hide((Control)s);
    public void Show(string text, IWin32Window w, int x, int y) { if (w is Control c && c.FindForm() is { } f) { var o = c.InForm(); Put(text, f, new Point(o.X + x, o.Y + y), 24); } }
    public void Show(string text, IWin32Window w, Point p) => Show(text, w, p.X, p.Y);
    public void Show(string text, IWin32Window w, int x, int y, int time) => Show(text, w, x, y);
    public void Hide(IWin32Window w) { _wait?.Dispose(); _wait = null; _open?.Close(); }
    public void RemoveAll() { foreach (var c in _text.Keys.ToList()) SetToolTip(c, null); }
    protected override void Dispose(bool d) { if (d) { RemoveAll(); _wait?.Dispose(); _open?.Close(); } base.Dispose(d); }
}

// ---- menus ----
public abstract class ToolStripItem : Component
{
    internal ToolStrip Of;
    public string Text { get; set; } = "";
    public string Name { get; set; } = "";
    public object Tag { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Visible { get; set; } = true;
    public bool Available { get => Visible; set => Visible = value; }
    public Image Image { get; set; }
    public Font Font { get; set; }
    public Color ForeColor { get; set; }
    public string ToolTipText { get; set; }
    public string AccessibleName { get; set; }
    public ToolStrip Owner => Of;
    public event EventHandler Click;
    public void PerformClick() => OnClick(EventArgs.Empty);
    protected virtual void OnClick(EventArgs e) => Click?.Invoke(this, e);
}
public class ToolStripSeparator : ToolStripItem { }
public abstract class ToolStripDropDownItem : ToolStripItem
{
    private ContextMenuStrip _down;
    internal bool HasDown => _down is { Items.Count: > 0 };
    public ToolStripDropDown DropDown => _down ??= new ContextMenuStrip();
    public ToolStripItemCollection DropDownItems => DropDown.Items;
    public bool HasDropDownItems => HasDown;
    public event EventHandler DropDownOpening;
    internal void Opens() => DropDownOpening?.Invoke(this, EventArgs.Empty);
}
public class ToolStripMenuItem : ToolStripDropDownItem
{
    public ToolStripMenuItem() { }
    public ToolStripMenuItem(string t) => Text = t;
    public ToolStripMenuItem(string t, Image i) : this(t) => Image = i;
    public ToolStripMenuItem(string t, Image i, EventHandler click) : this(t, i) { if (click != null) Click += click; }
    public ToolStripMenuItem(string t, Image i, params ToolStripItem[] items) : this(t, i) { foreach (var x in items) DropDownItems.Add(x); }
    public bool Checked { get; set; }
    public CheckState CheckState { get => Checked ? CheckState.Checked : CheckState.Unchecked; set => Checked = value != CheckState.Unchecked; }
    public bool CheckOnClick { get; set; }
    public Keys ShortcutKeys { get; set; }
    public bool ShowShortcutKeys { get; set; } = true;
    public string ShortcutKeyDisplayString { get; set; }
    public event EventHandler CheckedChanged;
    protected override void OnClick(EventArgs e) { if (CheckOnClick) { Checked = !Checked; CheckedChanged?.Invoke(this, e); } base.OnClick(e); }
}
public class ToolStripItemCollection(ToolStrip o) : IEnumerable<ToolStripItem>
{
    internal readonly List<ToolStripItem> List = new();
    public int Count => List.Count;
    public ToolStripItem this[int i] => List[i];
    public int Add(ToolStripItem i) { i.Of = o; List.Add(i); return List.Count - 1; }
    public ToolStripItem Add(string t) => Add(t, null, null);
    public ToolStripItem Add(string t, Image i) => Add(t, i, null);
    public ToolStripItem Add(string t, Image i, EventHandler click) { ToolStripItem x = t == "-" ? new ToolStripSeparator() : new ToolStripMenuItem(t, i, click); Add(x); return x; }
    public void AddRange(params ToolStripItem[] all) { foreach (var i in all) Add(i); }
    public void Insert(int at, ToolStripItem i) { i.Of = o; List.Insert(at, i); }
    public void Remove(ToolStripItem i) => List.Remove(i);
    public void RemoveAt(int i) => List.RemoveAt(i);
    public void Clear() => List.Clear();
    public int IndexOf(ToolStripItem i) => List.IndexOf(i);
    public IEnumerator<ToolStripItem> GetEnumerator() => List.ToList().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
public class ToolStrip : Control { public ToolStrip() => Items = new(this); public ToolStripItemCollection Items { get; } public bool ShowItemToolTips { get; set; } }
public class ToolStripDropDown : ToolStrip
{
    private MenuSurface _open;
    public event CancelEventHandler Opening, Closing;
    public event EventHandler Opened;
    public event ToolStripDropDownClosedEventHandler Closed;
    public Control SourceControl { get; private set; }
    public bool ShowImageMargin { get; set; }
    public bool ShowCheckMargin { get; set; }
    public bool IsOpen => _open != null;
    public void Show(Control c, Point p)
    {
        if (c.FindForm() is not { } f) return;
        SourceControl = c;
        var e = new CancelEventArgs();
        Opening?.Invoke(this, e);
        if (e.Cancel || Items.List.All(i => !i.Visible)) return;
        _open?.Close();
        _open = new MenuSurface(this, f.Font);
        _open.Gone = () => { _open = null; Closing?.Invoke(this, new CancelEventArgs()); Closed?.Invoke(this, new ToolStripDropDownClosedEventArgs()); };
        /* Near the bottom it opens upwards: over the button it came from. */
        f.Popup(_open, c, p, p.Y >= c.Height - 1 ? c.Height + 2 : 0);
        Opened?.Invoke(this, EventArgs.Empty);
    }
    public void Show(Control c, int x, int y) => Show(c, new Point(x, y));
    public void Show(Point screen) { if (Form.ActiveForm is { } f) Show(f, f.PointToClient(screen)); }
    public void Show(int x, int y) => Show(new Point(x, y));
    public void Close() => _open?.Close();
}
public class ContextMenuStrip : ToolStripDropDown { public ContextMenuStrip() { } public ContextMenuStrip(IContainer c) { } }

internal sealed class MenuSurface : PopupSurface
{
    private readonly ToolStripDropDown _menu;
    private readonly List<ToolStripItem> _items;
    private int _at = -1;
    private MenuSurface _sub;
    private Timer _wait;
    private const int Pad = 8, Gap = 9;
    private readonly bool _marks;
    public MenuSurface(ToolStripDropDown m, Font f)
    {
        (_menu, Font) = (m, f);
        _items = m.Items.List.Where(i => i.Visible).ToList();
        _marks = _items.OfType<ToolStripMenuItem>().Any(i => i.Checked || i.CheckOnClick);
        var w = _items.Count == 0 ? 60 : _items.Max(i => i is ToolStripSeparator ? 0 : TextRenderer.MeasureText(i.Text, f).Width + (Key_(i) is { Length: > 0 } k ? TextRenderer.MeasureText(k, f).Width + 26 : 0)) + (_marks ? 48 : 30) + (_items.Any(i => i is ToolStripDropDownItem { HasDown: true }) ? 14 : 0);
        Size = new Size(Math.Max(140, w) + 2 * Pad, _items.Sum(High) + 2 * Pad);
    }
    private static string Key_(ToolStripItem i) => i is ToolStripMenuItem m ? m.ShortcutKeyDisplayString ?? (m.ShortcutKeys == 0 ? "" : ((m.ShortcutKeys & Keys.Control) != 0 ? "Ctrl+" : "") + ((m.ShortcutKeys & Keys.Shift) != 0 ? "Shift+" : "") + ((m.ShortcutKeys & Keys.Alt) != 0 ? "Alt+" : "") + (m.ShortcutKeys & Keys.KeyCode)) : "";
    private int High(ToolStripItem i) => i is ToolStripSeparator ? Gap : Font.Height + 12;
    private Rectangle Row(int n) => new(Pad, Pad + _items.Take(n).Sum(High), Width - 2 * Pad, High(_items[n]));
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Frame(g);
        for (var n = 0; n < _items.Count; n++)
        {
            var (i, r) = (_items[n], Row(n));
            if (i is ToolStripSeparator) { using var p = new Pen(Color.FromArgb(232, 235, 242)); g.DrawLine(p, r.X + 6, r.Y + Gap / 2f, r.Right - 6, r.Y + Gap / 2f); continue; }
            if (n == _at && i.Enabled) Look.Box(g, new RectangleF(r.X, r.Y, r.Width, r.Height), 5, Look.Chosen, Color.Empty);
            var ink = i.Enabled ? i.ForeColor.A > 0 ? i.ForeColor : Look.Ink : Color.FromArgb(160, 168, 182);
            var x = r.X + (_marks ? 24 : 6);
            if (i is ToolStripMenuItem { Checked: true }) using (var p = new Pen(ink, 1.7f) { StartCap = Drawing.Drawing2D.LineCap.Round, EndCap = Drawing.Drawing2D.LineCap.Round, LineJoin = Drawing.Drawing2D.LineJoin.Round }) { float y = r.Y + r.Height / 2f; g.DrawLines(p, [new PointF(r.X + 8, y), new PointF(r.X + 11, y + 3), new PointF(r.X + 17, y - 4)]); }
            TextRenderer.DrawText(g, i.Text, i.Font ?? Font, new Rectangle(x, r.Y, r.Right - x, r.Height), ink, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            if (Key_(i) is { Length: > 0 } k) TextRenderer.DrawText(g, k, Font, new Rectangle(x, r.Y, r.Right - x - 6, r.Height), Look.Soft, TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.SingleLine);
            if (i is ToolStripDropDownItem { HasDown: true }) using (var p = new Pen(Look.Soft, 1.5f) { StartCap = Drawing.Drawing2D.LineCap.Round, EndCap = Drawing.Drawing2D.LineCap.Round }) { float y = r.Y + r.Height / 2f; g.DrawLines(p, [new PointF(r.Right - 11, y - 4), new PointF(r.Right - 7, y), new PointF(r.Right - 11, y + 4)]); }
        }
    }
    private int Under(Point p) { for (var n = 0; n < _items.Count; n++) if (Row(n).Contains(p)) return n; return -1; }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        var n = Under(e.Location);
        if (n == _at) return;
        if (n < 0 && _sub != null) return;
        _at = n;
        Invalidate();
        _wait?.Dispose();
        _wait = new Timer { Interval = 180 };
        _wait.Tick += (_, _) => { _wait?.Dispose(); _wait = null; Sub(); };
        _wait.Start();
    }
    protected override void OnMouseLeave(EventArgs e) { if (_sub == null && _at >= 0) { _at = -1; Invalidate(); } }
    private void Sub()
    {
        if (_sub != null) { var s = _sub; _sub = null; s.Close(); }
        if (_at < 0 || _items[_at] is not ToolStripDropDownItem { HasDown: true, Enabled: true } d || On == null) return;
        d.Opens();
        var r = Row(_at);
        var m = new MenuSurface(d.DropDown, Font) { Above = this };
        m.Gone = () => { if (_sub == m) _sub = null; };
        _sub = m;
        var x = Left + Width - 10;
        if (x + m.Width > On.ClientSize.Width) x = Math.Max(0, Left - m.Width + 10);
        On.Popup(m, null, new Point(x, Top + r.Y - Pad), 0);
    }
    private void Take(int n)
    {
        if (n < 0 || _items[n] is ToolStripSeparator || !_items[n].Enabled) return;
        if (_items[n] is ToolStripDropDownItem { HasDown: true }) { _wait?.Dispose(); _wait = null; Sub(); return; }
        var i = _items[n];
        On.UnpopAll();
        i.PerformClick();
    }
    protected override void OnMouseUp(MouseEventArgs e) { if (Under(e.Location) is var n and >= 0) Take(n); }
    public override bool Key(Keys k)
    {
        if (_sub != null && _sub.Key(k)) return true;
        void Step(int by) { for (var n = 0; n < _items.Count; n++) { _at = (_at + by + _items.Count) % _items.Count; if (_items[_at] is not ToolStripSeparator) break; } Invalidate(); }
        switch (k)
        {
            case Keys.Escape: Close(); return true;
            case Keys.Down: Step(1); return true;
            case Keys.Up: if (_at < 0) _at = 0; Step(-1); return true;
            case Keys.Right: if (_at >= 0 && _items[_at] is ToolStripDropDownItem { HasDown: true }) { Sub(); _sub?.Key(Keys.Down); } return true;
            case Keys.Left: if (Above != null) Close(); return true;
            case Keys.Enter: case Keys.Space: Take(_at); return true;
        }
        return true;
    }
    protected override void Dispose(bool d) { if (d) _wait?.Dispose(); base.Dispose(d); }
}
