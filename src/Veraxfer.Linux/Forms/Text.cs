// Boxes to type in.
#nullable disable
using System.Drawing;
using System.Drawing.Drawing2D;

namespace System.Windows.Forms;

public abstract class TextBoxBase : Control
{
    private string _t = "";
    private int _caret, _from, _side, _held;
    private readonly List<(string Text, int Caret)> _undo = new(), _redo = new();
    private long _undoAt;
    private bool _drag, _multi, _wrap = true, _blink = true, _words;
    private List<(int At, int Len)> _lines;
    private float _linesFor = -1;
    private readonly Rows _rows;
    private Timer _blinker;
    internal readonly List<(int At, int Len, Color C)> Inks = new();

    protected TextBoxBase()
    {
        _rows = new Rows(this, () => Lined().Count * LineHeight + 4, () => Inner.Height, Invalidate);
        BackColor = Color.White;
        ContextMenuStrip = null;
    }
    protected override Size DefaultSize => new(100, 23);
    public override Cursor Cursor { get => _over ? Cursors.Default : Cursors.IBeam; set { } }
    private bool _over;
    internal override bool Takes => true;

    public BorderStyle BorderStyle { get; set; } = BorderStyle.Fixed3D;
    public bool ReadOnly { get; set; }
    public int MaxLength { get; set; } = 32767;
    public bool Modified { get; set; }
    public bool HideSelection { get; set; } = true;
    public bool AcceptsTab { get; set; }
    public bool ShortcutsEnabled { get; set; } = true;
    public virtual bool Multiline { get => _multi; set { _multi = value; _lines = null; if (!value) Height = Height; Invalidate(); } }
    public bool WordWrap { get => _wrap; set { _wrap = value; _lines = null; Invalidate(); } }
    internal virtual bool Dots => false;
    internal virtual string Hint => "";
    internal virtual HorizontalAlignment Align => HorizontalAlignment.Left;
    internal virtual bool TakesReturn => _multi;

