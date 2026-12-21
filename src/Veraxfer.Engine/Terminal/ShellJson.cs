// VeraXfer Terminal: the small JSON reader jq and file use, ported from AdeeboMeter (Checks/Online.cs, Json).
#nullable disable
using System.Globalization;
using System.Text;

namespace Veraxfer.Engine.Terminal;

// A small, strict JSON reader: objects, arrays, strings, numbers, true / false / null. Nothing is executed or resolved.
internal static class ShellJson
{
    // nesting deeper than 64 is refused: a hostile server can't run the stack out (that would end the whole app)
    [ThreadStatic] static int depth;
    public static object Parse(string s) { int i = 0; depth = 0; try { return Val(s, ref i); } catch (InvalidDataException) { return null; } }
    // the whole text must be one value - nothing after it (Network Lab finding 1: '{"nodes":[]}};evil()' parsed as a drawing)
    public static object ParseWhole(string s) { int i = 0; depth = 0; try { var v = Val(s, ref i); Ws(s, ref i); return i >= s.Length ? v : null; } catch (InvalidDataException) { return null; } }
    // a value written back as JSON that is also safe inside a <script>: < > & and the two line separators escaped
    public static string Write(object v) { var sb = new StringBuilder(); Write(sb, v, 0); return sb.ToString(); }
    static void Write(StringBuilder sb, object v, int d)
    {
        if (d > 64) throw new InvalidDataException("JSON nested too deep");
        if (v == null) { sb.Append("null"); return; }
        if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
        if (v is double) { double x = (double)v; sb.Append(double.IsNaN(x) || double.IsInfinity(x) ? "null" : x.ToString("R", CultureInfo.InvariantCulture)); return; }
        var str = v as string;
        if (str != null)
        {
            sb.Append('"');
            foreach (char ch in str)
            {
                if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
                else if (ch < 0x20 || ch == '<' || ch == '>' || ch == '&' || ch == '\u2028' || ch == '\u2029' || char.IsSurrogate(ch)) sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append(ch);
            }
            sb.Append('"'); return;
        }
        var dict = v as Dictionary<string, object>;
        if (dict != null) { sb.Append('{'); bool first = true; foreach (var kv in dict) { if (!first) sb.Append(','); first = false; Write(sb, kv.Key, d + 1); sb.Append(':'); Write(sb, kv.Value, d + 1); } sb.Append('}'); return; }
        var list = v as List<object>;
        if (list != null) { sb.Append('['); for (int k = 0; k < list.Count; k++) { if (k > 0) sb.Append(','); Write(sb, list[k], d + 1); } sb.Append(']'); return; }
        sb.Append("null");
    }
    static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }
    static object Val(string s, ref int i)
    {
        Ws(s, ref i); if (i >= s.Length) return null;
        char c = s[i];
        if (c == '{' || c == '[') { if (++depth > 64) throw new InvalidDataException("JSON nested too deep"); try { return Container(s, ref i, c); } finally { depth--; } }
        return Scalar(s, ref i, c);
    }
    static object Container(string s, ref int i, char c)
    {
        if (c == '{') { var d = new Dictionary<string, object>(); i++; Ws(s, ref i); if (i < s.Length && s[i] == '}') { i++; return d; } while (i < s.Length) { Ws(s, ref i); string key = Str(s, ref i); Ws(s, ref i); if (i < s.Length && s[i] == ':') i++; d[key] = Val(s, ref i); Ws(s, ref i); if (i < s.Length && s[i] == ',') { i++; continue; } if (i < s.Length && s[i] == '}') i++; break; } return d; }
        if (c == '[') { var l = new List<object>(); i++; Ws(s, ref i); if (i < s.Length && s[i] == ']') { i++; return l; } while (i < s.Length && l.Count < 100000) { l.Add(Val(s, ref i)); Ws(s, ref i); if (i < s.Length && s[i] == ',') { i++; continue; } if (i < s.Length && s[i] == ']') i++; break; } return l; }
        return null;
    }
    static object Scalar(string s, ref int i, char c)
    {
        if (c == '"') return Str(s, ref i);
        if (s.Length - i >= 4 && string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
        if (s.Length - i >= 5 && string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
        if (s.Length - i >= 4 && string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
        int st = i; while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
        double v; if (i > st && double.TryParse(s.Substring(st, i - st), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
        i = Math.Max(i, st + 1); return null;
    }
    static string Str(string s, ref int i)
    {
        if (i >= s.Length || s[i] != '"') return "";
        var sb = new StringBuilder(); i++;
        while (i < s.Length && s[i] != '"')
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char e = s[++i];
                if (e == 'u' && i + 4 < s.Length) { int code; if (int.TryParse(s.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code)) sb.Append((char)code); i += 4; }
                else sb.Append(e == 'n' ? '\n' : e == 't' ? '\t' : e == 'r' ? '\r' : e == 'b' ? '\b' : e == 'f' ? '\f' : e);
            }
            else sb.Append(s[i]);
            i++;
        }
        i++; return sb.ToString();
    }
}
