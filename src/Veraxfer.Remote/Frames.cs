using System.Buffers.Binary;

namespace Veraxfer.Remote;

/// <summary>Gives the screen as 32-bit BGRX rows, top first.</summary>
internal interface IScreen
{
    /// <summary>Copies the screen now. False when it can't be seen (locked, or Windows is asking for an administrator).</summary>
    bool Grab(ref byte[] pixels, out int width, out int height);
    /// <summary>Where the pointer is, as parts of the width and height.</summary>
    (double X, double Y) Pointer { get; }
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
            i => pictures[i] = jpeg.Encode(_sent, w * 4, areas[i].X, areas[i].Y, areas[i].W, areas[i].H));

        message = new byte[12 + pictures.Sum(p => p.Length + 12)];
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
        return Result.Update;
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