    private int LineHeight => (int)Math.Ceiling(Font.GetHeight());
    private int Edge => BorderStyle == BorderStyle.None ? 0 : 5;
    private int EdgeY => BorderStyle == BorderStyle.None ? 0 : 4;
    public int PreferredHeight => LineHeight + 2 * EdgeY;
    private Rectangle Inner => new(Edge, EdgeY, Math.Max(1, Width - 2 * Edge), Math.Max(1, Height - 2 * EdgeY));
    /* As in Windows, one line is always as tall as its letters. AutoSize off lets the app decide. */
    private bool _fits = true;
    public override bool AutoSize { get => _fits; set => _fits = value; }
    public override Size GetPreferredSize(Size room) => new(Math.Max(Width, MinimumSize.Width), _multi ? Height : PreferredHeight);
    protected override void SetBoundsCore(int x, int y, int w, int h, BoundsSpecified s) => base.SetBoundsCore(x, y, w, !_multi && _fits ? PreferredHeight : h, s);
    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); _lines = null; if (!_multi && _fits) Height = PreferredHeight; }
    protected override void OnResize(EventArgs e) { base.OnResize(e); _lines = null; _rows?.Fix(); Seen(); }

    // ---- the text ----
    public override string Text
    {
        get => _t;
        set
        {
            value = Clean(value ?? "");
            if (_t == value) return;
            _undo.Clear();
            _redo.Clear();
            Inks.Clear();
            Put(value, 0);
            _rows.At = _side = 0;
            Modified = false;
        }
    }
    private string Clean(string s) => _multi ? s : s.Replace("\r", "").Replace('\n', ' ');
    private void Put(string s, int caret)
    {
        _t = s;
        _lines = null;
        _caret = _from = Math.Clamp(caret, 0, _t.Length);
        _rows.Fix();
        Invalidate();
        OnTextChanged(EventArgs.Empty);
    }
    public int TextLength => _t.Length;
    public string[] Lines { get => _t.Replace("\r", "").Split('\n'); set => Text = string.Join("\r\n", value); }
    public int SelectionStart { get => Math.Min(_caret, _from); set { var n = SelectionLength; _from = Math.Clamp(value, 0, _t.Length); _caret = Math.Clamp(_from + n, 0, _t.Length); Seen(); } }
    public virtual int SelectionLength { get => Math.Abs(_caret - _from); set { var a = SelectionStart; _from = a; _caret = Math.Clamp(a + value, 0, _t.Length); Seen(); } }
    public string SelectedText { get => _t.Substring(SelectionStart, SelectionLength); set => Insert(value, false); }
    public void Select(int from, int n) { _from = Math.Clamp(from, 0, _t.Length); _caret = Math.Clamp(from + n, 0, _t.Length); Seen(); }
    public void SelectAll() => Select(0, _t.Length);
    public void DeselectAll() => Select(_caret, 0);
    public void Clear() => Text = "";
    public void AppendText(string s)
    {
        if (string.IsNullOrEmpty(s)) return;
        _t += Clean(s);
        _lines = null;
        _caret = _from = _t.Length;
        Seen();
        OnTextChanged(EventArgs.Empty);
    }
    public void ScrollToCaret() => Seen();
    public bool CanUndo => _undo.Count > 0;
    public void Undo() => Swap(_undo, _redo);
    private void Swap(List<(string, int)> a, List<(string, int)> b) { if (a.Count == 0 || ReadOnly) return; b.Add((_t, _caret)); var (s, c) = a[^1]; a.RemoveAt(a.Count - 1); Modified = true; Put(s, c); Seen(); }
    public void Copy() { if (SelectionLength > 0 && !Dots) try { Clipboard.SetText(SelectedText); } catch (Runtime.InteropServices.ExternalException) { } }
    public void Cut() { if (ReadOnly || Dots || SelectionLength == 0) return; Copy(); Insert("", false); }
    public void Paste() { if (ReadOnly) return; var s = Clipboard.GetText(); if (!string.IsNullOrEmpty(s)) Insert(s, false); }
    public void Paste(string s) => Insert(s, false);
    public int GetLineFromCharIndex(int i) => LineOf(i);
    public int GetFirstCharIndexFromLine(int n) => n < Lined().Count ? Lined()[n].At : -1;
    public int GetCharIndexFromPosition(Point p) => At(p);

    private void Insert(string s, bool typed)
    {
        s = Clean(s ?? "");
        int a = SelectionStart, n = SelectionLength;
        if (MaxLength > 0 && _t.Length - n + s.Length > MaxLength) s = s[..Math.Max(0, Math.Min(s.Length, MaxLength - _t.Length + n))];
        if (n == 0 && s.Length == 0) return;
        /* Letters typed in one go are taken back in one go. */
        if (!typed || n > 0 || Environment.TickCount64 - _undoAt > 1200 || _undo.Count == 0) { _undo.Add((_t, _caret)); if (_undo.Count > 200) _undo.RemoveAt(0); }
        _undoAt = Environment.TickCount64;
        _redo.Clear();
        Modified = true;
        Put(string.Concat(_t.AsSpan(0, a), s, _t.AsSpan(a + n)), a + s.Length);
        Seen();
    }

    // ---- lines and places ----
    private string Shown(int at, int n) => Dots ? new string('\u2022', n) : _t.Substring(at, n).Replace('\t', ' ');
    private float W(int at, int n) => n <= 0 ? 0 : Letters.Width(Shown(at, n), Font);
    private List<(int At, int Len)> Lined()
    {
        float room = _multi && _wrap ? Inner.Width - Rows.Bar - 1 : -1;
        if (_lines != null && _linesFor == room) return _lines;
        var l = new List<(int, int)>();
        _linesFor = room;
        if (!_multi) { l.Add((0, _t.Length)); return _lines = l; }
        var at = 0;
        while (true)
        {
            var nl = _t.IndexOf('\n', at);
            var end = nl < 0 ? _t.Length : nl > at && _t[nl - 1] == '\r' ? nl - 1 : nl;
            var a = at;
            if (room > 0)
                while (end - a > 1 && W(a, Math.Min(end - a, 2000)) > room)
                {
                    int lo = 1, hi = Math.Min(end - a, 2000);
                    while (lo < hi) { var m = (lo + hi + 1) / 2; if (W(a, m) <= room) lo = m; else hi = m - 1; }
                    var cut = _t.LastIndexOf(' ', a + lo - 1, lo);
                    var n = cut > a ? cut - a + 1 : lo;
                    l.Add((a, n));
                    a += n;
                }
            l.Add((a, end - a));
            if (nl < 0) break;
            at = nl + 1;
        }
        return _lines = l;
    }
    private int LineOf(int i)
    {
        var l = Lined();
        int lo = 0, hi = l.Count - 1;
        while (lo < hi) { var m = (lo + hi + 1) / 2; if (l[m].At <= i) lo = m; else hi = m - 1; }
        return lo;
    }
    private float Left(int line) { if (Align == HorizontalAlignment.Left) return Inner.X; var (a, n) = Lined()[line]; var free = Inner.Width - W(a, n); return Inner.X + Math.Max(0, Align == HorizontalAlignment.Right ? free - 1 : free / 2); }
    private int Top_ => _multi ? Inner.Y - _rows.At : Inner.Y + Math.Max(0, (Inner.Height - LineHeight) / 2);
    private int At(Point p)
    {
        var l = Lined();
        var n = Math.Clamp((p.Y - Top_) / Math.Max(1, LineHeight), 0, l.Count - 1);
        var (a, len) = l[n];
        var x = p.X - Left(n) + _side;
        int lo = 0, hi = len;
        while (lo < hi) { var m = (lo + hi) / 2; if ((W(a, m) + W(a, m + 1)) / 2 < x) lo = m + 1; else hi = m; }
        return a + lo;
    }
    /// <summary>The place where one types is always in view.</summary>
    private void Seen()
    {
        if (_held > 0) return;
        _blink = true;
        var n = LineOf(_caret);
        if (_multi)
        {
            var h = LineHeight;
            if (n * h < _rows.At) _rows.To(n * h); else if ((n + 1) * h + 4 > _rows.At + Inner.Height) _rows.To((n + 1) * h + 4 - Inner.Height);
        }
        if (!_multi || !_wrap)
        {
            var (a, len) = Lined()[n];
            float x = W(a, _caret - a), all = W(a, len);
            var room = Inner.Width - 2 - (_multi && _rows.Needed ? Rows.Bar : 0);
            if (x - _side > room) _side = (int)(x - room); else if (x < _side) _side = (int)Math.Max(0, x - 20);
            if (all < room) _side = 0; else _side = (int)Math.Min(_side, all - room + 1);
        }
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e) { if (BorderStyle == BorderStyle.None) base.OnPaintBackground(e); else e.Graphics.Clear(Parent?.BackColor ?? BackColor); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (BorderStyle != BorderStyle.None) Look.Box(g, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 6, Enabled ? BackColor : Color.FromArgb(243, 245, 250), Focused ? Look.Accent : Look.Line);
        g.SmoothingMode = SmoothingMode.None;
        var inner = Inner;
        var st = g.Save();
        g.IntersectClip(new Rectangle(inner.X - 1, inner.Y - 2, inner.Width + 2, inner.Height + 4));
        var l = Lined();
        var h = LineHeight;
        int a = SelectionStart, z = a + SelectionLength, top = Top_;
        var ink = Enabled ? ForeColor : Look.Soft;
        if (_t.Length == 0 && Hint.Length > 0) using (var b = new SolidBrush(Color.FromArgb(148, 158, 176))) g.Text(Letters.Cut(Hint, Font, inner.Width, StringTrimming.EllipsisCharacter), Font, b, Align == HorizontalAlignment.Left ? inner.X : inner.Right - Letters.Width(Hint, Font), top);
        for (var n = Math.Max(0, (inner.Y - top) / h - 1); n < l.Count; n++)
        {
            var (at, len) = l[n];
            var y = top + n * h;
            if (y > inner.Bottom) break;
            var x = Left(n) - _side;
            if (z > a && z >= at && a <= at + len && (Focused || !HideSelection))
            {
                float x1 = W(at, Math.Max(0, a - at)), x2 = W(at, Math.Min(len, z - at)) + (z > at + len ? 5 : 0);
                using var b = new SolidBrush(Color.FromArgb(200, 203, 255));
                if (x2 > x1) g.FillRectangle(b, x + x1, y, x2 - x1, h);
            }
            if (len == 0) continue;
            if (Inks.Count == 0) { using var b = new SolidBrush(ink); g.Text(Shown(at, len), Font, b, x, y); }
            else
                /* Coloured pieces, each where the letters before it end. */
                for (var i = at; i < at + len;)
                {
                    var c = ink;
                    var end = at + len;
                    foreach (var (ia, il, ic) in Inks) if (ia <= i && i < ia + il) { c = ic; end = Math.Min(end, ia + il); } else if (ia > i) end = Math.Min(end, ia);
                    using var b = new SolidBrush(c);
                    g.Text(Shown(i, end - i), Font, b, x + W(at, i - at), y);
                    i = end;
                }
        }
        if (Focused && _blink && !(ReadOnly && !_multi && false))
        {
            var n = LineOf(_caret);
            var x = Left(n) - _side + W(l[n].At, _caret - l[n].At);
            using var p = new SolidBrush(ink);
            g.FillRectangle(p, (float)Math.Round(x), top + n * h, 1.3f, h);
        }
        g.Restore(st);
        if (_multi) _rows.Paint(g, new Rectangle(0, 1, Width - 1, Height - 2));
        base.OnPaint(e);
    }

    // ---- mouse and keys ----
    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        if (_multi && _rows.Down(e, new Rectangle(0, 1, Width - 1, Height - 2))) return;
        if (e.Button == MouseButtons.Left)
        {
            var p = At(e.Location);
            _words = false;
            if (e.Clicks == 2) { (_from, _caret) = Word(p); _words = true; Seen(); }
            else { _caret = p; if ((ModifierKeys & Keys.Shift) == 0) _from = p; _drag = true; Seen(); }
            Capture = true;
        }
        base.OnMouseDown(e);
    }
    private (int, int) Word(int p)
    {
        if (_t.Length == 0) return (0, 0);
        if (Dots) return (0, _t.Length);
        p = Math.Min(p, _t.Length - 1);
        bool Same(char c) => char.IsLetterOrDigit(c) || c == '_';
        var kind = Same(_t[p]);
        int a = p, z = p;
        while (a > 0 && Same(_t[a - 1]) == kind && _t[a - 1] != '\n') a--;
        while (z < _t.Length && Same(_t[z]) == kind && _t[z] is not ('\n' or '\r')) z++;
        return (a, z);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_rows.Move(e, new Rectangle(0, 1, Width - 1, Height - 2))) return;
        _over = _multi && _rows.Needed && e.X > Width - Rows.Bar;
        if (_drag) { _caret = At(e.Location); Seen(); }
        base.OnMouseMove(e);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_rows.Up()) return;
        _drag = false;
        Capture = false;
        if (e.Button == MouseButtons.Right && ContextMenuStrip == null) Menu_(e.Location);
        base.OnMouseUp(e);
    }
    private void Menu_(Point p)
    {
        var m = new ContextMenuStrip();
        m.Items.Add(new ToolStripMenuItem("Undo", null, (_, _) => Undo()) { Enabled = CanUndo && !ReadOnly, ShortcutKeyDisplayString = "Ctrl+Z" });
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(new ToolStripMenuItem("Cut", null, (_, _) => Cut()) { Enabled = SelectionLength > 0 && !ReadOnly && !Dots, ShortcutKeyDisplayString = "Ctrl+X" });
        m.Items.Add(new ToolStripMenuItem("Copy", null, (_, _) => Copy()) { Enabled = SelectionLength > 0 && !Dots, ShortcutKeyDisplayString = "Ctrl+C" });
        m.Items.Add(new ToolStripMenuItem("Paste", null, (_, _) => Paste()) { Enabled = !ReadOnly, ShortcutKeyDisplayString = "Ctrl+V" });
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(new ToolStripMenuItem("Select all", null, (_, _) => SelectAll()) { Enabled = _t.Length > 0, ShortcutKeyDisplayString = "Ctrl+A" });
        m.Show(this, p);
    }
    protected override void OnMouseWheel(MouseEventArgs e) { if (!_multi || !_rows.Wheel(e, 3 * LineHeight)) base.OnMouseWheel(e); }
    protected override void OnGotFocus(EventArgs e)
    {
        _blink = true;
        _blinker ??= new Timer { Interval = 530 };
        _blinker.Tick -= Blinks;
        _blinker.Tick += Blinks;
        _blinker.Start();
        Invalidate();
        base.OnGotFocus(e);
    }
    private void Blinks(object s, EventArgs e) { _blink = !_blink; Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { _blinker?.Stop(); _drag = false; Invalidate(); base.OnLostFocus(e); }
    protected override void Dispose(bool d) { if (d) _blinker?.Dispose(); base.Dispose(d); }

    protected override bool IsInputKey(Keys k) => (k & Keys.KeyCode) switch
    {
        Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown => true,
        Keys.Enter => _multi && TakesReturn && (k & Keys.Alt) == 0,
        Keys.Tab => _multi && AcceptsTab && (k & Keys.Control) == 0,
        _ => false,
    };
    private int Jump(int p, int way)
    {
        if (way < 0) { while (p > 0 && char.IsWhiteSpace(_t[p - 1])) p--; while (p > 0 && !char.IsWhiteSpace(_t[p - 1])) p--; }
        else { while (p < _t.Length && !char.IsWhiteSpace(_t[p])) p++; while (p < _t.Length && char.IsWhiteSpace(_t[p])) p++; }
        return p;
    }
    /* \r\n, and two halves of one sign, are passed in one step. */
    private int Step(int p, int way)
    {
        if (way < 0) return p <= 0 ? 0 : p - (p > 1 && (_t[p - 1] == '\n' && _t[p - 2] == '\r' || char.IsLowSurrogate(_t[p - 1])) ? 2 : 1);
        return p >= _t.Length ? _t.Length : p + (p + 1 < _t.Length && (_t[p] == '\r' && _t[p + 1] == '\n' || char.IsHighSurrogate(_t[p])) ? 2 : 1);
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Alt) return;
        var l = Lined();
        int n = LineOf(_caret), to = -1;
        switch (e.KeyCode)
        {
            case Keys.Left: to = SelectionLength > 0 && !e.Shift && !e.Control ? SelectionStart : e.Control ? Jump(_caret, -1) : Step(_caret, -1); break;
            case Keys.Right: to = SelectionLength > 0 && !e.Shift && !e.Control ? SelectionStart + SelectionLength : e.Control ? Jump(_caret, 1) : Step(_caret, 1); break;
            case Keys.Home: to = e.Control ? 0 : l[n].At; break;
            case Keys.End: to = e.Control ? _t.Length : l[n].At + l[n].Len; break;
            case Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown:
                if (!_multi) return;
                var rows = e.KeyCode is Keys.PageUp or Keys.PageDown ? Math.Max(1, Inner.Height / LineHeight - 1) : 1;
                var line = Math.Clamp(n + (e.KeyCode is Keys.Up or Keys.PageUp ? -rows : rows), 0, l.Count - 1);
                to = At(new Point((int)(Left(n) - _side + W(l[n].At, _caret - l[n].At)), Top_ + line * LineHeight + LineHeight / 2));
                break;
            case Keys.Back when !ReadOnly: if (SelectionLength == 0) _from = e.Control ? Jump(_caret, -1) : Step(_caret, -1); Insert("", false); e.SuppressKeyPress = true; return;
            case Keys.Delete when !ReadOnly: if (e.Shift) { Cut(); return; } if (SelectionLength == 0) _from = e.Control ? Jump(_caret, 1) : Step(_caret, 1); Insert("", false); e.Handled = true; return;
            case Keys.Enter when !ReadOnly && _multi && TakesReturn: Insert(Environment.NewLine == "\n" ? "\r\n" : Environment.NewLine, false); e.SuppressKeyPress = true; return;
            case Keys.Tab when !ReadOnly && _multi && AcceptsTab: Insert("\t", false); e.SuppressKeyPress = true; return;
            case Keys.Insert when e.Control: Copy(); e.Handled = true; return;
            case Keys.Insert when e.Shift: Paste(); e.Handled = true; return;
            case Keys.A when e.Control: SelectAll(); e.SuppressKeyPress = true; return;
            case Keys.C when e.Control: Copy(); e.SuppressKeyPress = true; return;
            case Keys.X when e.Control: Cut(); e.SuppressKeyPress = true; return;
            case Keys.V when e.Control: Paste(); e.SuppressKeyPress = true; return;
            case Keys.Z when e.Control: if (e.Shift) Swap(_redo, _undo); else Undo(); e.SuppressKeyPress = true; return;
            case Keys.Y when e.Control: Swap(_redo, _undo); e.SuppressKeyPress = true; return;
        }
        if (to < 0) return;
        _caret = to;
        if (!e.Shift) _from = to;
        Seen();
        e.Handled = true;
    }
    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        if (e.Handled || ReadOnly || char.IsControl(e.KeyChar)) return;
        Insert(e.KeyChar.ToString(), true);
        e.Handled = true;
    }
}

