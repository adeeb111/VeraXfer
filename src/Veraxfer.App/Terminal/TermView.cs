using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text;

namespace Veraxfer.App.Terminal;

/// <summary>
/// The Terminal's screen: text flows down from the top, the prompt and what you type sit
/// right after the last line, a block cursor, a status row a running command redraws in place, scroll back with the wheel or
/// the bar, drag to select, right-click copies a selection or pastes.
/// Wrapping is cached: only new lines and the last one are wrapped again, so a caret blink repaints a row, not the scrollback.
/// One line is kept to MaxLine characters on screen; the oldest lines go past MaxLines or MaxChars, with a note saying so.
/// Flat: one background colour, no window dots, no gradient (VeraXfer's house style).
/// </summary>
internal sealed class TermView : Control
{
    public readonly record struct Seg(string T, Color C);

    private sealed class Line
    {
        /* Its number in the last command's output, shown on the right (0: none). */
        public int No;
        public readonly List<Seg> S = new();
        public int Len;
        public string Text => string.Concat(S.Select(s => s.T));
        public void Add(Seg s) { S.Add(s); Len += s.T.Length; }
    }

    private const int MaxLines = 8000, MaxLine = 20000;
    private const long MaxChars = 4_000_000;
    private readonly List<Line> _lines = new() { new Line() };
    private long _held;
    private int _liveAt = -1;

    public List<Seg> PromptSegs = new();
    public string Input = "";
    public int Caret;
    public bool ShowInput = true;
    public bool Secret;
    public Color Bg = Color.FromArgb(17, 20, 26), Fg = Color.FromArgb(205, 211, 219), CaretColor = Color.FromArgb(120, 170, 255),
        SelColor = Color.FromArgb(80, 88, 140, 230), BarBg = Color.FromArgb(24, 28, 35), BarLine = Color.FromArgb(40, 46, 56),
        Dim = Color.FromArgb(128, 136, 148), NumColor = Color.FromArgb(78, 86, 98);
    public string Title = "";
    private int _numNext;
    private bool _numOn;

    /// <summary>The next lines are a command's output, numbered from 1 on the right.</summary>
    public void NumberStart() { _numOn = true; _numNext = 0; var l = _lines[^1]; if (l.Len == 0) l.No = ++_numNext; }
    public void NumberStop() { _numOn = false; var l = _lines[^1]; if (l.Len == 0) l.No = 0; }
    private const int GutterCols = 6;

    private readonly Font _mono;
    private float _cw, _chh;
    /* Visual rows up from the bottom (0: following the output). */
    private int _scroll;
    private readonly System.Windows.Forms.Timer _blink, _flashTimer;
    private bool _caretOn = true;
    private DateTime _typedAt;
    private Point _selA = new(-1, -1), _selB = new(-1, -1);
    private bool _selecting;
    public event KeyEventHandler? TermKey;
    public event KeyPressEventHandler? TermChar;
    public Action? Paste, CopyAll, SaveLog;
    public Func<string, string>? CopyScrub;

    private float S => DeviceDpi / 96f;

