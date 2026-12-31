// The drawing calls VeraXfer's window makes (System.Drawing), done by Skia. Only what the app uses.
#nullable disable
using System.Buffers.Binary;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using SkiaSharp;

namespace System.Drawing.Drawing2D
{
    public enum SmoothingMode { Default, HighSpeed, HighQuality, None, AntiAlias }
    public enum LineCap { Flat, Square, Round }
    public enum LineJoin { Miter, Bevel, Round }
    public enum DashStyle { Solid, Dash, Dot, DashDot, DashDotDot, Custom }
    public enum CombineMode { Replace, Intersect, Union, Xor, Exclude, Complement }
    public enum HatchStyle { Horizontal, Vertical, ForwardDiagonal, BackwardDiagonal, Cross, DiagonalCross, LightUpwardDiagonal, WideUpwardDiagonal, Percent50, LightDownwardDiagonal, WideDownwardDiagonal }
    public enum LinearGradientMode { Horizontal, Vertical, ForwardDiagonal, BackwardDiagonal }

    public sealed class GraphicsState { internal List<Region> Clips; internal SKMatrix Matrix; internal SmoothingMode Smooth; internal TextRenderingHint Hint; }

    public sealed class GraphicsPath : IDisposable
    {
        internal readonly SKPath P = new() { FillType = SKPathFillType.EvenOdd };
        private bool _fresh = true;
        private void To(float x, float y) { if (_fresh) { P.MoveTo(x, y); _fresh = false; } else P.LineTo(x, y); }
        public void StartFigure() => _fresh = true;
        public void CloseFigure() { P.Close(); _fresh = true; }
        public void AddArc(float x, float y, float w, float h, float start, float sweep)
        {
            if (Math.Abs(sweep) >= 360) { P.AddOval(new SKRect(x, y, x + w, y + h)); _fresh = true; return; }
            P.ArcTo(new SKRect(x, y, x + w, y + h), start, sweep, _fresh);
            _fresh = false;
        }
        public void AddArc(RectangleF r, float start, float sweep) => AddArc(r.X, r.Y, r.Width, r.Height, start, sweep);
        public void AddLine(float x1, float y1, float x2, float y2) { To(x1, y1); P.LineTo(x2, y2); }
        public void AddLine(PointF a, PointF b) => AddLine(a.X, a.Y, b.X, b.Y);
        public void AddLines(PointF[] p) { foreach (var q in p) To(q.X, q.Y); }
        public void AddRectangle(RectangleF r) { P.AddRect(Graphics.R(r)); _fresh = true; }
        public void AddEllipse(RectangleF r) { P.AddOval(Graphics.R(r)); _fresh = true; }
        public void AddPolygon(PointF[] p) { _fresh = true; AddLines(p); CloseFigure(); }
        public void Dispose() => P.Dispose();
    }

    public sealed class LinearGradientBrush : Brush
    {
        private readonly PointF _a, _b;
        private readonly Color _from, _to;
        public LinearGradientBrush(PointF a, PointF b, Color from, Color to) => (_a, _b, _from, _to) = (a, b, from, to);
        public LinearGradientBrush(Point a, Point b, Color from, Color to) : this((PointF)a, (PointF)b, from, to) { }
        public LinearGradientBrush(RectangleF r, Color from, Color to, LinearGradientMode mode) : this(r.Location, mode == LinearGradientMode.Horizontal ? new PointF(r.Right, r.Top) : mode == LinearGradientMode.Vertical ? new PointF(r.Left, r.Bottom) : new PointF(r.Right, r.Bottom), from, to) { }
        public LinearGradientBrush(Rectangle r, Color from, Color to, LinearGradientMode mode) : this((RectangleF)r, from, to, mode) { }
        public LinearGradientBrush(RectangleF r, Color from, Color to, float angle) : this(r, from, to, angle is >= 45 and < 135 ? LinearGradientMode.Vertical : LinearGradientMode.Horizontal) { }
        public LinearGradientBrush(Rectangle r, Color from, Color to, float angle) : this((RectangleF)r, from, to, angle) { }
        internal override void On(SKPaint p) => p.Shader = SKShader.CreateLinearGradient(new SKPoint(_a.X, _a.Y), new SKPoint(_b.X, _b.Y), [Graphics.C(_from), Graphics.C(_to)], SKShaderTileMode.Clamp);
    }

