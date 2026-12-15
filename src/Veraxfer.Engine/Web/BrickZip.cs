using System.IO.Compression;
using System.Text;

namespace Veraxfer.Engine.Web;

/// <summary>Why a .brickweb file is refused. The short codes are the ones in the shared test files (reasons.json).</summary>
public sealed class BrickWebException : IOException
{
    public string Why { get; }

    public BrickWebException(string why, string what = "") : base(Say(why, what)) => Why = why;

    private static string Say(string why, string what)
    {
        var text = why switch
        {
            "not-zip" => "This isn't a .brickweb file, or it was cut short.",
            "newer" => "This file was made by a newer version. Update VeraXfer to open it.",
            "changed" => "Part of this file was changed or damaged after it was made.",
            "damaged" or "short" => "Part of this file is damaged.",
            _ => "This file breaks the .brickweb rules, so it was not opened.",
        };
        return what.Length == 0 ? $"{text} ({why})" : $"{text} ({why}: {what})";
    }
}

/// <summary>One part of the container, as its directory describes it.</summary>
public sealed record BrickPart(string Name, bool Deflated, uint Crc, long Packed, long Size, long At);

/// <summary>
/// The container of a .brickweb file: a ZIP (ZIP64 when large). .NET's own reader accepts parts that overlap, names
/// given twice and names that lead out, so the directory is read here and everything in it is checked before any part is.
/// Only the directory is held in memory.
/// </summary>
internal static class BrickZip
{
    public const int MaxParts = 200_000;
    public const long MaxDirectory = 64L << 20;

    internal static readonly UTF8Encoding Utf8 = new(false, true);

    private static void ReadAt(FileStream f, long at, Span<byte> into)
    {
        if (at < 0 || at + into.Length > f.Length) throw new BrickWebException("short");
        var done = 0;
        while (done < into.Length)
        {
            var n = RandomAccess.Read(f.SafeFileHandle, into[done..], at + done);
            if (n <= 0) throw new BrickWebException("short");
            done += n;
        }
    }

    private static ushort U16(ReadOnlySpan<byte> b, int at) => BitConverter.ToUInt16(b.Slice(at, 2));
    private static uint U32(ReadOnlySpan<byte> b, int at) => BitConverter.ToUInt32(b.Slice(at, 4));

    private static long U64(ReadOnlySpan<byte> b, int at)
    {
        var n = BitConverter.ToUInt64(b.Slice(at, 8));
        return n <= 1UL << 53 ? (long)n : throw new BrickWebException("size");
    }

    public static Dictionary<string, BrickPart> ReadDirectory(FileStream f)
    {
        var size = f.Length;
        var tail = new byte[Math.Min(size, 65_557)];
        ReadAt(f, size - tail.Length, tail);
        var e = -1;
        /* Its comment must run exactly to the end, so a second end record hidden in a comment is never taken. */
        for (var i = tail.Length - 22; i >= 0; i--)
            if (U32(tail, i) == 0x06054b50 && i + 22 + U16(tail, i + 20) == tail.Length) { e = i; break; }
        if (e < 0) throw new BrickWebException("not-zip");
        if (U16(tail, e + 4) is not (0 or 0xffff)) throw new BrickWebException("split");
        long count = U16(tail, e + 10), length = U32(tail, e + 12), at = U32(tail, e + 16);
        var end = size - tail.Length + e;
        if (count == 0xffff || length == 0xffffffff || at == 0xffffffff)
        {
            if (end < 20) throw new BrickWebException("not-zip");
            var locator = new byte[20];
            ReadAt(f, end - 20, locator);
            if (U32(locator, 0) != 0x07064b50) throw new BrickWebException("not-zip");
            var record = U64(locator, 8);
            if (record + 56 > end) throw new BrickWebException("not-zip");
            var r = new byte[56];
            ReadAt(f, record, r);
            if (U32(r, 0) != 0x06064b50) throw new BrickWebException("not-zip");
            count = U64(r, 32);
            length = U64(r, 40);
            at = U64(r, 48);
            end = record;
        }
        if (count > MaxParts || length > MaxDirectory) throw new BrickWebException("too-many");
        if (at + length != end || count * 46 > length) throw new BrickWebException("directory");

        var b = new byte[length];
        ReadAt(f, at, b);
        var parts = new Dictionary<string, BrickPart>((int)count, StringComparer.Ordinal);
        var o = 0;
        for (var i = 0; i < count; i++)
        {
            if (o + 46 > length || U32(b, o) != 0x02014b50) throw new BrickWebException("directory");
            int flags = U16(b, o + 8), method = U16(b, o + 10), n = U16(b, o + 28), x = U16(b, o + 30), c = U16(b, o + 32);
            if (o + 46 + n + x + c > length) throw new BrickWebException("directory");
            string name;
            try { name = Utf8.GetString(b, o + 46, n); }
            catch (DecoderFallbackException) { throw new BrickWebException("name"); }
            if ((flags & 1) != 0) throw new BrickWebException("locked", name);
            if (method is not (0 or 8)) throw new BrickWebException("method", name);
            long packed = U32(b, o + 20), unpacked = U32(b, o + 24), from = U32(b, o + 42);
            ReadBigSizes(b.AsSpan(o + 46 + n, x), ref unpacked, ref packed, ref from);
            if (!NameOk(name)) throw new BrickWebException("name", name);
            if (parts.ContainsKey(name)) throw new BrickWebException("twice", name);
            /* Deflate cannot shrink anything beyond about 1032 to 1: a part that says so is a bomb. */
            if (method == 0 ? packed != unpacked : unpacked > packed * 1032 + 1024) throw new BrickWebException("bomb", name);
            if (from + 30 + n + packed > at) throw new BrickWebException("directory", name);
            parts[name] = new BrickPart(name, method == 8, U32(b, o + 16), packed, unpacked, from);
            o += 46 + n + x + c;
        }
        if (o != length) throw new BrickWebException("directory");
        /* No two parts may share bytes: a small file that unpacks to a huge one is made that way. */
        BrickPart? before = null;
        foreach (var p in parts.Values.OrderBy(p => p.At))
        {
            if (before != null && before.At + 30 + before.Packed > p.At) throw new BrickWebException("overlap", p.Name);
            before = p;
        }
        return parts;
    }

