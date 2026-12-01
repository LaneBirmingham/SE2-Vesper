using System.Text.Json;
using System.Text.Json.Serialization;

namespace SE2Vesper.Math;

/// <summary>Vectors travel as <c>[x, y, z]</c>; <c>{"x":..,"y":..,"z":..}</c> is accepted on input too.</summary>
public sealed class V3JsonConverter : JsonConverter<V3>
{
    public override V3 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var v = new double[3];
            int i = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (i >= 3 || reader.TokenType != JsonTokenType.Number)
                    throw new JsonException("a vector is an array of 3 numbers");
                v[i++] = reader.GetDouble();
            }
            if (i != 3)
                throw new JsonException("a vector is an array of 3 numbers");
            return new V3(v[0], v[1], v[2]);
        }
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            double x = 0, y = 0, z = 0;
            int seen = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string name = reader.GetString()?.ToLowerInvariant() ?? "";
                reader.Read();
                double val = reader.GetDouble();
                switch (name)
                {
                    case "x": x = val; seen |= 1; break;
                    case "y": y = val; seen |= 2; break;
                    case "z": z = val; seen |= 4; break;
                    default: throw new JsonException($"unknown vector member '{name}'");
                }
            }
            if (seen != 7)
                throw new JsonException("a vector needs x, y and z");
            return new V3(x, y, z);
        }
        throw new JsonException("a vector is an array of 3 numbers");
    }

    public override void Write(Utf8JsonWriter writer, V3 value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(Round(value.X));
        writer.WriteNumberValue(Round(value.Y));
        writer.WriteNumberValue(Round(value.Z));
        writer.WriteEndArray();
    }

    private static double Round(double v) => double.IsFinite(v) ? System.Math.Round(v, 3) : 0;
}