    public sealed class HatchBrush : Brush
    {
        private readonly HatchStyle _style;
        private readonly Color _fore, _back;
        public HatchBrush(HatchStyle style, Color fore, Color back) => (_style, _fore, _back) = (style, fore, back);
        public HatchBrush(HatchStyle style, Color fore) : this(style, fore, Color.Black) { }
        internal override void On(SKPaint p)
        {
            using var rec = new SKPictureRecorder();
            var k = rec.BeginRecording(new SKRect(0, 0, 8, 8));
            k.Clear(Graphics.C(_back));
            using var line = new SKPaint { Color = Graphics.C(_fore), StrokeWidth = _style is HatchStyle.WideUpwardDiagonal or HatchStyle.WideDownwardDiagonal ? 3 : 1.2f, IsAntialias = true };
            var down = _style is HatchStyle.ForwardDiagonal or HatchStyle.LightDownwardDiagonal or HatchStyle.WideDownwardDiagonal;
            for (var i = -8; i <= 8; i += 8)
                if (_style == HatchStyle.Horizontal) k.DrawLine(0, 4, 8, 4, line);
                else if (_style == HatchStyle.Vertical) k.DrawLine(4, 0, 4, 8, line);
                else if (down) k.DrawLine(i - 1, -1, i + 9, 9, line);
                else k.DrawLine(i - 1, 9, i + 9, -1, line);
            using var pic = rec.EndRecording();
            p.Shader = SKShader.CreatePicture(pic, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, SKMatrix.Identity, new SKRect(0, 0, 8, 8));
        }
    }
}

namespace System.Drawing.Text
{
    public enum TextRenderingHint { SystemDefault, SingleBitPerPixelGridFit, SingleBitPerPixel, AntiAliasGridFit, AntiAlias, ClearTypeGridFit }

    public abstract class FontCollection : IDisposable { public abstract FontFamily[] Families { get; } public void Dispose() { } }

    public sealed class InstalledFontCollection : FontCollection
    {
        /* The icon font counts as installed under the name the app looks for: it comes with the program. */
        private static readonly Lazy<FontFamily[]> All = new(() => SKFontManager.Default.GetFontFamilies().Select(n => new FontFamily(n, null)).Append(new FontFamily(FontFamily.Icons, null)).ToArray());
        public override FontFamily[] Families => All.Value;
    }

    /// <summary>The fonts inside the program, by the name Windows gives them ("Barlow SemiBold"), a family's bold beside its regular.</summary>
    public sealed class PrivateFontCollection : FontCollection
    {
        private readonly Dictionary<string, FontFamily> _all = new(StringComparer.Ordinal);
        public void AddMemoryFont(IntPtr mem, int length)
        {
            using var d = SKData.CreateCopy(mem, (ulong)length);
            var t = SKTypeface.FromData(d);
            if (t == null) return;
            var n = NameOf(t);
            if (!_all.TryGetValue(n, out var f)) _all[n] = f = new FontFamily(n, null);
            f.Put(t, t.FontWeight >= 700 && n is "Barlow Semi Condensed" or "Barlow");
        }
        public override FontFamily[] Families => _all.Values.ToArray();

        /// <summary>The family name in the font's own table (name 1), as Windows reads it.</summary>
        internal static string NameOf(SKTypeface t)
        {
            if (!t.TryGetTableData(0x6E616D65, out var b) || b.Length < 6) return t.FamilyName;
            int n = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(2)), at = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(4));
            for (var i = 0; i < n; i++)
            {
                var r = b.AsSpan(6 + 12 * i, 12);
                if (BinaryPrimitives.ReadUInt16BigEndian(r) == 3 && BinaryPrimitives.ReadUInt16BigEndian(r[6..]) == 1)
                    return System.Text.Encoding.BigEndianUnicode.GetString(b, at + BinaryPrimitives.ReadUInt16BigEndian(r[10..]), BinaryPrimitives.ReadUInt16BigEndian(r[8..]));
            }
            return t.FamilyName;
        }
    }
}

