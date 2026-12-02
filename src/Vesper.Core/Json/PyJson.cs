using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper.Core.Json;

/// <summary>A JSON object as Python's json module gives it: string keys in insertion order (also after a removal,
/// unlike <see cref="Dictionary{TKey,TValue}"/>).</summary>
public sealed class JsonDict : OrderedDictionary<string, object?>
{
    public JsonDict() : base(StringComparer.Ordinal) { }
    public JsonDict(int capacity) : base(capacity, StringComparer.Ordinal) { }
}

/// <summary>Malformed JSON text; the message is Python's, with line, column and
/// char offset.</summary>
public sealed class PyJsonDecodeException(string message, int position) : FormatException(message)
{
    public int Position { get; } = position;
}

/// <summary>
/// Python's <c>json.dumps</c> / <c>json.loads</c> and <c>repr(float)</c>, character for character, for every output
/// Vesper prints or writes (dumps, specs, <c>--json</c>, her settings): the format agents, the skill and files written by
/// earlier versions rely on. Values on the way out may be what <see cref="Loads"/>
/// gives (<see cref="JsonDict"/>, <see cref="List{T}"/>, string, long/ulong/BigInteger, double, bool, null) or any
/// CLR dictionary, list, number, char or System.Text.Json node.
/// </summary>
public static class PyJson
{
    // ---------------------------------------------------------------------------------------------
    // dumps
    // ---------------------------------------------------------------------------------------------

    /// <summary><c>json.dumps(value, indent=indent, ensure_ascii=ensureAscii, default=@default)</c>.</summary>
    public static string Dumps(object? value, int? indent = null, bool ensureAscii = true,
        Func<object, object?>? @default = null)
    {
        var sw = new StringWriter(CultureInfo.InvariantCulture);
        Dump(value, sw, indent, ensureAscii, @default);
        return sw.ToString();
    }

    /// <summary><c>json.dump</c> to a writer (large dumps never become one string).</summary>
    public static void Dump(object? value, TextWriter w, int? indent = null, bool ensureAscii = true,
        Func<object, object?>? @default = null) =>
        new Writer(w, indent, ensureAscii, @default).Value(value, 0);

    private sealed class Writer(TextWriter w, int? indent, bool ensureAscii, Func<object, object?>? @default)
    {
        private readonly string _itemSep = indent is null ? ", " : ",";

        private void Newline(int level)
        {
            w.Write('\n');
            w.Write(new string(' ', indent!.Value * level));
        }

        public void Value(object? o, int level)
        {
            switch (o)
            {
                case null: w.Write("null"); return;
                case string s: WriteString(w, s, ensureAscii); return;
                case char c: WriteString(w, c.ToString(), ensureAscii); return;
                case bool b: w.Write(b ? "true" : "false"); return;
                case float f: w.Write(FloatStr(f)); return;
                case double d: w.Write(FloatStr(d)); return;
                case decimal m: w.Write(FloatStr((double)m)); return;
                case JsonNode n: Node(n, level); return;
                case JsonElement e: Element(e, level); return;
                case IEnumerable<KeyValuePair<string, object?>> kv: Dict(kv.Select(x => ((object?)x.Key, x.Value)), level); return;
                case IDictionary d: Dict(Entries(d), level); return;
                case IEnumerable e: List(e, level); return;
            }
            if (Vrb.VrbValues.TryInteger(o, out var i))
            {
                w.Write(i.ToString(CultureInfo.InvariantCulture));
                return;
            }
            if (@default is null)
                throw new ArgumentException($"Object of type {o.GetType().Name} is not JSON serializable");
            Value(@default(o), level);
        }

        private void List(IEnumerable items, int level)
        {
            var e = items.GetEnumerator();
            if (!e.MoveNext())
            {
                w.Write("[]");
                return;
            }
            w.Write('[');
            if (indent is not null) Newline(level + 1);
            Value(e.Current, level + 1);
            while (e.MoveNext())
            {
                w.Write(_itemSep);
                if (indent is not null) Newline(level + 1);
                Value(e.Current, level + 1);
            }
            if (indent is not null) Newline(level);
            w.Write(']');
        }

        private static IEnumerable<(object? Key, object? Value)> Entries(IDictionary d)
        {
            var e = d.GetEnumerator();
            while (e.MoveNext()) yield return (e.Key, e.Value);
        }

