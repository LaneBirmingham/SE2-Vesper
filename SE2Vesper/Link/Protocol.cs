using System.Text.Json;
using System.Text.Json.Serialization;
using SE2Vesper.Math;

namespace SE2Vesper.Link;

/// <summary>
/// Wire format: one JSON object per line each way over the named pipe <see cref="PipeName"/>.
/// Request <c>{"id": 1, "method": "grids.list", "params": {...}}</c>;
/// response <c>{"id": 1, "ok": true, "result": ...}</c> or <c>{"id": 1, "ok": false, "error": "..."}</c>.
/// </summary>
public static class Protocol
{
    public const string PipeName = "se2-vesper-link";
    public const int Version = 1;

    public static readonly JsonSerializerOptions Json = Create();

    private static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DictionaryKeyPolicy = null,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            WriteIndented = false,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
        o.Converters.Add(new V3JsonConverter());
        o.Converters.Add(new RoundingDoubleConverter());
        o.MakeReadOnly(populateMissingResolver: true);
        return o;
    }

    /// <summary>Numbers travel rounded to 3 decimals; NaN/infinity become 0 (JSON cannot carry them).</summary>
    private sealed class RoundingDoubleConverter : JsonConverter<double>
    {
        public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetDouble();

        public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(double.IsFinite(value) ? System.Math.Round(value, 3) : 0);
    }
}

public sealed class LinkException(string message) : Exception(message);

/// <summary>Typed access to a request's params with errors that say which param is wrong.</summary>
public readonly struct Params(JsonElement element)
{
    public JsonElement Element => element;

    private bool TryGet(string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null)
            return true;
        value = default;
        return false;
    }

    public bool Has(string name) => TryGet(name, out _);

    public string Str(string name) => OptStr(name) ?? throw new LinkException($"missing param \"{name}\"");

    public string? OptStr(string name)
    {
        if (!TryGet(name, out var v))
            return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : throw new LinkException($"param \"{name}\" must be a string");
    }

    public double Num(string name, double fallback)
    {
        if (!TryGet(name, out var v))
            return fallback;
        return v.ValueKind == JsonValueKind.Number ? v.GetDouble() : throw new LinkException($"param \"{name}\" must be a number");
    }

    public bool Bool(string name, bool fallback)
    {
        if (!TryGet(name, out var v))
            return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new LinkException($"param \"{name}\" must be true or false"),
        };
    }

    public V3? Vec(string name)
    {
        if (!TryGet(name, out var v))
            return null;
        var errors = new List<string>();
        return Missions.SpecReader.ReadVec(v, name, errors) ?? throw new LinkException(errors[0]);
    }

    public JsonElement? Raw(string name) => TryGet(name, out var v) ? v : null;
}