namespace System.Drawing
{
    [Flags] public enum FontStyle { Regular = 0, Bold = 1, Italic = 2, Underline = 4, Strikeout = 8 }
    public enum GraphicsUnit { World, Display, Pixel, Point }
    public enum StringTrimming { None, Character, Word, EllipsisCharacter, EllipsisWord, EllipsisPath }
    public enum StringAlignment { Near, Center, Far }
    [Flags] public enum StringFormatFlags { DirectionRightToLeft = 1, NoWrap = 4096, NoClip = 16384 }
    public sealed class StringFormat : IDisposable
    {
        public StringAlignment Alignment { get; set; }
        public StringAlignment LineAlignment { get; set; }
        public StringTrimming Trimming { get; set; }
        public StringFormatFlags FormatFlags { get; set; }
        public void Dispose() { }
    }
    public enum ContentAlignment { TopLeft = 1, TopCenter = 2, TopRight = 4, MiddleLeft = 16, MiddleCenter = 32, MiddleRight = 64, BottomLeft = 256, BottomCenter = 512, BottomRight = 1024 }

    public sealed class FontFamily
    {
        internal const string Icons = "Segoe Fluent Icons";
        /* Windows' own faces, by what they are used for; whatever this system has stands in for them. */
        private static readonly string[] Mono = ["JetBrains Mono", "DejaVu Sans Mono", "Noto Sans Mono", "Liberation Mono", "Ubuntu Mono", "monospace"], Sans = ["Noto Sans", "Cantarell", "Ubuntu", "DejaVu Sans", "Liberation Sans", "sans-serif"];
        public string Name { get; }
        private SKTypeface _reg, _bold;

        internal FontFamily(string name, SKTypeface t) => (Name, _reg) = (name, t);
        public FontFamily(string name)
        {
            Name = name;
            if (name == Icons) { _reg = IconFont.Value; return; }
            var tries = name is "Consolas" or "Courier New" || name.StartsWith("Cascadia", StringComparison.Ordinal) ? Mono : new[] { name }.Concat(Sans);
            foreach (var n in tries)
            {
                _reg = SKFontManager.Default.MatchFamily(n, SKFontStyle.Normal);
                if (_reg == null) continue;
                _bold = SKFontManager.Default.MatchFamily(n, SKFontStyle.Bold);
                break;
            }
            _reg ??= SKTypeface.Default;
        }

        private static readonly Lazy<SKTypeface> IconFont = new(() =>
        {
            using var s = typeof(FontFamily).Assembly.GetManifestResourceStream("VeraXfer.icons");
            return s == null ? SKTypeface.Default : SKTypeface.FromStream(s);
        });

        internal void Put(SKTypeface t, bool bold) { if (bold) _bold = t; else _reg = t; }
        internal SKTypeface Face(FontStyle s) => (s & FontStyle.Bold) != 0 ? _bold ?? _reg : _reg ?? _bold;
        internal bool Fake(FontStyle s) => (s & FontStyle.Bold) != 0 && _bold == null;
        public bool IsStyleAvailable(FontStyle s) => (s & FontStyle.Bold) != 0 ? _bold != null : _reg != null;
        internal float Asc(FontStyle s) => Metrics(Face(s)).A;
        internal float Line(FontStyle s) => Metrics(Face(s)).L;

