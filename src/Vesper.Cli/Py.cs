using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using Vesper.Core.Json;

namespace Vesper.Cli;

/// <summary>
/// Python's view of JSON values (what <see cref="PyJson.Loads"/> gives: <see cref="JsonDict"/>, lists, strings, longs,
/// doubles, bools, null) and the f-string formatting the Python CLI prints them with, so the text comes out the same:
/// <c>str()</c>, truthiness, <c>dict[key]</c> (KeyError), <c>dict.get</c>, <c>f"{x:.1f}"</c> with round-half-even on
/// the exact binary value, widths and alignment.
/// </summary>
public static class Py
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ------------------------------------------------------------------ access

    /// <summary><c>d[key]</c>: a missing key is <see cref="KeyError"/>.</summary>
    public static object? Get(object? d, string key) =>
        d is JsonDict o && o.TryGetValue(key, out var v) ? v : throw new KeyError(key);

    /// <summary><c>d[i]</c> on a list.</summary>
    public static object? At(object? l, int i) =>
        l is List<object?> list ? list[i < 0 ? list.Count + i : i] : throw new PyError("TypeError", "object is not subscriptable");

    /// <summary><c>d.get(key, default)</c>.</summary>
    public static object? Opt(object? d, string key, object? dflt = null) =>
        d is JsonDict o && o.TryGetValue(key, out var v) ? v : dflt;

    /// <summary><c>a or b</c>.</summary>
    public static object? Or(object? a, object? b) => Truthy(a) ? a : b;

    public static List<object?> Items(object? l) => l as List<object?> ?? [];

    public static IEnumerable<KeyValuePair<string, object?>> Pairs(object? d) =>
        d as JsonDict ?? (IEnumerable<KeyValuePair<string, object?>>)[];

    public static bool Truthy(object? v) => v switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        long l => l != 0,
        int i => i != 0,
        double d => d != 0,
        ulong u => u != 0,
        BigInteger bi => !bi.IsZero,
        ICollection c => c.Count > 0,
        _ => true,
    };

    public static bool IsNumber(object? v) => v is long or int or double or ulong or BigInteger;

    /// <summary><c>float(v)</c> of a number (bools count as 0/1).</summary>
    public static double Num(object? v) => v switch
    {
        double d => d,
        long l => l,
        int i => i,
        ulong u => u,
        BigInteger b => (double)b,
        bool b => b ? 1 : 0,
        null => throw new PyError("TypeError", "unsupported operand type(s) for NoneType"),
        _ => throw new PyError("TypeError", $"must be real number, not {TypeName(v)}"),
    };

    public static string TypeName(object? v) => v switch
    {
        null => "NoneType",
        bool => "bool",
        string => "str",
        long or int or ulong or BigInteger => "int",
        double => "float",
        JsonDict => "dict",
        IList => "list",
        _ => v.GetType().Name,
    };

    // ------------------------------------------------------------------ str / repr

    /// <summary><c>str(v)</c>.</summary>
    public static string Str(object? v) => v switch
    {
        string s => s,
        _ => Repr(v),
    };

    /// <summary><c>repr(v)</c>.</summary>
    public static string Repr(object? v) => v switch
    {
        null => "None",
        bool b => b ? "True" : "False",
        string s => PyJson.ReprString(s),
        double d => PyJson.FloatRepr(d),
        long or int or ulong or BigInteger => Convert.ToString(v, Inv)!,
        JsonDict o => "{" + string.Join(", ", o.Select(kv => $"{PyJson.ReprString(kv.Key)}: {Repr(kv.Value)}")) + "}",
        IDictionary dict => "{" + string.Join(", ", dict.Keys.Cast<object>().Select(k => $"{Repr(k)}: {Repr(dict[k])}")) + "}",
        IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Select(Repr)) + "]",
        _ => v.ToString() ?? "",
    };

    // ------------------------------------------------------------------ formatting

    /// <summary><c>f"{v:.{digits}f}"</c>: fixed point, rounded half to even on the exact binary value as Python does
    /// (.NET rounds ties away from zero).</summary>
    public static string F(object? v, int digits = 0) => Fixed(Num(v), digits);

    /// <summary><c>f"{v:{width}.{digits}f}"</c> (right-aligned).</summary>
    public static string F(object? v, int width, int digits) => F(v, digits).PadLeft(width);

    public static string Fixed(double x, int digits)
    {
        if (double.IsNaN(x)) return "nan";
        if (double.IsInfinity(x)) return x > 0 ? "inf" : "-inf";
        bool neg = double.IsNegative(x);
        long bits = BitConverter.DoubleToInt64Bits(Math.Abs(x));
        int exp = (int)((bits >> 52) & 0x7FF);
        long man = bits & ((1L << 52) - 1);
        if (exp == 0) exp = 1;
        else man |= 1L << 52;
        exp -= 1075;
        BigInteger num = man, den = BigInteger.One;
        if (exp > 0) num <<= exp;
        else den <<= -exp;
        num *= BigInteger.Pow(10, digits);
        var q = BigInteger.DivRem(num, den, out var r);
        var twice = r * 2;
        if (twice > den || (twice == den && !q.IsEven)) q += 1;
        var s = q.ToString(Inv).PadLeft(digits + 1, '0');
        if (digits > 0) s = s[..^digits] + "." + s[^digits..];
        return neg ? "-" + s : s;
    }

    /// <summary><c>f"{v:{width}}"</c>: numbers right-aligned, everything else left-aligned.</summary>
    public static string W(object? v, int width) => IsNumber(v) || v is bool ? Str(v).PadLeft(width) : Str(v).PadRight(width);

    /// <summary><c>f"{v:&lt;{width}}"</c>.</summary>
    public static string L(object? v, int width) => Str(v).PadRight(width);

    /// <summary><c>round(x)</c>: the nearest int, ties to even.</summary>
    public static long Round(double x) => (long)Math.Round(x, MidpointRounding.ToEven);

    /// <summary><c>"a" if cond else "b"</c> helpers read better inline; this one is <c>"" if n == 1 else "s"</c>.</summary>
    public static string S(long n) => n == 1 ? "" : "s";

    /// <summary>A JSON list of strings (for <c>--json</c> data).</summary>
    public static List<object?> List(IEnumerable<string> items) => items.Cast<object?>().ToList();
}

