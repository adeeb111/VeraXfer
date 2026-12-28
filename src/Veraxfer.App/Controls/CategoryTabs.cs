using System.Drawing;
using System.Drawing.Drawing2D;
using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;

namespace Veraxfer.App.Controls;

/// <summary>
/// The bar over the transfer list. Left: kind tabs (All, Documents, Software, Archives, Media, Other) with counts.
/// Right: a status switch (Any, Active, Queued, Done, Needs attention, and Paused while something is) and search. "Any" is
/// always there, so a filter is never a trap. When the window is too narrow for one row, the switch and search move to a second row instead of overlapping.
/// </summary>
internal sealed class CategoryTabs : Control
{
    private static readonly (FileCategory? Category, string Label)[] Tabs =
    {
        (null, "All"), (FileCategory.Documents, "Documents"), (FileCategory.Software, "Software"),
        (FileCategory.Archives, "Archives"), (FileCategory.Media, "Media"), (FileCategory.Other, "Other"),
    };

    private static readonly (TransferStateFilter Filter, string Label)[] AllStates =
    {
        (TransferStateFilter.Any, "Any"), (TransferStateFilter.Active, "Active"), (TransferStateFilter.Queued, "Queued"),
        (TransferStateFilter.Paused, "Paused"), (TransferStateFilter.Done, "Done"), (TransferStateFilter.Attention, "Needs attention"),
    };

    /// <summary>The ones on screen: Paused only while something is paused, or while it is the one chosen.</summary>
    private (TransferStateFilter Filter, string Label)[] States =>
        _anyPaused || State == TransferStateFilter.Paused ? AllStates : AllStates.Where(s => s.Filter != TransferStateFilter.Paused).ToArray();

    /* Sizes at 100% display scale, grown with the screen's scale. */
    private int Px(int px) => (int)Math.Round(px * DeviceDpi / 96f);
    private int RowH => Px(48);
    private int SearchW => Px(180);
    private int TopY => Px(9);
    private int TabH => Px(30);
    private readonly int[] _counts = new int[Tabs.Length];
    private readonly Dictionary<TransferStateFilter, int> _stateCounts = AllStates.ToDictionary(s => s.Filter, _ => 0);
    private bool _anyPaused;
    private readonly List<(RectangleF Area, int Tab, TransferStateFilter? State)> _hits = new();
    private readonly TextField _searchBox = new() { PlaceholderText = "Search", Font = Theme.Body };
    private readonly RoundedInput _search;
    private int _hover = -1;
    private TransferStateFilter? _hoverState;

    public FileCategory? Category { get; private set; }
    public TransferStateFilter State { get; private set; } = TransferStateFilter.Any;
    public string SearchText => _searchBox.Text.Trim();
    public event EventHandler? FilterChanged;