        private static readonly Dictionary<IntPtr, (float A, float L)> Kept = new();
        /// <summary>Per em: the ascent and the line, from the same tables Windows uses (OS/2's win heights, hhea's gap).</summary>
        private static (float A, float L) Metrics(SKTypeface t)
        {
            lock (Kept)
            {
                if (Kept.TryGetValue(t.Handle, out var m)) return m;
                m = (0.95f, 1.2f);
                float em = t.UnitsPerEm;
                if (t.TryGetTableData(0x4F532F32, out var o) && o.Length >= 78 && t.TryGetTableData(0x68686561, out var h) && h.Length >= 10)
                {
                    float wa = BinaryPrimitives.ReadUInt16BigEndian(o.AsSpan(74)), wd = BinaryPrimitives.ReadUInt16BigEndian(o.AsSpan(76));
                    float ha = BinaryPrimitives.ReadInt16BigEndian(h.AsSpan(4)), hd = -BinaryPrimitives.ReadInt16BigEndian(h.AsSpan(6)), hg = BinaryPrimitives.ReadInt16BigEndian(h.AsSpan(8));
                    m = (wa / em, (wa + wd + Math.Max(0, hg - (wa + wd - ha - hd))) / em);
                }
                return Kept[t.Handle] = m;
            }
        }
    }

    public sealed class Font : IDisposable
    {
        public FontFamily FontFamily { get; }
        /// <summary>In pixels. The app gives points: 96 dots to the inch, as Windows counts at 100%; the screen's own scale comes on top.</summary>
        internal float Size { get; }
        public float SizeInPoints => Size * 72 / 96;
        public FontStyle Style { get; }
        public Font(FontFamily f, float size, FontStyle s = FontStyle.Regular, GraphicsUnit u = GraphicsUnit.Point) => (FontFamily, Size, Style) = (f, u == GraphicsUnit.Pixel ? size : size * 96 / 72, s);
        public Font(string f, float size, FontStyle s = FontStyle.Regular, GraphicsUnit u = GraphicsUnit.Point) : this(new FontFamily(f), size, s, u) { }
        public Font(Font f, FontStyle s) => (FontFamily, Size, Style) = (f.FontFamily, f.Size, s);
        public string Name => FontFamily.Name;
        public bool Bold => (Style & FontStyle.Bold) != 0;
        public int Height => (int)Math.Ceiling(GetHeight());
        public float GetHeight() => Size * FontFamily.Line(Style);
        public float GetHeight(Graphics g) => GetHeight();
        public void Dispose() { }
    }

    public abstract class Brush : IDisposable { internal abstract void On(SKPaint p); public void Dispose() { } }
    public sealed class SolidBrush(Color c) : Brush { public Color Color { get; set; } = c; internal override void On(SKPaint p) => p.Color = Graphics.C(Color); }

    public sealed class Pen : IDisposable
    {
        private readonly Brush _brush;
        public Color Color { get; set; }
        public float Width { get; set; }
        public LineCap StartCap { get; set; }
        public LineCap EndCap { get; set; }
        public LineJoin LineJoin { get; set; }
        public DashStyle DashStyle { get; set; }
        public float[] DashPattern { get; set; }
        public Pen(Color c, float w = 1) => (Color, Width) = (c, w);
        public Pen(Brush b, float w = 1) => (_brush, Width) = (b, w);
        public void Dispose() { }
        internal SKPaint Paint(bool aa)
        {
            var p = new SKPaint
            {
                Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(Width, 0.5f), IsAntialias = aa,
                StrokeCap = StartCap == LineCap.Round || EndCap == LineCap.Round ? SKStrokeCap.Round : StartCap == LineCap.Square ? SKStrokeCap.Square : SKStrokeCap.Butt,
                StrokeJoin = LineJoin == LineJoin.Round ? SKStrokeJoin.Round : LineJoin == LineJoin.Bevel ? SKStrokeJoin.Bevel : SKStrokeJoin.Miter,
            };
            if (_brush != null) _brush.On(p); else p.Color = Graphics.C(Color);
            var d = DashPattern ?? (DashStyle == DashStyle.Dash ? [3, 1] : DashStyle == DashStyle.Dot ? [1, 1] : null);
            if (d is { Length: > 0 })
            {
                if (d.Length % 2 == 1) d = [.. d, .. d];
                using var e = SKPathEffect.CreateDash(d.Select(v => v * p.StrokeWidth).ToArray(), 0);
                p.PathEffect = e;
            }
            return p;
        }
    }

    public sealed class Region : IDisposable
    {
        internal SKPath P;
        internal bool Out;
        public Region() { }
        public Region(RectangleF r) { P = new SKPath(); P.AddRect(Graphics.R(r)); }
        public Region(Rectangle r) : this((RectangleF)r) { }
        public Region(GraphicsPath p) => P = new SKPath(p.P);
        internal List<Region> All;
        public void Dispose() { }
    }