    private static void ReadBigSizes(ReadOnlySpan<byte> extra, ref long size, ref long packed, ref long at)
    {
        for (var k = 0; k + 4 <= extra.Length;)
        {
            int id = U16(extra, k), l = U16(extra, k + 2);
            if (k + 4 + l > extra.Length) throw new BrickWebException("directory");
            if (id == 1)
            {
                var field = extra.Slice(k + 4, l);
                var q = 0;
                if (size == 0xffffffff) size = Next(field, ref q);
                if (packed == 0xffffffff) packed = Next(field, ref q);
                if (at == 0xffffffff) at = Next(field, ref q);
            }
            k += 4 + l;
        }
    }

    private static long Next(ReadOnlySpan<byte> field, ref int q)
    {
        if (q + 8 > field.Length) throw new BrickWebException("directory");
        q += 8;
        return U64(field, q - 8);
    }

    private static bool NameOk(string name) =>
        name.Length > 0 && name[0] != '/' && !name.Any(c => c is '\\' or ':' or < ' ') && !name.Split('/').Any(p => p is ".." or ".");

    /// <summary>Where a part's bytes begin; its own header must describe the same part.</summary>
    public static long DataAt(FileStream f, BrickPart p)
    {
        var name = Utf8.GetBytes(p.Name);
        var h = new byte[30 + name.Length];
        ReadAt(f, p.At, h);
        if (U32(h, 0) != 0x04034b50 || U16(h, 8) != (p.Deflated ? 8 : 0) || U16(h, 26) != name.Length || !h.AsSpan(30).SequenceEqual(name))
            throw new BrickWebException("header", p.Name);
        return p.At + h.Length + U16(h, 28);
    }