public class TextBox : TextBoxBase
{
    private string _hint = "";
    private bool _dots;
    private HorizontalAlignment _align;
    public string PlaceholderText { get => _hint; set { _hint = value ?? ""; Invalidate(); } }
    public bool UseSystemPasswordChar { get => _dots; set { _dots = value; Invalidate(); } }
    public char PasswordChar { get => _dots ? '\u2022' : '\0'; set => UseSystemPasswordChar = value != 0; }
    public ScrollBars ScrollBars { get; set; }
    public bool AcceptsReturn { get; set; }
    public HorizontalAlignment TextAlign { get => _align; set { _align = value; Invalidate(); } }
    internal override bool Dots => _dots && !Multiline;
    internal override string Hint => _hint;
    internal override HorizontalAlignment Align => _align;
    internal override bool TakesReturn => Multiline && (AcceptsReturn || FindForm() is not { AcceptButton: not null });
}

public class RichTextBox : TextBoxBase
{
    public RichTextBox() => Multiline = true;
    protected override Size DefaultSize => new(100, 96);
    public bool DetectUrls { get; set; }
    public ScrollBars ScrollBars { get; set; }
    /// <summary>What is chosen now, or what is added at the end next, in this colour.</summary>
    public Color SelectionColor
    {
        get => ForeColor;
        set
        {
            if (SelectionLength > 0) { Inks.Add((SelectionStart, SelectionLength, value)); Invalidate(); }
            else _next = value;
        }
    }
    private Color? _next;
    public Color SelectionBackColor { get; set; }
    public new void AppendText(string s)
    {
        var at = TextLength;
        base.AppendText(s);
        if (_next is { } c && TextLength > at) Inks.Add((at, TextLength - at, c));
    }
}