    public class Image : IDisposable
    {
        internal SKBitmap B;
        public int Width => B.Width;
        public int Height => B.Height;
        public Size Size => new(Width, Height);
        public void Dispose() => B?.Dispose();
    }
    public sealed class Bitmap : Image { public Bitmap(int w, int h) => B = new SKBitmap(w, h); }

    public sealed class Icon : IDisposable
    {
        internal byte[] Data;
        public Icon(IO.Stream s) { using var m = new IO.MemoryStream(); s.CopyTo(m); Data = m.ToArray(); }
        internal Icon(byte[] d) => Data = d;
        public void Dispose() { }
        /// <summary>The largest picture in it. An .ico is a list of PNGs or bitmaps; VeraXfer's holds PNGs.</summary>
        internal byte[] Png()
        {
            if (Data == null || Data.Length < 22) return null;
            int n = BitConverter.ToUInt16(Data, 4), best = -1, size = -1;
            for (var i = 0; i < n && 6 + 16 * i + 16 <= Data.Length; i++)
            {
                int w = Data[6 + 16 * i] is 0 ? 256 : Data[6 + 16 * i], at = BitConverter.ToInt32(Data, 6 + 16 * i + 12);
                if (w > size && at + 8 < Data.Length && Data[at] == 0x89 && Data[at + 1] == 'P') (size, best) = (w, i);
            }
            if (best < 0) return null;
            return Data.AsSpan(BitConverter.ToInt32(Data, 6 + 16 * best + 12), BitConverter.ToInt32(Data, 6 + 16 * best + 8)).ToArray();
        }
    }
    public static class SystemIcons { public static Icon Application { get; } = new(Array.Empty<byte>()); public static Icon Information => Application; public static Icon Warning => Application; public static Icon Error => Application; }

    public interface IDeviceContext : IDisposable { }

    public sealed class Graphics : IDeviceContext
    {
        internal readonly SKCanvas K;
        private readonly int _base;
        private readonly SKMatrix _start;
        private readonly SKPictureRecorder _own;
        private List<Region> _clips = new();
        private SKMatrix _m = SKMatrix.Identity;

        internal Graphics(SKCanvas k)
        {
            K = k;
            _start = k.TotalMatrix;
            _base = k.Save();
            k.Save();
        }

        /// <summary>For measuring only: what is drawn here is seen nowhere.</summary>
        internal static Graphics Nowhere()
        {
            var r = new SKPictureRecorder();
            return new Graphics(r.BeginRecording(new SKRect(0, 0, 1, 1)), r);
        }
        private Graphics(SKCanvas k, SKPictureRecorder own) : this(k) => _own = own;
        public static Graphics FromImage(Image b) => new(new SKCanvas(b.B));

        public void Dispose()
        {
            if (_own != null) { using var _ = _own.EndRecording(); _own.Dispose(); return; }
            K.RestoreToCount(_base);
        }

        public SmoothingMode SmoothingMode { get; set; } = SmoothingMode.None;
        public TextRenderingHint TextRenderingHint { get; set; }
        public float DpiX => 96;
        public float DpiY => 96;
        private bool AA => SmoothingMode is SmoothingMode.AntiAlias or SmoothingMode.HighQuality;
        internal static SKColor C(Color c) => new(c.R, c.G, c.B, c.A);
        internal static SKRect R(RectangleF r) => new(r.X, r.Y, r.Right, r.Bottom);

