using System.Globalization;
using System.Text;
using Vesper.Core.Json;

namespace Vesper.Core;

// The formatting and text helpers the CLI and the companion print with, so their output reads as the Python
// version's: f"{x:.1f}", round(), time.time(), len() and slicing by code points, " ".join(s.split()), and the
// JSON access the Python code does on parsed replies (d.get, `a or b`, iterating a list that may be missing).
public static partial class Py
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ---------------------------------------------------------------------------------------------
    // numbers
    // ---------------------------------------------------------------------------------------------

    /// <summary><c>f"{x:.{digits}f}"</c>. .NET's "F" format rounds the exact binary value half to even, as Python
    /// does (0.125 gives "0.12", 2.675 gives "2.67"); only nan and inf are spelled differently.</summary>
    public static string F(double x, int digits = 0) =>
        double.IsNaN(x) ? "nan" : double.IsInfinity(x) ? (x > 0 ? "inf" : "-inf") : x.ToString("F" + digits, Inv);

    /// <summary><c>f"{v:.{digits}f}"</c> of a JSON number (ints and bools too).</summary>
    public static string F(object? v, int digits = 0) => F(AsDouble(v), digits);

    /// <summary><c>f"{v:{width}.{digits}f}"</c> (right-aligned).</summary>
    public static string F(object? v, int width, int digits) => F(v, digits).PadLeft(width);

    /// <summary><c>f"{x:+.{digits}f}"</c></summary>
    public static string SignedF(double x, int digits = 0)
    {
        var s = F(x, digits);
        return s.StartsWith('-') ? s : "+" + s;
    }

    /// <summary><c>round(x)</c>: half to even, an int.</summary>
    public static long Round(double x) => (long)Math.Round(x, MidpointRounding.ToEven);

    /// <summary><c>round(x, digits)</c>: half to even on the exact value, a float.</summary>
    public static double Round(double x, int digits) => double.IsFinite(x) ? double.Parse(F(x, digits), Inv) : x;

    /// <summary><c>time.time()</c></summary>
    public static double Now() => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

    /// <summary><c>isinstance(v, (int, float))</c> (bools are ints in Python).</summary>
    public static bool IsNumber(object? v) => v is not null && IsNumberCore(v);

    // ---------------------------------------------------------------------------------------------
    // text by code points
    // ---------------------------------------------------------------------------------------------

    /// <summary><c>len(s)</c>: code points.</summary>
    public static int Len(string s) => HasSurrogates(s) ? s.EnumerateRunes().Count() : s.Length;

    /// <summary><c>s.ljust(width)</c>: padded to <paramref name="width"/> code points.</summary>
    public static string LJust(string s, int width) => s + new string(' ', Math.Max(0, width - Len(s)));

    /// <summary><c>s[:n]</c> by code points (never cuts a character in two).</summary>
    public static string Head(string s, int n)
    {
        if (n <= 0) return "";
        if (s.Length <= n) return s;
        if (!HasSurrogates(s)) return s[..n];
        var i = 0;
        for (var cp = 0; i < s.Length && cp < n; cp++) i += char.IsSurrogatePair(s, i) ? 2 : 1;
        return s[..i];
    }

    /// <summary><c>s[-n:]</c> by code points.</summary>
    public static string Tail(string s, int n)
    {
        if (n <= 0) return "";
        if (s.Length <= n) return s;
        if (!HasSurrogates(s)) return s[^n..];
        var i = s.Length;
        for (var cp = 0; i > 0 && cp < n; cp++) i -= i >= 2 && char.IsSurrogatePair(s[i - 2], s[i - 1]) ? 2 : 1;
        return s[i..];
    }

    private static bool HasSurrogates(string s)
    {
        foreach (var c in s)
            if (char.IsSurrogate(c)) return true;
        return false;
    }

    /// <summary><c>" ".join(s.split())</c></summary>
    public static string Squash(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // ---------------------------------------------------------------------------------------------
    // bytes
    // ---------------------------------------------------------------------------------------------

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary><c>data.decode("utf-8")</c>: invalid bytes are <see cref="PyUnicodeDecodeError"/> with Python's text
    /// (which byte, where, and why), not .NET's.</summary>
    public static string DecodeUtf8(byte[] b, int start = 0)
    {
        try
        {
            return StrictUtf8.GetString(b, start, b.Length - start);
        }
        catch (DecoderFallbackException)
        {
            throw new PyUnicodeDecodeError(Utf8Error(b, start));
        }
    }

    // CPython's UTF-8 decoder: the first bad sequence, from its lead byte to the last byte that still fitted
    private static string Utf8Error(byte[] b, int start)
    {
        for (var i = start; i < b.Length;)
        {
            int c = b[i];
            if (c < 0x80)
            {
                i++;
                continue;
            }
            var need = c is >= 0xC2 and <= 0xDF ? 1 : c is >= 0xE0 and <= 0xEF ? 2 : c is >= 0xF0 and <= 0xF4 ? 3 : 0;
            if (need == 0) return Utf8Message(b, start, i, i + 1, "invalid start byte");
            for (var k = 1; k <= need; k++)
            {
                if (i + k >= b.Length) return Utf8Message(b, start, i, b.Length, "unexpected end of data");
                int d = b[i + k];
                var ok = k > 1 || c is not (0xE0 or 0xED or 0xF0 or 0xF4)
                    ? d is >= 0x80 and <= 0xBF
                    : c switch
                    {
                        0xE0 => d is >= 0xA0 and <= 0xBF, // overlong
                        0xED => d is >= 0x80 and <= 0x9F, // surrogates
                        0xF0 => d is >= 0x90 and <= 0xBF, // overlong
                        _ => d is >= 0x80 and <= 0x8F, // past U+10FFFF
                    };
                if (!ok) return Utf8Message(b, start, i, i + k, "invalid continuation byte");
            }
            i += need + 1;
        }
        return "'utf-8' codec can't decode bytes: invalid data";
    }

    private static string Utf8Message(byte[] b, int origin, int start, int end, string reason) => end - start == 1
        ? $"'utf-8' codec can't decode byte 0x{b[start]:x2} in position {start - origin}: {reason}"
        : $"'utf-8' codec can't decode bytes in position {start - origin}-{end - 1 - origin}: {reason}";

    // ---------------------------------------------------------------------------------------------
    // JSON access as the Python code does it on parsed replies
    // ---------------------------------------------------------------------------------------------

    /// <summary><c>a or b</c>.</summary>
    public static object? Or(object? a, object? b) => Truthy(a) ? a : b;

    /// <summary>The items of a JSON list (none when it is anything else: <c>for x in r.get(k) or []</c>).</summary>
    public static List<object?> Items(object? l) => l as List<object?> ?? [];

    /// <summary>The entries of a JSON object (none when it is anything else).</summary>
    public static IEnumerable<KeyValuePair<string, object?>> Pairs(object? d) =>
        d as IEnumerable<KeyValuePair<string, object?>> ?? [];

    /// <summary><c>l[i]</c> on a JSON list (negative from the end).</summary>
    public static object? At(object? l, int i) =>
        l is List<object?> list ? Index(list, i) : throw new PyTypeError($"'{TypeName(l)}' object is not subscriptable");

    /// <summary>A JSON list of strings.</summary>
    public static List<object?> List(IEnumerable<string> items) => items.Cast<object?>().ToList();

    /// <summary><c>"" if n == 1 else "s"</c></summary>
    public static string S(long n) => n == 1 ? "" : "s";
}
