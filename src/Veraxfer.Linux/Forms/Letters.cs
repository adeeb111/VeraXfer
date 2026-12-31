// Letters: which font has them, in what order they stand, and how they join. AdeeboMeter's own code for its Linux window
// (desktop/Gdi.cs), so both programs write alike.
#nullable disable
#pragma warning disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarfBuzzSharp;
using SkiaSharp;

namespace System.Drawing
{
    // ---------- letters: which font has them, in what order they stand, and how they join
    static class Letters
    {
        sealed class Run { public SKTypeface T; public bool Fake, Rtl; public ushort[] G; public SKPoint[] At; public float W; }
        static readonly Dictionary<string, Run[]> runs = new Dictionary<string, Run[]>(StringComparer.Ordinal); static readonly Queue<string> order = new Queue<string>();
        static readonly Dictionary<int, SKTypeface> other = new Dictionary<int, SKTypeface>(); static readonly Dictionary<IntPtr, HarfBuzzSharp.Font> shapers = new Dictionary<IntPtr, HarfBuzzSharp.Font>();
        internal static float Width(string s, Font f) { float w = 0; foreach (var r in Of(s, f, false)) w += r.W; return w; }
        internal static void Draw(SKCanvas k, string s, Font f, float x, float y, SKPaint p, bool rtl)
        {
            foreach (var r in Of(s, f, rtl))
            {
                if (r.G.Length > 0) using (var sk = new SKFont(r.T, f.Size) { Edging = SKFontEdging.Antialias, Hinting = SKFontHinting.Slight, Subpixel = true, Embolden = r.Fake }) using (var tb = new SKTextBlobBuilder()) { tb.AddPositionedRun(r.G, sk, r.At); using (var blob = tb.Build()) if (blob != null) k.DrawText(blob, x, y, p); }
                x += r.W;
            }
        }
        static bool Right(int c) { return c >= 0x590 && c <= 0x8FF || c >= 0xFB1D && c <= 0xFDFF || c >= 0xFE70 && c <= 0xFEFF; }
        static bool Mark(char c) { var k = char.GetUnicodeCategory(c); return k == System.Globalization.UnicodeCategory.NonSpacingMark || k == System.Globalization.UnicodeCategory.SpacingCombiningMark; }   /* the signs of a Bengali letter belong to it */
        static bool Silent(int c) { return c == 0x200E || c == 0x200F || c == 0xFE0F || c >= 0x2066 && c <= 0x2069; }
        static bool Join(int c) { return c == 0x200D || c == 0x200C; }
        static Run[] Of(string s, Font f, bool rtl)
        {
            string key = f.Name + "|" + (int)f.Style + "|" + f.Size.ToString("R") + (rtl ? "<" : "|") + s; lock (runs)
            {
                Run[] r; if (runs.TryGetValue(key, out r)) return r; r = Make(s, f, rtl); if (runs.Count >= 1500) for (int i = 0; i < 400; i++) runs.Remove(order.Dequeue()); runs[key] = r; order.Enqueue(key); return r;
            }
        }
        // pieces of one direction and one font; the pieces of a right-to-left line stand the other way round. A space or a sign goes with what is around it
        static Run[] Make(string s, Font f, bool rtl)
        {
            var cps = new List<int>(); for (int i = 0; i < s.Length; i++) { int c = char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? char.ConvertToUtf32(s[i], s[++i]) : s[i]; if (!Silent(c) && c >= 32) cps.Add(c); else if (c == '\t') cps.Add(' '); }
            int n = cps.Count; if (n == 0) return new Run[0]; bool any = cps.Any(Right); if (!any) rtl = false;   /* nothing in it is read from the right: a path or a line of settings stays as it is, only its place is on the right */ var dir = new bool[n];
            if (any)
            {
                var strong = cps.Select(c => Right(c) || rtl && c == 0xB7 ? 1 : c >= 0x300 && c < 0x10000 && Mark((char)c) ? 0 : c < 0x250 && (char.IsLetterOrDigit((char)c) || c == '%') || c >= 0x250 && c < 0x10000 && char.IsLetter((char)c) ? 0 : 2).ToArray();
                for (int i = 0; i < n; i++) { if (strong[i] != 2) { dir[i] = strong[i] == 1; continue; } int a = i - 1, b = i + 1; while (a >= 0 && strong[a] == 2) a--; while (b < n && strong[b] == 2) b++; int l = a >= 0 ? strong[a] : rtl ? 1 : 0, r = b < n ? strong[b] : rtl ? 1 : 0; dir[i] = l == r ? l == 1 : rtl; }
            }
            var main = f.FontFamily.Face(f.Style); bool fake = f.FontFamily.Fake(f.Style); var outp = new List<Run>(); int at = 0;
            while (at < n)
            {
                var t = FaceFor(main, cps[at], f.Style); int e = at + 1; while (e < n && dir[e] == dir[at] && (Join(cps[e]) || cps[e] == ' ' && t.ContainsGlyph(' ') || FaceFor(main, cps[e], f.Style) == t)) e++;
                outp.Add(Shape(cps, at, e, t, fake && t == main, dir[at], f.Size)); at = e;
            }
            if (!any) return outp.ToArray();
            var res = new List<Run>(); for (int i = 0; i < outp.Count;) { int e = i; while (e < outp.Count && outp[e].Rtl == outp[i].Rtl) e++; var part = outp.GetRange(i, e - i); if (part[0].Rtl) part.Reverse(); if (rtl) res.InsertRange(0, part); else res.AddRange(part); i = e; }
            return res.ToArray();
        }
        static SKTypeface FaceFor(SKTypeface main, int c, FontStyle st)
        {
            if (c < 128 || Join(c) || main.ContainsGlyph(c)) return main; int k = c * 2 + ((st & FontStyle.Bold) != 0 || main.FontWeight >= 600 ? 1 : 0); SKTypeface t;
            if (!other.TryGetValue(k, out t)) other[k] = t = SKFontManager.Default.MatchCharacter(null, (k & 1) == 1 ? SKFontStyle.Bold : SKFontStyle.Normal, null, c) ?? main; return t;
        }
        /* Barlow joins "--" into one long dash: rights like rw-r--r-- would read wrong. Windows' own drawing doesn't join either. */
        static readonly Feature[] NoJoin = { new Feature(new Tag('l','i','g','a'), 0), new Feature(new Tag('c','l','i','g'), 0) };
        static Run Shape(List<int> cps, int a, int b, SKTypeface t, bool fake, bool rtl, float size)
        {
            HarfBuzzSharp.Font h; if (!shapers.TryGetValue(t.Handle, out h))
            {
                int ix; var st = t.OpenStream(out ix); if (st.Length > 4000000) { st.Dispose(); shapers[t.Handle] = null; return Shape(cps, a, b, t, fake, rtl, size); }   /* a Chinese font: 20 MB to copy, and its signs don't join */
                var bytes = new byte[st.Length]; st.Read(bytes, bytes.Length); var pin = System.Runtime.InteropServices.GCHandle.Alloc(bytes, System.Runtime.InteropServices.GCHandleType.Pinned);
                using (var blob = new Blob(pin.AddrOfPinnedObject(), bytes.Length, MemoryMode.ReadOnly, () => pin.Free())) using (var face = new Face(blob, ix)) { face.UnitsPerEm = t.UnitsPerEm; h = new HarfBuzzSharp.Font(face); h.SetFunctionsOpenType(); h.SetScale(t.UnitsPerEm, t.UnitsPerEm); }
                shapers[t.Handle] = h;
            }
            if (h == null)
            {
                using (var sk = new SKFont(t, size) { Subpixel = true }) { var g = cps.GetRange(a, b - a).Where(c => !Join(c)).Select(c => sk.GetGlyph(c)).ToArray(); var ws = sk.GetGlyphWidths(g); var r = new Run { T = t, Fake = fake, Rtl = rtl, G = g, At = new SKPoint[g.Length] }; for (int i = 0; i < g.Length; i++) { r.At[i] = new SKPoint(r.W, 0); r.W += ws[i]; } return r; }
            }
            using (var u = new HarfBuzzSharp.Buffer())
            {
                u.AddCodepoints(cps.GetRange(a, b - a).ToArray()); u.GuessSegmentProperties(); u.Direction = rtl ? Direction.RightToLeft : Direction.LeftToRight; h.Shape(u, NoJoin); var gi = u.GetGlyphInfoSpan(); var gp = u.GetGlyphPositionSpan();
                var r = new Run { T = t, Fake = fake, Rtl = rtl, G = new ushort[gi.Length], At = new SKPoint[gi.Length] }; float x = 0, k = size / t.UnitsPerEm;
                for (int i = 0; i < gi.Length; i++) { r.G[i] = (ushort)gi[i].Codepoint; r.At[i] = new SKPoint(x + gp[i].XOffset * k, -gp[i].YOffset * k); x += gp[i].XAdvance * k; }
                r.W = x; return r;
            }
        }
        static readonly Dictionary<string, List<string>> broken = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        // lines no wider than that: between words, Chinese between any two signs, a word longer than the line anywhere
        internal static List<string> Break(string s, Font f, float w)
        {
            s = s.Replace("\r", ""); if (w > 1e6f) return s.Split('\n').ToList(); string key = f.Name + "|" + (int)f.Style + "|" + f.Size.ToString("R") + "|" + w.ToString("R") + "|" + s; List<string> l; lock (broken) if (broken.TryGetValue(key, out l)) return l.ToList();
            l = new List<string>(); foreach (var para in s.Split('\n'))
            {
                if (Width(para, f) <= w) { l.Add(para); continue; } string cur = "";
                foreach (var word in Words(para))
                {
                    if (cur != "" && Width((cur + word).TrimEnd(), f) > w) { l.Add(cur.TrimEnd()); cur = ""; }
                    cur += cur == "" ? word.TrimStart() : word; while (Width(cur.TrimEnd(), f) > w && cur.Length > 1) { int n = cur.Length - 1; while (n > 1 && Width(cur.Substring(0, n), f) > w) n--; l.Add(cur.Substring(0, n)); cur = cur.Substring(n); }
                }
                if (cur.Trim() != "" || l.Count == 0) l.Add(cur.TrimEnd());
            }
            lock (broken) { if (broken.Count > 800) broken.Clear(); broken[key] = l; } return l.ToList();
        }
        static IEnumerable<string> Words(string s)
        {
            int a = 0; for (int i = 0; i < s.Length; i++) { bool han = s[i] >= 0x3000 && s[i] <= 0x9FFF || s[i] >= 0xFF00 && s[i] <= 0xFFEF, close = i + 1 < s.Length && "，。、：；！？）」』”".IndexOf(s[i + 1]) >= 0; if ((s[i] == ' ' || han && !close) && i + 1 < s.Length) { yield return s.Substring(a, i + 1 - a); a = i + 1; } }
            yield return s.Substring(a);
        }
        internal static string Cut(string s, Font f, float w, StringTrimming t)
        {
            if (Width(s, f) <= w) return s; string end = t == StringTrimming.None || t == StringTrimming.Character ? "" : "…"; int lo = 0, hi = s.Length; while (lo < hi) { int m = (lo + hi + 1) / 2; if (Width(s.Substring(0, m) + end, f) <= w) lo = m; else hi = m - 1; }
            if (lo > 0 && lo < s.Length && char.IsHighSurrogate(s[lo - 1])) lo--; string r = s.Substring(0, lo); if (t == StringTrimming.EllipsisWord) { int sp = r.LastIndexOf(' '); if (sp > r.Length / 2) r = r.Substring(0, sp); } return r.TrimEnd() + end;
        }
    }
}
