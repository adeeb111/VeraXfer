// Controls that hold others: panels, flowing rows, tables, a split, and the scrolling they share.
#nullable disable
using System.Collections;
using System.Drawing;
using SkiaSharp;

namespace System.Windows.Forms.Layout
{
    public class ArrangedElementCollection : IEnumerable
    {
        internal readonly List<Control> List = new();
        public virtual int Count => List.Count;
        public IEnumerator GetEnumerator() => List.ToList().GetEnumerator();
    }
}

namespace System.Windows.Forms
{
    public class ScrollableControl : Control
    {
        private bool _auto;
        private Size _least;
        private Point _at;
        private Size _whole;
        private bool _v, _h;
        private int _grab = -1;
        private bool _grabH;
        internal const int Bar = 12;

        public virtual bool AutoScroll { get => _auto; set { if (_auto == value) return; _auto = value; PerformLayout(); } }
        public Size AutoScrollMinSize { get => _least; set { if (_least == value) return; _least = value; if (value != Size.Empty) _auto = true; PerformLayout(); } }
        public Size AutoScrollMargin { get; set; }
        /// <summary>As in Windows: read as a negative place, set as a positive one.</summary>
        public Point AutoScrollPosition { get => new(-_at.X, -_at.Y); set => To(value); }
        public event ScrollEventHandler Scroll;
        protected virtual void OnScroll(ScrollEventArgs e) => Scroll?.Invoke(this, e);