/// <summary>A Python exception the CLI reports as <c>error: message</c> (or <c>{"error", "type"}</c> with --json).</summary>
public class PyError(string type, string message) : Exception(message)
{
    public string PyType { get; } = type;
}

/// <summary><c>KeyError(key)</c>: the CLI prints the bare key, as Python's handler does with <c>e.args[0]</c>.</summary>
public sealed class KeyError(string key) : PyError("KeyError", key);

/// <summary><c>raise SystemExit(message)</c>: the message on stderr, exit code 1 (never JSON).</summary>
public sealed class SystemExitError(string message, int code = 1) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>A Python-style text table helper.</summary>
public static class Tables
{
    /// <summary>cli.py's <c>_table</c>: header, a dashed rule, columns padded to the widest cell, lines right-stripped.</summary>
    public static string Cli(List<List<object?>> rows, string[]? header = null)
    {
        var r = rows.Select(x => x.Select(c => c is null ? "" : Py.Str(c)).ToList()).ToList();
        if (header is not null) r.Insert(0, [.. header]);
        if (r.Count == 0) return "";
        int cols = r.Max(x => x.Count);
        var widths = Enumerable.Range(0, cols).Select(i => r.Where(x => i < x.Count).Max(x => x[i].Length)).ToArray();
        var lines = r.Select(x => string.Join("  ", x.Select((c, i) => c.PadRight(widths[i]))).TrimEnd()).ToList();
        if (header is not null) lines.Insert(1, string.Join("  ", widths.Select(w => new string('-', w))));
        return string.Join("\n", lines);
    }

    /// <summary>link/commands.py's <c>_table</c>: header and rows, no rule.</summary>
    public static string Link(List<List<object?>> rows, string[] header)
    {
        var cols = new List<List<string>> { header.ToList() };
        cols.AddRange(rows.Select(x => x.Select(Py.Str).ToList()));
        var widths = Enumerable.Range(0, header.Length).Select(i => cols.Max(x => x[i].Length)).ToArray();
        return string.Join("\n", cols.Select(x => string.Join("  ", x.Take(header.Length).Select((c, i) => c.PadRight(widths[i]))).TrimEnd()));
    }
}

internal static class TextExt
{
    /// <summary>Python's <c>str.rstrip()</c>.</summary>
    public static string RStrip(this string s) => s.TrimEnd();

    public static StringBuilder Line(this StringBuilder sb, string s) => sb.Append(sb.Length > 0 ? "\n" : "").Append(s);
}
