using System.Drawing;
using System.Drawing.Drawing2D;
using Veraxfer.Engine.Download;

namespace Veraxfer.App.Controls;

/// <summary>
/// Tabs over the Transfers list: All, Documents, Software, Archives, Media, Other, each with an
/// icon and a count; on the right, chips to show only Active, Done or Failed (click again for all).
/// The selected tab is marked by text weight and a short accent underline, nothing more.
/// </summary>
internal sealed class CategoryTabs : Control
{
    public enum StateFilter { Any, Active, Done, Failed }

    private static readonly (FileCategory? Category, string Glyph, string Label)[] Tabs =
    {
        (null, "", "All"),
        (FileCategory.Documents, "", "Documents"),
        (FileCategory.Software, "", "Software"),
        (FileCategory.Archives, "", "Archives"),
        (FileCategory.Media, "", "Media"),
        (FileCategory.Other, "", "Other"),
    };
    private static readonly (StateFilter Filter, string Label)[] Chips =
    {
        (StateFilter.Active, "Active"), (StateFilter.Done, "Done"), (StateFilter.Failed, "Failed"),
    };

    private readonly int[] _counts = new int[Tabs.Length];
    private readonly int[] _stateCounts = new int[Chips.Length];
    private readonly List<(RectangleF Area, int Tab, StateFilter? Chip)> _hits = new();
    private int _hover = -1;

    public FileCategory? Category { get; private set; }
    public StateFilter State { get; private set; } = StateFilter.Any;
    public event EventHandler? FilterChanged;

    public CategoryTabs()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Height = 40;
        BackColor = Theme.Background;
        Cursor = Cursors.Hand;
        AccessibleName = "Transfer categories";
    }

    /// <summary>New counts; repaints only when one changed.</summary>
    public void SetCounts(IReadOnlyDictionary<FileCategory, int> byCategory, int total, int active, int done, int failed)
    {
        var next = Tabs.Select(t => t.Category is { } c ? byCategory.GetValueOrDefault(c) : total).ToArray();
        var states = new[] { active, done, failed };
        if (next.SequenceEqual(_counts) && states.SequenceEqual(_stateCounts)) return;
        next.CopyTo(_counts, 0);
        states.CopyTo(_stateCounts, 0);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);
        _hits.Clear();
        var x = 4f;
        for (var i = 0; i < Tabs.Length; i++)
        {
            var (category, glyph, label) = Tabs[i];
            var selected = category == Category;
            var font = selected ? Theme.BodyStrong : Theme.Body;
            var colour = selected || _hover == i ? Theme.Text : Theme.Muted;
            var labelW = TextRenderer.MeasureText(label, font).Width;
            var count = _counts[i].ToString();
            var countW = TextRenderer.MeasureText(count, Theme.Small).Width;
            var w = 22 + labelW + countW + 10;
            TextRenderer.DrawText(g, glyph, Theme.IconSmall, new Point((int)x, 12), colour);
            TextRenderer.DrawText(g, label, font, new Point((int)x + 20, 9), colour);
            TextRenderer.DrawText(g, count, Theme.Small, new Point((int)x + 20 + labelW, 11), Theme.Muted);
            if (selected)
            {
                using var bar = Theme.Rounded(new RectangleF(x + 20, Height - 5, labelW - 6, 3), 1.5f);
                using var accent = new SolidBrush(Theme.Accent);
                g.FillPath(accent, bar);
            }
            _hits.Add((new RectangleF(x - 4, 0, w, Height), i, null));
            x += w + 14;
        }

        /* State chips, right-aligned. */
        var right = Width - 4f;
        for (var i = Chips.Length - 1; i >= 0; i--)
        {
            var (filter, label) = Chips[i];
            var text = $"{label} {_stateCounts[i]}";
            var w = TextRenderer.MeasureText(text, Theme.Small).Width + 18;
            var box = new RectangleF(right - w, 8, w, 24);
            var on = State == filter;
            using (var path = Theme.Rounded(box, 12))
            {
                using var fill = new SolidBrush(on ? Theme.AccentTint : Theme.Background);
                g.FillPath(fill, path);
                using var pen = new Pen(on ? Theme.Accent : Theme.Border);
                g.DrawPath(pen, path);
            }
            var colour = on ? Theme.Accent : filter == StateFilter.Failed && _stateCounts[i] > 0 ? Theme.Failure : Theme.Muted;
            TextRenderer.DrawText(g, text, Theme.Small, Rectangle.Round(box), colour, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            _hits.Add((box, -1, filter));
            right -= w + 6;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hover = _hits.FirstOrDefault(h => h.Area.Contains(e.Location) && h.Chip == null).Tab;
        if (_hits.All(h => !h.Area.Contains(e.Location))) hover = -1;
        if (hover != _hover) { _hover = hover; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != -1) { _hover = -1; Invalidate(); }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        foreach (var (area, tab, chip) in _hits)
        {
            if (!area.Contains(e.Location)) continue;
            if (chip is { } c) State = State == c ? StateFilter.Any : c;
            else Category = Tabs[tab].Category;
            Invalidate();
            FilterChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
    }
}
