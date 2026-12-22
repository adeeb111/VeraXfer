using System.Buffers.Binary;

namespace Veraxfer.Remote;

/// <summary>Gives the screen as 32-bit BGRX rows, top first.</summary>
internal interface IScreen
{
    /// <summary>Copies the screen now. False when it can't be seen (locked, or Windows is asking for an administrator).</summary>
    bool Grab(ref byte[] pixels, out int width, out int height);
    /// <summary>Where the pointer is, as parts of the width and height.</summary>
    (double X, double Y) Pointer { get; }
    /// <summary>The screens this PC has, the main one first. Empty: only one.</summary>
    IReadOnlyList<Area> Monitors => Array.Empty<Area>();
    /// <summary>Which of them is shown.</summary>
    int Showing { get => 0; set { } }
    /// <summary>A place on the shown screen, as parts of all screens together.</summary>
    (double X, double Y) OnDesk(double x, double y) => (x, y);
    /// <summary>The pointer's shape, by the name a web page has for it.</summary>
    string Shape => "default";
}

internal readonly record struct Area(int X, int Y, int W, int H);

/// <summary>
/// Turns the screen into updates: only the tiles that changed, at a quality the connection can keep up with. Once a place
/// stops changing it is sent again, sharp. Nothing is sent while nothing changes.
/// </summary>
internal sealed class FrameMaker
{
    internal const int Tile = 64;
    private byte[] _now = Array.Empty<byte>(), _sent = Array.Empty<byte>();
    private int _w, _h;
    private bool[] _rough = Array.Empty<bool>();
    private DateTime _changed = DateTime.MinValue;

    public int Quality { get; private set; } = 70;

    /// <summary>The viewer said an update arrived; how long that took decides the quality of the next ones.</summary>
    public void Took(double ms) => Quality = ms > 250 ? Math.Max(30, Quality - 8) : ms < 90 ? Math.Min(80, Quality + 2) : Quality;

    /// <summary>Sends everything again (a new viewer has nothing yet).</summary>
    public void Forget() => _w = _h = 0;

    public enum Result { Nothing, Update, Hidden }

