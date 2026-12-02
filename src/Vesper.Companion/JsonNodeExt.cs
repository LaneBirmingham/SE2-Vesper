using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper.Companion;

/// <summary>
/// The JSON access her code does on settings, replies and link results (System.Text.Json nodes): <c>obj.get(key)</c>
/// and friends. Python's own behaviour (str, repr, float(), truthiness, json.dumps) is in Vesper.Core's
/// <see cref="Py"/> and <see cref="PyJson"/>, which take nodes as they are.
/// </summary>
internal static class JsonNodeExt
{
    /// <summary><c>obj.get(key)</c> on whatever came back (null unless it is an object holding the key).</summary>
    internal static JsonNode? Get(this JsonNode? n, string key) => n is JsonObject o && o.TryGetPropertyValue(key, out var v) ? v : null;

    /// <summary><c>obj.get(key, default)</c> for a number (the default when missing or null).</summary>
    internal static double GetNum(this JsonNode? n, string key, double dflt = 0) => n.Get(key) is { } v ? Py.Float(v) : dflt;

    /// <summary>The items of a list (<c>obj.get(key) or []</c>).</summary>
    internal static IEnumerable<JsonNode?> Items(this JsonNode? n, string key) => n.Get(key) is JsonArray a ? a : [];

    /// <summary>A list's items as numbers (<c>[float(x) for x in v]</c>), or null when it is not a list.</summary>
    internal static double[]? Vec(JsonNode? v) => v is JsonArray a ? a.Select(x => Py.Float(x)).ToArray() : null;

    /// <summary>True when the node is a Python float (a number with a point or an exponent, or a .NET double).</summary>
    internal static bool IsFloat(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && PyJson.Scalar(v) is double;
}

/// <summary>A failure's Python-style name (as earlier versions printed it), for "{type}: {message}" lines (her tool
/// errors, the log).</summary>
public static class ErrorNames
{
    public static string Of(Exception e) => e switch
    {
        Link.LinkNotConnectedException => "NotConnected",
        Link.LinkException => "LinkError",
        Brains.ApiException => "ApiError",
        Brains.TurnFailedException => "TurnFailed",
        Brains.BrainUnavailableException => "BrainUnavailable",
        Brains.BrainException or InvalidOperationException => "RuntimeError",
        TimeoutException => "TimeoutError",
        PyUnicodeDecodeError => "UnicodeDecodeError",
        FormatException or ArgumentException or PyValueError => "ValueError",
        PyTypeError => "TypeError",
        PyIndexError => "IndexError",
        KeyNotFoundException => "KeyError",
        FileNotFoundException or DirectoryNotFoundException => "FileNotFoundError",
        IOException => "OSError",
        System.ComponentModel.Win32Exception { NativeErrorCode: 2 or 3 } => "FileNotFoundError",
        System.ComponentModel.Win32Exception => "OSError",
        HttpRequestException => "ConnectError",
        _ => e.GetType().Name,
    };
}
