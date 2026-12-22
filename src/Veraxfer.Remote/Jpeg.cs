namespace Veraxfer.Remote;

/// <summary>
/// A baseline JPEG encoder for pieces of the screen. Full colour resolution (4:4:4), because halved colour smears small
/// coloured text. Plain managed code: the same on every PC, no graphics driver or codec to depend on.
/// </summary>
internal sealed class Jpeg
{
    private static readonly byte[] ZigZag =
    {
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    };
    private static readonly byte[] LumaQuant =
    {
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
    };
    private static readonly byte[] ChromaQuant =
    {
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    };
    private static readonly byte[] DcLumaBits = { 0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0 };
    private static readonly byte[] DcChromaBits = { 0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0 };
    private static readonly byte[] DcValues = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };
    private static readonly byte[] AcLumaBits = { 0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d };
    private static readonly byte[] AcLumaValues = Convert.FromHexString(
        "01020300041105122131410613516107227114328191A1082342B1C11552D1F02433627282090A161718191A25262728292A3435363738393A43444546474849" +
        "4A535455565758595A636465666768696A737475767778797A838485868788898A92939495969798999AA2A3A4A5A6A7A8A9AAB2B3B4B5B6B7B8B9BAC2C3C4C5" +
        "C6C7C8C9CAD2D3D4D5D6D7D8D9DAE1E2E3E4E5E6E7E8E9EAF1F2F3F4F5F6F7F8F9FA");
    private static readonly byte[] AcChromaBits = { 0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77 };
    private static readonly byte[] AcChromaValues = Convert.FromHexString(
        "000102031104052131061241510761711322328108144291A1B1C109233352F0156272D10A162434E125F11718191A262728292A35363738393A434445464748" +
        "494A535455565758595A636465666768696A737475767778797A82838485868788898A92939495969798999AA2A3A4A5A6A7A8A9AAB2B3B4B5B6B7B8B9BAC2C3" +
        "C4C5C6C7C8C9CAD2D3D4D5D6D7D8D9DAE2E3E4E5E6E7E8E9EAF2F3F4F5F6F7F8F9FA");

    private static readonly (ushort Code, byte Length)[] DcLuma = Codes(DcLumaBits, DcValues), DcChroma = Codes(DcChromaBits, DcValues),
        AcLuma = Codes(AcLumaBits, AcLumaValues), AcChroma = Codes(AcChromaBits, AcChromaValues);

    private static (ushort, byte)[] Codes(byte[] bits, byte[] values)
    {
        var t = new (ushort, byte)[256];
        var code = 0;
        var k = 0;
        for (var length = 1; length <= 16; length++, code <<= 1)
            for (var i = 0; i < bits[length - 1]; i++) t[values[k++]] = ((ushort)code++, (byte)length);
        return t;
    }

    private readonly byte[] _head;
    private readonly float[] _luma = new float[64], _chroma = new float[64];

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, Jpeg> ByQuality = new();
    public static Jpeg At(int quality) => ByQuality.GetOrAdd(Math.Clamp(quality, 10, 95), q => new Jpeg(q));

    private Jpeg(int quality)
    {
        var scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
        var head = new MemoryStream();
        head.Write(new byte[] { 0xff, 0xd8, 0xff, 0xe0, 0, 16, 0x4a, 0x46, 0x49, 0x46, 0, 1, 1, 0, 0, 1, 0, 1, 0, 0 });
        double[] aan = { 1, 1.387039845, 1.306562965, 1.175875602, 1, 0.785694958, 0.541196100, 0.275899379 };
        for (var table = 0; table < 2; table++)
        {
            head.Write(new byte[] { 0xff, 0xdb, 0, 67, (byte)table });
            var source = table == 0 ? LumaQuant : ChromaQuant;
            var divide = table == 0 ? _luma : _chroma;
            var q = source.Select(v => (byte)Math.Clamp((v * scale + 50) / 100, 1, 255)).ToArray();
            for (var i = 0; i < 64; i++) head.WriteByte(q[ZigZag[i]]);
            for (var i = 0; i < 64; i++) divide[i] = (float)(1 / (q[i] * aan[i >> 3] * aan[i & 7] * 8));
        }
        foreach (var (id, bits, values) in new[] { (0x00, DcLumaBits, DcValues), (0x10, AcLumaBits, AcLumaValues), (0x01, DcChromaBits, DcValues), (0x11, AcChromaBits, AcChromaValues) })
        {
            var length = 19 + values.Length;
            head.Write(new byte[] { 0xff, 0xc4, (byte)(length >> 8), (byte)length, (byte)id });
            head.Write(bits);
            head.Write(values);
        }
        _head = head.ToArray();
    }

    /// <summary>One rectangle of a 32-bit BGRX picture.</summary>
    public byte[] Encode(byte[] pixels, int stride, int x, int y, int w, int h)
    {
        var o = new Writer(_head.Length + w * h / 4 + 256);
        o.Bytes(_head);
        o.Bytes(new byte[]
        {
            0xff, 0xc0, 0, 17, 8, (byte)(h >> 8), (byte)h, (byte)(w >> 8), (byte)w, 3, 1, 0x11, 0, 2, 0x11, 1, 3, 0x11, 1,
            0xff, 0xda, 0, 12, 3, 1, 0, 2, 0x11, 3, 0x11, 0, 63, 0,
        });
        Span<float> luma = stackalloc float[64], blue = stackalloc float[64], red = stackalloc float[64];
        int lastY = 0, lastB = 0, lastR = 0;
        for (var by = 0; by < h; by += 8)
            for (var bx = 0; bx < w; bx += 8)
            {
                /* Most of a screen is plain: one colour needs no transform, and grey needs no colour parts. */
                var plain = bx + 8 <= w && by + 8 <= h ? Look(pixels, (y + by) * stride + (x + bx) * 4, stride) : Kind.Colour;
                if (plain == Kind.Flat)
                {
                    var p = (y + by) * stride + (x + bx) * 4;
                    float b = pixels[p], g = pixels[p + 1], r = pixels[p + 2];
                    lastY = Flat(ref o, 0.299f * r + 0.587f * g + 0.114f * b - 128f, _luma, lastY, DcLuma, AcLuma);
                    lastB = Flat(ref o, -0.168736f * r - 0.331264f * g + 0.5f * b, _chroma, lastB, DcChroma, AcChroma);
                    lastR = Flat(ref o, 0.5f * r - 0.418688f * g - 0.081312f * b, _chroma, lastR, DcChroma, AcChroma);
                    continue;
                }
                for (var j = 0; j < 8; j++)
                {
                    var row = (y + Math.Min(by + j, h - 1)) * stride;
                    for (var i = 0; i < 8; i++)
                    {
                        var p = row + (x + Math.Min(bx + i, w - 1)) * 4;
                        float b = pixels[p], g = pixels[p + 1], r = pixels[p + 2];
                        var k = j * 8 + i;
                        luma[k] = 0.299f * r + 0.587f * g + 0.114f * b - 128f;
                        blue[k] = -0.168736f * r - 0.331264f * g + 0.5f * b;
                        red[k] = 0.5f * r - 0.418688f * g - 0.081312f * b;
                    }
                }
                lastY = Block(ref o, luma, _luma, lastY, DcLuma, AcLuma);
                if (plain == Kind.Grey)
                {
                    lastB = Flat(ref o, 0, _chroma, lastB, DcChroma, AcChroma);
                    lastR = Flat(ref o, 0, _chroma, lastR, DcChroma, AcChroma);
                    continue;
                }
                lastB = Block(ref o, blue, _chroma, lastB, DcChroma, AcChroma);
                lastR = Block(ref o, red, _chroma, lastR, DcChroma, AcChroma);
            }
        o.Flush();
        o.Bytes(new byte[] { 0xff, 0xd9 });
        return o.ToArray();
    }

    private enum Kind { Flat, Grey, Colour }

    private static Kind Look(byte[] pixels, int at, int stride)
    {
        var first = System.Runtime.InteropServices.MemoryMarshal.Read<uint>(pixels.AsSpan(at)) & 0xffffff;
        bool flat = true, grey = true;
        for (var j = 0; j < 8; j++)
            foreach (var v in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(pixels.AsSpan(at + j * stride, 32)))
            {
                flat &= (v & 0xffffff) == first;
                grey &= ((v ^ (v >> 8)) & 0xffff) == 0;
            }
        return flat ? Kind.Flat : grey ? Kind.Grey : Kind.Colour;
    }

    /// <summary>A block of one value: its average, and nothing else.</summary>
    private static int Flat(ref Writer o, float value, float[] divide, int last, (ushort Code, byte Length)[] dc, (ushort Code, byte Length)[] ac)
    {
        var f = value * 64 * divide[0];
        var v = (int)(f < 0 ? f - 0.5f : f + 0.5f);
        First(ref o, v - last, dc);
        o.Bits(ac[0].Code, ac[0].Length);
        return v;
    }

    private static void First(ref Writer o, int diff, (ushort Code, byte Length)[] dc)
    {
        var size = Size(diff);
        o.Bits(dc[size].Code, dc[size].Length);
        if (size > 0) o.Bits(diff < 0 ? diff - 1 + (1 << size) : diff, size);
    }

    private static int Block(ref Writer o, Span<float> d, float[] divide, int last, (ushort Code, byte Length)[] dc, (ushort Code, byte Length)[] ac)
    {
        for (var i = 0; i < 64; i += 8) Dct(ref d[i], ref d[i + 1], ref d[i + 2], ref d[i + 3], ref d[i + 4], ref d[i + 5], ref d[i + 6], ref d[i + 7]);
        for (var i = 0; i < 8; i++) Dct(ref d[i], ref d[i + 8], ref d[i + 16], ref d[i + 24], ref d[i + 32], ref d[i + 40], ref d[i + 48], ref d[i + 56]);
        Span<int> v = stackalloc int[64];
        var end = 0;
        for (var i = 0; i < 64; i++)
        {
            var z = ZigZag[i];
            var f = d[z] * divide[z];
            v[i] = (int)(f < 0 ? f - 0.5f : f + 0.5f);
            if (v[i] != 0) end = i;
        }
        First(ref o, v[0] - last, dc);
        var zeros = 0;
        for (var i = 1; i <= end; i++)
        {
            if (v[i] == 0) { zeros++; continue; }
            for (; zeros > 15; zeros -= 16) o.Bits(ac[0xf0].Code, ac[0xf0].Length);
            var size = Size(v[i]);
            var symbol = (zeros << 4) | size;
            o.Bits(ac[symbol].Code, ac[symbol].Length);
            o.Bits(v[i] < 0 ? v[i] - 1 + (1 << size) : v[i], size);
            zeros = 0;
        }
        if (end < 63) o.Bits(ac[0].Code, ac[0].Length);
        return v[0];
    }

    private static int Size(int v) => 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)Math.Abs(v));

    /// <summary>One row or column of the AAN cosine transform; its scale factors are part of the dividing table.</summary>
    private static void Dct(ref float d0, ref float d1, ref float d2, ref float d3, ref float d4, ref float d5, ref float d6, ref float d7)
    {
        float t0 = d0 + d7, t7 = d0 - d7, t1 = d1 + d6, t6 = d1 - d6, t2 = d2 + d5, t5 = d2 - d5, t3 = d3 + d4, t4 = d3 - d4;
        float a = t0 + t3, b = t0 - t3, c = t1 + t2, e = t1 - t2;
        d0 = a + c;
        d4 = a - c;
        var z1 = (e + b) * 0.707106781f;
        d2 = b + z1;
        d6 = b - z1;
        a = t4 + t5;
        c = t5 + t6;
        e = t6 + t7;
        var z5 = (a - e) * 0.382683433f;
        var z2 = 0.541196100f * a + z5;
        var z4 = 1.306562965f * e + z5;
        var z3 = c * 0.707106781f;
        float z11 = t7 + z3, z13 = t7 - z3;
        d5 = z13 + z2;
        d3 = z13 - z2;
        d1 = z11 + z4;
        d7 = z11 - z4;
    }

    private struct Writer(int room)
    {
        private byte[] _b = new byte[room];
        private int _n;
        private uint _bits;
        private int _held;

        public void Bytes(byte[] b)
        {
            Room(b.Length);
            b.CopyTo(_b, _n);
            _n += b.Length;
        }

        private void Room(int more)
        {
            if (_n + more > _b.Length) Array.Resize(ref _b, Math.Max(_b.Length * 2, _n + more));
        }

        public void Bits(int value, int count)
        {
            _bits = (_bits << count) | (uint)(value & ((1 << count) - 1));
            _held += count;
            if (_held < 8) return;
            Room(8);
            while (_held >= 8)
            {
                var b = (byte)(_bits >> (_held - 8));
                _b[_n++] = b;
                if (b == 0xff) _b[_n++] = 0;
                _held -= 8;
            }
        }

        public void Flush() { if (_held > 0) Bits(0x7f, 8 - _held); }
        public readonly byte[] ToArray() => _b.AsSpan(0, _n).ToArray();
    }
}