public class NumericUpDown : ContainerControl
{
    private readonly TextBox _box = new() { BorderStyle = BorderStyle.None };
    private decimal _value, _min, _max = 100;
    private int _places;
    private bool _mine;
    private int _press;
    private Timer _repeat;
    public NumericUpDown()
    {
        BackColor = Color.White;
        Controls.Add(_box);
        _box.TextAlign = HorizontalAlignment.Left;
        _box.LostFocus += (_, _) => { Read(); Write(); Invalidate(); };
        _box.GotFocus += (_, _) => Invalidate();
        _box.KeyDown += (_, e) =>
        {
            if (e.KeyCode is Keys.Up or Keys.Down) { Read(); Value = Math.Clamp(_value + (e.KeyCode == Keys.Up ? Increment : -Increment), _min, _max); e.Handled = true; }
            else if (e.KeyCode == Keys.Enter) { Read(); Write(); }
            OnKeyDown(e);
        };
        _box.TextChanged += (_, _) => { if (!_mine) OnTextChanged(EventArgs.Empty); };
        Write();
    }
    protected override Size DefaultSize => new(120, 25);
    public decimal Minimum { get => _min; set { _min = value; if (_max < value) _max = value; Value = Math.Max(_value, value); } }
    public decimal Maximum { get => _max; set { _max = value; if (_min > value) _min = value; Value = Math.Min(_value, value); } }
    public decimal Increment { get; set; } = 1;
    public int DecimalPlaces { get => _places; set { _places = value; Write(); } }
    public bool ThousandsSeparator { get; set; }
    public HorizontalAlignment TextAlign { get => _box.TextAlign; set => _box.TextAlign = value; }
    public bool ReadOnly { get => _box.ReadOnly; set => _box.ReadOnly = value; }
    public BorderStyle BorderStyle { get; set; }
    public decimal Value
    {
        get { Read(); return _value; }
        set { if (value < _min || value > _max) throw new ArgumentOutOfRangeException(nameof(value), $"{value} is not between {_min} and {_max}."); if (_value == value) { Write(); return; } _value = value; Write(); ValueChanged?.Invoke(this, EventArgs.Empty); }
    }
    public event EventHandler ValueChanged;
    public override string Text { get => _box.Text; set => _box.Text = value; }
    private void Read()
    {
        if (_mine || !decimal.TryParse(_box.Text, Globalization.NumberStyles.Number, Globalization.CultureInfo.CurrentCulture, out var v)) return;
        v = Math.Clamp(v, _min, _max);
        if (v == _value) return;
        _value = v;
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }
    private void Write() { _mine = true; _box.Text = _value.ToString((ThousandsSeparator ? "N" : "F") + _places, Globalization.CultureInfo.CurrentCulture); _mine = false; }
    protected override void SetBoundsCore(int x, int y, int w, int h, BoundsSpecified s) => base.SetBoundsCore(x, y, w, Dock == DockStyle.Fill ? h : Math.Max(h, Font.Height + 8), s);
    public override Size GetPreferredSize(Size room) => new(Width, Font.Height + 8);
    internal override void Arrange() { var h = _box.PreferredHeight; _box.Place(7, Math.Max(1, (Height - h) / 2), Math.Max(1, Width - 32), h); }
    protected override void OnPaintBackground(PaintEventArgs e) => e.Graphics.Clear(Parent?.BackColor ?? BackColor);
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Look.Box(g, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 7, Enabled ? Color.White : Color.FromArgb(243, 245, 250), _box.Focused ? Look.Accent : Look.Line);
        using var p = new Pen(Enabled ? Look.Soft : Look.Line, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        float x = Width - 13, y = Height / 2f;
        g.DrawLines(p, [new PointF(x - 3.5f, y - 3), new PointF(x, y - 6.5f), new PointF(x + 3.5f, y - 3)]);
        g.DrawLines(p, [new PointF(x - 3.5f, y + 3), new PointF(x, y + 6.5f), new PointF(x + 3.5f, y + 3)]);
        base.OnPaint(e);
    }
    private void Turn() { Read(); var v = Math.Clamp(_value + _press * Increment, _min, _max); if (v != _value) Value = v; }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        _box.Focus();
        if (e.Button == MouseButtons.Left && e.X > Width - 24)
        {
            _press = e.Y < Height / 2 ? 1 : -1;
            Turn();
            _repeat?.Dispose();
            _repeat = new Timer { Interval = 380 };
            _repeat.Tick += (_, _) => { _repeat.Interval = 60; Turn(); };
            _repeat.Start();
            Capture = true;
        }
        base.OnMouseDown(e);
    }
    protected override void OnMouseUp(MouseEventArgs e) { _repeat?.Dispose(); _repeat = null; Capture = false; base.OnMouseUp(e); }
    protected override void Dispose(bool d) { if (d) _repeat?.Dispose(); base.Dispose(d); }
}