    public CategoryTabs()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw
                 | ControlStyles.Selectable, true);
        TabStop = true;
        /* Before the height: setting a size lays the bar out, and that needs the search box. */
        _search = new RoundedInput(_searchBox) { Width = SearchW };
        Height = RowH;
        BackColor = Theme.Surface;
        AccessibleRole = AccessibleRole.PageTabList;
        AccessibleName = "Filter transfers";
        _searchBox.AccessibleName = "Search transfers";
        _searchBox.TextChanged += (_, _) => FilterChanged?.Invoke(this, EventArgs.Empty);
        _searchBox.KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { _searchBox.Clear(); e.SuppressKeyPress = true; } };
        Controls.Add(_search);
    }

    public void FocusSearch() => _searchBox.Focus();

    /// <summary>Back to everything: All, Any, no search.</summary>
    public void ShowAll()
    {
        Category = null;
        State = TransferStateFilter.Any;
        _searchBox.Clear();
        Relayout();
        Invalidate();
        FilterChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>New counts; repaints only when one changed.</summary>
    public void SetCounts(TransferCounts counts)
    {
        var next = Tabs.Select(t => t.Category is { } c ? counts.ByCategory[c] : counts.AllCategories).ToArray();
        if (next.SequenceEqual(_counts) && counts.AnyPaused == _anyPaused && AllStates.All(s => _stateCounts[s.Filter] == counts.ByState[s.Filter])) return;
        next.CopyTo(_counts, 0);
        foreach (var (filter, _) in AllStates) _stateCounts[filter] = counts.ByState[filter];
        _anyPaused = counts.AnyPaused;
        Relayout();
        Invalidate();
    }

    private float TabsWidth() => Tabs.Select((t, i) => TabWidth(t.Label, _counts[i])).Sum() + 4;

    private static float TabWidth(string label, int count) =>
        TextRenderer.MeasureText(label, Theme.BodyStrong).Width + TextRenderer.MeasureText(count.ToString(), Theme.Small).Width + 26;

    private float SwitchWidth() => States.Sum(s => StateWidth(s.Filter, s.Label)) + 6;

    private string StateText(TransferStateFilter f, string label) => f == TransferStateFilter.Any ? label : $"{label} {_stateCounts[f]}";

    private float StateWidth(TransferStateFilter f, string label) => TextRenderer.MeasureText(StateText(f, label), Theme.Small).Width + 20;

    private bool TwoRows => TabsWidth() + 16 + SwitchWidth() + 10 + SearchW + 24 > Width;

    private void Relayout()
    {
        var height = TwoRows ? RowH * 2 - Px(6) : RowH;
        if (Height != height) Height = height;
        _search.Width = SearchW;
        _search.Location = new Point(Width - SearchW - Px(12), Height - RowH + (RowH - _search.Height) / 2);
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); Relayout(); }

    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); Relayout(); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);
        _hits.Clear();
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

        /* Kind tabs: a tinted tile marks the chosen one. */
        var x = 10f;
        for (var i = 0; i < Tabs.Length; i++)
        {
            var (category, label) = Tabs[i];
            var w = TabWidth(label, _counts[i]);
            var tab = new RectangleF(x, TopY, w, TabH);
            var on = category == Category;
            if (on || _hover == i)
            {
                using var path = Theme.Rounded(tab, 8);
                using var b = new SolidBrush(on ? Theme.AccentTint : Theme.SurfaceHover);
                g.FillPath(b, path);
            }
            if (on && Focused && ShowFocusCues)
            {
                using var ring = Theme.Rounded(tab, 8);
                using var p = new Pen(Theme.Accent, 1.5f);
                g.DrawPath(p, ring);
            }
            var labelW = TextRenderer.MeasureText(label, Theme.BodyStrong).Width;
            TextRenderer.DrawText(g, label, Theme.BodyStrong, new Rectangle((int)x + Px(10), TopY, labelW + 4, TabH), on ? Theme.AccentPressed : Theme.Text, flags);
            TextRenderer.DrawText(g, _counts[i].ToString(), Theme.Small, new Rectangle((int)x + Px(10) + labelW, TopY, Px(40), TabH), Theme.Muted, flags);
            _hits.Add((tab, i, null));
            x += w + 2;
        }

        /* Status switch: a track with the chosen segment raised. */
        var y = TwoRows ? RowH - Px(6) + TopY : TopY;
        var sw = SwitchWidth();
        var left = Width - SearchW - 24 - sw;
        if (TwoRows) left = 10;
        var track = new RectangleF(left, y, sw, TabH);
        using (var path = Theme.Rounded(track, 8))
        using (var b = new SolidBrush(Theme.CellEmpty)) g.FillPath(b, path);
        var sx = left + 3;
        foreach (var (filter, label) in States)
        {
            var w = StateWidth(filter, label);
            var seg = new RectangleF(sx, y + Px(3), w, TabH - Px(6));
            var on = State == filter;
            if (on)
            {
                using var shadow = Theme.Rounded(new RectangleF(seg.X, seg.Y + 1, seg.Width, seg.Height), 6);
                using (var sb = new SolidBrush(Color.FromArgb(22, Theme.Shadow))) g.FillPath(sb, shadow);
                using var path = Theme.Rounded(seg, 6);
                using var b = new SolidBrush(Theme.Surface);
                g.FillPath(b, path);
            }
            else if (_hoverState == filter)
            {
                using var path = Theme.Rounded(seg, 6);
                using var b = new SolidBrush(Color.FromArgb(222, 226, 238));
                g.FillPath(b, path);
            }
            var text = StateText(filter, label);
            var colour = filter == TransferStateFilter.Attention && _stateCounts[filter] > 0 ? Theme.Failure : on ? Theme.Text : Color.FromArgb(51, 65, 85);
            TextRenderer.DrawText(g, text, Theme.Small, Rectangle.Round(seg), colour, flags | TextFormatFlags.HorizontalCenter);
            _hits.Add((seg, -1, filter));
            sx += w;
        }
        using var line = new Pen(Theme.Border);
        g.DrawLine(line, 0, Height - 1, Width, Height - 1);
    }

    /* Keyboard: Left/Right change the kind, Up/Down the status; Escape goes back to everything. */
    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var tab = Array.FindIndex(Tabs, t => t.Category == Category);
        var states = States;
        var state = Array.FindIndex(states, x => x.Filter == State);
        switch (e.KeyCode)
        {
            case Keys.Left: Category = Tabs[(tab + Tabs.Length - 1) % Tabs.Length].Category; break;
            case Keys.Right: Category = Tabs[(tab + 1) % Tabs.Length].Category; break;
            case Keys.Up: State = states[(state + states.Length - 1) % states.Length].Filter; break;
            case Keys.Down: State = states[(state + 1) % states.Length].Filter; break;
            case Keys.Escape: ShowAll(); e.Handled = true; return;
            default: return;
        }
        e.Handled = true;
        AccessibleDescription = $"{Tabs[Array.FindIndex(Tabs, t => t.Category == Category)].Label}, {AllStates.First(s => s.Filter == State).Label}";
        Relayout();
        Invalidate();
        FilterChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = _hits.FirstOrDefault(h => h.Area.Contains(e.Location));
        var tab = hit.Area.IsEmpty ? -1 : hit.Tab;
        var state = hit.Area.IsEmpty ? null : hit.State;
        Cursor = hit.Area.IsEmpty ? Cursors.Default : Cursors.Hand;
        if (tab != _hover || state != _hoverState) { _hover = tab; _hoverState = state; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != -1 || _hoverState != null) { _hover = -1; _hoverState = null; Invalidate(); }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        foreach (var (area, tab, state) in _hits)
        {
            if (!area.Contains(e.Location)) continue;
            if (state is { } s) State = s;
            else Category = Tabs[tab].Category;
            Relayout();
            Invalidate();
            FilterChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
    }
}
