using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Vesper.Core.Json;
using Vesper.Core.Vrb;

namespace Vesper.Core;

// Python behaviour the model layer leans on, so messages, selectors and name patterns come out as the Python Vesper
// prints them: repr/str, format(x, 'g'), float()/int() parsing, shlex.split, fnmatch, str.format with keywords, and
// the exceptions Python raises where the CLI reports them (ValueError, KeyError) or does not (IndexError, TypeError).

/// <summary>Python's ValueError: the CLI reports it as an error (exit code 1).</summary>
public class PyValueError(string message) : Exception(message);

/// <summary>Python's KeyError: <see cref="Exception.Message"/> is the key (what the CLI prints, <c>e.args[0]</c>);
/// <see cref="Str"/> is <c>str(e)</c>, the key's repr.</summary>
public class PyKeyError(string key) : KeyNotFoundException(key)
{
    public string Str => Json.PyJson.ReprString(Message);
}

/// <summary>Python's IndexError (not caught by the CLI: a bug or a bad spec, as in Python).</summary>
public class PyIndexError(string message) : Exception(message);

/// <summary>Python's TypeError or AttributeError (not caught by the CLI, as in Python).</summary>
public class PyTypeError(string message) : Exception(message);

/// <summary>Python's UnicodeDecodeError (a ValueError): the text says which byte, where and why, as Python's does.</summary>
public class PyUnicodeDecodeError(string message) : PyValueError(message);

/// <summary>Python's FileNotFoundError for a path: <c>[Errno 2] No such file or directory: 'path'</c>.</summary>
public sealed class PyFileNotFoundException(string path)
    : FileNotFoundException($"[Errno 2] No such file or directory: {PyJson.ReprString(PyPath.Norm(path))}", path);

public static partial class Py
{
    // ---------------------------------------------------------------------------------------------
    // repr / str
    // ---------------------------------------------------------------------------------------------

    /// <summary>Python's <c>repr()</c> of a value tree or JSON value.</summary>
    public static string Repr(object? v)
    {
        var sb = new StringBuilder();
        AppendRepr(sb, v);
        return sb.ToString();
    }

    /// <summary>Python's <c>str()</c>: strings as they are, everything else as <see cref="Repr"/>.</summary>
    public static string Str(object? v) => v switch
    {
        string s => s,
        char c => c.ToString(),
        Guid g => g.ToString(),
        JsonValue n when n.GetValueKind() == System.Text.Json.JsonValueKind.String => n.GetValue<string>(),
        _ => Repr(v),
    };