    /// <summary>Copies a part's contents out, never more than the directory said it holds.</summary>
    public static async Task CopyAsync(FileStream f, BrickPart p, Stream to, CancellationToken ct)
    {
        await using var raw = new Window(f, DataAt(f, p), p.Packed);
        await using var source = p.Deflated ? new DeflateStream(raw, CompressionMode.Decompress) : (Stream)raw;
        var buffer = new byte[128 * 1024];
        long got = 0;
        try
        {
            while (true)
            {
                var n = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n == 0) break;
                got += n;
                if (got > p.Size) throw new BrickWebException("bomb", p.Name);
                await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }
        }
        catch (InvalidDataException) { throw new BrickWebException("damaged", p.Name); }
        if (got != p.Size) throw new BrickWebException("damaged", p.Name);
    }

    /// <summary>A stretch of the file, read without moving the file's own position.</summary>
    internal sealed class Window(FileStream file, long start, long length) : Stream
    {
        private long _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _at; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var want = (int)Math.Min(buffer.Length, length - _at);
            if (want <= 0) return 0;
            var n = RandomAccess.Read(file.SafeFileHandle, buffer[..want], start + _at);
            if (n <= 0) throw new BrickWebException("short");
            _at += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// Writes the container from start to end. Every part carries the same date, so the same website always makes the same
/// file. Parts of an earlier file are copied as packed.
/// </summary>
internal sealed class BrickZipWriter(FileStream output)
{
    private readonly List<BrickPart> _parts = new();
    private static readonly uint[] CrcTable = MakeTable();

    private static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    /// <summary>Packed already by their own format: packing again takes time and gains nothing.</summary>
    private static bool WorthPacking(string type) =>
        !((type.StartsWith("image/", StringComparison.Ordinal) && type is not ("image/svg+xml" or "image/bmp" or "image/x-icon"))
          || type.StartsWith("video/", StringComparison.Ordinal) || type.StartsWith("audio/", StringComparison.Ordinal)
          || type.StartsWith("font/woff", StringComparison.Ordinal) || type is "application/zip" or "application/gzip" or "application/pdf");

    public Task AddAsync(string name, byte[] bytes, bool pack, CancellationToken ct) => AddAsync(name, new MemoryStream(bytes), bytes.Length, pack, ct);

    public async Task AddFileAsync(string name, string path, string type, CancellationToken ct)
    {
        await using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true);
        await AddAsync(name, f, f.Length, WorthPacking(type), ct).ConfigureAwait(false);
    }

    private async Task AddAsync(string name, Stream source, long size, bool pack, CancellationToken ct)
    {
        var at = output.Position;
        pack &= size > 0;
        var part = new BrickPart(name, pack, 0, 0, size, at);
        await output.WriteAsync(Header(part, false), ct).ConfigureAwait(false);
        var data = output.Position;
        var crc = 0u;
        if (pack)
        {
            await using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
                crc = await PumpAsync(source, deflate, size, ct).ConfigureAwait(false);
            if (output.Position - data >= size)
            {
                /* Packing gained nothing: written again as it is. */
                output.Position = data;
                output.SetLength(data);
                source.Position = 0;
                pack = false;
            }
        }
        if (!pack) crc = await PumpAsync(source, output, size, ct).ConfigureAwait(false);
        var end = output.Position;
        part = part with { Deflated = pack, Crc = crc, Packed = end - data };
        output.Position = at;
        await output.WriteAsync(Header(part, false), ct).ConfigureAwait(false);
        output.Position = end;
        _parts.Add(part);
    }

    private static async Task<uint> PumpAsync(Stream from, Stream to, long size, CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        var crc = 0xffffffffu;
        long total = 0;
        int n;
        while ((n = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            for (var i = 0; i < n; i++) crc = CrcTable[(byte)(crc ^ buffer[i])] ^ (crc >> 8);
            await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            total += n;
        }
        return total == size ? crc ^ 0xffffffff : throw new IOException("A file changed while it was being packed.");
    }

    /// <summary>A part of another .brickweb file, copied as it is packed there.</summary>
    public async Task CarryAsync(string name, FileStream from, BrickPart was, CancellationToken ct)
    {
        var part = was with { Name = name, At = output.Position };
        await using var raw = new BrickZip.Window(from, BrickZip.DataAt(from, was), was.Packed);
        await output.WriteAsync(Header(part, false), ct).ConfigureAwait(false);
        await raw.CopyToAsync(output, ct).ConfigureAwait(false);
        _parts.Add(part);
    }

    private static byte[] Header(BrickPart p, bool central)
    {
        var name = BrickZip.Utf8.GetBytes(p.Name);
        var big = p.Size >= uint.MaxValue || p.Packed >= uint.MaxValue || (central && p.At >= uint.MaxValue);
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(central ? 0x02014b50u : 0x04034b50u);
        if (central) w.Write((ushort)45);
        w.Write((ushort)(big ? 45 : 20));
        w.Write((ushort)0x800);
        w.Write((ushort)(p.Deflated ? 8 : 0));
        w.Write((ushort)0);
        w.Write((ushort)0x21);
        w.Write(p.Crc);
        w.Write(big ? uint.MaxValue : (uint)p.Packed);
        w.Write(big ? uint.MaxValue : (uint)p.Size);
        w.Write((ushort)name.Length);
        w.Write((ushort)(big ? (central ? 28 : 20) : 0));
        if (central)
        {
            w.Write(new byte[10]);
            w.Write(big ? uint.MaxValue : (uint)p.At);
        }
        w.Write(name);
        if (big)
        {
            w.Write((ushort)1);
            w.Write((ushort)(central ? 24 : 16));
            w.Write(p.Size);
            w.Write(p.Packed);
            if (central) w.Write(p.At);
        }
        w.Flush();
        return ms.ToArray();
    }

    public async Task EndAsync(CancellationToken ct)
    {
        var at = output.Position;
        foreach (var p in _parts) await output.WriteAsync(Header(p, true), ct).ConfigureAwait(false);
        var after = output.Position;
        long length = after - at, n = _parts.Count;
        var big = n >= 0xffff || at >= uint.MaxValue || length >= uint.MaxValue;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        if (big)
        {
            w.Write(0x06064b50u);
            w.Write(44L);
            w.Write((ushort)45);
            w.Write((ushort)45);
            w.Write(0L);
            w.Write(n);
            w.Write(n);
            w.Write(length);
            w.Write(at);
            w.Write(0x07064b50u);
            w.Write(0u);
            w.Write(after);
            w.Write(1u);
        }
        w.Write(0x06054b50u);
        w.Write(0u);
        w.Write(big ? (ushort)0xffff : (ushort)n);
        w.Write(big ? (ushort)0xffff : (ushort)n);
        w.Write(big ? uint.MaxValue : (uint)length);
        w.Write(big ? uint.MaxValue : (uint)at);
        w.Write((ushort)0);
        w.Flush();
        await output.WriteAsync(ms.ToArray(), ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }
}