        // ---- where: the clip and the shift are kept here and set anew, because Skia can only ever make a clip smaller ----
        private void Apply()
        {
            K.RestoreToCount(_base + 1);
            K.Save();
            K.SetMatrix(_start);
            foreach (var c in _clips) if (c.P != null) K.ClipPath(c.P, c.Out ? SKClipOperation.Difference : SKClipOperation.Intersect, true);
            K.SetMatrix(_start.PreConcat(_m));
        }
        public GraphicsState Save() => new() { Clips = new(_clips), Matrix = _m, Smooth = SmoothingMode, Hint = TextRenderingHint };
        public void Restore(GraphicsState s) { (_clips, _m, SmoothingMode, TextRenderingHint) = (new(s.Clips), s.Matrix, s.Smooth, s.Hint); Apply(); }
        public void TranslateTransform(float x, float y) { _m = _m.PreConcat(SKMatrix.CreateTranslation(x, y)); Apply(); }
        public void ScaleTransform(float x, float y) { _m = _m.PreConcat(SKMatrix.CreateScale(x, y)); Apply(); }
        public void RotateTransform(float a) { _m = _m.PreConcat(SKMatrix.CreateRotationDegrees(a)); Apply(); }
        public void ResetTransform() { _m = SKMatrix.Identity; Apply(); }

        private void Clipped(SKPath p, CombineMode m)
        {
            var q = new SKPath();
            p.Transform(_m, q);
            if (m == CombineMode.Replace) _clips.Clear();
            _clips.Add(new Region { P = q, Out = m == CombineMode.Exclude });
            Apply();
        }
        public void SetClip(RectangleF r, CombineMode m = CombineMode.Replace) { using var p = new SKPath(); p.AddRect(R(r)); Clipped(p, m); }
        public void SetClip(Rectangle r, CombineMode m = CombineMode.Replace) => SetClip((RectangleF)r, m);
        public void SetClip(GraphicsPath p, CombineMode m = CombineMode.Replace) => Clipped(p.P, m);
        public void IntersectClip(RectangleF r) => SetClip(r, CombineMode.Intersect);
        public void IntersectClip(Rectangle r) => SetClip((RectangleF)r, CombineMode.Intersect);
        public void ExcludeClip(Rectangle r) => SetClip((RectangleF)r, CombineMode.Exclude);
        public void ResetClip() { _clips.Clear(); Apply(); }
        public Region Clip
        {
            get => new() { All = new(_clips) };
            set { _clips = value?.All != null ? new(value.All) : value?.P != null ? [value] : new(); Apply(); }
        }

        // ---- shapes ----
        public void Clear(Color c)
        {
            /* Not Skia's own Clear, which knows no clip of ours: the window's other controls are on the same picture. */
            using var p = new SKPaint { Color = C(c), BlendMode = SKBlendMode.Src };
            if (c.A < 255) p.BlendMode = SKBlendMode.SrcOver;
            K.DrawPaint(p);
        }
        private SKPaint Fill(Brush b) { var p = new SKPaint { IsAntialias = AA }; b.On(p); return p; }
        /* A line one pixel wide goes through the middle of its pixels, as GDI+ draws it. */
        private float Half(Pen n) => AA || n.Width > 1.5f ? 0 : 0.5f;
        public void FillPath(Brush b, GraphicsPath p) { using var q = Fill(b); K.DrawPath(p.P, q); }
        public void DrawPath(Pen n, GraphicsPath p) { using var q = n.Paint(AA); K.DrawPath(p.P, q); }
        public void FillRectangle(Brush b, RectangleF r) { using var q = Fill(b); K.DrawRect(R(r), q); }
        public void FillRectangle(Brush b, Rectangle r) => FillRectangle(b, (RectangleF)r);
        public void FillRectangle(Brush b, float x, float y, float w, float h) => FillRectangle(b, new RectangleF(x, y, w, h));
        public void DrawRectangle(Pen n, float x, float y, float w, float h) { using var q = n.Paint(AA); var d = Half(n); K.DrawRect(new SKRect(x + d, y + d, x + w + d, y + h + d), q); }
        public void DrawRectangle(Pen n, Rectangle r) => DrawRectangle(n, r.X, r.Y, r.Width, r.Height);
        public void DrawRectangle(Pen n, RectangleF r) => DrawRectangle(n, r.X, r.Y, r.Width, r.Height);
        public void FillEllipse(Brush b, RectangleF r) { using var q = Fill(b); K.DrawOval(R(r), q); }
        public void FillEllipse(Brush b, Rectangle r) => FillEllipse(b, (RectangleF)r);
        public void FillEllipse(Brush b, float x, float y, float w, float h) => FillEllipse(b, new RectangleF(x, y, w, h));
        public void DrawEllipse(Pen n, RectangleF r) { using var q = n.Paint(AA); K.DrawOval(R(r), q); }
        public void DrawEllipse(Pen n, Rectangle r) => DrawEllipse(n, (RectangleF)r);
        public void DrawEllipse(Pen n, float x, float y, float w, float h) => DrawEllipse(n, new RectangleF(x, y, w, h));
        public void FillPolygon(Brush b, PointF[] p) { using var g = new GraphicsPath(); g.AddPolygon(p); FillPath(b, g); }
        public void DrawArc(Pen n, RectangleF r, float start, float sweep) { using var g = new GraphicsPath(); g.AddArc(r, start, sweep); DrawPath(n, g); }
        public void DrawArc(Pen n, float x, float y, float w, float h, float start, float sweep) => DrawArc(n, new RectangleF(x, y, w, h), start, sweep);
        public void DrawLine(Pen n, float x1, float y1, float x2, float y2) { using var q = n.Paint(AA); var d = Half(n); K.DrawLine(x1 + d, y1 + d, x2 + d, y2 + d, q); }
        public void DrawLine(Pen n, PointF a, PointF b) => DrawLine(n, a.X, a.Y, b.X, b.Y);
        public void DrawLine(Pen n, Point a, Point b) => DrawLine(n, a.X, a.Y, b.X, b.Y);
        public void DrawLine(Pen n, int x1, int y1, int x2, int y2) => DrawLine(n, (float)x1, y1, x2, y2);
        public void DrawLines(Pen n, PointF[] p) { using var g = new GraphicsPath(); g.AddLines(p); DrawPath(n, g); }
        public void DrawImage(Image b, RectangleF r) => K.DrawBitmap(b.B, R(r));
        public void DrawImage(Image b, Rectangle r) => K.DrawBitmap(b.B, R(r));