    /// <param name="font">The font text is drawn in; the view owns it from now on and disposes it.</param>
    public TermView(Font font)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        _mono = font;
        TabStop = true;
        Cursor = Cursors.IBeam;
        AccessibleName = "Terminal";
        AccessibleRole = AccessibleRole.Text;
        Measure();
        /* The caret blinks only while the Terminal has the keyboard; unfocused it is a still outline and nothing repaints. */
        _blink = new System.Windows.Forms.Timer { Interval = 530 };
        _blink.Tick += (_, _) =>
        {
            if (!Visible || !Focused) return;
            _caretOn = !_caretOn || (DateTime.UtcNow - _typedAt).TotalMilliseconds < 500;
            InvalidateCaret();
        };
        _blink.Start();
        /* One timer for every flash: a new note restarts it. */
        _flashTimer = new System.Windows.Forms.Timer { Interval = 2600 };
        _flashTimer.Tick += (_, _) => { _flashTimer.Stop(); if (!IsDisposed) Invalidate(new Rectangle(0, 0, Width, (int)(BarH + 1))); };
    }

    private void Measure()
    {
        using var g = CreateGraphics();
        var a = TextRenderer.MeasureText(g, new string('M', 40), _mono, Size.Empty, TextFormatFlags.NoPadding);
        _cw = a.Width / 40f;
        _chh = MathF.Ceiling(_mono.GetHeight(g) * 1.18f);
        ResetCache();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); Measure(); Invalidate(); }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _blink.Dispose();
            _flashTimer.Dispose();
            _mono.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override bool IsInputKey(Keys k)
    {
        var b = k & Keys.KeyCode;
        /* Shift+Tab and Ctrl+Tab step out of the Terminal, as everywhere else. */
        return (b == Keys.Tab && (k & (Keys.Control | Keys.Shift)) == 0) || b is Keys.Escape or Keys.Enter or Keys.Up or Keys.Down or Keys.Left or Keys.Right
            or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown || base.IsInputKey(k);
    }

    protected override void OnKeyDown(KeyEventArgs e) { _typedAt = DateTime.UtcNow; _caretOn = true; TermKey?.Invoke(this, e); base.OnKeyDown(e); }
    protected override void OnKeyPress(KeyPressEventArgs e) { TermChar?.Invoke(this, e); base.OnKeyPress(e); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    // ---- writing ----------------------------------------------------------------------------------------------------------

    public DateTime LastWrite = DateTime.UtcNow;

    public void Write(string s, Color c)
    {
        if (string.IsNullOrEmpty(s)) return;
        /* The passing "running" row steps aside for real output. */
        if (_statusOn) EndLive();
        LastWrite = DateTime.UtcNow;
        var parts = s.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0) _lines.Add(new Line { No = _numOn && _liveAt < 0 ? ++_numNext : 0 });
            var ln = _lines[^1];
            var t = parts[i];
            if (t.Length == 0 || ln.Len > MaxLine) continue;
            var before = ln.Len;
            if (t.Contains('\t'))
            {
                var sb = new StringBuilder();
                var col = ln.Len;
                foreach (var ch in t)
                {
                    if (ch == '\t') { var n = 8 - col % 8; sb.Append(' ', n); col += n; }
                    else { sb.Append(ch); col++; }
                }
                t = sb.ToString();
            }
            if (ln.Len + t.Length > MaxLine)
            {
                var keep = Math.Max(0, MaxLine - ln.Len);
                ln.Add(new Seg(t[..keep], c));
                ln.Add(new Seg($"  … ({(t.Length - keep).ToString("N0", CultureInfo.CurrentCulture)} more characters on this line, not shown; > file keeps them all)", Dim));
                ln.Len = MaxLine + 1;
                _held += ln.Len - before;
                continue;
            }
            ln.Add(new Seg(t, c));
            _held += t.Length;
        }
        Trim();
        Invalidate();
    }

    /// <summary>Ctrl+L as in bash: the screen is cleared by scrolling, the scrollback stays.</summary>
    public void ClearScreen()
    {
        var n = VisibleRows - 1;
        if (!AtLineStart) n++;
        var on = _numOn;
        _numOn = false;
        Write(new string('\n', Math.Max(1, n)), Fg);
        _numOn = on;
        _scroll = 0;
        Invalidate();
    }

    private bool _statusOn;
    public bool StatusOn => _statusOn;
    public bool CanStatus => _statusOn || (_liveAt < 0 && AtLineStart);

    /// <summary>A passing status row ("running: wait 12 · 4 s"), only while nothing else is live and the line is empty.</summary>
    public void Status(List<Seg> row)
    {
        if (!CanStatus) return;
        if (_statusOn && _scroll == 0 && _liveAt == _lines.Count - 1)
        {
            /* The ticking row repaints only its own rows. */
            var was = Relayout();
            _held -= _lines[_liveAt].Len;
            _lines[_liveAt] = new Line();
            foreach (var sg in row) _lines[_liveAt].Add(sg);
            _held += _lines[_liveAt].Len;
            DirtyFrom(_liveAt);
            int now = Relayout(), vis = VisibleRows;
            if (now != was && Math.Max(now, was) > vis) { Invalidate(); return; }
            var y0 = Math.Max(0, (int)(TopY + (_cache.Count - Math.Max(0, now - vis)) * _chh) - 2);
            Invalidate(new Rectangle(0, y0, ClientSize.Width, Math.Max(1, ClientSize.Height - y0)));
            return;
        }
        Live(new List<List<Seg>> { row });
        _statusOn = true;
    }

    public void ClearStatus() { if (_statusOn) EndLive(); }

    public void Live(List<List<Seg>> rows)
    {
        _statusOn = false;
        if (_liveAt < 0) { if (_lines[^1].Len > 0) _lines.Add(new Line()); _liveAt = _lines.Count - 1; }
        DirtyFrom(_liveAt);
        _held -= CharsFrom(_liveAt);
        _lines.RemoveRange(_liveAt, _lines.Count - _liveAt);
        if (rows.Count == 0) _lines.Add(new Line());
        foreach (var r in rows) { var l = new Line(); foreach (var sg in r) l.Add(sg); _lines.Add(l); _held += l.Len; }
        Invalidate();
    }

    public void EndLive()
    {
        _statusOn = false;
        if (_liveAt < 0) return;
        DirtyFrom(_liveAt);
        _held -= CharsFrom(_liveAt);
        _lines.RemoveRange(_liveAt, _lines.Count - _liveAt);
        _lines.Add(new Line());
        _liveAt = -1;
        Invalidate();
    }

    public bool AtLineStart => _lines[^1].Len == 0;
    private long CharsFrom(int from) { long t = 0; for (var i = Math.Max(0, from); i < _lines.Count; i++) t += _lines[i].Len; return t; }

    private void Trim()
    {
        bool many = _lines.Count > MaxLines + 500, big = _held > MaxChars;
        if (!many && !big) return;
        var n = many ? _lines.Count - MaxLines : 0;
        var total = _held;
        for (var i = 0; i < n; i++) total -= _lines[i].Len;
        if (big)
        {
            var stop = (_liveAt >= 0 ? _liveAt : _lines.Count) - 1;
            while (total > MaxChars * 3 / 4 && n < stop) total -= _lines[n++].Len;
        }
        if (n == 0) return;
        _lines.RemoveRange(0, n);
        var note = new Line();
        note.Add(new Seg($"… older lines dropped; the last {_lines.Count.ToString("N0", CultureInfo.CurrentCulture)} are kept here (> file keeps everything)", Dim));
        _lines.Insert(0, note);
        _held = total + note.Len;
        if (_liveAt >= 0) _liveAt = Math.Max(1, _liveAt - n + 1);
        ClearSel();
        _lastCount = -1;
        _anchorLine = -1;
        /* Keep the wrapped rows of the lines that stay (renumbered) and wrap only the new note. */
        var k = _cachedLines > n ? _cache.FindIndex(r => r.Line >= n) : -1;
        if (k < 0 || _cacheCols <= 0) { ResetCache(); return; }
        _cache.RemoveRange(0, k);
        foreach (var r in _cache) r.Line = r.Line - n + 1;
        _cachedLines = _cachedLines - n + 1;
        _cache.InsertRange(0, Wrap(0, note.S, false, _cacheCols));
    }

    /// <summary>Everything on screen but the ticking status row, for Copy all and Save log.</summary>
    public string AllText() => string.Join("\n", (_statusOn && _liveAt >= 0 ? _lines.Take(_liveAt) : _lines).Select(l => l.Text));

    // ---- layout: every logical line wrapped into rows of Cols characters; all but the last line cached ---------------------

    private int Cols => Math.Max(10, (int)((ClientSize.Width - 2 * Pad - 10 * S) / _cw) - GutterCols);
    private float Pad => 14 * S;
    private float BarH => 30 * S;
    private float TopY => 38 * S;

    private sealed class Row { public List<Seg> S = new(); public int Line, From; public bool IsInput; }
    private int NoOf(Row r) => r.From == 0 && r.Line >= 0 && r.Line < _lines.Count ? _lines[r.Line].No : 0;
    private readonly List<Row> _cache = new();
    private int _cachedLines, _cacheCols = -1;
    private List<Row> _tail = new();
    private string _tailKey = "";
    private object? _tailFor;

    private string PromptKey() => string.Concat(PromptSegs.Select(p => p.T + '\u0001' + p.C.ToArgb() + '\u0002'));
    private void ResetCache() { _cache.Clear(); _cachedLines = 0; _tailKey = ""; }

    private void DirtyFrom(int line)
    {
        if (line >= _cachedLines) return;
        _cachedLines = line;
        var k = _cache.FindIndex(r => r.Line >= line);
        if (k >= 0) _cache.RemoveRange(k, _cache.Count - k);
    }

    private static List<Row> Wrap(int li, List<Seg> segs, bool input, int cols)
    {
        var rows = new List<Row>();
        var row = new Row { Line = li, From = 0, IsInput = input };
        int used = 0, pos = 0;
        foreach (var sg in segs)
        {
            var t = sg.T;
            var i = 0;
            while (i < t.Length)
            {
                var take = Math.Min(cols - used, t.Length - i);
                if (take <= 0) { rows.Add(row); row = new Row { Line = li, From = pos, IsInput = input }; used = 0; continue; }
                row.S.Add(new Seg(t.Substring(i, take), sg.C));
                used += take;
                i += take;
                pos += take;
            }
        }
        rows.Add(row);
        return rows;
    }

    private int _caretLine, _caretCol;

    /// <summary>Brings the cache up to date and wraps the last line (with the prompt and what you type); returns the row count.</summary>
    private int Relayout()
    {
        var cols = Cols;
        if (cols != _cacheCols) { ResetCache(); _cacheCols = cols; }
        while (_cachedLines < _lines.Count - 1) { _cache.AddRange(Wrap(_cachedLines, _lines[_cachedLines].S, false, cols)); _cachedLines++; }
        var li = _lines.Count - 1;
        /* The last line is wrapped again only when something in it changed, not on every paint and blink. */
        var tk = $"{li}|{_lines[li].Len}|{_lines[li].S.Count}|{cols}|{ShowInput}|{Secret}|{Caret}|{PromptKey()}|{Input}";
        if (tk == _tailKey && ReferenceEquals(_tailFor, _lines[li])) return _cache.Count + _tail.Count;
        var segs = new List<Seg>(_lines[li].S);
        if (ShowInput)
        {
            var inputFrom = _lines[li].Len + PromptSegs.Sum(z => z.T.Length);
            segs.AddRange(PromptSegs);
            segs.Add(new Seg(Secret ? new string('*', Input.Length) : Input, Fg));
            _caretLine = li;
            _caretCol = inputFrom + Caret;
        }
        _tail = Wrap(li, segs, ShowInput, cols);
        _tailKey = tk;
        _tailFor = _lines[li];
        return _cache.Count + _tail.Count;
    }

    private Row RowAt(int i) => i < _cache.Count ? _cache[i] : _tail[i - _cache.Count];
    private int VisibleRows => Math.Max(1, (int)((ClientSize.Height - TopY - 8 * S) / _chh));

    private const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsTranslateTransform | TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using (var bg = new SolidBrush(Bg)) g.FillRectangle(bg, e.ClipRectangle);
        if (e.ClipRectangle.Top <= BarH + 1) PaintBar(g);

        var rewrap = _scroll > 0 && _anchorLine >= 0 && Cols != _cacheCols && _cacheCols > 0;
        int count = Relayout(), vis = VisibleRows;
        if (rewrap)
        {
            /* A narrower or wider window rewraps every line: keep the same line at the top instead of a row count. */
            var idx = -1;
            for (var r = 0; r < count; r++)
            {
                var rw = RowAt(r);
                if (rw.Line > _anchorLine || (rw.Line == _anchorLine && rw.From > _anchorFrom)) break;
                if (rw.Line == _anchorLine) idx = r;
            }
            if (idx >= 0) _scroll = Math.Max(0, count - vis - idx);
            _lastCount = count;
        }
        if (_dragging) _lastCount = count;
        /* Scrolled up: new output never drags what you're reading away. */
        if (_scroll > 0 && _lastCount >= 0 && count != _lastCount) _scroll = Math.Max(0, _scroll + count - _lastCount);
        _lastCount = count;
        _scroll = Math.Min(_scroll, Math.Max(0, count - vis));
        int first = Math.Max(0, count - vis - _scroll), cols = Cols;
        if (_scroll > 0 && first < count) { var ar = RowAt(first); _anchorLine = ar.Line; _anchorFrom = ar.From; } else _anchorLine = -1;
        var y = TopY;
        var sel = SelRange();
        var clip = e.ClipRectangle;
        var keep = g.Clip;
        g.SetClip(new RectangleF(0, BarH + 1, ClientSize.Width, Math.Max(1, ClientSize.Height - BarH - 1)), CombineMode.Intersect);
        var numRight = ClientSize.Width - 12 * S;
        for (var r = first; r < count && r < first + vis; r++, y += _chh)
        {
            /* A blink or a status tick repaints a row or two: the other rows aren't drawn again. */
            if (y + _chh + 4 < clip.Top || y - 4 > clip.Bottom) continue;
            var row = RowAt(r);
            var col = 0;
            if (sel != null)
            {
                int a = Math.Max(row.From, RowSelFrom(sel, row)), b = RowSelTo(sel, row);
                if (b > a) using (var sb = new SolidBrush(SelColor)) g.FillRectangle(sb, Pad + (a - row.From) * _cw, y, (b - a) * _cw, _chh);
            }
            foreach (var sg in row.S)
            {
                TextRenderer.DrawText(g, sg.T, _mono, new Point((int)(Pad + col * _cw), (int)y), sg.C, Flags);
                col += sg.T.Length;
            }
            if (!row.IsInput && NoOf(row) is > 0 and var no)
            {
                var ns = no.ToString(CultureInfo.InvariantCulture);
                TextRenderer.DrawText(g, ns, _mono, new Point((int)(numRight - ns.Length * _cw), (int)y), NumColor, Flags);
            }
            if (row.IsInput && row.Line == _caretLine && _caretCol >= row.From && (_caretCol < row.From + cols || r == count - 1) && _caretCol - row.From <= cols)
            {
                var cx = Pad + (_caretCol - row.From) * _cw;
                if (_caretOn || !Focused)
                {
                    if (Focused)
                    {
                        using (var cb = new SolidBrush(CaretColor)) g.FillRectangle(cb, cx, y + 1 * S, _cw, _chh - 2 * S);
                        var ic = _caretCol - InputStartCol();
                        var under = ic >= 0 && ic < Input.Length ? (Secret ? "*" : Input.Substring(ic, 1)) : "";
                        if (under != "") TextRenderer.DrawText(g, under, _mono, new Point((int)cx, (int)y), Bg, Flags);
                    }
                    else using (var cp = new Pen(CaretColor, 1)) g.DrawRectangle(cp, cx, y + 1 * S, _cw, _chh - 3 * S);
                }
            }
        }
        g.Clip = keep;
        keep.Dispose();
        var th = Thumb(count, vis);
        if (th.Height > 0)
        {
            using (var tb = new SolidBrush(Color.FromArgb(28, 255, 255, 255))) g.FillRectangle(tb, Track());
            using (var tb = new SolidBrush(Color.FromArgb(_dragging || _scroll > 0 ? 150 : 90, 139, 148, 158))) g.FillRectangle(tb, th);
        }
        if (_scroll > 0)
        {
            var s = $"↓ {_scroll} more: scroll down or type";
            var sz = TextRenderer.MeasureText(g, s, Theme.Small);
            var rr = new Rectangle((int)(Width - sz.Width - 34 * S), (int)(Height - sz.Height - 16 * S), (int)(sz.Width + 16 * S), (int)(sz.Height + 6 * S));
            using (var b = new SolidBrush(BarBg)) g.FillRectangle(b, rr);
            using (var p = new Pen(BarLine)) g.DrawRectangle(p, rr);
            TextRenderer.DrawText(g, s, Theme.Small, rr, Fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    private int InputStartCol() => _lines[^1].Len + PromptSegs.Sum(z => z.T.Length);

    /// <summary>The blink repaints only the input's own rows.</summary>
    private void InvalidateCaret()
    {
        if (!ShowInput || _scroll > 0) return;
        int count = Relayout(), vis = VisibleRows, first = Math.Max(0, count - vis);
        for (var r = count - 1; r >= first; r--)
        {
            if (!RowAt(r).IsInput) { if (r < count - 1) break; continue; }
            Invalidate(new Rectangle(0, (int)(TopY + (r - first) * _chh - 2 * S), Width, (int)(_chh + 4 * S) + 2));
        }
    }

    // ---- the bar: title, Copy all and Save log ------------------------------------------------------------------------------

    private string _flash = "";
    private DateTime _flashAt;
    private readonly RectangleF[] _barBtns = new RectangleF[2];

    /// <summary>A short note in the bar ("Copied"), gone after a few seconds.</summary>
    public void Flash(string s)
    {
        _flash = s;
        _flashAt = DateTime.UtcNow;
        Invalidate(new Rectangle(0, 0, Width, (int)(BarH + 1)));
        _flashTimer.Stop();
        _flashTimer.Start();
    }

    private void PaintBar(Graphics g)
    {
        using (var bar = new SolidBrush(BarBg)) g.FillRectangle(bar, 0, 0, Width, BarH);
        using (var line = new Pen(BarLine)) g.DrawLine(line, 0, BarH, Width, BarH);
        TextRenderer.DrawText(g, Title, Theme.Small, new Rectangle((int)Pad, 0, Width / 2, (int)BarH), Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        var x = ClientSize.Width - 14 * S;
        var labels = new[] { SelRange() != null ? "Copy selection" : "Copy all", "Save log" };
        for (var i = labels.Length - 1; i >= 0; i--)
        {
            var sz = TextRenderer.MeasureText(g, labels[i], Theme.Small);
            var r = new RectangleF(x - sz.Width - 16 * S, 5 * S, sz.Width + 16 * S, 20 * S);
            x = r.X - 8 * S;
            _barBtns[i] = r;
            using (var p = new Pen(BarLine)) g.DrawRectangle(p, r.X, r.Y, r.Width, r.Height);
            TextRenderer.DrawText(g, labels[i], Theme.Small, Rectangle.Round(r), Fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        if (_flash != "" && (DateTime.UtcNow - _flashAt).TotalSeconds < 2.5)
            TextRenderer.DrawText(g, _flash, Theme.Small, new Rectangle(Width / 2, 0, (int)Math.Max(1, x - Width / 2f), (int)BarH), Fg,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    /// <summary>The two drawn buttons, for screen readers and other tools: named, placed and pressable like real ones.</summary>
    protected override AccessibleObject CreateAccessibilityInstance() => new TermAccess(this);

    private sealed class TermAccess(TermView term) : ControlAccessibleObject(term)
    {
        public override int GetChildCount() => 2;
        public override AccessibleObject? GetChild(int index) => index is 0 or 1 ? new BarButtonAccess(term, index, this) : null;
        public override AccessibleObject? HitTest(int x, int y)
        {
            var at = term.PointToClient(new Point(x, y));
            for (var i = 0; i < 2; i++) if (term._barBtns[i].Contains(at)) return GetChild(i);
            return base.HitTest(x, y);
        }
    }

    private sealed class BarButtonAccess(TermView term, int index, AccessibleObject parent) : AccessibleObject
    {
        public override AccessibleObject Parent => parent;
        public override AccessibleRole Role => AccessibleRole.PushButton;
        public override string? Name => index == 1 ? "Save log" : term.SelRange() != null ? "Copy selection" : "Copy all";
        public override string? DefaultAction => "Press";
        public override Rectangle Bounds => term.RectangleToScreen(Rectangle.Round(term._barBtns[index]));
        public override void DoDefaultAction() { if (index == 0) term.CopyAll?.Invoke(); else term.SaveLog?.Invoke(); }
    }

    // ---- scrolling and selection -------------------------------------------------------------------------------------------

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        var rows = Relayout();
        _scroll = Math.Clamp(_scroll + (e.Delta > 0 ? 3 : -3), 0, Math.Max(0, rows - VisibleRows));
        Invalidate();
    }

    public void ScrollPage(int dir)
    {
        var rows = Relayout();
        _scroll = Math.Clamp(_scroll + dir * (VisibleRows - 2), 0, Math.Max(0, rows - VisibleRows));
        Invalidate();
    }

    public void Follow() => _scroll = 0;

    private int _lastCount = -1, _anchorLine = -1, _anchorFrom;
    private bool _dragging;
    private float _dragOff;

    private RectangleF Track() => new(ClientSize.Width - 9 * S, TopY, 6 * S, Math.Max(1, ClientSize.Height - TopY - 8 * S));

    private RectangleF Thumb(int count, int vis)
    {
        if (count <= vis) return RectangleF.Empty;
        var t = Track();
        float h = Math.Min(t.Height, Math.Max(28 * S, t.Height * vis / count)), top = count - vis - _scroll;
        return new RectangleF(t.X, t.Y + (t.Height - h) * top / (count - vis), t.Width, h);
    }

    private void DragTo(float y)
    {
        int count = Relayout(), vis = VisibleRows;
        if (count <= vis) return;
        var t = Track();
        var th = Thumb(count, vis);
        float span = Math.Max(1, t.Height - th.Height), top = Math.Clamp(y - _dragOff - t.Y, 0, span) / span * (count - vis);
        _scroll = Math.Clamp(count - vis - (int)Math.Round(top), 0, count - vis);
        Invalidate();
    }

    private bool OnScrollBar(Point p) => p.X >= ClientSize.Width - 16 * S && p.Y >= TopY;

    private Point CellAt(Point p)
    {
        int count = Relayout(), vis = VisibleRows, first = Math.Max(0, count - vis - _scroll);
        var r = Math.Clamp(first + (int)Math.Floor((p.Y - TopY) / _chh), 0, count - 1);
        var row = RowAt(r);
        var c = Math.Clamp((int)Math.Round((p.X - Pad) / _cw), 0, row.S.Sum(z => z.T.Length));
        return new Point(row.From + c, row.Line);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        if (e.Button == MouseButtons.Left && e.Y < BarH)
        {
            if (_barBtns[0].Contains(e.Location)) CopyAll?.Invoke();
            else if (_barBtns[1].Contains(e.Location)) SaveLog?.Invoke();
            return;
        }
        if (e.Button == MouseButtons.Right)
        {
            if (!Copy()) Paste?.Invoke();
            return;
        }
        if (e.Button == MouseButtons.Left && OnScrollBar(e.Location))
        {
            int count = Relayout(), vis = VisibleRows;
            var th = Thumb(count, vis);
            if (th.Height <= 0) return;
            if (e.Y >= th.Top && e.Y <= th.Bottom) { _dragging = true; _dragOff = e.Y - th.Top; Capture = true; Invalidate(); }
            else ScrollPage(e.Y < th.Top ? 1 : -1);
            return;
        }
        if (e.Button == MouseButtons.Left) { _selA = _selB = CellAt(e.Location); _selecting = true; Capture = true; Invalidate(); }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragging) { DragTo(e.Y); return; }
        Cursor = OnScrollBar(e.Location) || e.Y < BarH ? Cursors.Default : Cursors.IBeam;
        if (!_selecting) return;
        /* Dragging past the edge scrolls, so more than a screenful can be selected. */
        int rows = Relayout(), vis = VisibleRows;
        if (e.Y < TopY && _scroll < rows - vis) _scroll++;
        else if (e.Y > ClientSize.Height - 4 && _scroll > 0) _scroll--;
        _selB = CellAt(e.Location);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_dragging) { _dragging = false; Capture = false; Invalidate(); return; }
        if (!_selecting) return;
        _selecting = false;
        Capture = false;
        if (_selA == _selB) ClearSel();
        Invalidate();
    }

    public void ClearSel() { _selA = _selB = new Point(-1, -1); }

    private Point[]? SelRange()
    {
        if (_selA.X < 0 || _selA == _selB) return null;
        var aFirst = _selA.Y < _selB.Y || (_selA.Y == _selB.Y && _selA.X <= _selB.X);
        return aFirst ? new[] { _selA, _selB } : new[] { _selB, _selA };
    }

    private static int RowSelFrom(Point[] s, Row r) => r.Line < s[0].Y || r.Line > s[1].Y ? int.MaxValue : r.Line == s[0].Y ? s[0].X : 0;

    private static int RowSelTo(Point[] s, Row r)
    {
        if (r.Line < s[0].Y || r.Line > s[1].Y) return int.MinValue;
        var end = r.From + r.S.Sum(z => z.T.Length);
        return Math.Min(end, r.Line == s[1].Y ? s[1].X : int.MaxValue);
    }

    public string SelectedText()
    {
        var s = SelRange();
        if (s == null) return "";
        var sb = new StringBuilder();
        for (var li = s[0].Y; li <= s[1].Y && li < _lines.Count; li++)
        {
            var t = _lines[li].Text;
            int a = li == s[0].Y ? Math.Min(t.Length, s[0].X) : 0, b = li == s[1].Y ? Math.Min(t.Length, s[1].X) : t.Length;
            if (b > a) sb.Append(t, a, b - a);
            if (li < s[1].Y) sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Copies the selection (scrubbed of secrets); false when nothing is selected.</summary>
    public bool Copy()
    {
        var t = SelectedText();
        if (t == "") return false;
        if (CopyScrub != null) t = CopyScrub(t);
        try { Clipboard.SetText(t.Replace("\n", "\r\n")); }
        catch (System.Runtime.InteropServices.ExternalException) { Flash("The clipboard is busy. Try again."); return true; }
        ClearSel();
        Invalidate();
        Flash("Copied");
        return true;
    }
}