        private void Dict(IEnumerable<(object? Key, object? Value)> items, int level)
        {
            bool first = true;
            foreach (var (key, value) in items)
            {
                w.Write(first ? "{" : _itemSep);
                if (indent is not null) Newline(level + 1);
                first = false;
                WriteString(w, Key(key), ensureAscii);
                w.Write(": ");
                Value(value, level + 1);
            }
            if (first)
            {
                w.Write("{}");
                return;
            }
            if (indent is not null) Newline(level);
            w.Write('}');
        }

        private static string Key(object? key) => key switch
        {
            string s => s,
            char c => c.ToString(),
            float f => FloatStr(f),
            double d => FloatStr(d),
            bool b => b ? "true" : "false",
            null => "null",
            _ when Vrb.VrbValues.TryInteger(key, out var i) => i.ToString(CultureInfo.InvariantCulture),
            _ => throw new ArgumentException($"keys must be str, int, float, bool or None, not {key.GetType().Name}"),
        };

        private void Node(JsonNode n, int level)
        {
            switch (n)
            {
                case JsonObject o:
                    Dict(o.Select(kv => ((object?)kv.Key, (object?)kv.Value)), level);
                    return;
                case JsonArray a:
                    List(a, level);
                    return;
                case JsonValue v:
                    Value(v.GetValue<object>(), level);
                    return;
            }
        }