    private static void AppendRepr(StringBuilder sb, object? v)
    {
        switch (v)
        {
            case null: sb.Append("None"); return;
            case string s: sb.Append(PyJson.ReprString(s)); return;
            case char c: sb.Append(PyJson.ReprString(c.ToString())); return;
            case bool b: sb.Append(b ? "True" : "False"); return;
            case float f: sb.Append(PyJson.FloatRepr(f)); return;
            case double d: sb.Append(PyJson.FloatRepr(d)); return;
            case Guid g: sb.Append("UUID('").Append(g.ToString()).Append("')"); return;
            case JsonValue n: AppendRepr(sb, PyJson.Scalar(n)); return;
            case JsonObject o:
                AppendDict(sb, o.Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value)));
                return;
            case Name n:
                sb.Append("Name(value=");
                AppendRepr(sb, n.Value);
                sb.Append(')');
                return;
            case Boxed bx:
                sb.Append("Boxed(type=").Append(bx.Type?.ToString(CultureInfo.InvariantCulture) ?? "None").Append(", value=");
                AppendRepr(sb, bx.Value);
                sb.Append(", object_id=").Append(bx.ObjectId?.ToString(CultureInfo.InvariantCulture) ?? "None").Append(')');
                return;
            case Obj o:
                sb.Append("Obj<").Append(o.Type.ToString(CultureInfo.InvariantCulture)).Append(">(");
                AppendDict(sb, o);
                sb.Append(')');
                return;
            case IEnumerable<KeyValuePair<string, object?>> d:
                AppendDict(sb, d);
                return;
            case ITuple t:
                sb.Append('(');
                for (int i = 0; i < t.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    AppendRepr(sb, t[i]);
                }
                if (t.Length == 1) sb.Append(',');
                sb.Append(')');
                return;
            case IEnumerable e:
            {
                sb.Append('[');
                bool first = true;
                foreach (var x in e)
                {
                    if (!first) sb.Append(", ");
                    first = false;
                    AppendRepr(sb, x);
                }
                sb.Append(']');
                return;
            }
        }
        if (VrbValues.TryInteger(v, out var i2))
        {
            sb.Append(i2.ToString(CultureInfo.InvariantCulture));
            return;
        }
        sb.Append(v.ToString());
    }

    private static void AppendDict(StringBuilder sb, IEnumerable<KeyValuePair<string, object?>> d)
    {
        sb.Append('{');
        bool first = true;
        foreach (var (k, x) in d)
        {
            if (!first) sb.Append(", ");
            first = false;
            sb.Append(PyJson.ReprString(k)).Append(": ");
            AppendRepr(sb, x);
        }
        sb.Append('}');
    }

    /// <summary>Python truthiness of a JSON or tree value.</summary>
    public static bool Truthy(object? v) => v switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        float f => f != 0,
        double d => d != 0,
        ICollection c => c.Count > 0,
        Obj o => o.Count > 0,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        JsonValue n => Truthy(PyJson.Scalar(n)),
        _ when VrbValues.TryInteger(v, out var i) => !i.IsZero,
        _ => true,
    };

    /// <summary>Python's <c>a == b</c> for JSON and tree scalars (1 == 1.0 == True).</summary>
    public static bool Eq(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (IsNumberCore(a) && IsNumberCore(b))
        {
            if (VrbValues.TryInteger(Num(a), out var x) && VrbValues.TryInteger(Num(b), out var y)) return x == y;
            return ToDouble(a) == ToDouble(b);
        }
        if (a is string sa && b is string sb) return sa == sb;
        return a.Equals(b);
    }

    private static bool IsNumberCore(object v) => v is bool or float or double || VrbValues.TryInteger(v, out _);

    private static object Num(object v) => v is bool b ? (b ? 1 : 0) : v;

    private static double ToDouble(object v) => v switch
    {
        bool b => b ? 1 : 0,
        float f => f,
        double d => d,
        _ => VrbValues.TryInteger(v, out var i) ? (double)i : throw new InvalidCastException(),
    };

    /// <summary>Python's <c>str.lower()</c> (close enough: invariant lower casing).</summary>
    public static string Lower(string s) => s.ToLowerInvariant();

    /// <summary>The characters Python's <c>str.strip()</c> and <c>str.isspace()</c> treat as whitespace.</summary>
    public static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r' or (>= '\x1c' and <= '\x1f')
        or '\x85' or '\xa0' or '\u1680' or (>= '\u2000' and <= '\u200a') or '\u2028' or '\u2029' or '\u202f' or '\u205f'
        or '\u3000';

    /// <summary>Python's <c>str.strip()</c>.</summary>
    public static string Strip(string s)
    {
        int a = 0, b = s.Length;
        while (a < b && IsSpace(s[a])) a++;
        while (b > a && IsSpace(s[b - 1])) b--;
        return s[a..b];
    }

    /// <summary>Python's <c>str.rstrip()</c>.</summary>
    public static string RStrip(string s)
    {
        int b = s.Length;
        while (b > 0 && IsSpace(s[b - 1])) b--;
        return s[..b];
    }

    /// <summary>Python's sorted() of strings (code point order).</summary>
    public static List<string> Sorted(IEnumerable<string> items)
    {
        var l = items.ToList();
        l.Sort(StringComparer.Ordinal);
        return l;
    }

    // ---------------------------------------------------------------------------------------------
    // numbers
    // ---------------------------------------------------------------------------------------------

    /// <summary>Python's <c>format(x, 'g')</c> (6 significant digits, round half to even on the exact value).</summary>
    public static string FormatG(double x, int precision = 6)
    {
        if (double.IsNaN(x)) return "nan";
        if (double.IsInfinity(x)) return x > 0 ? "inf" : "-inf";
        bool neg = double.IsNegative(x);
        if (x == 0) return neg ? "-0" : "0";
        // the exact decimal expansion, then round it ourselves (.NET rounds ties away from zero)
        var e = Math.Abs(x).ToString("E800", CultureInfo.InvariantCulture);
        int ePos = e.IndexOf('E');
        string digits = (e[0] + e[2..ePos]).TrimEnd('0');
        int decpt = int.Parse(e.AsSpan(ePos + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) + 1;
        if (digits.Length > precision)
        {
            var kept = BigInteger.Parse(digits[..precision], CultureInfo.InvariantCulture);
            char next = digits[precision];
            bool restNonZero = digits.AsSpan(precision + 1).IndexOfAnyExcept('0') >= 0;
            bool up = next > '5' || (next == '5' && (restNonZero || !kept.IsEven));
            if (up) kept += 1;
            var s = kept.ToString(CultureInfo.InvariantCulture);
            if (s.Length > precision)
            {
                decpt++;
                s = s[..precision];
            }
            digits = s.TrimEnd('0');
            if (digits.Length == 0) digits = "0";
        }
        int exp = decpt - 1;
        var sb = new StringBuilder();
        if (neg) sb.Append('-');
        if (exp >= -4 && exp < precision)
        {
            if (decpt <= 0) sb.Append("0.").Append('0', -decpt).Append(digits);
            else if (decpt >= digits.Length) sb.Append(digits).Append('0', decpt - digits.Length);
            else sb.Append(digits, 0, decpt).Append('.').Append(digits, decpt, digits.Length - decpt);
        }
        else
        {
            sb.Append(digits[0]);
            if (digits.Length > 1) sb.Append('.').Append(digits, 1, digits.Length - 1);
            sb.Append('e').Append(exp < 0 ? '-' : '+').Append(Math.Abs(exp).ToString("00", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>Unicode decimal digits as ASCII (Python's int() and float() accept any of them).</summary>
    private static string AsciiDigits(string s)
    {
        if (s.All(char.IsAscii)) return s;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (!char.IsAscii(c) && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.DecimalDigitNumber)
                sb.Append((char)('0' + (int)CharUnicodeInfo.GetDecimalDigitValue(c)));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static readonly Regex IntLiteral = new(@"^[+-]?[0-9](?:_?[0-9])*$", RegexOptions.CultureInvariant);
    private static readonly Regex FloatLiteral = new(
        @"^[+-]?(?:[0-9](?:_?[0-9])*(?:\.(?:[0-9](?:_?[0-9])*)?)?|\.[0-9](?:_?[0-9])*)(?:[eE][+-]?[0-9](?:_?[0-9])*)?$",
        RegexOptions.CultureInvariant);

    /// <summary>Python's <c>int(s)</c> for a string (base 10).</summary>
    public static long ParseInt(string s)
    {
        var t = AsciiDigits(Strip(s));
        if (!IntLiteral.IsMatch(t)) throw new PyValueError($"invalid literal for int() with base 10: {PyJson.ReprString(s)}");
        return long.Parse(t.Replace("_", ""), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
    }

    /// <summary>Python's <c>float(s)</c> for a string.</summary>
    public static double ParseFloat(string s)
    {
        var t = AsciiDigits(Strip(s));
        var low = t.ToLowerInvariant();
        string body = low.TrimStart('+', '-');
        bool minus = low.StartsWith('-');
        if (low.Length - body.Length <= 1)
        {
            if (body is "inf" or "infinity") return minus ? double.NegativeInfinity : double.PositiveInfinity;
            if (body == "nan") return minus ? -JsonViewNaN : JsonViewNaN;
        }
        if (!FloatLiteral.IsMatch(t)) throw new PyValueError($"could not convert string to float: {PyJson.ReprString(s)}");
        return double.Parse(t.Replace("_", ""), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private static readonly double JsonViewNaN = BitConverter.Int64BitsToDouble(0x7FF8000000000000);

    /// <summary>Python's <c>float(x)</c> for a JSON value.</summary>
    public static double Float(object? v) => v switch
    {
        string s => ParseFloat(s),
        bool b => b ? 1 : 0,
        float f => f,
        double d => d,
        JsonValue n => Float(PyJson.Scalar(n)),
        _ when VrbValues.TryInteger(v, out var i) => (double)i,
        _ => throw new PyTypeError($"float() argument must be a string or a real number, not '{TypeName(v)}'"),
    };

    /// <summary>Python's <c>int(x)</c> for a JSON value.</summary>
    public static long Int(object? v)
    {
        switch (v)
        {
            case string s: return ParseInt(s);
            case bool b: return b ? 1 : 0;
            case float or double:
            {
                double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (double.IsNaN(d)) throw new PyValueError("cannot convert float NaN to integer");
                if (double.IsInfinity(d)) throw new OverflowException("cannot convert float infinity to integer");
                return (long)Math.Truncate(d);
            }
        }
        if (VrbValues.TryInteger(v, out var i)) return (long)i;
        throw new PyTypeError($"int() argument must be a string, a bytes-like object or a real number, not '{TypeName(v)}'");
    }

    /// <summary>A tree or JSON integer as a long (null when it is not an integer).</summary>
    public static long? AsLong(object? v) =>
        v is not bool && VrbValues.TryInteger(v, out var i) && i >= long.MinValue && i <= long.MaxValue ? (long)i : null;

    /// <summary>A tree or JSON number as a double (Single values widen exactly, as Python's float does).</summary>
    public static double AsDouble(object? v) => v switch
    {
        double d => d,
        float f => f,
        bool b => b ? 1 : 0,
        JsonValue n => AsDouble(PyJson.Scalar(n)),
        _ when VrbValues.TryInteger(v, out var i) => (double)i,
        _ => throw new PyTypeError($"a number is needed, not '{TypeName(v)}'"),
    };

    /// <summary>The Python type name of a JSON value, for messages.</summary>
    public static string TypeName(object? v) => v switch
    {
        null => "NoneType",
        string => "str",
        bool => "bool",
        float or double => "float",
        JsonValue n => TypeName(PyJson.Scalar(n)),
        JsonObject => "dict",
        JsonArray => "list",
        IDictionary or IEnumerable<KeyValuePair<string, object?>> => "dict",
        IEnumerable => "list",
        _ when VrbValues.TryInteger(v, out _) => "int",
        _ => v.GetType().Name,
    };

    /// <summary>A JSON value that must be a string (Python fails with AttributeError on anything else).</summary>
    public static string AsStr(object? v) =>
        v as string ?? throw new PyTypeError($"'{TypeName(v)}' object has no attribute 'strip' (a string is needed)");

    /// <summary>Python list indexing: negative indices count from the end.</summary>
    public static T Index<T>(IReadOnlyList<T> list, long i)
    {
        long j = i < 0 ? i + list.Count : i;
        if (j < 0 || j >= list.Count) throw new PyIndexError("list index out of range");
        return list[(int)j];
    }

    // ---------------------------------------------------------------------------------------------
    // shlex.split (POSIX mode, no comments)
    // ---------------------------------------------------------------------------------------------

    /// <summary>Python's <c>shlex.split(s)</c>; throws <see cref="PyValueError"/> with shlex's messages.</summary>
    public static List<string> ShlexSplit(string s)
    {
        const string whitespace = " \t\r\n";
        var tokens = new List<string>();
        int pos = 0;
        char state = ' ';
        while (true)
        {
            var token = new StringBuilder();
            bool quoted = false;
            char escapedState = ' ';
            state = ' ';
            bool eof = false;
            while (true)
            {
                char c = pos < s.Length ? s[pos] : '\0';
                bool end = pos >= s.Length;
                pos++;
                if (state == ' ')
                {
                    if (end)
                    {
                        eof = true;
                        break;
                    }
                    if (whitespace.Contains(c))
                    {
                        if (token.Length > 0 || quoted) break;
                        continue;
                    }
                    if (c == '\\')
                    {
                        escapedState = 'a';
                        state = '\\';
                    }
                    else if (c is '\'' or '"') state = c;
                    else
                    {
                        token.Append(c);
                        state = 'a';
                    }
                }
                else if (state is '\'' or '"')
                {
                    quoted = true;
                    if (end) throw new PyValueError("No closing quotation");
                    if (c == state) state = 'a';
                    else if (c == '\\' && state == '"')
                    {
                        escapedState = state;
                        state = '\\';
                    }
                    else token.Append(c);
                }
                else if (state == '\\')
                {
                    if (end) throw new PyValueError("No escaped character");
                    // in quotes only the quote itself or the escape character may be escaped
                    if (escapedState is '\'' or '"' && c != state && c != escapedState) token.Append(state);
                    token.Append(c);
                    state = escapedState;
                }
                else // 'a'
                {
                    if (end)
                    {
                        eof = true;
                        break;
                    }
                    if (whitespace.Contains(c))
                    {
                        state = ' ';
                        if (token.Length > 0 || quoted) break;
                        continue;
                    }
                    if (c is '\'' or '"') state = c;
                    else if (c == '\\')
                    {
                        escapedState = 'a';
                        state = '\\';
                    }
                    else token.Append(c);
                }
            }
            if (token.Length > 0 || quoted) tokens.Add(token.ToString());
            if (eof) return tokens;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // fnmatch
    // ---------------------------------------------------------------------------------------------

    /// <summary>Python's <c>fnmatch.fnmatch(name, pattern)</c> on Windows (case folded, '/' as '\').</summary>
    public static bool Fnmatch(string name, string pattern)
    {
        static string NormCase(string x) => OperatingSystem.IsWindows() ? x.Replace('/', '\\').ToLowerInvariant() : x;
        return FnmatchCase(NormCase(name), NormCase(pattern));
    }

    public static bool FnmatchCase(string name, string pattern) =>
        Regex.IsMatch(name, "^(?:" + FnTranslate(pattern) + @")\z", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>fnmatch.translate (Python 3.13) as a .NET pattern body.</summary>
    private static string FnTranslate(string pat)
    {
        var res = new StringBuilder();
        bool lastStar = false;
        int i = 0, n = pat.Length;
        while (i < n)
        {
            char c = pat[i++];
            if (c == '*')
            {
                if (!lastStar) res.Append(".*");
                lastStar = true;
                continue;
            }
            lastStar = false;
            if (c == '?')
            {
                res.Append('.');
            }
            else if (c == '[')
            {
                int j = i;
                if (j < n && pat[j] == '!') j++;
                if (j < n && pat[j] == ']') j++;
                while (j < n && pat[j] != ']') j++;
                if (j >= n)
                {
                    res.Append(@"\[");
                    continue;
                }
                string stuff;
                if (!pat[i..j].Contains('-'))
                {
                    stuff = pat[i..j].Replace("\\", @"\\");
                }
                else
                {
                    var chunks = new List<string>();
                    int k = pat[i] == '!' ? i + 2 : i + 1;
                    while (true)
                    {
                        k = pat.IndexOf('-', k, j - k);
                        if (k < 0) break;
                        chunks.Add(pat[i..k]);
                        i = k + 1;
                        k += 3;
                        if (k > j) break;
                    }
                    var chunk = pat[i..j];
                    if (chunk.Length > 0) chunks.Add(chunk);
                    else chunks[^1] += "-";
                    for (int m = chunks.Count - 1; m > 0; m--)
                    {
                        if (chunks[m - 1].Length > 0 && chunks[m].Length > 0 && chunks[m - 1][^1] > chunks[m][0])
                        {
                            chunks[m - 1] = chunks[m - 1][..^1] + chunks[m][1..];
                            chunks.RemoveAt(m);
                        }
                    }
                    stuff = string.Join("-", chunks.Select(x => x.Replace("\\", @"\\").Replace("-", @"\-")));
                }
                stuff = Regex.Replace(stuff, @"([&~|\[])", @"\$1");
                i = j + 1;
                if (stuff.Length == 0) res.Append("(?!)");
                else if (stuff == "!") res.Append('.');
                else
                {
                    if (stuff[0] == '!') stuff = "^" + stuff[1..];
                    else if (stuff[0] == '^') stuff = "\\" + stuff;
                    res.Append('[').Append(stuff).Append(']');
                }
            }
            else
            {
                res.Append(Regex.Escape(c.ToString()));
            }
        }
        return res.ToString();
    }

    // ---------------------------------------------------------------------------------------------
    // str.format with keyword arguments
    // ---------------------------------------------------------------------------------------------

    // A port of CPython's Objects/stringlib/unicode_format.h (MarkupIterator, parse_field, field_name_split) and
    // Python/formatter_unicode.c (the format spec of str and int, and of int as a float), so a name pattern gives the
    // same text, or the same error message, as template.format(**kwargs) in the Python Vesper.

    /// <summary>
    /// Python's <c>template.format(**kwargs)</c> for string and integer keywords. Throws <see cref="PyKeyError"/>,
    /// <see cref="PyIndexError"/> (positional fields: there are no positional arguments) or <see cref="PyValueError"/>
    /// with Python's messages, and <see cref="PyTypeError"/> where Python raises TypeError or AttributeError.
    /// Attributes are limited to an int's <c>real</c>, <c>imag</c>, <c>numerator</c>, <c>denominator</c>.
    /// </summary>
    public static string Format(string template, IReadOnlyDictionary<string, object?> kwargs)
    {
        int auto = 0;
        return BuildString(template, kwargs, 2, ref auto);
    }

    private static string BuildString(string s, IReadOnlyDictionary<string, object?> kwargs, int recursionDepth, ref int auto)
    {
        if (recursionDepth <= 0) throw new PyValueError("Max string recursion exceeded");
        var sb = new StringBuilder();
        int pos = 0, end = s.Length;
        while (pos < end)
        {
            // MarkupIterator_next: literal text up to the first '{' or '}'
            int start = pos;
            char c = '\0';
            bool markup = false;
            while (pos < end)
            {
                c = s[pos++];
                if (c is '{' or '}')
                {
                    markup = true;
                    break;
                }
            }
            bool atEnd = pos >= end;
            int len = pos - start;
            if (c == '}' && markup && (atEnd || s[pos] != c)) throw new PyValueError("Single '}' encountered in format string");
            if (atEnd && c == '{' && markup) throw new PyValueError("Single '{' encountered in format string");
            if (markup)
            {
                if (s[pos] == c)
                {
                    pos++; // an escaped brace: literal text, no field
                    markup = false;
                }
                else
                {
                    len--;
                }
            }
            sb.Append(s, start, len);
            if (!markup) continue;
            ParseField(s, ref pos, out var fieldName, out var spec, out bool expand, out char conversion);
            var obj = GetField(fieldName, kwargs, ref auto);
            if (conversion != '\0')
            {
                obj = conversion switch
                {
                    'r' => Repr(obj),
                    's' => Str(obj),
                    'a' => Ascii(Repr(obj)),
                    _ => throw new PyValueError(conversion is > ' ' and < (char)128
                        ? $"Unknown conversion specifier {conversion}"
                        : $"Unknown conversion specifier \\x{(int)conversion:x}"),
                };
            }
            if (expand) spec = BuildString(spec, kwargs, recursionDepth - 1, ref auto);
            sb.Append(FormatValue(obj, spec));
        }
        return sb.ToString();
    }

    private static void ParseField(string s, ref int pos, out string fieldName, out string spec, out bool expand, out char conversion)
    {
        conversion = '\0';
        spec = "";
        expand = false;
        int nameStart = pos, end = s.Length;
        char c = '\0';
        while (pos < end)
        {
            c = s[pos++];
            if (c == '{') throw new PyValueError("unexpected '{' in field name");
            if (c == '[')
            {
                while (pos < end && s[pos] != ']') pos++;
                continue;
            }
            if (c is '}' or ':' or '!') break;
        }
        fieldName = s[nameStart..(pos - 1)];
        if (c is '!' or ':')
        {
            if (c == '!')
            {
                if (pos >= end) throw new PyValueError("end of string while looking for conversion specifier");
                conversion = s[pos++];
                if (pos < end)
                {
                    c = s[pos++];
                    if (c == '}') return;
                    if (c != ':') throw new PyValueError("expected ':' after conversion specifier");
                }
            }
            int specStart = pos, count = 1;
            while (pos < end)
            {
                c = s[pos++];
                if (c == '{')
                {
                    expand = true;
                    count++;
                }
                else if (c == '}' && --count == 0)
                {
                    spec = s[specStart..(pos - 1)];
                    return;
                }
            }
            throw new PyValueError("unmatched '{' in format spec");
        }
        if (c != '}') throw new PyValueError("expected '}' before end of string");
    }

    /// <summary>A run of decimal digits as an index (-1 when it is not one), as CPython's get_integer.</summary>
    private static long GetInteger(string s)
    {
        if (s.Length == 0) return -1;
        long v = 0;
        foreach (char ch in s)
        {
            int d = (int)char.GetNumericValue(ch);
            if (!char.IsDigit(ch) || d < 0) return -1;
            if (v > (long.MaxValue - d) / 10) throw new PyValueError("Too many decimal digits in format string");
            v = v * 10 + d;
        }
        return v;
    }

    private static object? GetField(string name, IReadOnlyDictionary<string, object?> kwargs, ref int auto)
    {
        int i = 0;
        while (i < name.Length && name[i] is not ('.' or '[')) i++;
        string first = name[..i];
        long index = GetInteger(first);
        if (first.Length == 0) index = auto++;
        object? obj;
        if (index >= 0) throw new PyIndexError($"Replacement index {index} out of range for positional args tuple");
        if (!kwargs.TryGetValue(first, out obj)) throw new PyKeyError(first);
        while (i < name.Length)
        {
            char c = name[i++];
            int start = i;
            string part;
            bool attribute = c == '.';
            if (c == '.')
            {
                while (i < name.Length && name[i] is not ('.' or '[')) i++;
                part = name[start..i];
            }
            else if (c == '[')
            {
                while (i < name.Length && name[i] != ']') i++;
                if (i >= name.Length) throw new PyValueError("Missing ']' in format string");
                part = name[start..i];
                i++;
            }
            else
            {
                throw new PyValueError("Only '.' or '[' may follow ']' in format field specifier");
            }
            if (part.Length == 0) throw new PyValueError("Empty attribute in format string");
            obj = attribute ? GetAttribute(obj, part) : GetItem(obj, part);
        }
        return obj;
    }

    private static object? GetAttribute(object? obj, string attr)
    {
        if (obj is not bool && AsLong(obj) is { } l)
        {
            switch (attr)
            {
                case "real" or "numerator": return l;
                case "imag": return 0L;
                case "denominator": return 1L;
            }
        }
        // Python raises AttributeError (not caught where name patterns are formatted, like TypeError); other
        // attributes, e.g. a str's methods, would format as "<built-in method ...>"
        throw new PyTypeError($"'{TypeName(obj)}' object has no attribute '{attr}'");
    }

    private static object? GetItem(object? obj, string key)
    {
        long idx = GetInteger(key);
        if (obj is string s)
        {
            if (idx < 0) throw new PyTypeError("string indices must be integers, not 'str'");
            if (idx >= s.Length) throw new PyIndexError("string index out of range");
            return s[(int)idx].ToString();
        }
        throw new PyTypeError($"'{TypeName(obj)}' object is not subscriptable");
    }

    /// <summary>Python's <c>ascii()</c> from a <c>repr()</c>: non-ASCII characters escaped.</summary>
    private static string Ascii(string repr)
    {
        var sb = new StringBuilder();
        foreach (var r in repr.EnumerateRunes())
        {
            if (r.Value < 0x80) sb.Append((char)r.Value);
            else if (r.Value <= 0xFF) sb.Append(CultureInfo.InvariantCulture, $"\\x{r.Value:x2}");
            else if (r.Value <= 0xFFFF) sb.Append(CultureInfo.InvariantCulture, $"\\u{r.Value:x4}");
            else sb.Append(CultureInfo.InvariantCulture, $"\\U{r.Value:x8}");
        }
        return sb.ToString();
    }

    private sealed class FormatSpec
    {
        public char Fill = ' ', Align, Sign, Type;
        public bool Alternate, NoNegZero;
        public long Width = -1, Precision = -1;
        /// <summary>'\0', ',' or '_'; <see cref="GroupFour"/> for '_' in bin/oct/hex.</summary>
        public char Thousands;
        public bool GroupFour;
    }

    private static bool IsAlign(char c) => c is '<' or '>' or '=' or '^';

    /// <summary>Digits of a width or precision; how many were read.</summary>
    private static int SpecInteger(string s, ref int pos, out long value)
    {
        value = 0;
        int n = 0;
        while (pos < s.Length && char.IsDigit(s[pos]))
        {
            long d = (long)char.GetNumericValue(s[pos]);
            if (value > (long.MaxValue - d) / 10) throw new PyValueError("Too many decimal digits in format string");
            value = value * 10 + d;
            pos++;
            n++;
        }
        return n;
    }

    private static string FormatCode(char c) => c is > ' ' and < (char)128 ? $"'{c}'" : $"'\\x{(int)c:x}'";

    /// <summary>CPython's parse_internal_render_format_spec.</summary>
    private static FormatSpec ParseSpec(string s, string typeName, char defaultType, char defaultAlign)
    {
        var f = new FormatSpec { Align = defaultAlign, Type = defaultType };
        int pos = 0, end = s.Length;
        bool alignSpecified = false, fillSpecified = false;
        if (end - pos >= 2 && IsAlign(s[pos + 1]))
        {
            f.Align = s[pos + 1];
            f.Fill = s[pos];
            fillSpecified = alignSpecified = true;
            pos += 2;
        }
        else if (end - pos >= 1 && IsAlign(s[pos]))
        {
            f.Align = s[pos];
            alignSpecified = true;
            pos++;
        }
        if (end - pos >= 1 && s[pos] is ' ' or '+' or '-') f.Sign = s[pos++];
        if (end - pos >= 1 && s[pos] == 'z')
        {
            f.NoNegZero = true;
            pos++;
        }
        if (end - pos >= 1 && s[pos] == '#')
        {
            f.Alternate = true;
            pos++;
        }
        if (!fillSpecified && end - pos >= 1 && s[pos] == '0')
        {
            f.Fill = '0';
            if (!alignSpecified && defaultAlign == '>') f.Align = '=';
            pos++;
        }
        if (SpecInteger(s, ref pos, out long width) > 0) f.Width = width;
        if (end - pos > 0 && s[pos] == ',')
        {
            f.Thousands = ',';
            pos++;
        }
        if (end - pos > 0 && s[pos] == '_')
        {
            if (f.Thousands != '\0') throw new PyValueError("Cannot specify both ',' and '_'.");
            f.Thousands = '_';
            pos++;
        }
        if (end - pos > 0 && s[pos] == ',' && f.Thousands == '_') throw new PyValueError("Cannot specify both ',' and '_'.");
        if (end - pos > 0 && s[pos] == '.')
        {
            pos++;
            if (SpecInteger(s, ref pos, out long prec) == 0) throw new PyValueError("Format specifier missing precision");
            f.Precision = prec;
        }
        if (end - pos > 1) throw new PyValueError($"Invalid format specifier '{s}' for object of type '{typeName}'");
        if (end - pos == 1) f.Type = s[pos];
        if (f.Thousands != '\0')
        {
            switch (f.Type)
            {
                case 'd' or 'e' or 'f' or 'g' or 'E' or 'G' or '%' or 'F' or '\0':
                    break;
                case 'b' or 'o' or 'x' or 'X' when f.Thousands == '_':
                    f.GroupFour = true;
                    break;
                default:
                    throw new PyValueError($"Cannot specify '{f.Thousands}' with {FormatCode(f.Type)}.");
            }
        }
        return f;
    }

    /// <summary>
    /// <c>format(value, spec)</c> for the strings and integers a name pattern formats (other values only with an empty
    /// spec, as <c>str()</c>).
    /// </summary>
    public static string FormatValue(object? value, string spec)
    {
        if (spec.Length == 0) return Str(value);
        if (value is string s) return FormatString(s, ParseSpec(spec, "str", 's', '<'));
        if (value is not bool && AsLong(value) is { } l)
        {
            var f = ParseSpec(spec, "int", 'd', '>');
            return f.Type switch
            {
                'b' or 'c' or 'd' or 'o' or 'x' or 'X' or 'n' => FormatInt(l, f),
                'e' or 'E' or 'f' or 'F' or 'g' or 'G' or '%' => FormatIntAsFloat(l, f),
                _ => throw new PyValueError($"Unknown format code {FormatCode(f.Type)} for object of type 'int'"),
            };
        }
        throw new PyTypeError($"unsupported format string passed to {TypeName(value)}.__format__");
    }

    private static string FormatString(string s, FormatSpec f)
    {
        if (f.Type != 's') throw new PyValueError($"Unknown format code {FormatCode(f.Type)} for object of type 'str'");
        if (f.Sign != '\0')
            throw new PyValueError(f.Sign == ' ' ? "Space not allowed in string format specifier" : "Sign not allowed in string format specifier");
        if (f.NoNegZero) throw new PyValueError("Negative zero coercion (z) not allowed in string format specifier");
        if (f.Alternate) throw new PyValueError("Alternate form (#) not allowed in string format specifier");
        if (f.Align == '=') throw new PyValueError("'=' alignment not allowed in string format specifier");
        var body = f.Precision >= 0 && f.Precision < s.Length ? s[..(int)f.Precision] : s;
        long padding = f.Width - body.Length;
        if (padding <= 0) return body;
        string Pad(long n) => new(f.Fill, (int)n);
        return f.Align switch
        {
            '>' => Pad(padding) + body,
            '^' => Pad(padding / 2) + body + Pad(padding - padding / 2),
            _ => body + Pad(padding),
        };
    }

    private static string FormatInt(long v, FormatSpec f)
    {
        if (f.Precision != -1) throw new PyValueError("Precision not allowed in integer format specifier");
        if (f.NoNegZero) throw new PyValueError("Negative zero coercion (z) not allowed in integer format specifier");
        string sign = "", prefix = "", digits, remainder = "";
        if (f.Type == 'c')
        {
            if (f.Sign != '\0') throw new PyValueError("Sign not allowed with integer format specifier 'c'");
            if (f.Alternate) throw new PyValueError("Alternate form (#) not allowed with integer format specifier 'c'");
            if (v < 0 || v > 0x10FFFF) throw new OverflowException("%c arg not in range(0x110000)"); // OverflowError
            digits = "";
            remainder = v <= 0xFFFF ? ((char)(int)v).ToString() : char.ConvertFromUtf32((int)v);
        }
        else
        {
            var mag = BigInteger.Abs(new BigInteger(v));
            digits = f.Type switch
            {
                'b' => ToBase(mag, 2),
                'o' => ToBase(mag, 8),
                'x' => ToBase(mag, 16),
                'X' => ToBase(mag, 16).ToUpperInvariant(),
                _ => mag.ToString(CultureInfo.InvariantCulture),
            };
            if (f.Alternate) prefix = f.Type switch { 'b' => "0b", 'o' => "0o", 'x' => "0x", 'X' => "0X", _ => "" };
            sign = v < 0 ? "-" : f.Sign is '+' or ' ' ? f.Sign.ToString() : "";
        }
        // 'n' uses the locale, which Python leaves at "C": no grouping
        char sep = f.Type == 'n' ? '\0' : f.Thousands;
        return FillNumber(sign + prefix, digits, remainder, f, sep, f.GroupFour ? 4 : 3);
    }

    private static string ToBase(BigInteger mag, int b)
    {
        if (mag.IsZero) return "0";
        var sb = new StringBuilder();
        while (!mag.IsZero)
        {
            sb.Insert(0, "0123456789abcdef"[(int)(mag % b)]);
            mag /= b;
        }
        return sb.ToString();
    }

    private static string FormatIntAsFloat(long v, FormatSpec f)
    {
        double x = v; // Python's float(int): correctly rounded
        char type = f.Type;
        if (f.Precision > int.MaxValue) throw new PyValueError("precision too big");
        int prec = f.Precision < 0 ? 6 : (int)f.Precision;
        string suffix = "";
        if (type == '%')
        {
            x *= 100;
            type = 'f';
            suffix = "%";
        }
        double a = Math.Abs(x); // an integer: no -0, no rounding to zero, so 'z' changes nothing
        string text = type switch
        {
            'f' or 'F' => new BigInteger(a).ToString(CultureInfo.InvariantCulture) +
                          (prec > 0 ? "." + new string('0', prec) : f.Alternate ? "." : ""),
            'e' or 'E' => Exponent(a, prec, f.Alternate),
            _ => General(a, prec == 0 ? 1 : prec, f.Alternate),
        };
        if (type is 'E' or 'G') text = text.ToUpperInvariant();
        int split = 0;
        while (split < text.Length && char.IsAsciiDigit(text[split])) split++;
        string sign = x < 0 ? "-" : f.Sign is '+' or ' ' ? f.Sign.ToString() : "";
        return FillNumber(sign, text[..split], text[split..] + suffix, f, f.Thousands, 3);
    }

    /// <summary>The exact decimal digits of a finite double (no trailing zeros) and the decimal point position.</summary>
    private static (string Digits, int Decpt) ExactDigits(double a)
    {
        if (a == 0) return ("0", 1);
        var e = a.ToString("E800", CultureInfo.InvariantCulture);
        int ePos = e.IndexOf('E');
        string digits = (e[0] + e[2..ePos]).TrimEnd('0');
        return (digits, int.Parse(e.AsSpan(ePos + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) + 1);
    }

    /// <summary>Exactly <paramref name="keep"/> significant digits, rounded half to even on the exact value.</summary>
    private static (string Digits, int Decpt) RoundDigits(double a, int keep)
    {
        var (digits, decpt) = ExactDigits(a);
        if (digits.Length <= keep) return (digits + new string('0', keep - digits.Length), decpt);
        var kept = BigInteger.Parse(digits[..keep], CultureInfo.InvariantCulture);
        char next = digits[keep];
        bool restNonZero = digits.AsSpan(keep + 1).IndexOfAnyExcept('0') >= 0;
        if (next > '5' || (next == '5' && (restNonZero || !kept.IsEven))) kept += 1;
        var s = kept.ToString(CultureInfo.InvariantCulture).PadLeft(keep, '0');
        if (s.Length > keep)
        {
            decpt++;
            s = s[..keep];
        }
        return (s, decpt);
    }

    private static string ExponentPart(int exp) =>
        (exp < 0 ? "e-" : "e+") + Math.Abs(exp).ToString("00", CultureInfo.InvariantCulture);

    /// <summary><c>format(a, ".{prec}e")</c> for a non-negative finite double.</summary>
    private static string Exponent(double a, int prec, bool alternate)
    {
        var (d, decpt) = RoundDigits(a, prec + 1);
        int exp = a == 0 ? 0 : decpt - 1;
        return d[..1] + (prec > 0 ? "." + d[1..] : alternate ? "." : "") + ExponentPart(exp);
    }

    /// <summary><c>format(a, ".{prec}g")</c> (with '#': trailing zeros and the point kept) for a non-negative finite double.</summary>
    private static string General(double a, int prec, bool alternate)
    {
        var (d, decpt) = RoundDigits(a, prec);
        int exp = a == 0 ? 0 : decpt - 1;
        if (a == 0) decpt = 1;
        string text;
        if (exp >= -4 && exp < prec)
        {
            if (decpt <= 0) text = "0." + new string('0', -decpt) + d;
            else if (decpt >= d.Length) text = d + new string('0', decpt - d.Length) + ".";
            else text = d[..decpt] + "." + d[decpt..];
            if (!alternate) text = text.TrimEnd('0').TrimEnd('.');
            return text;
        }
        string mantissa = d[..1] + "." + d[1..];
        if (!alternate) mantissa = mantissa.TrimEnd('0').TrimEnd('.');
        return mantissa + ExponentPart(exp);
    }

    /// <summary>calc_number_widths + fill_number: sign and prefix, grouped digits (zero padding grouped too when the
    /// fill is '0' with '=' alignment), the rest, padded to the width.</summary>
    private static string FillNumber(string lead, string digits, string remainder, FormatSpec f, char sep, int group)
    {
        long minWidth = f.Fill == '0' && f.Align == '=' ? f.Width - lead.Length - remainder.Length : 0;
        string grouped = digits.Length == 0 ? "" : InsertGrouping(digits, minWidth, sep == '\0' ? 0 : group, sep);
        long padding = f.Width - (lead.Length + grouped.Length + remainder.Length);
        string Pad(long n) => n > 0 ? new string(f.Fill, (int)n) : "";
        return f.Align switch
        {
            '<' => lead + grouped + remainder + Pad(padding),
            '^' => Pad(padding / 2) + lead + grouped + remainder + Pad(padding - padding / 2),
            '=' => lead + Pad(padding) + grouped + remainder,
            _ => Pad(padding) + lead + grouped + remainder,
        };
    }

    /// <summary>_PyUnicode_InsertThousandsGrouping: groups from the right, adding zeros until <paramref name="minWidth"/>.</summary>
    private static string InsertGrouping(string digits, long minWidth, int group, char sep)
    {
        var parts = new List<string>();
        long remaining = digits.Length;
        bool broken = false;
        if (group > 0)
        {
            while (true)
            {
                long l = Math.Min(group, Math.Max(Math.Max(remaining, minWidth), 1));
                long zeros = Math.Max(0, l - remaining), chars = Math.Max(0, Math.Min(remaining, l));
                parts.Add(new string('0', (int)zeros) + digits.Substring((int)(remaining - chars), (int)chars));
                remaining -= chars;
                minWidth -= l;
                if (remaining <= 0 && minWidth <= 0)
                {
                    broken = true;
                    break;
                }
                minWidth -= 1;
            }
        }
        if (!broken)
        {
            long l = Math.Max(Math.Max(remaining, minWidth), 1);
            long zeros = Math.Max(0, l - remaining), chars = Math.Max(0, Math.Min(remaining, l));
            parts.Add(new string('0', (int)zeros) + digits.Substring((int)(remaining - chars), (int)chars));
        }
        parts.Reverse();
        return string.Join(sep == '\0' ? "" : sep.ToString(), parts);
    }

    // ---------------------------------------------------------------------------------------------
    // dict access as Python's subscripts (KeyError / TypeError)
    // ---------------------------------------------------------------------------------------------

    /// <summary><c>d[key]</c> on a JSON value: KeyError when missing, TypeError when it is not a dict.</summary>
    public static object? Item(object? d, string key)
    {
        if (d is IDictionary<string, object?> dict)
            return dict.TryGetValue(key, out var v) ? v : throw new PyKeyError(key);
        throw new PyTypeError($"'{TypeName(d)}' object is not subscriptable");
    }

    /// <summary><c>d[key] = value</c> on a JSON value: TypeError when it is not a dict.</summary>
    public static void SetItem(object? d, string key, object? value)
    {
        if (d is IDictionary<string, object?> dict) dict[key] = value;
        else throw new PyTypeError($"'{TypeName(d)}' object does not support item assignment");
    }

    /// <summary><c>d.get(key)</c> on a JSON value that must be a dict.</summary>
    public static object? Get(object? d, string key, object? fallback = null)
    {
        if (d is IDictionary<string, object?> dict) return dict.TryGetValue(key, out var v) ? v : fallback;
        throw new PyTypeError($"'{TypeName(d)}' object has no attribute 'get'");
    }

    /// <summary>Python's <c>datetime.now().astimezone().isoformat()</c>.</summary>
    public static string IsoNow()
    {
        var now = DateTimeOffset.Now;
        long micro = now.Ticks % TimeSpan.TicksPerSecond / 10;
        var off = now.Offset;
        string sign = off < TimeSpan.Zero ? "-" : "+";
        off = off.Duration();
        string text = now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        if (micro != 0) text += "." + micro.ToString("000000", CultureInfo.InvariantCulture);
        return text + sign + off.Hours.ToString("00", CultureInfo.InvariantCulture) + ":" + off.Minutes.ToString("00", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Path text as Python's pathlib prints it, and its file helpers (Python reads with universal newlines and writes
/// os.linesep, so the files Vesper writes have CRLF line ends on Windows like the Python version's).
/// </summary>
public static class PyPath
{
    /// <summary><c>str(Path(p))</c>: separators unified, "." parts and trailing separators dropped.</summary>
    public static string Norm(string p)
    {
        if (p.Length == 0) return ".";
        if (!OperatingSystem.IsWindows())
        {
            var joined = (p.StartsWith('/') ? "/" : "") + string.Join('/', p.Split('/').Where(x => x.Length > 0 && x != "."));
            return joined.Length == 0 ? "." : joined;
        }
        p = p.Replace('/', '\\');
        string prefix = "";
        if (p.StartsWith(@"\\"))
        {
            // UNC: \\server\share is the root, as pathlib keeps it (a bare share prints as "\\server\share\")
            var head = p[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (head.Length < 2) return p;
            prefix = $@"\\{head[0]}\{head[1]}\";
            p = string.Join('\\', head.Skip(2));
        }
        else if (p.Length >= 2 && p[1] == ':')
        {
            prefix = p[..2];
            p = p[2..];
            if (p.StartsWith('\\'))
            {
                prefix += "\\";
                p = p.TrimStart('\\');
            }
        }
        else if (p.StartsWith('\\'))
        {
            prefix = "\\";
            p = p.TrimStart('\\');
        }
        var parts = p.Split('\\').Where(x => x.Length > 0 && x != ".");
        var result = prefix + string.Join('\\', parts);
        return result.Length == 0 ? "." : result;
    }

    /// <summary><c>Path(p) / child</c>.</summary>
    public static string Join(string p, params string[] children) => Norm(Path.Combine([p, .. children]));

    /// <summary><c>Path(p).name</c>.</summary>
    public static string Name(string p)
    {
        var n = Norm(p);
        int i = n.LastIndexOfAny(['\\', '/']);
        var name = i >= 0 ? n[(i + 1)..] : n;
        return name == "." || (name.Length == 2 && name[1] == ':') ? "" : name;
    }

    /// <summary><c>Path(p).parent</c>.</summary>
    public static string Parent(string p)
    {
        var n = Norm(p);
        int i = n.LastIndexOfAny(['\\', '/']);
        if (i < 0) return n.Length == 2 && n[1] == ':' ? n : ".";
        var parent = n[..i];
        if (parent.Length == 0 || (parent.Length == 2 && parent[1] == ':') || parent == @"\") return n[..(i + 1)];
        return parent;
    }

    /// <summary><c>path.read_text(encoding="utf-8" or "utf-8-sig")</c>: strict UTF-8, universal newlines, and
    /// Python's errors: <see cref="PyFileNotFoundException"/>, PermissionError for a folder,
    /// <see cref="PyUnicodeDecodeError"/>.</summary>
    public static string ReadText(string path, bool sig = false)
    {
        if (!File.Exists(path))
        {
            if (Directory.Exists(path))
                throw new UnauthorizedAccessException($"[Errno 13] Permission denied: {PyJson.ReprString(Norm(path))}");
            throw new PyFileNotFoundException(path);
        }
        var bytes = File.ReadAllBytes(path);
        int start = sig && bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var text = Py.DecodeUtf8(bytes, start);
        return text.Contains('\r') ? text.Replace("\r\n", "\n").Replace('\r', '\n') : text;
    }

    /// <summary><c>path.write_text(text, encoding="utf-8")</c>: newlines become the platform's line end; a missing
    /// folder is <see cref="PyFileNotFoundException"/>, like Python's.</summary>
    public static void WriteText(string path, string text)
    {
        if (Environment.NewLine != "\n") text = text.Replace("\n", Environment.NewLine);
        try
        {
            File.WriteAllBytes(path, StrictUtf8.GetBytes(text));
        }
        catch (DirectoryNotFoundException)
        {
            throw new PyFileNotFoundException(path);
        }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Sorts paths the way Python sorts Path objects on Windows (case folded, part by part).</summary>
    public static List<string> SortPaths(IEnumerable<string> paths)
    {
        var l = paths.ToList();
        if (OperatingSystem.IsWindows())
            l.Sort((a, b) => string.CompareOrdinal(a.ToLowerInvariant().Replace('/', '\\'), b.ToLowerInvariant().Replace('/', '\\')));
        else l.Sort(StringComparer.Ordinal);
        return l;
    }

    /// <summary>The entries of a folder, as <c>sorted(folder.iterdir())</c> gives them.</summary>
    public static List<string> SortedEntries(string folder) =>
        SortPaths(Directory.EnumerateFileSystemEntries(folder).Select(e => Join(folder, Path.GetFileName(e))));

    /// <summary><c>shutil.copytree(src, dst)</c>: the folder must not exist; files keep their times.</summary>
    public static void CopyTree(string src, string dst)
    {
        if (Directory.Exists(dst) || File.Exists(dst)) throw new IOException($"{dst} already exists");
        Directory.CreateDirectory(dst);
        foreach (var e in Directory.EnumerateFileSystemEntries(src))
        {
            var target = Path.Combine(dst, Path.GetFileName(e));
            if (Directory.Exists(e)) CopyTree(e, target);
            else File.Copy(e, target);
        }
        Directory.SetLastWriteTimeUtc(dst, Directory.GetLastWriteTimeUtc(src));
    }

    /// <summary><c>shutil.rmtree(p, ignore_errors=True)</c>.</summary>
    public static void RmTree(string p)
    {
        try
        {
            Directory.Delete(p, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Python's <c>Path.__eq__</c> on Windows (case folded).</summary>
    public static bool Same(string a, string b) =>
        string.Equals(Norm(a), Norm(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