        public override Rectangle ClientRectangle { get { var r = base.ClientRectangle; if (_v) r.Width = Math.Max(0, r.Width - Bar); if (_h) r.Height = Math.Max(0, r.Height - Bar); return r; } }
        public override Rectangle DisplayRectangle
        {
            get
            {
                var r = base.DisplayRectangle;
                if (!_auto) return r;
                r.Offset(-_at.X, -_at.Y);
                r.Width = Math.Max(r.Width, _least.Width - Padding.Horizontal);
                r.Height = Math.Max(r.Height, _least.Height - Padding.Vertical);
                return r;
            }
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (!_auto) return;
            for (var i = 0; i < 3; i++)
            {
                var full = base.ClientRectangle.Size;
                int w = _least.Width, h = _least.Height;
                foreach (var c in Controls)
                {
                    if (!c.Shown_) continue;
                    if (c.Dock is DockStyle.None or DockStyle.Top or DockStyle.Left && (c.Dock != DockStyle.None || (c.Anchor & AnchorStyles.Bottom) == 0)) { h = Math.Max(h, c.Bottom + _at.Y + Padding.Bottom + (c.Dock == DockStyle.None ? c.Margin.Bottom : 0)); }
                    if (c.Dock == DockStyle.None && (c.Anchor & AnchorStyles.Right) == 0) w = Math.Max(w, c.Right + _at.X + Padding.Right);
                }
                var v = h > full.Height;
                var hh = w > full.Width - (v ? Bar : 0);
                if (hh && !v) v = h > full.Height - Bar;
                _whole = new Size(w, h);
                var same = v == _v && hh == _h;
                (_v, _h) = (v, hh);
                var at = new Point(_h ? Math.Clamp(_at.X, 0, Math.Max(0, w - ClientRectangle.Width)) : 0, _v ? Math.Clamp(_at.Y, 0, Math.Max(0, h - ClientRectangle.Height)) : 0);
                if (at != _at) { Shift(at); same = false; }
                if (same) return;
                Invalidate();
                base.OnLayout(e);
            }
        }
        private void Shift(Point to)
        {
            int dx = _at.X - to.X, dy = _at.Y - to.Y;
            _at = to;
            foreach (var c in Controls) if (c.Dock == DockStyle.None) c.Place(c.Left + dx, c.Top + dy, c.Width, c.Height);
        }
        private void To(Point p)
        {
            var c = ClientRectangle;
            p = new Point(Math.Clamp(p.X, 0, Math.Max(0, _whole.Width - c.Width)), Math.Clamp(p.Y, 0, Math.Max(0, _whole.Height - c.Height)));
            if (p == _at) return;
            Shift(p);
            PerformLayout();
            Invalidate();
            OnScroll(new ScrollEventArgs(ScrollEventType.ThumbPosition, p.Y));
        }
        public void ScrollControlIntoView(Control x)
        {
            if (!_auto) return;
            var p = Point.Empty;
            for (var c = x; c != null && c != this; c = c.Parent) p.Offset(c.Location);
            if (p.Y < 0) To(new Point(_at.X, _at.Y + p.Y - 8)); else if (p.Y + x.Height > ClientRectangle.Height) To(new Point(_at.X, _at.Y + p.Y + x.Height - ClientRectangle.Height + 8));
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (_auto && (_v || _h))
            {
                var was = _at;
                if (_v && (ModifierKeys & Keys.Shift) == 0) To(new Point(_at.X, _at.Y - e.Delta * 60 / 120)); else if (_h) To(new Point(_at.X - e.Delta * 60 / 120, _at.Y));
                if (was != _at) return;
            }
            base.OnMouseWheel(e);
        }
        private Rectangle Thumb(bool h)
        {
            var c = ClientRectangle;
            var full = base.ClientRectangle;
            int room = h ? c.Width : c.Height, whole = Math.Max(1, h ? _whole.Width : _whole.Height), at = h ? _at.X : _at.Y;
            var len = Math.Clamp((int)((long)room * room / whole), 24, Math.Max(24, room));
            var pos = whole <= room ? 0 : (int)((long)(room - len) * at / (whole - room));
            return h ? new Rectangle(pos, full.Height - Bar + 2, len, Bar - 4) : new Rectangle(full.Width - Bar + 2, pos, Bar - 4, len);
        }
        internal override void DrawOver(SKCanvas k)
        {
            if (!_v && !_h) return;
            using var back = new SKPaint { Color = Graphics.C(BackColor) };
            using var p = new SKPaint { Color = new SKColor(100, 116, 139, 110), IsAntialias = true };
            var full = base.ClientRectangle;
            if (_v) { k.DrawRect(full.Width - Bar, 0, Bar, full.Height, back); var t = Thumb(false); k.DrawRoundRect(new SKRect(t.X, t.Y + 2, t.Right, t.Bottom - 2), 4, 4, p); }
            if (_h) { k.DrawRect(0, full.Height - Bar, full.Width, Bar, back); var t = Thumb(true); k.DrawRoundRect(new SKRect(t.X + 2, t.Y, t.Right - 2, t.Bottom), 4, 4, p); }
        }
        internal override bool OverChildren(Point p) => _v && p.X >= base.ClientRectangle.Width - Bar || _h && p.Y >= base.ClientRectangle.Height - Bar;
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (OverChildren(e.Location) && e.Button == MouseButtons.Left)
            {
                _grabH = _h && e.Y >= base.ClientRectangle.Height - Bar;
                var t = Thumb(_grabH);
                int at = _grabH ? e.X : e.Y, from = _grabH ? t.X : t.Y, len = _grabH ? t.Width : t.Height;
                if (at < from || at > from + len)
                {
                    var page = (_grabH ? ClientRectangle.Width : ClientRectangle.Height) * 9 / 10 * (at < from ? -1 : 1);
                    To(_grabH ? new Point(_at.X + page, _at.Y) : new Point(_at.X, _at.Y + page));
                }
                else { _grab = at - from; Capture = true; }
                return;
            }
            base.OnMouseDown(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_grab >= 0)
            {
                var t = Thumb(_grabH);
                int room = _grabH ? ClientRectangle.Width - t.Width : ClientRectangle.Height - t.Height, whole = _grabH ? _whole.Width - ClientRectangle.Width : _whole.Height - ClientRectangle.Height;
                var v = room <= 0 ? 0 : (int)((long)((_grabH ? e.X : e.Y) - _grab) * whole / room);
                To(_grabH ? new Point(v, _at.Y) : new Point(_at.X, v));
                return;
            }
            base.OnMouseMove(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) { if (_grab >= 0) { _grab = -1; Capture = false; return; } base.OnMouseUp(e); }
    }

