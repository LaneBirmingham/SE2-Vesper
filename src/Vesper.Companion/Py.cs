using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper.Companion;

/// <summary>
/// Python's formatting, so what she writes (the snapshot, job briefs, HUD lines, log files) reads exactly as the
/// Python companion wrote it: <c>f"{x:.1f}"</c>, <c>round</c>, <c>repr</c>, <c>str</c> of parsed JSON, slicing by
/// code points. .NET's "F" format already rounds the exact binary value half to even, like Python's.
/// </summary>
public static class Py
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary><c>f"{x:.{digits}f}"</c></summary>
    public static string F(double x, int digits = 0) => x.ToString("F" + digits, Inv);

    /// <summary><c>f"{x:+.{digits}f}"</c></summary>
    public static string SignedF(double x, int digits = 0)
    {
        var s = F(x, digits);
        return s.StartsWith('-') ? s : "+" + s;
    }

    /// <summary><c>round(x)</c>: half to even, an int.</summary>
    public static long Round(double x) => (long)Math.Round(x, MidpointRounding.ToEven);

    /// <summary><c>round(x, digits)</c>: half to even on the exact value, a float.</summary>
    public static double Round(double x, int digits) =>
        double.IsFinite(x) ? double.Parse(F(x, digits), Inv) : x;

    /// <summary><c>time.time()</c></summary>
    public static double Now() => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

    /// <summary><c>repr(float)</c>: the shortest digits that read back, fixed between 1e-4 and 1e16.</summary>
    public static string Repr(double x)
    {
        if (double.IsNaN(x)) return "nan";
        if (double.IsInfinity(x)) return x > 0 ? "inf" : "-inf";
        if (x == 0) return double.IsNegative(x) ? "-0.0" : "0.0";
        var s = x.ToString("R", Inv);
        var neg = s.StartsWith('-');
        if (neg) s = s[1..];
        var exp = 0;
        var ei = s.IndexOfAny(['E', 'e']);
        if (ei >= 0)
        {
            exp = int.Parse(s[(ei + 1)..], Inv);
            s = s[..ei];
        }
        var dot = s.IndexOf('.');
        var intPart = dot < 0 ? s : s[..dot];
        var digits = intPart + (dot < 0 ? "" : s[(dot + 1)..]);
        var point = intPart.Length + exp; // the decimal point sits before digits[point]
        var lead = 0;
        while (lead < digits.Length - 1 && digits[lead] == '0') lead++;
        digits = digits[lead..];
        point -= lead;
        digits = digits.TrimEnd('0');
        if (digits.Length == 0) digits = "0";
        var exp10 = point - 1;
        string body;
        if (exp10 >= -4 && exp10 < 16)
        {
            if (point <= 0) body = "0." + new string('0', -point) + digits;
            else if (point >= digits.Length) body = digits + new string('0', point - digits.Length) + ".0";
            else body = digits[..point] + "." + digits[point..];
        }
        else
        {
            body = digits[..1] + (digits.Length > 1 ? "." + digits[1..] : "") + "e" + (exp10 < 0 ? "-" : "+")
                   + Math.Abs(exp10).ToString("00", Inv);
        }
        return neg ? "-" + body : body;
    }

    /// <summary><c>repr(str)</c>: single quotes unless the text has one and no double quote.</summary>
    public static string Repr(string s)
    {
        var q = s.Contains('\'') && !s.Contains('"') ? '"' : '\'';
        var sb = new StringBuilder(s.Length + 2).Append(q);
        foreach (var r in s.EnumerateRunes())
        {
            var c = r.Value;
            if (c == '\\') sb.Append(@"\\");
            else if (c == q) sb.Append('\\').Append(q);
            else if (c == '\n') sb.Append(@"\n");
            else if (c == '\r') sb.Append(@"\r");
            else if (c == '\t') sb.Append(@"\t");
            else if (Printable(r)) sb.Append(r.ToString());
            else if (c < 0x100) sb.Append(@"\x").Append(c.ToString("x2", Inv));
            else if (c < 0x10000) sb.Append(@"\u").Append(c.ToString("x4", Inv));
            else sb.Append(@"\U").Append(c.ToString("x8", Inv));
        }
        return sb.Append(q).ToString();
    }

    static bool Printable(Rune r)
    {
        if (r.Value == ' ') return true;
        return Rune.GetUnicodeCategory(r) switch
        {
            UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator => false,
            _ => true,
        };
    }

    /// <summary><c>repr</c> of a parsed JSON value (None, True, 'text', 1.5, [..], {..}).</summary>
    public static string Repr(JsonNode? n) => n switch
    {
        null => "None",
        JsonArray a => "[" + string.Join(", ", a.Select(Repr)) + "]",
        JsonObject o => "{" + string.Join(", ", o.Select(kv => Repr(kv.Key) + ": " + Repr(kv.Value))) + "}",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => Repr(v.GetValue<string>()),
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            JsonValueKind.Number => Number(v),
            _ => "None",
        },
        _ => "None",
    };

    /// <summary><c>str</c> of a parsed JSON value: text as is, the rest as <see cref="Repr(JsonNode?)"/>.</summary>
    public static string Str(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : Repr(n);

    /// <summary>A JSON number as Python prints it: an int as is, a float as <c>repr</c>. A number read from JSON
    /// is a float when its text has a point or an exponent (as <c>json.loads</c> decides); one made here keeps its
    /// .NET type (double and float are floats).</summary>
    internal static string Number(JsonValue v)
    {
        if (v.TryGetValue<JsonElement>(out var el))
        {
            var raw = el.GetRawText();
            return raw.IndexOfAny(['.', 'e', 'E']) >= 0 ? Repr(double.Parse(raw, Inv)) : raw;
        }
        if (v.TryGetValue<double>(out var d)) return Repr(d);
        if (v.TryGetValue<float>(out var f)) return Repr((double)f);
        if (v.TryGetValue<decimal>(out var m)) return Repr((double)m);
        var text = v.ToJsonString();
        return text.IndexOfAny(['.', 'e', 'E']) >= 0 ? Repr(double.Parse(text, Inv)) : text;
    }

    /// <summary>True when the parsed number is a Python float (see <see cref="Number"/>).</summary>
    internal static bool IsFloat(JsonNode? n)
    {
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        if (v.TryGetValue<JsonElement>(out var el)) return el.GetRawText().IndexOfAny(['.', 'e', 'E']) >= 0;
        return v.TryGetValue<double>(out _) || v.TryGetValue<float>(out _) || v.TryGetValue<decimal>(out _);
    }

    /// <summary>Python truthiness of a parsed JSON value.</summary>
    public static bool Truthy(JsonNode? n) => n switch
    {
        null => false,
        JsonArray a => a.Count > 0,
        JsonObject o => o.Count > 0,
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>().Length > 0,
            JsonValueKind.True => true,
            JsonValueKind.Number => ToDouble(v) != 0,
            _ => false,
        },
        _ => false,
    };

    /// <summary><c>float(x)</c> of a parsed JSON value (a number, a bool or numeric text). Throws
    /// <see cref="FormatException"/> like Python's ValueError/TypeError.</summary>
    public static double Float(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            switch (v.GetValueKind())
            {
                case JsonValueKind.Number: return ToDouble(v);
                case JsonValueKind.True: return 1;
                case JsonValueKind.False: return 0;
                case JsonValueKind.String: return Float(v.GetValue<string>());
            }
        }
        throw new FormatException($"float() argument must be a string or a real number, not '{TypeName(n)}'");
    }

    /// <summary><c>float(text)</c></summary>
    public static double Float(string s)
    {
        var t = s.Trim().Replace("_", "");
        if (double.TryParse(t, NumberStyles.Float, Inv, out var d)) return d;
        switch (t.ToLowerInvariant())
        {
            case "inf" or "+inf" or "infinity" or "+infinity": return double.PositiveInfinity;
            case "-inf" or "-infinity": return double.NegativeInfinity;
            case "nan" or "+nan" or "-nan": return double.NaN;
        }
        throw new FormatException($"could not convert string to float: {Repr(s)}");
    }

    static double ToDouble(JsonValue v) =>
        v.TryGetValue<JsonElement>(out var el) ? el.GetDouble()
        : v.TryGetValue<double>(out var d) ? d
        : double.Parse(v.ToJsonString(), Inv);

    static string TypeName(JsonNode? n) => n switch
    {
        null => "NoneType",
        JsonArray => "list",
        JsonObject => "dict",
        _ => "str",
    };

    /// <summary><c>obj.get(key)</c> on whatever came back (null unless it is an object holding the key).</summary>
    internal static JsonNode? Get(this JsonNode? n, string key) => n is JsonObject o && o.TryGetPropertyValue(key, out var v) ? v : null;

    /// <summary><c>obj.get(key, default)</c> for a number (the default when missing or null).</summary>
    internal static double GetNum(this JsonNode? n, string key, double dflt = 0)
    {
        var v = n.Get(key);
        return v is JsonValue jv && jv.GetValueKind() == JsonValueKind.Number ? ToDouble(jv)
            : v is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? (b.GetValue<bool>() ? 1 : 0)
            : v is null ? dflt : Float(v);
    }

    /// <summary>The items of a list (<c>obj.get(key) or []</c>).</summary>
    internal static IEnumerable<JsonNode?> Items(this JsonNode? n, string key) => n.Get(key) is JsonArray a ? a : [];

    /// <summary>A list's items as numbers (<c>[float(x) for x in v]</c>), or null when it is not a list.</summary>
    internal static double[]? Vec(JsonNode? v) => v is JsonArray a ? a.Select(Float).ToArray() : null;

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

    /// <summary><c>len(s)</c>: code points.</summary>
    public static int Len(string s) => HasSurrogates(s) ? s.EnumerateRunes().Count() : s.Length;

    static bool HasSurrogates(string s)
    {
        foreach (var c in s)
            if (char.IsSurrogate(c)) return true;
        return false;
    }

    /// <summary><c>" ".join(s.split())</c></summary>
    public static string Squash(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The name Python gave the same failure, for "{type}: {message}" lines (her tool errors, the log).</summary>
    public static string ErrorName(Exception e) => e switch
    {
        Link.LinkNotConnectedException => "NotConnected",
        Link.LinkException => "LinkError",
        Brains.ApiException => "ApiError",
        Brains.TurnFailedException => "TurnFailed",
        Brains.BrainUnavailableException => "BrainUnavailable",
        Brains.BrainException or InvalidOperationException => "RuntimeError",
        TimeoutException => "TimeoutError",
        FormatException or ArgumentException => "ValueError",
        KeyNotFoundException => "KeyError",
        IOException => "OSError",
        System.ComponentModel.Win32Exception { NativeErrorCode: 2 or 3 } => "FileNotFoundError",
        System.ComponentModel.Win32Exception => "OSError",
        HttpRequestException => "ConnectError",
        _ => e.GetType().Name,
    };
}
