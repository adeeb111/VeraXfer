// Labels, buttons, boxes to tick, lists to choose from.
#nullable disable
using System.Collections;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace System.Windows.Forms
{
    internal static class Look
    {
        public static readonly Color Line = Color.FromArgb(203, 209, 222), Accent = Color.FromArgb(91, 91, 247), Ink = Color.FromArgb(15, 23, 42), Soft = Color.FromArgb(100, 116, 139), Hover = Color.FromArgb(243, 245, 250), Chosen = Color.FromArgb(232, 232, 255);
        public static GraphicsPath Round(RectangleF r, float d)
        {
            var p = new GraphicsPath();
            d = Math.Min(d * 2, Math.Min(r.Width, r.Height));
            if (d <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
        public static void Box(Graphics g, RectangleF r, float round, Color fill, Color line, float wide = 1)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var p = Round(r, round);
            if (fill.A > 0) using (var b = new SolidBrush(fill)) g.FillPath(b, p);
            if (line.A > 0) using (var n = new Pen(line, wide)) g.DrawPath(n, p);
        }
        public static void Down(Graphics g, Rectangle r, Color c)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var n = new Pen(c, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            float x = r.X + r.Width / 2f, y = r.Y + r.Height / 2f;
            g.DrawLines(n, [new PointF(x - 4, y - 2), new PointF(x, y + 2), new PointF(x + 4, y - 2)]);
        }
        public static TextFormatFlags Flags(ContentAlignment a)
        {
            var t = TextFormatFlags.Default;
            if (((int)a & 0x222) != 0) t |= TextFormatFlags.HorizontalCenter; else if (((int)a & 0x444) != 0) t |= TextFormatFlags.Right;
            if (((int)a & 0x70) != 0) t |= TextFormatFlags.VerticalCenter; else if (((int)a & 0x700) != 0) t |= TextFormatFlags.Bottom;
            return t;
        }
    }

    public class Label : Control
    {
        private ContentAlignment _align = ContentAlignment.TopLeft;
        public Label() { SetStyle(ControlStyles.Selectable, false); TabStop = false; }
        protected override Size DefaultSize => new(100, 23);
        protected override Padding DefaultMargin => new(3, 0, 3, 0);
        public ContentAlignment TextAlign { get => _align; set { _align = value; Invalidate(); } }
        public bool AutoEllipsis { get; set; }
        public bool UseMnemonic { get; set; } = true;
        public BorderStyle BorderStyle { get; set; }
        public FlatStyle FlatStyle { get; set; }
        private TextFormatFlags Flags => TextFormatFlags.WordBreak | (UseMnemonic ? 0 : TextFormatFlags.NoPrefix);
        public override Size GetPreferredSize(Size room)
        {
            var most = MaximumSize.Width > 0 ? MaximumSize.Width : room.Width;
            var s = TextRenderer.MeasureText(Text, Font, new Size(most > 0 ? Math.Max(1, most - Padding.Horizontal) : 0, 0), Flags);
            if (Text.Length == 0) s = new Size(0, Font.Height);
            s = new Size(s.Width + Padding.Horizontal, s.Height + Padding.Vertical);
            if (MaximumSize.Height > 0) s.Height = Math.Min(s.Height, MaximumSize.Height);
            return new Size(Math.Max(s.Width, MinimumSize.Width), Math.Max(s.Height, MinimumSize.Height));
        }
        public int PreferredWidth => GetPreferredSize(Size.Empty).Width;
        public int PreferredHeight => GetPreferredSize(Size.Empty).Height;
        protected override void OnResize(EventArgs e) { Invalidate(); base.OnResize(e); }
        protected internal virtual Color Ink => Enabled ? ForeColor : Color.FromArgb(160, 168, 182);
        protected internal virtual Font Face => Font;
        protected override void OnPaint(PaintEventArgs e)
        {
            var r = DisplayRectangle;
            var one = AutoEllipsis && r.Height < Font.Height * 2;
            TextRenderer.DrawText(e.Graphics, Text, Face, r, Ink, Look.Flags(_align) | (one ? TextFormatFlags.SingleLine : Flags) | (UseMnemonic ? 0 : TextFormatFlags.NoPrefix) | (AutoEllipsis ? TextFormatFlags.EndEllipsis : 0));
            base.OnPaint(e);
        }
    }

    public class LinkLabel : Label
    {
        private bool _over;
        public LinkLabel() { SetStyle(ControlStyles.Selectable, true); TabStop = true; Cursor = Cursors.Hand; }
        public Color LinkColor { get; set; } = Look.Accent;
        public Color ActiveLinkColor { get; set; } = Look.Accent;
        public Color VisitedLinkColor { get; set; } = Look.Accent;
        public LinkBehavior LinkBehavior { get; set; }
        internal override bool Takes => true;
        public event LinkLabelLinkClickedEventHandler LinkClicked;
        protected internal override Color Ink => Enabled ? LinkColor : Look.Soft;
        protected internal override Font Face => Font;
        protected override void OnMouseEnter(EventArgs e) { _over = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _over = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnClick(EventArgs e) { base.OnClick(e); LinkClicked?.Invoke(this, new LinkLabelLinkClickedEventArgs(MouseButtons.Left)); }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode is Keys.Enter or Keys.Space) { e.SuppressKeyPress = true; OnClick(e); } base.OnKeyDown(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (LinkBehavior == LinkBehavior.NeverUnderline || LinkBehavior == LinkBehavior.HoverUnderline && !_over && !(Focused && ShowFocusCues)) return;
            var s = TextRenderer.MeasureText(Text, Font, new Size(Width, 0), TextFormatFlags.WordBreak);
            using var p = new Pen(Ink);
            var y = DisplayRectangle.Y + (TextAlign is ContentAlignment.MiddleLeft ? (DisplayRectangle.Height + s.Height) / 2 : s.Height) - 2;
            e.Graphics.DrawLine(p, DisplayRectangle.X + 3, y, DisplayRectangle.X + s.Width - 5, y);
        }
    }

    public class FlatButtonAppearance { public int BorderSize { get; set; } = 1; public Color BorderColor { get; set; } public Color MouseOverBackColor { get; set; } public Color MouseDownBackColor { get; set; } }

    public abstract class ButtonBase : Control
    {
        protected internal bool Over_, Down_;
        private ContentAlignment _align = ContentAlignment.MiddleCenter;
        protected override Size DefaultSize => new(75, 23);
        public FlatStyle FlatStyle { get; set; } = FlatStyle.Standard;
        public FlatButtonAppearance FlatAppearance { get; } = new();
        public ContentAlignment TextAlign { get => _align; set { _align = value; Invalidate(); } }
        public bool UseVisualStyleBackColor { get; set; }
        public bool UseMnemonic { get; set; } = true;
        public bool AutoEllipsis { get; set; }
        public AutoSizeMode AutoSizeMode { get; set; }
        public Image Image { get; set; }
        internal override bool Takes => GetStyle(ControlStyles.Selectable);
        internal override bool TakesClick => Takes;
        protected ButtonBase() => SetStyle(ControlStyles.StandardDoubleClick, false);
        protected override void OnMouseEnter(EventArgs e) { Over_ = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { Over_ = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { Down_ = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { Down_ = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Down_ = false; Invalidate(); base.OnLostFocus(e); }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space && !e.Alt) { e.Handled = true; Down_ = true; Invalidate(); } base.OnKeyDown(e); }
        protected override void OnKeyUp(KeyEventArgs e) { if (e.KeyCode == Keys.Space && Down_) { Down_ = false; Invalidate(); OnClick(EventArgs.Empty); } base.OnKeyUp(e); }
        public void PerformClick() { if (Enabled && Visible) OnClick(EventArgs.Empty); }
        public void NotifyDefault(bool v) { }
        protected override void OnClick(EventArgs e) { if (e is MouseEventArgs { Button: not MouseButtons.Left }) return; base.OnClick(e); }
    }

    public class Button : ButtonBase, IButtonControl
    {
        public DialogResult DialogResult { get; set; }
        protected override void OnClick(EventArgs e)
        {
            if (e is MouseEventArgs { Button: not MouseButtons.Left }) return;
            var f = FindForm();
            if (DialogResult != DialogResult.None && f != null) f.DialogResult = DialogResult;
            base.OnClick(e);
        }
        public override Size GetPreferredSize(Size room)
        {
            var s = TextRenderer.MeasureText(Text, Font);
            s = new Size(s.Width + 18 + Padding.Horizontal, s.Height + 12 + Padding.Vertical);
            return AutoSizeMode == AutoSizeMode.GrowOnly && !AutoSize ? new Size(Math.Max(s.Width, Width), Math.Max(s.Height, Height)) : new Size(Math.Max(s.Width, MinimumSize.Width), Math.Max(s.Height, MinimumSize.Height));
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var flat = FlatStyle == FlatStyle.Flat;
            var fill = Down_ ? Color.FromArgb(228, 231, 240) : Over_ ? Look.Hover : flat ? BackColor : Color.White;
            Look.Box(e.Graphics, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), flat ? 3 : 7, Enabled ? fill : Color.FromArgb(243, 245, 250), flat && FlatAppearance.BorderSize == 0 ? Color.Empty : Focused && ShowFocusCues ? Look.Accent : flat && FlatAppearance.BorderColor.A > 0 ? FlatAppearance.BorderColor : Look.Line);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Enabled ? ForeColor : Color.FromArgb(160, 168, 182), Look.Flags(TextAlign) | (UseMnemonic ? 0 : TextFormatFlags.NoPrefix) | TextFormatFlags.EndEllipsis);
            base.OnPaint(e);
        }
    }

    public class CheckBox : ButtonBase
    {
        private CheckState _state;
        public CheckBox() => TextAlign = ContentAlignment.MiddleLeft;
        protected override Size DefaultSize => new(104, 24);
        public bool AutoCheck { get; set; } = true;
        public bool ThreeState { get; set; }
        public ContentAlignment CheckAlign { get; set; } = ContentAlignment.MiddleLeft;
        public bool Checked { get => _state != CheckState.Unchecked; set => CheckState = value ? CheckState.Checked : CheckState.Unchecked; }
        public CheckState CheckState { get => _state; set { if (_state == value) return; var was = Checked; _state = value; Invalidate(); if (was != Checked) CheckedChanged?.Invoke(this, EventArgs.Empty); CheckStateChanged?.Invoke(this, EventArgs.Empty); } }
        public event EventHandler CheckedChanged, CheckStateChanged;
        protected override void OnClick(EventArgs e) { if (e is MouseEventArgs { Button: not MouseButtons.Left }) return; if (AutoCheck) Checked = !Checked; base.OnClick(e); }
        internal const int Mark = 17;
        public override Size GetPreferredSize(Size room)
        {
            var most = MaximumSize.Width > 0 ? MaximumSize.Width : room.Width;
            var s = TextRenderer.MeasureText(Text, Font, new Size(most > 0 ? Math.Max(1, most - Mark - 4 - Padding.Horizontal) : 0, 0), TextFormatFlags.WordBreak | (UseMnemonic ? 0 : TextFormatFlags.NoPrefix));
            return new Size(Math.Max(MinimumSize.Width, s.Width + Mark + 4 + Padding.Horizontal), Math.Max(MinimumSize.Height, Math.Max(s.Height, Mark) + 2 + Padding.Vertical));
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var r = DisplayRectangle;
            var top = TextAlign is ContentAlignment.TopLeft;
            CheckBoxRenderer.Draw(e.Graphics, new Rectangle(r.X + 1, top ? r.Y + 2 : r.Y + (r.Height - 15) / 2, 15, 15), _state, Enabled, Over_ || Focused && ShowFocusCues, false);
            TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(r.X + Mark + 1, r.Y, Math.Max(0, r.Width - Mark - 1), r.Height), Enabled ? ForeColor : Color.FromArgb(160, 168, 182), (top ? 0 : TextFormatFlags.VerticalCenter) | TextFormatFlags.WordBreak | TextFormatFlags.NoClipping | (UseMnemonic ? 0 : TextFormatFlags.NoPrefix));
            base.OnPaint(e);
        }
    }

    public class RadioButton : ButtonBase
    {
        private bool _on;
        public RadioButton() => TextAlign = ContentAlignment.MiddleLeft;
        protected override Size DefaultSize => new(104, 24);
        public bool AutoCheck { get; set; } = true;
        public bool Checked
        {
            get => _on;
            set
            {
                if (_on == value) return;
                _on = value;
                if (value && AutoCheck && Parent != null) foreach (var c in Parent.Controls) if (c is RadioButton { AutoCheck: true } r && r != this) r.Checked = false;
                Invalidate();
                CheckedChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler CheckedChanged;
        protected override void OnClick(EventArgs e) { if (e is MouseEventArgs { Button: not MouseButtons.Left }) return; if (AutoCheck) Checked = true; base.OnClick(e); }
        protected override bool IsInputKey(Keys k) => (k & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Left or Keys.Right;
        protected override void OnKeyDown(KeyEventArgs e)
        {
            var step = e.KeyCode is Keys.Down or Keys.Right ? 1 : e.KeyCode is Keys.Up or Keys.Left ? -1 : 0;
            if (step != 0 && Parent != null)
            {
                var all = Parent.Controls.List.OfType<RadioButton>().Where(r => r.Enabled && r.Shown_).OrderBy(r => r.TabIndex).ToList();
                var n = all[(all.IndexOf(this) + step + all.Count) % all.Count];
                n.Focus();
                n.Checked = true;
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }
        public override Size GetPreferredSize(Size room)
        {
            var most = MaximumSize.Width > 0 ? MaximumSize.Width : room.Width;
            var s = TextRenderer.MeasureText(Text, Font, new Size(most > 0 ? Math.Max(1, most - CheckBox.Mark - 4) : 0, 0), TextFormatFlags.WordBreak);
            return new Size(Math.Max(MinimumSize.Width, s.Width + CheckBox.Mark + 4 + Padding.Horizontal), Math.Max(MinimumSize.Height, Math.Max(s.Height, CheckBox.Mark) + 2 + Padding.Vertical));
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var r = DisplayRectangle;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var o = new RectangleF(r.X + 1.5f, r.Y + (r.Height - 15) / 2 + 0.5f, 14, 14);
            var c = !Enabled ? Look.Line : _on || Over_ || Focused && ShowFocusCues ? Look.Accent : Look.Soft;
            using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, o);
            using (var p = new Pen(c, _on ? 1.5f : 1f)) g.DrawEllipse(p, o);
            if (_on) using (var b = new SolidBrush(c)) g.FillEllipse(b, RectangleF.Inflate(o, -3.5f, -3.5f));
            TextRenderer.DrawText(g, Text, Font, new Rectangle(r.X + CheckBox.Mark + 1, r.Y, Math.Max(0, r.Width - CheckBox.Mark - 1), r.Height), Enabled ? ForeColor : Color.FromArgb(160, 168, 182), TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoClipping | (UseMnemonic ? 0 : TextFormatFlags.NoPrefix));
            base.OnPaint(e);
        }
    }

    public static class CheckBoxRenderer
    {
        public static Size GetGlyphSize(Graphics g, VisualStyles.CheckBoxState s) => new(15, 15);
        public static void DrawCheckBox(Graphics g, Point p, VisualStyles.CheckBoxState s) => Draw(g, new Rectangle(p, new Size(15, 15)), (int)s is >= 5 and <= 8 ? CheckState.Checked : (int)s >= 9 ? CheckState.Indeterminate : CheckState.Unchecked, (int)s % 4 != 0, (int)s % 4 == 2, false);
        internal static void Draw(Graphics g, Rectangle r, CheckState s, bool on, bool hot, bool _)
        {
            var c = !on ? Look.Line : s != CheckState.Unchecked || hot ? Look.Accent : Look.Soft;
            var st = g.Save();
            Look.Box(g, new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), 4, s != CheckState.Unchecked ? c : Color.White, c);
            using var p = new Pen(Color.White, 2) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            if (s == CheckState.Checked) g.DrawLines(p, [new PointF(r.X + 3.7f, r.Y + 7.6f), new PointF(r.X + 6.4f, r.Y + 10.3f), new PointF(r.X + 11.2f, r.Y + 4.9f)]);
            else if (s == CheckState.Indeterminate) g.DrawLine(p, r.X + 4f, r.Y + 7.5f, r.X + 11f, r.Y + 7.5f);
            g.Restore(st);
        }
    }

    // ---- lists ----
    public class ListObjects(Action<string, int> changed) : IList
    {
        internal readonly List<object> List = new();
        public int Count => List.Count;
        public object this[int i] { get => List[i]; set { List[i] = value; changed("set", i); } }
        public int Add(object o) { List.Add(o); changed("add", List.Count - 1); return List.Count - 1; }
        public void AddRange(params object[] o) { foreach (var x in o) List.Add(x); changed("add", List.Count - 1); }
        public void Insert(int i, object o) { List.Insert(i, o); changed("insert", i); }
        public void Remove(object o) { var i = List.IndexOf(o); if (i >= 0) RemoveAt(i); }
        public void RemoveAt(int i) { List.RemoveAt(i); changed("remove", i); }
        public void Clear() { List.Clear(); changed("clear", -1); }
        public bool Contains(object o) => List.Contains(o);
        public int IndexOf(object o) => List.IndexOf(o);
        public IEnumerator GetEnumerator() => List.ToList().GetEnumerator();
        public void CopyTo(Array a, int i) => ((ICollection)List).CopyTo(a, i);
        bool IList.IsFixedSize => false;
        bool IList.IsReadOnly => false;
        bool ICollection.IsSynchronized => false;
        object ICollection.SyncRoot => List;
    }

    public abstract class ListControl : Control
    {
        public abstract int SelectedIndex { get; set; }
        public string DisplayMember { get; set; } = "";
        public string ValueMember { get; set; } = "";
        public bool FormattingEnabled { get; set; }
        public string GetItemText(object o) => o == null ? "" : DisplayMember.Length > 0 ? o.GetType().GetProperty(DisplayMember)?.GetValue(o)?.ToString() ?? "" : o.ToString() ?? "";
        internal override bool Takes => true;
    }

    /// <summary>What every scrolling list shares: rows, the bar at the side, and keeping a row in view.</summary>
    internal sealed class Rows(Control owner, Func<int> whole, Func<int> room, Action moved)
    {
        public int At;
        private int _grab = -1;
        public const int Bar = 11;
        public bool Needed => whole() > room();
        public void To(int y) { y = Math.Clamp(y, 0, Math.Max(0, whole() - room())); if (y == At) return; At = y; moved(); }
        public void Fix() => At = Math.Clamp(At, 0, Math.Max(0, whole() - room()));
        private Rectangle Track(Rectangle r) => new(r.Right - Bar, r.Y, Bar, r.Height);
        private Rectangle Thumb(Rectangle r)
        {
            var t = Track(r);
            var len = Math.Clamp((int)((long)t.Height * room() / Math.Max(1, whole())), 22, Math.Max(22, t.Height));
            return new Rectangle(t.X + 2, t.Y + (whole() <= room() ? 0 : (int)((long)(t.Height - len) * At / (whole() - room()))), Bar - 4, len);
        }
        public void Paint(Graphics g, Rectangle r)
        {
            if (!Needed) return;
            var t = Thumb(r);
            var s = g.Save();
            Look.Box(g, new RectangleF(t.X, t.Y + 2, t.Width, t.Height - 4), 4, Color.FromArgb(_grab >= 0 ? 170 : 110, 100, 116, 139), Color.Empty);
            g.Restore(s);
        }
        public bool Down(MouseEventArgs e, Rectangle r)
        {
            if (!Needed || !Track(r).Contains(e.Location)) return false;
            var t = Thumb(r);
            if (e.Y < t.Y) To(At - room() * 9 / 10); else if (e.Y > t.Bottom) To(At + room() * 9 / 10); else { _grab = e.Y - t.Y; owner.Capture = true; }
            return true;
        }
        public bool Move(MouseEventArgs e, Rectangle r)
        {
            if (_grab < 0) return false;
            var free = r.Height - Thumb(r).Height;
            To(free <= 0 ? 0 : (int)((long)(e.Y - _grab - r.Y) * (whole() - room()) / free));
            return true;
        }
        public bool Up() { if (_grab < 0) return false; _grab = -1; owner.Capture = false; owner.Invalidate(); return true; }
        public bool Wheel(MouseEventArgs e, int step) { if (!Needed) return false; var was = At; To(At - e.Delta * step / 120); return was != At; }
    }

    public class ListBox : ListControl
    {
        private readonly SortedSet<int> _chosen = new();
        private int _focus = -1, _from = -1, _row, _held;
        private readonly Rows _rows;
        private bool _drag;
        public class ObjectCollection : ListObjects { internal ObjectCollection(Action<string, int> c) : base(c) { } }
        public ListBox()
        {
            Items = new ObjectCollection(Changed);
            _rows = new Rows(this, () => Items.Count * ItemHeight, () => Inner.Height, Invalidate);
            BackColor = Color.White;
        }
        protected override Size DefaultSize => new(120, 96);
        public ObjectCollection Items { get; }
        public BorderStyle BorderStyle { get; set; } = BorderStyle.Fixed3D;
        public DrawMode DrawMode { get; set; }
        public bool IntegralHeight { get; set; }
        public bool HorizontalScrollbar { get; set; }
        public SelectionMode SelectionMode { get; set; } = SelectionMode.One;
        public int ItemHeight
        {
            get
            {
                if (DrawMode == DrawMode.OwnerDrawVariable && MeasureItem != null && Items.Count > 0) { var m = new MeasureItemEventArgs(null, 0, Font.Height); MeasureItem(this, m); return Math.Max(1, m.ItemHeight); }
                return _row > 0 && DrawMode != DrawMode.Normal ? _row : Font.Height + 3;
            }
            set => _row = value;
        }
        private Rectangle Inner { get { var b = BorderStyle == BorderStyle.None ? 0 : 1; return new Rectangle(b, b, Math.Max(0, Width - 2 * b), Math.Max(0, Height - 2 * b)); } }
        public int TopIndex { get => ItemHeight == 0 ? 0 : _rows.At / ItemHeight; set => _rows.To(value * ItemHeight); }
        public override int SelectedIndex
        {
            get => _chosen.Count > 0 ? _chosen.Min : -1;
            set { if (value >= Items.Count || value < -1) throw new ArgumentOutOfRangeException(nameof(value)); if (_chosen.Count <= 1 && SelectedIndex == value) return; _chosen.Clear(); if (value >= 0) { _chosen.Add(value); _focus = _from = value; Show(value); } Told(); }
        }
        public object SelectedItem { get => SelectedIndex >= 0 ? Items[SelectedIndex] : null; set => SelectedIndex = value == null ? -1 : Items.IndexOf(value); }
        public List<object> SelectedItems => _chosen.Select(i => Items[i]).ToList();
        public List<int> SelectedIndices => _chosen.ToList();
        public bool GetSelected(int i) => _chosen.Contains(i);
        public void SetSelected(int i, bool on) { if (on ? _chosen.Add(i) : _chosen.Remove(i)) Told(); }
        public void ClearSelected() { if (_chosen.Count == 0) return; _chosen.Clear(); Told(); }
        public void BeginUpdate() => _held++;
        public void EndUpdate() { if (_held > 0) _held--; _rows.Fix(); Invalidate(); }
        public int IndexFromPoint(Point p) { var i = (p.Y - Inner.Y + _rows.At) / ItemHeight; return Inner.Contains(p) && i >= 0 && i < Items.Count ? i : -1; }
        public int IndexFromPoint(int x, int y) => IndexFromPoint(new Point(x, y));
        public Rectangle GetItemRectangle(int i) => new(Inner.X, Inner.Y + i * ItemHeight - _rows.At, Inner.Width - (_rows.Needed ? Rows.Bar : 0), ItemHeight);
        private void Show(int i) { var h = ItemHeight; if (i * h < _rows.At) _rows.To(i * h); else if ((i + 1) * h > _rows.At + Inner.Height) _rows.To((i + 1) * h - Inner.Height); }
        private void Told() { Invalidate(); OnSelectedIndexChanged(EventArgs.Empty); }
        internal virtual void Changed(string what, int i)
        {
            if (what == "clear") { var had = _chosen.Count > 0; _chosen.Clear(); _focus = _from = -1; if (had) OnSelectedIndexChanged(EventArgs.Empty); }
            else if (what is "insert" or "remove")
            {
                var had = _chosen.Contains(i);
                var now = _chosen.Where(x => what == "insert" || x != i).Select(x => what == "insert" ? x >= i ? x + 1 : x : x > i ? x - 1 : x).ToList();
                _chosen.Clear();
                _chosen.UnionWith(now);
                _focus = Math.Min(_focus, Items.Count - 1);
                if (what == "remove" && had) OnSelectedIndexChanged(EventArgs.Empty);
            }
            if (_held > 0) return;
            _rows?.Fix();
            Invalidate();
        }
        public event EventHandler SelectedIndexChanged;
        public event DrawItemEventHandler DrawItem;
        public event MeasureItemEventHandler MeasureItem;
        protected virtual void OnSelectedIndexChanged(EventArgs e) => SelectedIndexChanged?.Invoke(this, e);
        protected virtual void OnDrawItem(DrawItemEventArgs e) => DrawItem?.Invoke(this, e);
        protected virtual void OnMeasureItem(MeasureItemEventArgs e) => MeasureItem?.Invoke(this, e);
        internal virtual void Row(Graphics g, Rectangle r, int i, bool on)
        {
            if (on) using (var b = new SolidBrush(Look.Chosen)) g.FillRectangle(b, r);
            TextRenderer.DrawText(g, GetItemText(Items[i]), Font, r, Enabled ? ForeColor : Look.Soft, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }
        protected override void OnResize(EventArgs e) { base.OnResize(e); _rows?.Fix(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var h = ItemHeight;
            for (var i = _rows.At / h; i < Items.Count && i * h - _rows.At < Inner.Height; i++)
            {
                var r = GetItemRectangle(i);
                var on = _chosen.Contains(i);
                if (DrawMode == DrawMode.Normal) { Row(g, r, i, on); continue; }
                var s = g.Save();
                g.IntersectClip(r);
                OnDrawItem(new DrawItemEventArgs(g, Font, r, i, (on ? DrawItemState.Selected : 0) | (i == _focus && Focused ? DrawItemState.Focus : 0)));
                g.Restore(s);
            }
            _rows.Paint(g, Inner);
            if (BorderStyle != BorderStyle.None) using (var p = new Pen(Look.Line)) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
            base.OnPaint(e);
        }
        private void Choose(int i, bool ctrl, bool shift)
        {
            if (i < 0 || i >= Items.Count || SelectionMode == SelectionMode.None) return;
            var was = _chosen.ToList();
            if (SelectionMode == SelectionMode.One) { _chosen.Clear(); _chosen.Add(i); }
            else if (SelectionMode == SelectionMode.MultiSimple || ctrl && !shift) { if (!_chosen.Remove(i)) _chosen.Add(i); _from = i; }
            else if (shift && _from >= 0) { _chosen.Clear(); for (var x = Math.Min(_from, i); x <= Math.Max(_from, i); x++) _chosen.Add(x); }
            else { _chosen.Clear(); _chosen.Add(i); _from = i; }
            _focus = i;
            Show(i);
            if (!was.SequenceEqual(_chosen)) Told(); else Invalidate();
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            if (_rows.Down(e, Inner)) return;
            var i = IndexFromPoint(e.Location);
            if (e.Button == MouseButtons.Left) { Choose(i, (ModifierKeys & Keys.Control) != 0, (ModifierKeys & Keys.Shift) != 0); _drag = SelectionMode is SelectionMode.One or SelectionMode.MultiExtended; Picked(e, i); }
            base.OnMouseDown(e);
        }
        internal virtual void Picked(MouseEventArgs e, int i) { }
        protected override void OnMouseMove(MouseEventArgs e) { if (_rows.Move(e, Inner)) return; if (_drag && e.Button == MouseButtons.Left && IndexFromPoint(e.Location) is var i and >= 0 && i != _focus) Choose(i, false, SelectionMode == SelectionMode.MultiExtended); base.OnMouseMove(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _drag = false; if (_rows.Up()) return; base.OnMouseUp(e); }
        protected override void OnMouseWheel(MouseEventArgs e) { if (!_rows.Wheel(e, 3 * ItemHeight)) base.OnMouseWheel(e); }
        protected override bool IsInputKey(Keys k) => (k & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.PageDown or Keys.PageUp or Keys.Home or Keys.End;
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Handled) return;
            var page = Math.Max(1, Inner.Height / ItemHeight - 1);
            var to = e.KeyCode switch { Keys.Up => _focus - 1, Keys.Down => _focus + 1, Keys.PageUp => _focus - page, Keys.PageDown => _focus + page, Keys.Home => 0, Keys.End => Items.Count - 1, _ => int.MinValue };
            if (to != int.MinValue && Items.Count > 0) { Choose(Math.Clamp(to, 0, Items.Count - 1), false, e.Shift); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.A && SelectionMode == SelectionMode.MultiExtended) { for (var i = 0; i < Items.Count; i++) _chosen.Add(i); Told(); e.Handled = true; }
        }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    }

    public class CheckedListBox : ListBox
    {
        private readonly HashSet<int> _ticked = new();
        public new class ObjectCollection(CheckedListBox b) { public int Add(object o, bool on = false) { var i = ((ListBox)b).Items.Add(o); if (on) b._ticked.Add(i); return i; } public void Clear() => ((ListBox)b).Items.Clear(); public int Count => ((ListBox)b).Items.Count; public object this[int i] => ((ListBox)b).Items[i]; public IEnumerator GetEnumerator() => ((ListBox)b).Items.GetEnumerator(); }
        public class CheckedItemCollection(CheckedListBox b) : IEnumerable { public int Count => b._ticked.Count; public object this[int i] => ((ListBox)b).Items[b._ticked.Order().ElementAt(i)]; public IEnumerator GetEnumerator() => b._ticked.Order().Select(i => ((ListBox)b).Items[i]).ToList().GetEnumerator(); }
        public CheckedListBox() { Items = new ObjectCollection(this); CheckedItems = new CheckedItemCollection(this); }
        public new ObjectCollection Items { get; }
        public CheckedItemCollection CheckedItems { get; }
        public List<int> CheckedIndices => _ticked.Order().ToList();
        public bool CheckOnClick { get; set; }
        public event ItemCheckEventHandler ItemCheck;
        public bool GetItemChecked(int i) => _ticked.Contains(i);
        public void SetItemChecked(int i, bool on)
        {
            var e = new ItemCheckEventArgs(i, on ? CheckState.Checked : CheckState.Unchecked, _ticked.Contains(i) ? CheckState.Checked : CheckState.Unchecked);
            if (e.NewValue == e.CurrentValue) return;
            ItemCheck?.Invoke(this, e);
            if (e.NewValue == CheckState.Checked) _ticked.Add(i); else _ticked.Remove(i);
            Invalidate();
        }
        internal override void Changed(string what, int i) { if (what == "clear") _ticked?.Clear(); else if (what == "remove") { var n = _ticked.Where(x => x != i).Select(x => x > i ? x - 1 : x).ToList(); _ticked.Clear(); _ticked.UnionWith(n); } base.Changed(what, i); }
        internal override void Row(Graphics g, Rectangle r, int i, bool on)
        {
            if (on && Focused) using (var b = new SolidBrush(Look.Hover)) g.FillRectangle(b, r);
            CheckBoxRenderer.Draw(g, new Rectangle(r.X + 3, r.Y + (r.Height - 15) / 2, 15, 15), _ticked.Contains(i) ? CheckState.Checked : CheckState.Unchecked, Enabled, false, false);
            TextRenderer.DrawText(g, GetItemText(((ListBox)this).Items[i]), Font, new Rectangle(r.X + 20, r.Y, r.Width - 20, r.Height), Enabled ? ForeColor : Look.Soft, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }
        private int _last = -1;
        internal override void Picked(MouseEventArgs e, int i) { if (i >= 0 && (CheckOnClick || e.X < 21 || _last == i)) SetItemChecked(i, !GetItemChecked(i)); _last = i; }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space && SelectedIndex >= 0) { SetItemChecked(SelectedIndex, !GetItemChecked(SelectedIndex)); e.SuppressKeyPress = true; } base.OnKeyDown(e); }
    }

    public class ComboBox : ListControl
    {
        private int _at = -1;
        private bool _over;
        private readonly TextBox _edit = new() { BorderStyle = BorderStyle.None, Visible = false };
        private ComboBoxStyle _style = ComboBoxStyle.DropDown;
        private PopupList _open;
        public class ObjectCollection : ListObjects { internal ObjectCollection(Action<string, int> c) : base(c) { } }
        public ComboBox()
        {
            Items = new ObjectCollection((what, i) => { if (what == "clear") { _at = -1; } else if (what == "remove" && _at >= Items!.Count) _at = -1; else if (what == "insert" && i <= _at) _at++; Invalidate(); });
            BackColor = Color.White;
            Controls.Add(_edit);
            _edit.Visible = true;
            _edit.TextChanged += (_, _) => { OnTextChanged(EventArgs.Empty); if (_at >= 0 && GetItemText(Items[_at]) != _edit.Text) _at = -1; };
            _edit.KeyDown += (_, e) => { OnKeyDown(e); };
        }
        protected override Size DefaultSize => new(121, 25);
        public ObjectCollection Items { get; }
        public ComboBoxStyle DropDownStyle { get => _style; set { _style = value; _edit.Visible = value != ComboBoxStyle.DropDownList; PerformLayout(); Invalidate(); } }
        public FlatStyle FlatStyle { get; set; }
        public int MaxDropDownItems { get; set; } = 12;
        public int DropDownWidth { get; set; }
        public int DropDownHeight { get; set; }
        public int MaxLength { get => _edit.MaxLength; set => _edit.MaxLength = value; }
        public bool DroppedDown { get => _open != null; set { if (value) Drop(); else _open?.Close(); } }
        private bool Edits => _style != ComboBoxStyle.DropDownList;
        public override string Text { get => Edits ? _edit.Text : _at >= 0 ? GetItemText(Items[_at]) : ""; set { if (Edits) _edit.Text = value; var i = Items.List.FindIndex(o => GetItemText(o) == value); if (i >= 0) SelectedIndex = i; } }
        public override int SelectedIndex
        {
            get => _at;
            set
            {
                if (value < -1 || value >= Items.Count) throw new ArgumentOutOfRangeException(nameof(value));
                if (_at == value) return;
                _at = value;
                if (Edits) { _edit.Text = value >= 0 ? GetItemText(Items[value]) : ""; _at = value; } else OnTextChanged(EventArgs.Empty);
                Invalidate();
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
                SelectedValueChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public object SelectedItem { get => _at >= 0 && _at < Items.Count ? Items[_at] : null; set { var i = value == null ? -1 : Items.IndexOf(value); if (i >= 0 || value == null) SelectedIndex = i; } }
        public event EventHandler SelectedIndexChanged, SelectedValueChanged, SelectionChangeCommitted, DropDown, DropDownClosed;
        public void Select(int from, int n) => _edit.Select(from, n);
        public void SelectAll() => _edit.SelectAll();
        internal override bool Takes => !Edits;
        public override bool Focused => base.Focused || _edit.Focused;
        protected override void SetBoundsCore(int x, int y, int w, int h, BoundsSpecified s) => base.SetBoundsCore(x, y, w, Dock is DockStyle.Fill or DockStyle.Left or DockStyle.Right ? h : Math.Max(h, Font.Height + 8), s);
        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); if (Height < Font.Height + 8) Height = Font.Height + 8; }
        public override Size GetPreferredSize(Size room) => new(Width, Font.Height + 8);
        internal override void Arrange() { var h = _edit.PreferredHeight; _edit.Place(6, Math.Max(1, (Height - h) / 2), Math.Max(1, Width - 28), h); }
        protected override void OnMouseEnter(EventArgs e) { _over = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _over = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { if (Edits) _edit.Focus(); Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnPaintBackground(PaintEventArgs e) { if (FlatStyle == FlatStyle.Flat) base.OnPaintBackground(e); else e.Graphics.Clear(Parent?.BackColor ?? BackColor); }
        protected override void OnPaint(PaintEventArgs e)
        {
            /* The small flat one in Explorer's address bar stands in a frame already. */
            var flat = FlatStyle == FlatStyle.Flat && Width < 90;
            if (!flat)
                Look.Box(e.Graphics, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 7, Enabled ? BackColor.A == 255 ? BackColor : Color.White : Color.FromArgb(243, 245, 250), Focused || _open != null ? Look.Accent : _over ? Look.Soft : Look.Line);
            if (!Edits) TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(flat ? 0 : 4, 0, Width - (flat ? 16 : 26), Height), Enabled ? ForeColor : Look.Soft, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            Look.Down(e.Graphics, new Rectangle(Width - (flat ? 17 : 22), 0, flat ? 16 : 18, Height), Enabled ? Look.Soft : Look.Line);
            base.OnPaint(e);
        }
        private void Drop()
        {
            if (_open != null || FindForm() is not { } f) return;
            DropDown?.Invoke(this, EventArgs.Empty);
            if (Items.Count == 0) return;
            _open = new PopupList(Items.List.Select(GetItemText).ToList(), _at, Font, Math.Max(Width, DropDownWidth), MaxDropDownItems, i => { SelectedIndex = i; SelectionChangeCommitted?.Invoke(this, EventArgs.Empty); });
            _open.Gone = () => { _open = null; Invalidate(); DropDownClosed?.Invoke(this, EventArgs.Empty); };
            f.Popup(_open, this, new Point(0, Height + 2), Height + 4);
            Invalidate();
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { if (!Edits) Focus(); else if (e.X < Width - 24) _edit.Focus(); if (_open != null) _open.Close(); else if (!Edits || e.X >= Width - 24) Drop(); }
            base.OnMouseDown(e);
        }
        protected override void OnMouseWheel(MouseEventArgs e) => base.OnMouseWheel(e);
        protected override bool IsInputKey(Keys k) => (k & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Home or Keys.End || _open != null && (k & Keys.KeyCode) is Keys.Enter or Keys.Escape;
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Handled) return;
            if (_open != null && _open.Key(e.KeyCode)) { e.SuppressKeyPress = true; return; }
            if (e.KeyCode is Keys.F4 or Keys.Down && e.Alt || !Edits && e.KeyCode == Keys.Space) { Drop(); e.SuppressKeyPress = true; return; }
            var to = e.KeyCode switch { Keys.Up => _at - 1, Keys.Down => _at + 1, Keys.Home when !Edits => 0, Keys.End when !Edits => Items.Count - 1, _ => int.MinValue };
            if (to != int.MinValue && Items.Count > 0) { SelectedIndex = Math.Clamp(to, 0, Items.Count - 1); e.Handled = true; }
        }
        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (Edits || char.IsControl(e.KeyChar)) return;
            for (var i = 1; i <= Items.Count; i++) { var x = (_at + i) % Items.Count; if (GetItemText(Items[x]).StartsWith(e.KeyChar.ToString(), StringComparison.CurrentCultureIgnoreCase)) { SelectedIndex = x; break; } }
        }
    }

    // ---- scroll bars that stand alone ----
    public abstract class ScrollBar : Control
    {
        private int _value, _max = 100, _large = 10, _grab = -1;
        protected ScrollBar() { SetStyle(ControlStyles.Selectable, false); TabStop = false; }
        internal abstract bool Flat { get; }
        public int Minimum { get; set; }
        public int Maximum { get => _max; set { if (_max == value) return; _max = value; Value = Math.Min(_value, Most); Invalidate(); } }
        public int LargeChange { get => Math.Min(_large, Math.Max(1, _max - Minimum + 1)); set { _large = value; Invalidate(); } }
        public int SmallChange { get; set; } = 1;
        private int Most => Math.Max(Minimum, _max);
        public int Value { get => _value; set { value = Math.Clamp(value, Minimum, Most); if (_value == value) return; _value = value; Invalidate(); ValueChanged?.Invoke(this, EventArgs.Empty); } }
        public event EventHandler ValueChanged;
        public event ScrollEventHandler Scroll;
        private void User(int v) { v = Math.Clamp(v, Minimum, Math.Max(Minimum, _max - LargeChange + 1)); if (v == _value) return; Value = v; Scroll?.Invoke(this, new ScrollEventArgs(ScrollEventType.ThumbTrack, v)); }
        private int Long => Flat ? Width : Height;
        private (int At, int Len) Thumb { get { long whole = Math.Max(1, _max - Minimum + 1); var len = Math.Clamp((int)(Long * (long)LargeChange / whole), 22, Math.Max(22, Long)); var span = Math.Max(1, _max - LargeChange + 1 - Minimum); return ((int)((long)(Long - len) * (_value - Minimum) / span), len); } }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (_max - Minimum + 1 > LargeChange)
            {
                var (at, len) = Thumb;
                var r = Flat ? new RectangleF(at + 2, 2, len - 4, Height - 4) : new RectangleF(2, at + 2, Width - 4, len - 4);
                Look.Box(e.Graphics, r, 4, Color.FromArgb(_grab >= 0 ? 170 : 110, 100, 116, 139), Color.Empty);
            }
            base.OnPaint(e);
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            var (at, len) = Thumb;
            var p = Flat ? e.X : e.Y;
            if (p < at) User(_value - LargeChange); else if (p > at + len) User(_value + LargeChange); else { _grab = p - at; Capture = true; Invalidate(); }
            base.OnMouseDown(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_grab >= 0) { var free = Long - Thumb.Len; User(free <= 0 ? Minimum : Minimum + (int)((long)((Flat ? e.X : e.Y) - _grab) * (_max - LargeChange + 1 - Minimum) / free)); }
            base.OnMouseMove(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) { _grab = -1; Capture = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnMouseWheel(MouseEventArgs e) => User(_value - Math.Sign(e.Delta) * SmallChange * 3);
    }
    public class VScrollBar : ScrollBar { internal override bool Flat => false; protected override Size DefaultSize => new(14, 80); }
    public class HScrollBar : ScrollBar { internal override bool Flat => true; protected override Size DefaultSize => new(80, 14); }

    public class ProgressBar : Control
    {
        private int _value;
        public int Minimum { get; set; }
        public int Maximum { get; set; } = 100;
        public int Value { get => _value; set { _value = value; Invalidate(); } }
        protected override Size DefaultSize => new(100, 23);
        protected override void OnPaint(PaintEventArgs e)
        {
            Look.Box(e.Graphics, new RectangleF(0, 0, Width, Height), 4, Color.FromArgb(232, 235, 244), Color.Empty);
            if (Maximum > Minimum && _value > Minimum) Look.Box(e.Graphics, new RectangleF(0, 0, Width * (float)(_value - Minimum) / (Maximum - Minimum), Height), 4, Look.Accent, Color.Empty);
        }
    }

    public class ImageList : IDisposable { public ImageList() { } public ImageList(IContainer c) { } public Size ImageSize { get; set; } = new(16, 16); public void Dispose() { } }

    // ---- the big list with columns ----
    public class ColumnHeader
    {
        internal ListView Of;
        private int _width = 60;
        private string _text = "";
        private HorizontalAlignment _align;
        public string Name { get; set; } = "";
        public object Tag { get; set; }
        public string Text { get => _text; set { _text = value ?? ""; Of?.Invalidate(); } }
        /// <summary>-1 and -2 ask for as much as the content or the heading needs.</summary>
        public int Width { get => _width; set { _width = value < 0 && Of != null ? Of.Best(this, value) : Math.Max(0, value); Of?.Invalidate(); } }
        public HorizontalAlignment TextAlign { get => _align; set { _align = value; Of?.Invalidate(); } }
        public int Index => Of?.Columns.IndexOf(this) ?? -1;
        public int DisplayIndex => Index;
    }

    public class ListViewItem
    {
        internal ListView Of;
        internal bool On, Ticked;
        public class ListViewSubItem
        {
            internal ListViewItem Of;
            private string _text = "";
            private Color _fore, _back;
            private Font _font;
            public ListViewSubItem() { }
            public ListViewSubItem(ListViewItem i, string text) { Of = i; _text = text ?? ""; }
            public string Text { get => _text; set { value ??= ""; if (_text == value) return; _text = value; Of?.Of?.Invalidate(); } }
            public Color ForeColor { get => _fore.A > 0 ? _fore : Of?.Of?.ForeColor ?? Color.Black; set { if (_fore == value) return; _fore = value; Of?.Of?.Invalidate(); } }
            public Color BackColor { get => _back.A > 0 ? _back : Of?.Of?.BackColor ?? Color.White; set => _back = value; }
            public Font Font { get => _font ?? Of?.Of?.Font; set => _font = value; }
            public object Tag { get; set; }
            public Rectangle Bounds => Of?.Of?.Cell(Of, Of.SubItems.IndexOf(this)) ?? Rectangle.Empty;
        }
        public class ListViewSubItemCollection(ListViewItem i) : IEnumerable
        {
            internal readonly List<ListViewSubItem> List = new();
            public int Count => List.Count;
            public ListViewSubItem this[int n] => List[n];
            public ListViewSubItem Add(string s) { var x = new ListViewSubItem(i, s); List.Add(x); i.Of?.Invalidate(); return x; }
            public ListViewSubItem Add(ListViewSubItem s) { s.Of = i; List.Add(s); i.Of?.Invalidate(); return s; }
            public void AddRange(string[] s) { foreach (var x in s) Add(x); }
            public int IndexOf(ListViewSubItem s) => List.IndexOf(s);
            public void Clear() { List.Clear(); Add(""); }
            public IEnumerator GetEnumerator() => List.GetEnumerator();
        }
        public ListViewItem() : this("") { }
        public ListViewItem(string s) { SubItems = new(this); SubItems.Add(s); }
        public ListViewItem(string s, int image) : this(s) { }
        public ListViewItem(string[] s) { SubItems = new(this); foreach (var x in s) SubItems.Add(x); if (s.Length == 0) SubItems.Add(""); }
        public ListViewSubItemCollection SubItems { get; }
        public string Name { get; set; } = "";
        public string Text { get => SubItems[0].Text; set => SubItems[0].Text = value; }
        public Color ForeColor { get => SubItems[0].ForeColor; set { SubItems[0].ForeColor = value; } }
        public Color BackColor { get => SubItems[0].BackColor; set => SubItems[0].BackColor = value; }
        public Font Font { get => SubItems[0].Font; set => SubItems[0].Font = value; }
        public bool UseItemStyleForSubItems { get; set; } = true;
        public object Tag { get; set; }
        public string ToolTipText { get; set; } = "";
        public int ImageIndex { get; set; } = -1;
        public string ImageKey { get; set; } = "";
        public ListView ListView => Of;
        public int Index => Of?.Items.IndexOf(this) ?? -1;
        public bool Selected { get => On; set { if (On == value) return; if (Of != null) Of.Choose(this, value); else On = value; } }
        public bool Focused { get => Of?.FocusedItem == this; set { if (value && Of != null) Of.FocusedItem = this; } }
        public bool Checked { get => Ticked; set { if (Ticked == value) return; Ticked = value; Of?.Tick(this); } }
        public Rectangle Bounds => Of?.Row(Index) ?? Rectangle.Empty;
        public void EnsureVisible() => Of?.EnsureVisible(Index);
        public void Remove() => Of?.Items.Remove(this);
        public void BeginEdit() { }
    }

    public class ListView : Control
    {
        private readonly Rows _rows;
        private int _held, _grabCol = -1, _grabX, _grabW, _side;
        private ListViewItem _focus, _from, _press;
        private Point _pressAt;
        private bool _pressLater;
        private readonly ToolTip _tip = new();
        private ListViewItem _tipFor;

        public class ColumnHeaderCollection(ListView v) : IEnumerable
        {
            internal readonly List<ColumnHeader> List = new();
            public int Count => List.Count;
            public ColumnHeader this[int i] => List[i];
            public ColumnHeader Add(string t, int w = 60, HorizontalAlignment a = HorizontalAlignment.Left) { var c = new ColumnHeader { Of = v, Text = t, TextAlign = a }; List.Add(c); c.Width = w; return c; }
            public int Add(ColumnHeader c) { c.Of = v; List.Add(c); v.Invalidate(); return List.Count - 1; }
            public void AddRange(ColumnHeader[] c) { foreach (var x in c) Add(x); }
            public int IndexOf(ColumnHeader c) => List.IndexOf(c);
            public void Clear() { List.Clear(); v.Invalidate(); }
            public IEnumerator GetEnumerator() => List.GetEnumerator();
        }
        public class ListViewItemCollection(ListView v) : IEnumerable
        {
            internal readonly List<ListViewItem> List = new();
            public int Count => List.Count;
            public ListViewItem this[int i] => List[i];
            public ListViewItem Add(ListViewItem i) { i.Of = v; List.Add(i); v.Grew(); return i; }
            public ListViewItem Add(string s) => Add(new ListViewItem(s));
            public void AddRange(ListViewItem[] all) { foreach (var i in all) { i.Of = v; List.Add(i); } v.Grew(); }
            public ListViewItem Insert(int at, ListViewItem i) { i.Of = v; List.Insert(at, i); v.Grew(); return i; }
            public void Remove(ListViewItem i) { if (List.Remove(i)) v.Lost(i); }
            public void RemoveAt(int n) => Remove(List[n]);
            public void Clear() { var had = List.Any(i => i.On); foreach (var i in List) { i.Of = null; i.On = false; } List.Clear(); v._focus = v._from = null; v._rows.At = 0; v.Grew(); if (had) v.OnSelectedIndexChanged(EventArgs.Empty); }
            public bool Contains(ListViewItem i) => List.Contains(i);
            public int IndexOf(ListViewItem i) => List.IndexOf(i);
            public IEnumerator<ListViewItem> GetEnumerator() => List.ToList().GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
        public class SelectedListViewItemCollection(ListView v) : IEnumerable { private List<ListViewItem> L => v.Items.List.Where(i => i.On).ToList(); public int Count => v.Items.List.Count(i => i.On); public ListViewItem this[int i] => L[i]; public void Clear() { foreach (var i in L) i.Selected = false; } public IEnumerator GetEnumerator() => L.GetEnumerator(); }
        public class CheckedListViewItemCollection(ListView v) : IEnumerable { private List<ListViewItem> L => v.Items.List.Where(i => i.Ticked).ToList(); public int Count => v.Items.List.Count(i => i.Ticked); public ListViewItem this[int i] => L[i]; public IEnumerator GetEnumerator() => L.GetEnumerator(); }

        public ListView()
        {
            Columns = new(this);
            Items = new(this);
            SelectedItems = new(this);
            CheckedItems = new(this);
            _rows = new Rows(this, () => Items.Count * RowHeight, () => Body.Height, Invalidate);
            BackColor = Color.White;
        }
        protected override Size DefaultSize => new(121, 97);
        internal override bool Takes => true;
        public ColumnHeaderCollection Columns { get; }
        public ListViewItemCollection Items { get; }
        public SelectedListViewItemCollection SelectedItems { get; }
        public List<int> SelectedIndices => Enumerable.Range(0, Items.Count).Where(i => Items[i].On).ToList();
        public CheckedListViewItemCollection CheckedItems { get; }
        public ListViewItem FocusedItem { get => _focus; set { _focus = value; Invalidate(); } }
        public ListViewItem TopItem => Items.Count == 0 ? null : Items[Math.Min(Items.Count - 1, _rows.At / RowHeight)];
        public View View { get; set; }
        public BorderStyle BorderStyle { get; set; } = BorderStyle.Fixed3D;
        public ColumnHeaderStyle HeaderStyle { get; set; } = ColumnHeaderStyle.Clickable;
        public bool FullRowSelect { get; set; }
        public bool HideSelection { get; set; }
        public bool MultiSelect { get; set; } = true;
        public bool OwnerDraw { get; set; }
        public bool CheckBoxes { get; set; }
        public bool GridLines { get; set; }
        public bool ShowItemToolTips { get; set; }
        public bool LabelEdit { get; set; }
        public ImageList SmallImageList { get; set; }
        public event ColumnClickEventHandler ColumnClick;
        public event EventHandler SelectedIndexChanged, ItemActivate;
        public event ItemCheckedEventHandler ItemChecked;
        public event ItemDragEventHandler ItemDrag;
        public event DrawListViewItemEventHandler DrawItem;
        public event DrawListViewSubItemEventHandler DrawSubItem;
        public event DrawListViewColumnHeaderEventHandler DrawColumnHeader;
        protected virtual void OnSelectedIndexChanged(EventArgs e) => SelectedIndexChanged?.Invoke(this, e);
        protected virtual void OnColumnClick(ColumnClickEventArgs e) => ColumnClick?.Invoke(this, e);

        private int RowHeight => Math.Max(Font.Height + 5, (SmallImageList?.ImageSize.Height ?? 0) + 1);
        private int Head => HeaderStyle == ColumnHeaderStyle.None ? 0 : Font.Height + 9;
        private int B => BorderStyle == BorderStyle.None ? 0 : 1;
        private int Whole => Columns.List.Sum(c => c.Width);
        private bool Wide => Whole > Width - 2 * B - (_rows.Needed ? Rows.Bar : 0) + 1;
        private Rectangle Body => new(B, B + Head, Math.Max(0, Width - 2 * B), Math.Max(0, Height - 2 * B - Head - (Whole > Width - 2 * B + 1 ? Rows.Bar : 0)));
        internal Rectangle Row(int i) => i < 0 ? Rectangle.Empty : new(B - _side, Body.Y + i * RowHeight - _rows.At, Whole, RowHeight);
        internal Rectangle Cell(ListViewItem i, int c) { var r = Row(i.Index); return new Rectangle(r.X + Columns.List.Take(c).Sum(x => x.Width), r.Y, c < Columns.Count ? Columns[c].Width : 0, r.Height); }
        internal int Best(ColumnHeader c, int how)
        {
            var n = Columns.IndexOf(c);
            var w = TextRenderer.MeasureText(c.Text, Font).Width + 14;
            foreach (var i in Items.List) if (n < i.SubItems.Count) w = Math.Max(w, TextRenderer.MeasureText(i.SubItems[n].Text, i.SubItems[n].Font ?? Font).Width + 10 + (n == 0 && CheckBoxes ? 20 : 0));
            if (how == -2 && n == Columns.Count - 1) w = Math.Max(w, Width - 2 * B - Columns.List.Take(n).Sum(x => x.Width) - Rows.Bar);
            return w;
        }
        public void AutoResizeColumns(int how) { foreach (var c in Columns.List) c.Width = -1; }
        public void BeginUpdate() => _held++;
        public void EndUpdate() { if (_held > 0) _held--; Grew(); }
        internal void Grew() { if (_held > 0) return; _rows.Fix(); Invalidate(); }
        internal void Lost(ListViewItem i) { var on = i.On; i.Of = null; i.On = false; if (_focus == i) _focus = null; if (_from == i) _from = null; Grew(); if (on) OnSelectedIndexChanged(EventArgs.Empty); }
        internal void Tick(ListViewItem i) { Invalidate(); ItemChecked?.Invoke(this, new ItemCheckedEventArgs(i)); }
        internal void Choose(ListViewItem i, bool on) { if (on && !MultiSelect) foreach (var x in Items.List) x.On = false; i.On = on; Invalidate(); OnSelectedIndexChanged(EventArgs.Empty); }
        public void EnsureVisible(int i) { if (i < 0 || i >= Items.Count) return; var h = RowHeight; if (i * h < _rows.At) _rows.To(i * h); else if ((i + 1) * h > _rows.At + Body.Height) _rows.To((i + 1) * h - Body.Height); }
        public ListViewItem GetItemAt(int x, int y) { if (!Body.Contains(x, y)) return null; var i = (y - Body.Y + _rows.At) / RowHeight; return i >= 0 && i < Items.Count ? Items[i] : null; }
        public Comparison<ListViewItem> Order { get; set; }

        protected override void OnResize(EventArgs e) { base.OnResize(e); _rows?.Fix(); _side = Math.Clamp(_side, 0, Math.Max(0, Whole - Width + 2 * B)); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var body = Body;
            var h = RowHeight;
            var s = g.Save();
            g.IntersectClip(body);
            for (var n = _rows.At / h; n < Items.Count && n * h - _rows.At < body.Height; n++)
            {
                var i = Items[n];
                var r = Row(n);
                var full = new Rectangle(r.X, r.Y, Math.Max(r.Width, body.Width), r.Height);
                var own = false;
                if (OwnerDraw && DrawItem != null) { var a = new DrawListViewItemEventArgs(g, i, full, n); DrawItem(this, a); own = !a.DrawDefault; }
                if (!own && i.On) using (var b = new SolidBrush(Focused || !HideSelection ? Look.Chosen : Look.Hover)) g.FillRectangle(b, full);
                var x = r.X;
                for (var c = 0; c < Columns.Count; c++)
                {
                    var cell = new Rectangle(x, r.Y, Columns[c].Width, r.Height);
                    x += cell.Width;
                    if (cell.Width == 0 || cell.Right < 0 || cell.X > Width) continue;
                    var sub = c < i.SubItems.Count ? i.SubItems[c] : null;
                    var plain = true;
                    if (OwnerDraw && DrawSubItem != null) { var st = g.Save(); g.IntersectClip(cell); var a = new DrawListViewSubItemEventArgs(g, cell, i, sub, n, c, Columns[c]); DrawSubItem(this, a); plain = a.DrawDefault; g.Restore(st); }
                    if (!plain || sub == null) continue;
                    var pad = 4;
                    if (c == 0 && CheckBoxes) { CheckBoxRenderer.Draw(g, new Rectangle(cell.X + 4, cell.Y + (h - 15) / 2, 15, 15), i.Ticked ? CheckState.Checked : CheckState.Unchecked, Enabled, false, false); pad = 21; }
                    TextRenderer.DrawText(g, sub.Text, sub.Font, new Rectangle(cell.X + pad - 2, cell.Y, Math.Max(0, cell.Width - pad), h), i.UseItemStyleForSubItems ? i.ForeColor : sub.ForeColor, Align(Columns[c]) | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                }
                if (i == _focus && Focused && ShowFocusCues) Look.Box(g, new RectangleF(full.X + 0.5f, full.Y + 0.5f, full.Width - 1, full.Height - 1), 3, Color.Empty, Look.Accent);
                g.SmoothingMode = SmoothingMode.None;
                if (GridLines) using (var p = new Pen(Color.FromArgb(241, 243, 248))) g.DrawLine(p, r.X, r.Bottom - 1, full.Right, r.Bottom - 1);
            }
            g.Restore(s);
            if (Head > 0)
            {
                var x = B - _side;
                s = g.Save();
                g.IntersectClip(new Rectangle(B, B, Width - 2 * B, Head));
                using (var b = new SolidBrush(Color.FromArgb(248, 249, 252))) g.FillRectangle(b, B, B, Width, Head);
                for (var c = 0; c < Columns.Count; c++)
                {
                    var r = new Rectangle(x, B, Columns[c].Width, Head);
                    x += r.Width;
                    var plain = true;
                    if (OwnerDraw && DrawColumnHeader != null) { var a = new DrawListViewColumnHeaderEventArgs(g, r, c, Columns[c]); DrawColumnHeader(this, a); plain = a.DrawDefault; }
                    if (plain) TextRenderer.DrawText(g, Columns[c].Text, Font, new Rectangle(r.X + 2, r.Y, Math.Max(0, r.Width - 4), r.Height), Look.Soft, Align(Columns[c]) | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                }
                using (var p = new Pen(Color.FromArgb(228, 231, 240))) g.DrawLine(p, B, B + Head - 1, Width, B + Head - 1);
                g.Restore(s);
            }
            _rows.Paint(g, body);
            if (Whole > Width - 2 * B + 1) { var t = Side(); Look.Box(g, t, 4, Color.FromArgb(110, 100, 116, 139), Color.Empty); }
            if (B > 0) { g.SmoothingMode = SmoothingMode.None; using var p = new Pen(Look.Line); g.DrawRectangle(p, 0, 0, Width - 1, Height - 1); }
            base.OnPaint(e);
        }
        private RectangleF Side() { float room = Width - 2 * B, len = Math.Max(24, room * room / Whole); return new RectangleF(B + (room - len) * _side / Math.Max(1, Whole - room), Height - B - Rows.Bar + 2, len, Rows.Bar - 4); }
        private static TextFormatFlags Align(ColumnHeader c) => c.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : c.TextAlign == HorizontalAlignment.Center ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left;

        private int Edge(Point p)
        {
            if (Head == 0 || p.Y > B + Head) return -1;
            var x = B - _side;
            for (var c = 0; c < Columns.Count; c++) { x += Columns[c].Width; if (Math.Abs(p.X - x) <= 4) return c; }
            return -1;
        }
        private bool _sideGrab;
        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            if (_rows.Down(e, Body)) return;
            if (Whole > Width - 2 * B + 1 && e.Y >= Height - B - Rows.Bar) { _sideGrab = true; _grabX = e.X; _grabW = _side; Capture = true; return; }
            if (e.Button == MouseButtons.Left && Edge(e.Location) is var c and >= 0) { (_grabCol, _grabX, _grabW) = (c, e.X, Columns[c].Width); Capture = true; return; }
            var i = GetItemAt(e.X, e.Y);
            bool ctrl = (ModifierKeys & Keys.Control) != 0, shift = (ModifierKeys & Keys.Shift) != 0;
            if (i != null && CheckBoxes && e.Button == MouseButtons.Left && e.X + _side < 21) { i.Checked = !i.Checked; base.OnMouseDown(e); return; }
            _press = i;
            _pressAt = e.Location;
            /* Pressing on one of several chosen may be the start of a drag: they stay chosen until it is let go. */
            _pressLater = i is { On: true } && !ctrl && !shift;
            if (!_pressLater) Click_(i, ctrl, shift, e.Button);
            else { _focus = i; Invalidate(); }
            base.OnMouseDown(e);
        }
        private void Click_(ListViewItem i, bool ctrl, bool shift, MouseButtons b)
        {
            var was = Items.List.Where(x => x.On).ToList();
            if (i == null) { if (e_InBody && !ctrl && !shift) foreach (var x in Items.List) x.On = false; }
            else if (MultiSelect && ctrl && b == MouseButtons.Left) { i.On = !i.On; _from = _focus = i; }
            else if (MultiSelect && shift && _from != null) { int a = _from.Index, z = i.Index; for (var n = 0; n < Items.Count; n++) Items[n].On = n >= Math.Min(a, z) && n <= Math.Max(a, z); _focus = i; }
            else { foreach (var x in Items.List) x.On = x == i; _from = _focus = i; }
            Invalidate();
            if (!was.SequenceEqual(Items.List.Where(x => x.On))) OnSelectedIndexChanged(EventArgs.Empty);
        }
        private bool e_InBody => Body.Contains(_pressAt);
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_rows.Move(e, Body)) return;
            if (_sideGrab) { var room = Width - 2 * B; _side = Math.Clamp(_grabW + (int)((e.X - _grabX) * (float)Whole / Math.Max(1, room)), 0, Math.Max(0, Whole - room)); Invalidate(); return; }
            if (_grabCol >= 0) { Columns[_grabCol].Width = Math.Max(20, _grabW + e.X - _grabX); return; }
            Cursor = Edge(e.Location) >= 0 ? Cursors.VSplit : null;
            if (_press != null && e.Button != MouseButtons.None && (Math.Abs(e.X - _pressAt.X) > 5 || Math.Abs(e.Y - _pressAt.Y) > 5)) { var i = _press; _press = null; _pressLater = false; ItemDrag?.Invoke(this, new ItemDragEventArgs(e.Button, i)); return; }
            if (ShowItemToolTips && GetItemAt(e.X, e.Y) is var t && t != _tipFor) { _tipFor = t; _tip.SetToolTip(this, t == null || t.ToolTipText.Length == 0 ? null : t.ToolTipText); }
            base.OnMouseMove(e);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_rows.Up()) return;
            if (_sideGrab) { _sideGrab = false; Capture = false; return; }
            if (_grabCol >= 0) { _grabCol = -1; Capture = false; return; }
            if (_pressLater && e.Button == MouseButtons.Left) Click_(_press, false, false, e.Button);
            _pressLater = false;
            _press = null;
            if (e.Button == MouseButtons.Left && Head > 0 && e.Y < B + Head && HeaderStyle == ColumnHeaderStyle.Clickable)
            {
                var x = B - _side;
                for (var c = 0; c < Columns.Count; c++) { if (e.X >= x && e.X < x + Columns[c].Width) { OnColumnClick(new ColumnClickEventArgs(c)); break; } x += Columns[c].Width; }
            }
            base.OnMouseUp(e);
        }
        protected override void OnDoubleClick(EventArgs e) { base.OnDoubleClick(e); if (SelectedItems.Count > 0) ItemActivate?.Invoke(this, e); }
        protected override void OnMouseWheel(MouseEventArgs e) { if (!_rows.Wheel(e, 3 * RowHeight)) base.OnMouseWheel(e); }
        protected override bool IsInputKey(Keys k) => (k & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.PageDown or Keys.PageUp or Keys.Home or Keys.End;
        private string _typed = "";
        private long _typedAt;
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Handled || Items.Count == 0) return;
            int at = _focus?.Index ?? -1, page = Math.Max(1, Body.Height / RowHeight - 1);
            var to = e.KeyCode switch { Keys.Up => at - 1, Keys.Down => at + 1, Keys.PageUp => at - page, Keys.PageDown => at + page, Keys.Home => 0, Keys.End => Items.Count - 1, _ => int.MinValue };
            if (to != int.MinValue) { var i = Items[Math.Clamp(to, 0, Items.Count - 1)]; Click_(i, false, e.Shift, MouseButtons.Left); EnsureVisible(i.Index); e.Handled = true; }
            else if (e.KeyCode == Keys.Space && CheckBoxes && _focus != null) { _focus.Checked = !_focus.Checked; e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Enter && ItemActivate != null && SelectedItems.Count > 0) { ItemActivate(this, e); e.Handled = true; }
        }
        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (e.Handled || char.IsControl(e.KeyChar) || Items.Count == 0) return;
            if (Environment.TickCount64 - _typedAt > 900) _typed = "";
            _typedAt = Environment.TickCount64;
            _typed += e.KeyChar;
            var from = Math.Max(0, _focus?.Index ?? 0);
            for (var n = _typed.Length == 1 ? 1 : 0; n <= Items.Count; n++) { var i = Items[(from + n) % Items.Count]; if (i.Text.StartsWith(_typed, StringComparison.CurrentCultureIgnoreCase)) { Click_(i, false, false, MouseButtons.Left); EnsureVisible(i.Index); break; } }
        }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void Dispose(bool d) { if (d) _tip.Dispose(); base.Dispose(d); }
    }
}
namespace System.Windows.Forms.VisualStyles
{
    public enum CheckBoxState { UncheckedNormal = 1, UncheckedHot, UncheckedPressed, UncheckedDisabled, CheckedNormal, CheckedHot, CheckedPressed, CheckedDisabled, MixedNormal, MixedHot, MixedPressed, MixedDisabled }
}