        // ---- text ----
        public SizeF MeasureString(string s, Font f) => string.IsNullOrEmpty(s) ? SizeF.Empty : new SizeF(s.Split('\n').Max(x => Letters.Width(x, f)) + f.Size / 3, s.Split('\n').Length * f.GetHeight());
        public void DrawString(string s, Font f, Brush b, float x, float y)
        {
            if (string.IsNullOrEmpty(s)) return;
            foreach (var line in s.Split('\n')) { Text(line, f, b, x + f.Size / 6, y); y += f.GetHeight(); }
        }
        public void DrawString(string s, Font f, Brush b, PointF p) => DrawString(s, f, b, p.X, p.Y);
        public void DrawString(string s, Font f, Brush b, RectangleF r, StringFormat sf = null)
        {
            if (string.IsNullOrEmpty(s)) return;
            var room = Math.Max(1, r.Width - f.Size / 3);
            var lines = sf != null && (sf.FormatFlags & StringFormatFlags.NoWrap) != 0 ? s.Split('\n').Select(l => Letters.Cut(l, f, room, sf.Trimming)).ToList() : Letters.Break(s, f, room);
            float h = f.GetHeight(), y = r.Y + (sf?.LineAlignment == StringAlignment.Center ? (r.Height - lines.Count * h) / 2 : sf?.LineAlignment == StringAlignment.Far ? r.Height - lines.Count * h : 0);
            foreach (var l in lines)
            {
                var w = Letters.Width(l, f);
                Text(l, f, b, sf?.Alignment == StringAlignment.Center ? r.X + (r.Width - w) / 2 : sf?.Alignment == StringAlignment.Far ? r.Right - w - f.Size / 6 : r.X + f.Size / 6, y);
                y += h;
            }
        }
        /// <summary>One line, its left edge and its top exactly there.</summary>
        internal void Text(string s, Font f, Brush b, float x, float y)
        {
            using var p = new SKPaint { IsAntialias = true };
            b.On(p);
            Letters.Draw(K, s, f, x, (float)Math.Round(y + f.Size * f.FontFamily.Asc(f.Style)), p, false);
        }
    }
}