    public class Panel : ScrollableControl
    {
        protected override Size DefaultSize => new(200, 100);
        public Panel() { SetStyle(ControlStyles.Selectable, false); TabStop = false; }
        public virtual AutoSizeMode AutoSizeMode { get; set; } = AutoSizeMode.GrowOnly;
        public BorderStyle BorderStyle { get; set; }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (BorderStyle != BorderStyle.None) using (var p = new Pen(Color.FromArgb(200, 205, 215))) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        }
    }

    public class ContainerControl : ScrollableControl
    {
        private Control _active;
        public Control ActiveControl { get => FindForm() is { } f && f != this ? f.Focus_ : _active; set { _active = value; if (value != null && FindForm() is { } f) f.SetFocus(value); } }
        internal Control ActiveKept { get => _active; set => _active = value; }
        public bool Validate() => true;
    }
    public class UserControl : ContainerControl { protected override Size DefaultSize => new(150, 150); }

    public class FlowLayoutPanel : Panel
    {
        private FlowDirection _way;
        private bool _wrap = true;
        private readonly HashSet<Control> _breaks = new();
        public FlowDirection FlowDirection { get => _way; set { _way = value; PerformLayout(); Asked(); } }
        public bool WrapContents { get => _wrap; set { _wrap = value; PerformLayout(); Asked(); } }
        public void SetFlowBreak(Control c, bool on) { if (on) _breaks.Add(c); else _breaks.Remove(c); PerformLayout(); }

        internal override void Arrange() => Flow(DisplayRectangle, true, AutoSize && Dock == DockStyle.None ? MaximumSize.Width : 0);
        private Size Flow(Rectangle r, bool place, int most)
        {
            var down = _way is FlowDirection.TopDown or FlowDirection.BottomUp;
            var back = _way is FlowDirection.RightToLeft or FlowDirection.BottomUp;
            var room = down ? r.Height : r.Width;
            if (place && AutoSize && Dock == DockStyle.None) room = most > 0 && !down ? most - Padding.Horizontal : int.MaxValue;
            if (!place && room <= 0) room = int.MaxValue;
            int along = 0, across = 0, line = 0, longest = 0;
            var row = new List<(Control C, int At, Size S)>();
            void End()
            {
                if (place)
                    foreach (var (c, at, s) in row)
                    {
                        var m = c.Margin;
                        int a = back ? (down ? r.Height : r.Width) - at - (down ? s.Height + m.Vertical : s.Width + m.Horizontal) : at, x, y, w = s.Width, h = s.Height;
                        /* Across the row an anchor or dock decides, as in Windows. */
                        if (down)
                        {
                            bool l = (c.Anchor & AnchorStyles.Left) != 0, rr = (c.Anchor & AnchorStyles.Right) != 0;
                            if (c.Dock is DockStyle.Fill or DockStyle.Top or DockStyle.Bottom || l && rr) w = line - m.Horizontal;
                            x = r.X + across + m.Left + (l || w == line - m.Horizontal ? 0 : rr ? line - m.Horizontal - w : (line - m.Horizontal - w) / 2);
                            y = r.Y + a + m.Top;
                        }
                        else
                        {
                            bool t = (c.Anchor & AnchorStyles.Top) != 0, b = (c.Anchor & AnchorStyles.Bottom) != 0;
                            if (c.Dock is DockStyle.Fill or DockStyle.Left or DockStyle.Right || t && b) h = line - m.Vertical;
                            y = r.Y + across + m.Top + (t || h == line - m.Vertical ? 0 : b ? line - m.Vertical - h : (line - m.Vertical - h) / 2);
                            x = r.X + a + m.Left;
                        }
                        c.Place(x, y, w, h);
                    }
                row.Clear();
                longest = Math.Max(longest, along);
                across += line;
                along = line = 0;
            }
            foreach (var c in Controls)
            {
                if (!c.Shown_) continue;
                var s = c.AutoSize ? c.GetPreferredSize(new Size(c.MaximumSize.Width, 0)) : c.Size;
                int len = down ? s.Height + c.Margin.Vertical : s.Width + c.Margin.Horizontal, wide = down ? s.Width + c.Margin.Horizontal : s.Height + c.Margin.Vertical;
                if (_wrap && along > 0 && along + len > room) End();
                row.Add((c, along, s));
                along += len;
                line = Math.Max(line, wide);
                if (_breaks.Contains(c)) End();
            }
            End();
            return down ? new Size(across, longest) : new Size(longest, across);
        }
        public override Size GetPreferredSize(Size room)
        {
            var most = MaximumSize.Width > 0 ? MaximumSize.Width : room.Width;
            var s = Flow(new Rectangle(0, 0, most > 0 ? most - Padding.Horizontal : 0, 0), false, 0);
            s = new Size(s.Width + Padding.Horizontal, s.Height + Padding.Vertical);
            return new Size(Math.Max(s.Width, MinimumSize.Width), Math.Max(s.Height, MinimumSize.Height));
        }
    }

    public abstract class TableLayoutStyle { public SizeType SizeType { get; set; } internal float Amount; }
    public class ColumnStyle : TableLayoutStyle { public ColumnStyle() { } public ColumnStyle(SizeType t, float w = 0) { SizeType = t; Amount = w; } public float Width { get => Amount; set => Amount = value; } }
    public class RowStyle : TableLayoutStyle { public RowStyle() { } public RowStyle(SizeType t, float h = 0) { SizeType = t; Amount = h; } public float Height { get => Amount; set => Amount = value; } }
    public class TableLayoutStyleCollection<T>(TableLayoutPanel t) : IEnumerable<T> where T : TableLayoutStyle
    {
        internal readonly List<T> List = new();
        public int Add(T s) { List.Add(s); t.PerformLayout(); return List.Count - 1; }
        public void Clear() { List.Clear(); t.PerformLayout(); }
        public int Count => List.Count;
        public T this[int i] => List[i];
        public IEnumerator<T> GetEnumerator() => List.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => List.GetEnumerator();
    }
    public sealed class TableLayoutColumnStyleCollection(TableLayoutPanel t) : TableLayoutStyleCollection<ColumnStyle>(t);
    public sealed class TableLayoutRowStyleCollection(TableLayoutPanel t) : TableLayoutStyleCollection<RowStyle>(t);
    public class TableLayoutControlCollection(TableLayoutPanel t) : Control.ControlCollection(t)
    {
        public virtual void Add(Control c, int column, int row) { t.Set(c, column, row); Add(c); }
    }

    public class TableLayoutPanel : Panel
    {
        private readonly Dictionary<Control, (int C, int R)> _cell = new();
        private readonly Dictionary<Control, int> _colSpan = new(), _rowSpan = new();
        private int _cols, _rows;
        public TableLayoutPanel() { ColumnStyles = new(this); RowStyles = new(this); }
        public new TableLayoutControlCollection Controls => (TableLayoutControlCollection)base.Controls;
        protected override ControlCollection CreateControlsInstance() => new TableLayoutControlCollection(this);
        public TableLayoutColumnStyleCollection ColumnStyles { get; }
        public TableLayoutRowStyleCollection RowStyles { get; }
        public int ColumnCount { get => _cols; set { _cols = value; PerformLayout(); } }
        public int RowCount { get => _rows; set { _rows = value; PerformLayout(); } }
        private (int C, int R) CellOf(Control c) => _cell.TryGetValue(c, out var at) ? at : (-1, -1);
        internal void Set(Control c, int column, int row) => _cell[c] = (column, row);
        public void SetColumnSpan(Control c, int n) { _colSpan[c] = n; PerformLayout(); }
        public void SetRowSpan(Control c, int n) { _rowSpan[c] = n; PerformLayout(); }
        public void SetCellPosition(Control c, int column, int row) { Set(c, column, row); PerformLayout(); }
        public void SetRow(Control c, int row) => SetCellPosition(c, CellOf(c).C, row);
        public void SetColumn(Control c, int column) => SetCellPosition(c, column, CellOf(c).R);
        public int GetRow(Control c) => CellOf(c).R;

        private sealed record Spot(Control C, int Col, int Row, int Cols, int Rows);
        private List<Spot> Spots(out int cols, out int rows)
        {
            var list = new List<Spot>();
            var taken = new HashSet<(int, int)>();
            cols = Math.Max(1, _cols);
            rows = _rows;
            void Put(Control c, int col, int row)
            {
                int cs = Math.Max(1, _colSpan.GetValueOrDefault(c, 1)), rs = Math.Max(1, _rowSpan.GetValueOrDefault(c, 1));
                list.Add(new Spot(c, col, row, cs, rs));
                for (var x = 0; x < cs; x++) for (var y = 0; y < rs; y++) taken.Add((col + x, row + y));
            }
            foreach (var c in Controls) if (c.Shown_ && _cell.TryGetValue(c, out var at) && at is { C: >= 0, R: >= 0 }) { Put(c, at.C, at.R); cols = Math.Max(cols, at.C + 1); }
            int nc = 0, nr = 0;
            foreach (var c in Controls)
            {
                if (!c.Shown_ || _cell.TryGetValue(c, out var at) && at is { C: >= 0, R: >= 0 }) continue;
                var span = Math.Min(cols, Math.Max(1, _colSpan.GetValueOrDefault(c, 1)));
                while (nc + span > cols || Enumerable.Range(nc, span).Any(x => taken.Contains((x, nr)))) { if (++nc + span > cols) { nc = 0; nr++; } }
                Put(c, nc, nr);
                nc += span;
            }
            foreach (var s in list) rows = Math.Max(rows, s.Row + s.Rows);
            rows = Math.Max(1, rows);
            return list;
        }
        private static Size Wish(Control c, int room) => c.AutoSize || c is Label { AutoSize: true } ? c.GetPreferredSize(new Size(room, 0)) : c.Dock == DockStyle.Fill && c.HasChildren == false && !c.AutoSize && c is not (TextBox or ComboBox) ? new Size(Math.Min(c.Width, Math.Max(c.MinimumSize.Width, c.Width)), c.Height) : c.Size;

        private (int[] W, int[] H) Measure(List<Spot> spots, int cols, int rows, Size room, bool fill)
        {
            var w = new float[cols];
            var h = new float[rows];
            SizeType Ct(int i) => i < ColumnStyles.Count ? ColumnStyles[i].SizeType : SizeType.AutoSize;
            SizeType Rt(int i) => i < RowStyles.Count ? RowStyles[i].SizeType : SizeType.AutoSize;
            for (var i = 0; i < cols; i++) if (Ct(i) == SizeType.Absolute) w[i] = ColumnStyles[i].Width;
            foreach (var s in spots.Where(s => s.Cols == 1 && Ct(s.Col) != SizeType.Absolute))
                if (Ct(s.Col) == SizeType.AutoSize || !fill) w[s.Col] = Math.Max(w[s.Col], Wish(s.C, 0).Width + s.C.Margin.Horizontal);
            foreach (var s in spots.Where(s => s.Cols > 1))
            {
                /* Something across several columns widens the last one that may grow, unless a share of the rest takes it up. */
                var r = Enumerable.Range(s.Col, Math.Min(s.Cols, cols - s.Col)).ToList();
                if (r.Any(i => Ct(i) == SizeType.Percent) && fill) continue;
                var more = Wish(s.C, 0).Width + s.C.Margin.Horizontal - r.Sum(i => w[i]);
                var last = r.LastOrDefault(i => Ct(i) != SizeType.Absolute, -1);
                if (more > 0 && last >= 0 && !(s.C is Label && room.Width > 0)) w[last] += more;
            }
            Share(w, i => Ct(i), i => ColumnStyles[i].Width, room.Width, fill);
            for (var i = 0; i < rows; i++) if (Rt(i) == SizeType.Absolute) h[i] = RowStyles[i].Height;
            foreach (var s in spots.OrderBy(s => s.Rows))
            {
                var wide = (int)Enumerable.Range(s.Col, Math.Min(s.Cols, cols - s.Col)).Sum(i => w[i]) - s.C.Margin.Horizontal;
                var tall = Wish(s.C, wide).Height + s.C.Margin.Vertical;
                if (s.Rows == 1) { if (Rt(s.Row) == SizeType.AutoSize || Rt(s.Row) == SizeType.Percent && !fill) h[s.Row] = Math.Max(h[s.Row], tall); }
                else { var r = Enumerable.Range(s.Row, Math.Min(s.Rows, rows - s.Row)).ToList(); var more = tall - r.Sum(i => h[i]); var last = r.LastOrDefault(i => Rt(i) == SizeType.AutoSize, -1); if (more > 0 && last >= 0) h[last] += more; }
            }
            Share(h, i => Rt(i), i => RowStyles[i].Height, room.Height, fill);
            return (Whole(w), Whole(h));
        }
        private static void Share(float[] a, Func<int, SizeType> type, Func<int, float> amount, int room, bool fill)
        {
            var part = Enumerable.Range(0, a.Length).Where(i => type(i) == SizeType.Percent).ToList();
            if (part.Count > 0 && fill)
            {
                var rest = Math.Max(0, room - Enumerable.Range(0, a.Length).Where(i => type(i) != SizeType.Percent).Sum(i => a[i]));
                var sum = Math.Max(0.01f, part.Sum(amount));
                foreach (var i in part) a[i] = rest * amount(i) / sum;
            }
            /* Nobody asked for the rest: the last one gets it, as in Windows. */
            else if (fill && part.Count == 0 && a.Length > 0) { var left = room - a.Sum(); if (left > 0) a[^1] += left; }
        }
        private static int[] Whole(float[] a) { var o = new int[a.Length]; float at = 0; for (var i = 0; i < a.Length; i++) { var to = at + a[i]; o[i] = (int)Math.Round(to) - (int)Math.Round(at); at = to; } return o; }

        internal override void Arrange()
        {
            var r = DisplayRectangle;
            var spots = Spots(out var cols, out var rows);
            var (w, h) = Measure(spots, cols, rows, r.Size, true);
            foreach (var s in spots)
            {
                if (s.Col >= cols) continue;
                var cell = new Rectangle(r.X + w.Take(s.Col).Sum(), r.Y + h.Take(s.Row).Sum(), w.Skip(s.Col).Take(s.Cols).Sum(), h.Skip(s.Row).Take(s.Rows).Sum());
                var m = s.C.Margin;
                cell = new Rectangle(cell.X + m.Left, cell.Y + m.Top, Math.Max(0, cell.Width - m.Horizontal), Math.Max(0, cell.Height - m.Vertical));
                var want = Wish(s.C, cell.Width);
                var (d, a) = (s.C.Dock, s.C.Anchor);
                bool al = (a & AnchorStyles.Left) != 0, ar = (a & AnchorStyles.Right) != 0, at = (a & AnchorStyles.Top) != 0, ab = (a & AnchorStyles.Bottom) != 0;
                var fx = d is DockStyle.Fill or DockStyle.Top or DockStyle.Bottom || d == DockStyle.None && al && ar;
                var fy = d is DockStyle.Fill or DockStyle.Left or DockStyle.Right || d == DockStyle.None && at && ab;
                int cw = fx ? cell.Width : Math.Min(want.Width, cell.Width), ch = fy ? cell.Height : Math.Min(want.Height, Math.Max(cell.Height, 0));
                var x = fx || (d == DockStyle.None ? al : d == DockStyle.Left) ? cell.X : (d == DockStyle.None ? ar : d == DockStyle.Right) ? cell.Right - cw : cell.X + (cell.Width - cw) / 2;
                var y = fy || (d == DockStyle.None ? at : d == DockStyle.Top) ? cell.Y : (d == DockStyle.None ? ab : d == DockStyle.Bottom) ? cell.Bottom - ch : cell.Y + (cell.Height - ch) / 2;
                s.C.Place(x, y, cw, ch);
            }
        }
        public override Size GetPreferredSize(Size room)
        {
            var spots = Spots(out var cols, out var rows);
            var max = MaximumSize.Width > 0 ? MaximumSize.Width : room.Width;
            var (w, h) = Measure(spots, cols, rows, new Size(Math.Max(0, max - Padding.Horizontal), 0), max > 0 && Dock != DockStyle.None);
            var s = new Size(w.Sum() + Padding.Horizontal, h.Sum() + Padding.Vertical);
            return new Size(Math.Max(s.Width, MinimumSize.Width), Math.Max(s.Height, MinimumSize.Height));
        }
        protected override void OnControlRemoved(ControlEventArgs e) { _cell.Remove(e.Control); _colSpan.Remove(e.Control); _rowSpan.Remove(e.Control); base.OnControlRemoved(e); }
    }

    public sealed class SplitterPanel : Panel { public SplitterPanel() => Cursor = Cursors.Default; }
    public class SplitContainer : ContainerControl
    {
        private int _at = 50, _grab = -1;
        private Size _was;
        private Orientation _way = Orientation.Vertical;
        public SplitContainer() { SetStyle(ControlStyles.Selectable, false); Controls.Add(Panel1); Controls.Add(Panel2); }
        protected override Size DefaultSize => new(150, 100);
        public SplitterPanel Panel1 { get; } = new();
        public SplitterPanel Panel2 { get; } = new();
        /// <summary>Vertical: the line stands, the panels are side by side.</summary>
        public Orientation Orientation { get => _way; set { _way = value; PerformLayout(); } }
        public int SplitterDistance { get => _at; set { _at = value; _was = Size; PerformLayout(); } }
        public int SplitterWidth { get; set; } = 6;
        public int Panel1MinSize { get; set; } = 25;
        public int Panel2MinSize { get; set; } = 25;
        public FixedPanel FixedPanel { get; set; }
        public bool Panel1Collapsed { get => !Panel1.Shown_; set { Panel1.Visible = !value; PerformLayout(); } }
        public bool Panel2Collapsed { get => !Panel2.Shown_; set { Panel2.Visible = !value; PerformLayout(); } }
        public bool IsSplitterFixed { get; set; }
        public BorderStyle BorderStyle { get; set; }
        public event SplitterEventHandler SplitterMoved;
        internal override void Arrange()
        {
            var side = _way == Orientation.Vertical;
            int all = side ? Width : Height, was = side ? _was.Width : _was.Height;
            /* The window grows: both sides grow alike, unless one is held. */
            if (was > 0 && was != all && _grab < 0)
                _at = FixedPanel == FixedPanel.Panel1 ? _at : FixedPanel == FixedPanel.Panel2 ? _at + all - was : (int)Math.Round((double)_at * all / was);
            if (all > 0) _was = Size;
            var at = Math.Clamp(_at, Math.Min(Panel1MinSize, all), Math.Max(Math.Min(Panel1MinSize, all), all - SplitterWidth - Panel2MinSize));
            if (!Panel1.Shown_) { Panel2.Place(0, 0, Width, Height); return; }
            if (!Panel2.Shown_) { Panel1.Place(0, 0, Width, Height); return; }
            if (side) { Panel1.Place(0, 0, at, Height); Panel2.Place(at + SplitterWidth, 0, Math.Max(0, Width - at - SplitterWidth), Height); }
            else { Panel1.Place(0, 0, Width, at); Panel2.Place(0, at + SplitterWidth, Width, Math.Max(0, Height - at - SplitterWidth)); }
        }
        public override Cursor Cursor { get => IsSplitterFixed ? base.Cursor : _way == Orientation.Vertical ? Cursors.VSplit : Cursors.HSplit; set => base.Cursor = value; }
        protected override void OnMouseDown(MouseEventArgs e) { if (!IsSplitterFixed && e.Button == MouseButtons.Left) { _grab = (_way == Orientation.Vertical ? e.X : e.Y) - _at; Capture = true; } base.OnMouseDown(e); }
        protected override void OnMouseMove(MouseEventArgs e) { if (_grab >= 0) { _at = Math.Max(0, (_way == Orientation.Vertical ? e.X : e.Y) - _grab); PerformLayout(); Invalidate(); } base.OnMouseMove(e); }
        protected override void OnMouseUp(MouseEventArgs e) { if (_grab >= 0) { _grab = -1; Capture = false; SplitterMoved?.Invoke(this, new SplitterEventArgs()); } base.OnMouseUp(e); }
    }
}
