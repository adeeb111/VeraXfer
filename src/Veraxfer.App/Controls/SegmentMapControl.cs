using System.Drawing;

namespace Veraxfer.App.Controls;

/// <summary>
/// The file as a strip of a fixed number of cells (cost does not grow with file size).
/// Each cell shows how much of its byte range is done and which link carried it.
/// Only cells whose state changed are invalidated; nothing loops or pulses.
/// </summary>
internal sealed class SegmentMapControl : Control
{
    public const int CellCount = 96;

    private readonly float[] _fill = new float[CellCount];
    private readonly int[] _link = new int[CellCount];
    private readonly bool[] _live = new bool[CellCount];

    public SegmentMapControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Height = 12;
        BackColor = Theme.Surface;
        Array.Fill(_link, -1);
    }

    /// <summary>
    /// Update from a segment snapshot. linkIndexOf maps a link id to 0,1,2 for its shade.
    /// </summary>
    public void SetSegments(long length, IReadOnlyList<(int id, long start, long next, long end, string? link, bool active)> segments,
        Func<string?, int> linkIndexOf)
    {
        if (length <= 0) return;
        var cellBytes = length / (double)CellCount;
        var fill = new float[CellCount];
        var link = new int[CellCount];
        var live = new bool[CellCount];
        Array.Fill(link, -1);

        foreach (var s in segments)
        {
            // Bytes [start, next) are done; add them to every cell they overlap.
            if (s.next > s.start) AddDone(fill, cellBytes, s.start, s.next);
            var li = linkIndexOf(s.link);
            var firstCell = (int)Math.Min(CellCount - 1, s.start / cellBytes);
            var lastCell = (int)Math.Min(CellCount - 1, Math.Max(s.start, s.next - 1) / cellBytes);
            for (var c = firstCell; c <= lastCell; c++) if (li >= 0) link[c] = li;
            if (s.active && s.next < s.end)
            {
                var liveCell = (int)Math.Min(CellCount - 1, s.next / cellBytes);
                live[liveCell] = true;
                if (li >= 0) link[liveCell] = li;
            }
        }

        var cellWidth = Width / (float)CellCount;
        for (var c = 0; c < CellCount; c++)
        {
            var f = Math.Clamp(fill[c] / (float)cellBytes, 0f, 1f);
            if (Math.Abs(f - _fill[c]) < 0.01f && link[c] == _link[c] && live[c] == _live[c]) continue;
            _fill[c] = f; _link[c] = link[c]; _live[c] = live[c];
            Invalidate(new Rectangle((int)(c * cellWidth), 0, (int)Math.Ceiling(cellWidth) + 1, Height)); /* narrow redraw */
        }
    }

    /// <summary>Uploads: cells straight from pieces (0..1 each, folded onto the strip), the ones being sent marked.</summary>
    public void SetFill(IReadOnlyList<float> pieces, Func<int, bool> sending)
    {
        if (pieces.Count == 0) return;
        var cellWidth = Width / (float)CellCount;
        for (var c = 0; c < CellCount; c++)
        {
            var a = c * pieces.Count / CellCount;
            var b = Math.Max(a + 1, (c + 1) * pieces.Count / CellCount);
            var f = 0f;
            var live = false;
            for (var k = a; k < b && k < pieces.Count; k++) { f += pieces[k]; live |= sending(k); }
            f = Math.Clamp(f / (b - a), 0f, 1f);
            if (Math.Abs(f - _fill[c]) < 0.01f && _link[c] == 0 && live == _live[c]) continue;
            _fill[c] = f; _link[c] = 0; _live[c] = live;
            Invalidate(new Rectangle((int)(c * cellWidth), 0, (int)Math.Ceiling(cellWidth) + 1, Height));
        }
    }

    private static void AddDone(float[] fill, double cellBytes, long from, long to)
    {
        var c = (int)(from / cellBytes);
        while (from < to && c < CellCount)
        {
            var cellEnd = (long)((c + 1) * cellBytes);
            var chunk = Math.Min(to, cellEnd) - from;
            if (chunk > 0) fill[c] += chunk;
            from = Math.Max(from, cellEnd);
            c++;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(BackColor);
        var cellWidth = Width / (float)CellCount;
        using var empty = new SolidBrush(Theme.CellEmpty);
        for (var c = 0; c < CellCount; c++)
        {
            var x = c * cellWidth;
            var rect = new RectangleF(x, 0, cellWidth - 1, Height);
            if (!rect.IntersectsWith(e.ClipRectangle)) continue;
            var radius = Math.Min(3f, (cellWidth - 1) / 2f);
            using (var cell = Theme.Rounded(rect, radius)) g.FillPath(empty, cell);
            if (_fill[c] > 0)
            {
                using var b = new SolidBrush(Theme.LinkShade(Math.Max(0, _link[c])));
                using var done = Theme.Rounded(new RectangleF(x, 0, Math.Max(radius * 2, (cellWidth - 1) * _fill[c]), Height), radius);
                g.FillPath(b, done);
            }
            if (_live[c])
            {
                using var p = new Pen(Theme.Text, 1f);
                g.DrawLine(p, x + (cellWidth - 1) * _fill[c], 0, x + (cellWidth - 1) * _fill[c], Height);
            }
        }
    }
}