    public Result Next(IScreen screen, uint number, DateTime now, out byte[] message)
    {
        message = Array.Empty<byte>();
        if (!screen.Grab(ref _now, out var w, out var h)) return Result.Hidden;
        int across = (w + Tile - 1) / Tile, down = (h + Tile - 1) / Tile;
        var dirty = new bool[across * down];
        var any = false;
        Move? moved = null;
        if (w != _w || h != _h)
        {
            (_w, _h) = (w, h);
            _sent = new byte[w * h * 4];
            _rough = new bool[dirty.Length];
            Array.Fill(dirty, true);
            any = true;
        }
        else
        {
            moved = Slide(w, h);
            for (var y = 0; y < h; y++)
            {
                var at = y * w * 4;
                /* Most rows of most screens are still: one comparison passes the whole row. */
                if (_now.AsSpan(at, w * 4).SequenceEqual(_sent.AsSpan(at, w * 4))) continue;
                for (var t = 0; t < across; t++)
                {
                    var i = y / Tile * across + t;
                    if (dirty[i]) continue;
                    int from = at + t * Tile * 4, n = Math.Min(Tile, w - t * Tile) * 4;
                    if (!_now.AsSpan(from, n).SequenceEqual(_sent.AsSpan(from, n))) dirty[i] = any = true;
                }
            }
        }
        if (moved is { } m)
        {
            /* What moved there keeps the quality it had: it gets sharp with the rest, once things are still. */
            any = true;
            var before = (bool[])_rough.Clone();
            for (var t = m.Y / Tile; t <= (m.Y + m.H - 1) / Tile; t++)
            {
                /* The rows of this row of tiles that moved, and where they came from: rough only if that was. */
                int first = Math.Max(t * Tile, m.Y) + m.From - m.Y, last = Math.Min((t + 1) * Tile, m.Y + m.H) - 1 + m.From - m.Y;
                for (var c = m.X / Tile; c <= (m.X + m.W - 1) / Tile; c++)
                    for (var f = first / Tile; f <= last / Tile; f++) _rough[t * across + c] |= before[f * across + c];
            }
        }
        var sharp = false;
        if (any)
        {
            _changed = now;
            for (var i = 0; i < dirty.Length; i++) _rough[i] |= dirty[i];
        }
        else
        {
            if (!_rough.Contains(true) || (now - _changed).TotalMilliseconds < 250) return Result.Nothing;
            sharp = true;
            /* A part at a time, so a change in between is never kept waiting behind a whole sharp screen. */
            var room = Math.Max(across, dirty.Length / 4);
            for (var i = 0; i < dirty.Length && room > 0; i++) if (_rough[i]) { dirty[i] = true; _rough[i] = false; room--; }
        }
        var areas = Join(dirty, across, down, w, h);
        foreach (var a in areas)
            for (var y = a.Y; y < a.Y + a.H; y++) Buffer.BlockCopy(_now, (y * w + a.X) * 4, _sent, (y * w + a.X) * 4, a.W * 4);

        var jpeg = Jpeg.At(sharp ? 92 : Quality);
        var pictures = new byte[areas.Count][];
        Parallel.For(0, areas.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) },
            i =>
            {
                /* The programs on this PC come first: a film here must not make them stutter. */
                var was = Thread.CurrentThread.Priority;
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                try { pictures[i] = jpeg.Encode(_sent, w * 4, areas[i].X, areas[i].Y, areas[i].W, areas[i].H); }
                finally { Thread.CurrentThread.Priority = was; }
            });

        message = new byte[12 + pictures.Sum(p => p.Length + 12) + (moved != null ? 10 : 0)];
        BinaryPrimitives.WriteUInt32LittleEndian(message, number);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(4), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(6), (ushort)h);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(8), (uint)areas.Count);
        var o = 12;
        for (var i = 0; i < areas.Count; i++)
        {
            var a = areas[i];
            foreach (var v in new[] { a.X, a.Y, a.W, a.H }) { BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(o), (ushort)v); o += 2; }
            BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(o), (uint)pictures[i].Length);
            pictures[i].CopyTo(message, o + 4);
            o += 4 + pictures[i].Length;
        }
        /* At the end, and done first by the viewer: this part of the picture it already has, from another height. */
        if (moved is { } s) foreach (var v in new[] { s.X, s.Y, s.W, s.H, s.From }) { BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(o), (ushort)v); o += 2; }
        return Result.Update;
    }

    private readonly record struct Move(int X, int Y, int W, int H, int From);
    private ulong[] _rowsNow = Array.Empty<ulong>(), _rowsSent = Array.Empty<ulong>();

    /// <summary>
    /// A page that scrolled is the picture the viewer has, at another height. Found by rows that are the same somewhere else;
    /// then only what came into view has to be sent. A wrong guess costs time, never a wrong picture: what is compared
    /// afterwards is the viewer's picture as it is after the move.
    /// </summary>
    private Move? Slide(int w, int h)
    {
        /* The columns that changed much; a clock somewhere else doesn't count. */
        var across = (w + Tile - 1) / Tile;
        var changed = new int[across];
        for (var y = 2; y < h; y += 5)
        {
            var at = y * w * 4;
            if (_now.AsSpan(at, w * 4).SequenceEqual(_sent.AsSpan(at, w * 4))) continue;
            for (var t = 0; t < across; t++)
            {
                int from = at + t * Tile * 4, n = Math.Min(Tile, w - t * Tile) * 4;
                if (!_now.AsSpan(from, n).SequenceEqual(_sent.AsSpan(from, n))) changed[t]++;
            }
        }
        var most = changed.Max();
        if (most * 5 < 100) return null;
        int first = Array.FindIndex(changed, c => c * 4 >= most), last = Array.FindLastIndex(changed, c => c * 4 >= most);
        int x = first * Tile, edge = Math.Min(w, (last + 1) * Tile);
        /* A window's edge is hardly ever a tile's edge: to the pixel, or the still border beside it hides the move. */
        int left = edge, right = x;
        for (var y = 2; y < h; y += 5)
        {
            var pixelsNow = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(_now.AsSpan((y * w + x) * 4, (edge - x) * 4));
            var pixelsSent = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(_sent.AsSpan((y * w + x) * 4, (edge - x) * 4));
            var same = pixelsNow.CommonPrefixLength(pixelsSent);
            if (same == pixelsNow.Length) continue;
            left = Math.Min(left, x + same);
            var k = pixelsNow.Length;
            while (k > right - x && pixelsNow[k - 1] == pixelsSent[k - 1]) k--;
            right = Math.Max(right, x + k);
        }
        if (right - left < 32) return null;
        x = left;
        var wide = right - left;
        if (_rowsNow.Length != h) (_rowsNow, _rowsSent) = (new ulong[h], new ulong[h]);
        var where = new Dictionary<ulong, int>(h);
        for (var y = 0; y < h; y++)
        {
            var at = (y * w + x) * 4;
            _rowsNow[y] = Mark(_now.AsSpan(at, wide * 4));
            _rowsSent[y] = Mark(_sent.AsSpan(at, wide * 4));
            /* A row that is there twice (blank paper) says nothing about where it came from. */
            where[_rowsSent[y]] = where.ContainsKey(_rowsSent[y]) ? -1 : y;
        }
        var votes = new Dictionary<int, int>();
        for (var y = 0; y < h; y++)
            if (_rowsNow[y] != _rowsSent[y] && where.TryGetValue(_rowsNow[y], out var from) && from >= 0)
                votes[from - y] = votes.GetValueOrDefault(from - y) + 1;
        if (votes.Count == 0) return null;
        var (by, count) = votes.MaxBy(v => v.Value);
        if (count < 16 || by == 0) return null;
        int best = 0, end = 0, run = 0;
        for (var y = Math.Max(0, -by); y < Math.Min(h, h - by); y++)
        {
            run = _rowsNow[y] == _rowsSent[y + by] ? run + 1 : 0;
            if (run > best) (best, end) = (run, y + 1);
        }
        if (best < 64) return null;
        var m = new Move(x, end - best, wide, best, end - best + by);
        /* The same move in our own copy of what the viewer has, in the order that never reads a row already written over. */
        for (var i = 0; i < m.H; i++)
        {
            var row = by > 0 ? i : m.H - 1 - i;
            Buffer.BlockCopy(_sent, ((m.From + row) * w + x) * 4, _sent, ((m.Y + row) * w + x) * 4, wide * 4);
        }
        return m;
    }

    private static ulong Mark(ReadOnlySpan<byte> row)
    {
        ulong h = 0x9E3779B97F4A7C15;
        foreach (var v in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(row)) h = (System.Numerics.BitOperations.RotateLeft(h, 23) ^ v) * 0xFF51AFD7ED558CCD;
        return h;
    }

    /// <summary>Neighbouring tiles become one picture: along the row first, then rows of the same shape, up to 256 pixels high.</summary>
    internal static List<Area> Join(bool[] dirty, int across, int down, int w, int h)
    {
        var list = new List<Area>();
        var open = new List<int>();
        for (var y = 0; y < down; y++)
        {
            var next = new List<int>();
            for (var x = 0; x < across; x++)
            {
                if (!dirty[y * across + x]) continue;
                var from = x;
                while (x + 1 < across && dirty[y * across + x + 1]) x++;
                int px = from * Tile, pw = Math.Min(w, (x + 1) * Tile) - px, py = y * Tile, ph = Math.Min(h, (y + 1) * Tile) - py;
                var above = open.FindIndex(i => list[i].X == px && list[i].W == pw && list[i].H < 256);
                if (above >= 0)
                {
                    var i = open[above];
                    list[i] = list[i] with { H = list[i].H + ph };
                    next.Add(i);
                }
                else
                {
                    list.Add(new Area(px, py, pw, ph));
                    next.Add(list.Count - 1);
                }
            }
            open = next;
        }
        return list;
    }
}