        private void Element(JsonElement e, int level)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    // duplicate names: the last value at the first one's place, as Python's dict keeps them
                    var d = new JsonDict();
                    foreach (var p in e.EnumerateObject()) d[p.Name] = p.Value;
                    Dict(d.Select(kv => ((object?)kv.Key, kv.Value)), level);
                    return;
                }
                case JsonValueKind.Array:
                    List(e.EnumerateArray().Select(x => (object)x), level);
                    return;
                case JsonValueKind.String: WriteString(w, e.GetString()!, ensureAscii); return;
                case JsonValueKind.Number: Value(ParseNumber(e.GetRawText()), level); return;
                case JsonValueKind.True: w.Write("true"); return;
                case JsonValueKind.False: w.Write("false"); return;
                default: w.Write("null"); return;
            }
        }
    }

    private static string FloatStr(double d) =>
        double.IsNaN(d) ? "NaN" : double.IsPositiveInfinity(d) ? "Infinity" : double.IsNegativeInfinity(d) ? "-Infinity" : FloatRepr(d);

    private static void WriteString(TextWriter w, string s, bool ensureAscii)
    {
        w.Write('"');
        int run = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            string? esc = c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\b' => "\\b",
                '\f' => "\\f",
                _ => null,
            };
            if (esc is null)
            {
                bool plain = c >= ' ' && (ensureAscii ? c <= '~' : !IsLoneSurrogate(s, i));
                if (plain)
                {
                    run++;
                    continue;
                }
                // Python escapes these as \u00XX (and with ensure_ascii every non-ASCII char); a lone surrogate gets the
                // same escape even without ensure_ascii, where Python would fail to write the text at all
                esc = "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture);
            }
            if (run > 0) w.Write(s.AsSpan(i - run, run));
            run = 0;
            w.Write(esc);
        }
        if (run > 0) w.Write(s.AsSpan(s.Length - run, run));
        w.Write('"');
    }

    private static bool IsLoneSurrogate(string s, int i)
    {
        char c = s[i];
        if (char.IsHighSurrogate(c)) return i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]);
        if (char.IsLowSurrogate(c)) return i == 0 || !char.IsHighSurrogate(s[i - 1]);
        return false;
    }

    // ---------------------------------------------------------------------------------------------
    // repr
    // ---------------------------------------------------------------------------------------------

    /// <summary>Python's <c>repr(float)</c>: the shortest digits that read back to the same double, in fixed notation
    /// for 1e-4 &lt;= |d| &lt; 1e16 (with ".0" when whole), else <c>1e-05</c> / <c>1.5e+16</c>.</summary>
    public static string FloatRepr(double d)
    {
        if (double.IsNaN(d)) return "nan";
        if (double.IsInfinity(d)) return d > 0 ? "inf" : "-inf";
        if (d == 0) return double.IsNegative(d) ? "-0.0" : "0.0";

        bool neg = double.IsNegative(d);
        var (digits, decpt) = ShortestDigits(Math.Abs(d));

        var sb = new StringBuilder(32);
        if (neg) sb.Append('-');
        bool useExp = decpt <= -4 || decpt > 16;
        int e10 = 0;
        if (useExp)
        {
            e10 = decpt - 1;
            decpt = 1;
        }
        if (decpt <= 0)
        {
            sb.Append("0.").Append('0', -decpt).Append(digits);
        }
        else if (decpt >= digits.Length)
        {
            sb.Append(digits).Append('0', decpt - digits.Length);
            if (!useExp) sb.Append(".0");
        }
        else
        {
            sb.Append(digits, 0, decpt).Append('.').Append(digits, decpt, digits.Length - decpt);
        }
        if (useExp)
            sb.Append('e').Append(e10 < 0 ? '-' : '+').Append(Math.Abs(e10).ToString("00", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    /// <summary>
    /// The digits of the shortest decimal that reads back as <paramref name="v"/> (positive, finite), and where its
    /// decimal point goes (value = 0.DIGITS x 10^decpt), as Python's dtoa (mode 0) gives them: shortest, then closest,
    /// then even.
    /// </summary>
    private static (string Digits, int DecPt) ShortestDigits(double v)
    {
        // .NET's "R" is the shortest round trip too, except that .NET 9 sometimes drops a digit at a power of two (the
        // gap to the double below is half the gap above) and the string no longer reads back, e.g. 2^-25 gives
        // 2.980232238769531E-08 where Python says 2.9802322387695312e-08. Check it and work it out exactly then.
        string r = v.ToString("R", CultureInfo.InvariantCulture);
        if (double.Parse(r, CultureInfo.InvariantCulture) == v) return SplitDigits(r);

        // the exact decimal expansion (every double has a finite one, at most 767 significant digits)
        var (exact, exactPt) = SplitDigits(v.ToString("E800", CultureInfo.InvariantCulture));
        var x = BigInteger.Parse(exact, CultureInfo.InvariantCulture);
        for (int p = 1; p <= 17; p++)
        {
            int drop = exact.Length - p;
            if (drop <= 0) return (exact, exactPt);
            var unit = BigInteger.Pow(10, drop);
            var below = BigInteger.DivRem(x, unit, out var rem);
            var above = below + 1;
            bool belowOk = !below.IsZero && ReadsBack(below, p, exactPt, v);
            bool aboveOk = ReadsBack(above, p, exactPt, v);
            if (!belowOk && !aboveOk) continue;
            BigInteger pick;
            if (belowOk && aboveOk)
            {
                int cmp = (rem * 2).CompareTo(unit);
                pick = cmp < 0 ? below : cmp > 0 ? above : below.IsEven ? below : above;
            }
            else
            {
                pick = belowOk ? below : above;
            }
            string s = pick.ToString(CultureInfo.InvariantCulture);
            // 999 + 1 = 1000: one more digit before the point
            return (s.TrimEnd('0') is { Length: > 0 } t ? t : "0", exactPt + (s.Length - p));
        }
        return SplitDigits(v.ToString("E16", CultureInfo.InvariantCulture));

        static bool ReadsBack(BigInteger digits, int p, int pointPos, double v)
        {
            string s = digits.ToString(CultureInfo.InvariantCulture);
            int exp10 = pointPos + (s.Length - p) - s.Length;
            return double.Parse(s + "E" + exp10.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) == v;
        }
    }

    /// <summary>"1.25E-05", "123.5" -> digits without leading or trailing zeros, and decpt.</summary>
    private static (string Digits, int DecPt) SplitDigits(string r)
    {
        int ePos = r.IndexOfAny(['E', 'e']);
        string mant = ePos >= 0 ? r[..ePos] : r;
        int exp = ePos >= 0 ? int.Parse(r.AsSpan(ePos + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : 0;
        int dot = mant.IndexOf('.');
        string digits = dot >= 0 ? mant.Remove(dot, 1) : mant;
        int decpt = (dot >= 0 ? dot : mant.Length) + exp;
        int lead = 0;
        while (lead < digits.Length - 1 && digits[lead] == '0') lead++;
        digits = digits[lead..].TrimEnd('0');
        decpt -= lead;
        return (digits.Length == 0 ? "0" : digits, decpt);
    }

    /// <summary>Python's <c>repr(str)</c>: single quotes unless the text has one and no double quote; what
    /// <c>str.isprintable</c> rejects (controls, format characters, separators other than the space, unassigned,
    /// private use, lone surrogates) as <c>\xhh</c>, <c>\uhhhh</c> or <c>\Uhhhhhhhh</c>.</summary>
    public static string ReprString(string s)
    {
        char q = s.Contains('\'') && !s.Contains('"') ? '"' : '\'';
        var sb = new StringBuilder(s.Length + 2).Append(q);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == q || c == '\\') sb.Append('\\').Append(c);
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else if (Rune.TryGetRuneAt(s, i, out var r))
            {
                if (Printable(r)) sb.Append(s, i, r.Utf16SequenceLength);
                else if (r.Value < 0x100) sb.Append("\\x").Append(r.Value.ToString("x2", CultureInfo.InvariantCulture));
                else if (r.Value < 0x10000) sb.Append("\\u").Append(r.Value.ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append("\\U").Append(r.Value.ToString("x8", CultureInfo.InvariantCulture));
                i += r.Utf16SequenceLength - 1;
            }
            else sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); // a lone surrogate
        }
        return sb.Append(q).ToString();
    }

    static bool Printable(Rune r) => r.Value == ' ' || Rune.GetUnicodeCategory(r) is not (UnicodeCategory.Control
        or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
        or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
        or UnicodeCategory.SpaceSeparator);

    // ---------------------------------------------------------------------------------------------
    // loads
    // ---------------------------------------------------------------------------------------------

    /// <summary><c>json.loads</c>: objects become <see cref="JsonDict"/>, arrays <c>List&lt;object?&gt;</c>, integers
    /// long (ulong or BigInteger when bigger), other numbers double. NaN and Infinity are accepted, as in Python.</summary>
    public static object? Loads(string s)
    {
        var p = new Parser(s);
        if (s.Length > 0 && s[0] == '﻿') throw p.Fail("Unexpected UTF-8 BOM (decode using utf-8-sig)", 0);
        p.SkipWs();
        var v = p.Value();
        p.SkipWs();
        if (p.Pos != s.Length) throw p.Fail("Extra data", p.Pos);
        return v;
    }

    /// <summary>JSON text as a System.Text.Json node, the way Python reads its files (a BOM is allowed). The companion
    /// keeps its settings, replies and page data as nodes: they go to and come from System.Text.Json APIs (HTTP,
    /// streams, the in-process link), while <see cref="Loads"/> is for values that must behave as Python's do.</summary>
    public static JsonNode? Parse(string text) => JsonNode.Parse(text.TrimStart('﻿'));

    /// <summary>The Python value of a node's scalar: str, bool, None, or an int/float as <c>json.loads</c> decides (a
    /// number read from text is a float when it has a point or an exponent; one made in code keeps its .NET type,
    /// double, float and decimal being floats).</summary>
    public static object? Scalar(JsonValue v)
    {
        switch (v.GetValueKind())
        {
            case JsonValueKind.String: return v.GetValue<string>();
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Number:
                if (v.TryGetValue<JsonElement>(out var el)) return ParseNumber(el.GetRawText());
                if (v.TryGetValue<double>(out var d)) return d;
                if (v.TryGetValue<float>(out var f)) return (double)f;
                if (v.TryGetValue<decimal>(out var m)) return (double)m;
                return ParseNumber(v.ToJsonString());
            default: return null;
        }
    }

    /// <summary>A JSON number token as Python reads it: int unless it has a fraction or exponent.</summary>
    public static object ParseNumber(string token)
    {
        if (token.AsSpan().IndexOfAny('.', 'e', 'E') >= 0)
            return double.Parse(token, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long l)) return l;
        if (ulong.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out ulong u)) return u;
        return BigInteger.Parse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
    }

    private sealed class Parser(string s)
    {
        public int Pos;
        private int _depth;

        public PyJsonDecodeException Fail(string msg, int pos)
        {
            int line = 1, lastNl = -1;
            for (int i = 0; i < pos && i < s.Length; i++)
            {
                if (s[i] == '\n')
                {
                    line++;
                    lastNl = i;
                }
            }
            return new PyJsonDecodeException($"{msg}: line {line} column {pos - lastNl} (char {pos})", pos);
        }

        public void SkipWs()
        {
            while (Pos < s.Length && s[Pos] is ' ' or '\t' or '\n' or '\r') Pos++;
        }

        private bool At(string lit) => string.CompareOrdinal(s, Pos, lit, 0, lit.Length) == 0;

        public object? Value()
        {
            if (Pos >= s.Length) throw Fail("Expecting value", Pos);
            char c = s[Pos];
            switch (c)
            {
                case '"':
                    return String();
                case '{':
                    return Object();
                case '[':
                    return Array();
                case 'n' when At("null"):
                    Pos += 4;
                    return null;
                case 't' when At("true"):
                    Pos += 4;
                    return true;
                case 'f' when At("false"):
                    Pos += 5;
                    return false;
                case 'N' when At("NaN"):
                    Pos += 3;
                    return BitConverter.Int64BitsToDouble(0x7FF8000000000000); // Python's nan, not .NET's negative one
                case 'I' when At("Infinity"):
                    Pos += 8;
                    return double.PositiveInfinity;
                case '-' when At("-Infinity"):
                    Pos += 9;
                    return double.NegativeInfinity;
            }
            return Number() ?? throw Fail("Expecting value", Pos);
        }

        private object? Number()
        {
            int start = Pos, i = Pos;
            if (i < s.Length && s[i] == '-') i++;
            if (i >= s.Length || !char.IsAsciiDigit(s[i])) return null;
            if (s[i] == '0') i++;
            else
                while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
            if (i + 1 < s.Length && s[i] == '.' && char.IsAsciiDigit(s[i + 1]))
            {
                i += 2;
                while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
            }
            if (i < s.Length && s[i] is 'e' or 'E')
            {
                int j = i + 1;
                if (j < s.Length && s[j] is '+' or '-') j++;
                if (j < s.Length && char.IsAsciiDigit(s[j]))
                {
                    while (j < s.Length && char.IsAsciiDigit(s[j])) j++;
                    i = j;
                }
            }
            Pos = i;
            return ParseNumber(s[start..i]);
        }

        private string String()
        {
            int begin = Pos++;
            StringBuilder? sb = null;
            int run = Pos;
            while (true)
            {
                if (Pos >= s.Length) throw Fail("Unterminated string starting at", begin);
                char c = s[Pos];
                if (c == '"')
                {
                    string result = sb is null ? s[run..Pos] : sb.Append(s, run, Pos - run).ToString();
                    Pos++;
                    return result;
                }
                if (c < ' ') throw Fail("Invalid control character at", Pos);
                if (c != '\\')
                {
                    Pos++;
                    continue;
                }
                sb ??= new StringBuilder();
                sb.Append(s, run, Pos - run);
                if (Pos + 1 >= s.Length) throw Fail("Unterminated string starting at", begin);
                char e = s[Pos + 1];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                    {
                        if (Pos + 6 > s.Length || !ushort.TryParse(s.AsSpan(Pos + 2, 4), NumberStyles.AllowHexSpecifier,
                                CultureInfo.InvariantCulture, out ushort u)
                            || s.AsSpan(Pos + 2, 4).ContainsAny('+', '-'))
                            throw Fail("Invalid \\uXXXX escape", Pos + 1);
                        sb.Append((char)u);
                        Pos += 4;
                        break;
                    }
                    default:
                        throw Fail("Invalid \\escape", Pos);
                }
                Pos += 2;
                run = Pos;
            }
        }

        private JsonDict Object()
        {
            int start = Pos++;
            Enter(start);
            var d = new JsonDict();
            SkipWs();
            if (Pos < s.Length && s[Pos] == '}')
            {
                Pos++;
                _depth--;
                return d;
            }
            while (true)
            {
                if (Pos >= s.Length || s[Pos] != '"')
                    throw Fail("Expecting property name enclosed in double quotes", Pos);
                string key = String();
                SkipWs();
                if (Pos >= s.Length || s[Pos] != ':') throw Fail("Expecting ':' delimiter", Pos);
                Pos++;
                SkipWs();
                d[key] = Value();
                SkipWs();
                if (Pos < s.Length && s[Pos] == '}')
                {
                    Pos++;
                    _depth--;
                    return d;
                }
                if (Pos >= s.Length || s[Pos] != ',') throw Fail("Expecting ',' delimiter", Pos);
                int comma = Pos++;
                SkipWs();
                if (Pos < s.Length && s[Pos] == '}') throw Fail("Illegal trailing comma before end of object", comma);
            }
        }

        private List<object?> Array()
        {
            int start = Pos++;
            Enter(start);
            var list = new List<object?>();
            SkipWs();
            if (Pos < s.Length && s[Pos] == ']')
            {
                Pos++;
                _depth--;
                return list;
            }
            while (true)
            {
                SkipWs();
                list.Add(Value());
                SkipWs();
                if (Pos < s.Length && s[Pos] == ']')
                {
                    Pos++;
                    _depth--;
                    return list;
                }
                if (Pos >= s.Length || s[Pos] != ',') throw Fail("Expecting ',' delimiter", Pos);
                int comma = Pos++;
                SkipWs();
                if (Pos < s.Length && s[Pos] == ']') throw Fail("Illegal trailing comma before end of array", comma);
            }
        }

        private void Enter(int pos)
        {
            // Python stops at its recursion limit; stop well before the stack does
            if (++_depth > 2000) throw Fail("Too deeply nested", pos);
        }
    }
}