/// <summary>A date and time to type; the arrow keys change the part the cursor is in.</summary>
public class DateTimePicker : Control
{
    private DateTime _value = DateTime.Now;
    private int _part;
    private string _typed = "";
    public DateTimePicker() => BackColor = Color.White;
    protected override Size DefaultSize => new(200, 25);
    internal override bool Takes => true;
    public DateTimePickerFormat Format { get; set; } = DateTimePickerFormat.Long;
    public string CustomFormat { get; set; }
    public bool ShowUpDown { get; set; }
    public bool ShowCheckBox { get; set; }
    public bool Checked { get; set; } = true;
    public DateTime MinDate { get; set; } = new(1753, 1, 1);
    public DateTime MaxDate { get; set; } = new(9998, 12, 31);
    public DateTime Value { get => _value; set { value = value < MinDate ? MinDate : value > MaxDate ? MaxDate : value; if (_value == value) return; _value = value; Invalidate(); ValueChanged?.Invoke(this, EventArgs.Empty); } }
    public event EventHandler ValueChanged;
    private string Pattern => Format switch { DateTimePickerFormat.Custom => CustomFormat ?? "yyyy-MM-dd", DateTimePickerFormat.Time => "HH:mm:ss", DateTimePickerFormat.Short => "yyyy-MM-dd", _ => "d MMMM yyyy" };
    public override string Text { get => _value.ToString(Pattern, Globalization.CultureInfo.CurrentCulture); set { if (DateTime.TryParse(value, out var d)) Value = d; } }
    private List<(string P, string T, bool Field)> Parts()
    {
        var l = new List<(string, string, bool)>();
        var f = Pattern;
        for (var i = 0; i < f.Length;)
        {
            var n = i + 1;
            while (n < f.Length && f[n] == f[i] && char.IsLetter(f[i])) n++;
            var p = f[i..n];
            var field = "yMdHhmst".Contains(p[0]);
            if (p[0] == '\'') { var q = f.IndexOf('\'', i + 1); if (q < 0) q = f.Length - 1; l.Add(("", f[(i + 1)..q], false)); i = q + 1; continue; }
            l.Add((p, field ? _value.ToString(p.Length == 1 ? "%" + p : p, Globalization.CultureInfo.CurrentCulture) : p, field));
            i = n;
        }
        return l;
    }
    protected override void OnPaintBackground(PaintEventArgs e) => e.Graphics.Clear(Parent?.BackColor ?? BackColor);
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Look.Box(g, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 7, Enabled ? Color.White : Color.FromArgb(243, 245, 250), Focused ? Look.Accent : Look.Line);
        float x = 8, y = (Height - Font.GetHeight()) / 2;
        var n = 0;
        foreach (var (_, t, field) in Parts())
        {
            var w = Letters.Width(t, Font);
            if (field && Focused && n == _part) using (var b = new SolidBrush(Color.FromArgb(200, 203, 255))) g.FillRectangle(b, x - 1, y, w + 2, Font.GetHeight());
            using (var b = new SolidBrush(Enabled ? ForeColor : Look.Soft)) g.Text(t, Font, b, x, y);
            if (field) n++;
            x += w;
        }
        base.OnPaint(e);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        float x = 8;
        var n = 0;
        foreach (var (_, t, field) in Parts()) { x += Letters.Width(t, Font); if (!field) continue; if (e.X <= x) { _part = n; break; } _part = n++; }
        _typed = "";
        Invalidate();
        base.OnMouseDown(e);
    }
    protected override void OnMouseWheel(MouseEventArgs e) { if (Focused) Turn(Math.Sign(e.Delta)); else base.OnMouseWheel(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { _typed = ""; Invalidate(); base.OnLostFocus(e); }
    protected override bool IsInputKey(Keys k) => (k & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Left or Keys.Right;
    private string Field => Parts().Where(p => p.Field).ElementAtOrDefault(_part).P ?? "d";
    private void Turn(int by) => Value = Field[0] switch { 'y' => _value.AddYears(by), 'M' => _value.AddMonths(by), 'd' => _value.AddDays(by), 'H' or 'h' => _value.AddHours(by), 'm' => _value.AddMinutes(by), 's' => _value.AddSeconds(by), _ => _value.AddHours(12 * by) };
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        var n = Parts().Count(p => p.Field);
        switch (e.KeyCode) { case Keys.Up: Turn(1); break; case Keys.Down: Turn(-1); break; case Keys.Left: _part = Math.Max(0, _part - 1); _typed = ""; break; case Keys.Right: _part = Math.Min(n - 1, _part + 1); _typed = ""; break; default: return; }
        Invalidate();
        e.Handled = true;
    }
    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        if (!char.IsAsciiDigit(e.KeyChar)) return;
        _typed += e.KeyChar;
        var full = Field[0] == 'y' ? 4 : 2;
        var v = int.Parse(_typed, Globalization.CultureInfo.InvariantCulture);
        var d = _value;
        try
        {
            if (Field[0] != 'y' || _typed.Length == 4)
                Value = Field[0] switch
                {
                    'y' => new DateTime(v, d.Month, Math.Min(d.Day, DateTime.DaysInMonth(v, d.Month)), d.Hour, d.Minute, d.Second),
                    'M' => new DateTime(d.Year, v, Math.Min(d.Day, DateTime.DaysInMonth(d.Year, v)), d.Hour, d.Minute, d.Second),
                    'd' => new DateTime(d.Year, d.Month, v, d.Hour, d.Minute, d.Second), 'H' or 'h' => d.Date.AddHours(v < 24 ? v : throw new ArgumentOutOfRangeException()).AddMinutes(d.Minute).AddSeconds(d.Second),
                    'm' => d.Date.AddHours(d.Hour).AddMinutes(v < 60 ? v : throw new ArgumentOutOfRangeException()).AddSeconds(d.Second), _ => d,
                };
        }
        catch (ArgumentOutOfRangeException) { if (_typed.Length >= full) _typed = ""; return; }
        if (_typed.Length >= full) { _typed = ""; _part = Math.Min(_part + 1, Parts().Count(p => p.Field) - 1); }
        Invalidate();
    }
}
