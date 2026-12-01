using System.Text.Json;
using SE2Vesper.Math;

namespace SE2Vesper.Missions;

/// <summary>
/// Reads one JSON object with path-aware errors ("steps[2].speed: must be a number &gt; 0") and rejects unknown keys,
/// so a typo in a spec an agent wrote is reported instead of silently ignored.
/// </summary>
internal sealed class SpecReader
{
    private readonly JsonElement _obj;
    private readonly string _path;
    private readonly List<string> _errors;
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    private SpecReader(JsonElement obj, string path, List<string> errors)
    {
        _obj = obj;
        _path = path;
        _errors = errors;
    }

    public static SpecReader? Open(JsonElement element, string path, List<string> errors)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"{Label(path)}must be an object");
            return null;
        }
        return new SpecReader(element, path, errors);
    }

    public string Path => _path;
    public List<string> Errors => _errors;

    public string At(string key) => _path.Length == 0 ? key : $"{_path}.{key}";

    private static string Label(string path) => path.Length == 0 ? "" : path + ": ";

    public void Error(string key, string message) => _errors.Add($"{At(key)}: {message}");

    public bool Has(string key) => _obj.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null;

    public bool TryGet(string key, out JsonElement value)
    {
        _seen.Add(key);
        if (_obj.TryGetProperty(key, out value) && value.ValueKind != JsonValueKind.Null)
            return true;
        value = default;
        return false;
    }

    public string? Str(string key, bool required = false)
    {
        if (!TryGet(key, out var v))
        {
            if (required)
                Error(key, "is required");
            return null;
        }
        if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString()))
        {
            Error(key, "must be a non-empty string");
            return null;
        }
        return v.GetString()!.Trim();
    }

    public double? Num(string key, double min = double.NegativeInfinity, double max = double.PositiveInfinity, bool exclusiveMin = false, bool required = false)
    {
        if (!TryGet(key, out var v))
        {
            if (required)
                Error(key, "is required");
            return null;
        }
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double d) || !double.IsFinite(d))
        {
            Error(key, "must be a number");
            return null;
        }
        if (exclusiveMin ? d <= min : d < min)
        {
            Error(key, exclusiveMin ? $"must be > {min}" : $"must be >= {min}");
            return null;
        }
        if (d > max)
        {
            Error(key, $"must be <= {max}");
            return null;
        }
        return d;
    }

    public int? Int(string key, int min, int max)
    {
        double? d = Num(key, min, max);
        if (d is null)
            return null;
        if (d.Value != System.Math.Floor(d.Value))
        {
            Error(key, "must be a whole number");
            return null;
        }
        return (int)d.Value;
    }

    public bool? Bool(string key)
    {
        if (!TryGet(key, out var v))
            return null;
        if (v.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return v.GetBoolean();
        Error(key, "must be true or false");
        return null;
    }

    public V3? Vec(string key, bool required = false)
    {
        if (!TryGet(key, out var v))
        {
            if (required)
                Error(key, "is required");
            return null;
        }
        return ReadVec(v, At(key), _errors);
    }

    public static V3? ReadVec(JsonElement v, string path, List<string> errors)
    {
        if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 3 && v.EnumerateArray().All(e => e.ValueKind == JsonValueKind.Number))
        {
            var a = v.EnumerateArray().Select(e => e.GetDouble()).ToArray();
            var r = new V3(a[0], a[1], a[2]);
            if (r.IsFinite)
                return r;
        }
        errors.Add($"{path}: must be a position [x, y, z] in meters");
        return null;
    }

    public T? Enum<T>(string key, IReadOnlyDictionary<string, T> values) where T : struct
    {
        string? s = Str(key);
        if (s is null)
            return null;
        if (values.TryGetValue(s.ToLowerInvariant(), out var r))
            return r;
        Error(key, $"must be one of {string.Join(", ", values.Keys.Select(k => '"' + k + '"'))}");
        return null;
    }

    /// <summary>Report keys nobody asked for. Call last.</summary>
    public void RejectUnknown(params string[] alsoAllowed)
    {
        foreach (var p in _obj.EnumerateObject())
        {
            if (!_seen.Contains(p.Name) && !alsoAllowed.Contains(p.Name))
                _errors.Add($"{At(p.Name)}: unknown key");
        }
    }
}
