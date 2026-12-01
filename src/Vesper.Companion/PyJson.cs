using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper.Companion;

/// <summary>
/// <c>json.dumps</c> as Python writes it (ASCII only, ", " and ": " separators, floats as <c>repr</c>), so the files
/// both versions share (<c>companion.json</c>, <c>companion.log.jsonl</c>, <c>inbox.jsonl</c>) and the text she
/// reads (her snapshot) come out the same from either.
/// </summary>
public static class PyJson
{
    /// <summary><c>json.dumps(node)</c>, or <c>json.dumps(node, indent=indent)</c>.</summary>
    public static string Dumps(JsonNode? node, int? indent = null)
    {
        var sb = new StringBuilder();
        Write(sb, node, indent, 0);
        return sb.ToString();
    }

    static void Write(StringBuilder sb, JsonNode? n, int? indent, int level)
    {
        switch (n)
        {
            case null:
                sb.Append("null");
                return;
            case JsonObject o:
                if (o.Count == 0)
                {
                    sb.Append("{}");
                    return;
                }
                sb.Append('{');
                var first = true;
                foreach (var (k, v) in o)
                {
                    if (!first) sb.Append(indent is null ? ", " : ",");
                    first = false;
                    NewLine(sb, indent, level + 1);
                    Str(sb, k);
                    sb.Append(": ");
                    Write(sb, v, indent, level + 1);
                }
                NewLine(sb, indent, level);
                sb.Append('}');
                return;
            case JsonArray a:
                if (a.Count == 0)
                {
                    sb.Append("[]");
                    return;
                }
                sb.Append('[');
                for (var i = 0; i < a.Count; i++)
                {
                    if (i > 0) sb.Append(indent is null ? ", " : ",");
                    NewLine(sb, indent, level + 1);
                    Write(sb, a[i], indent, level + 1);
                }
                NewLine(sb, indent, level);
                sb.Append(']');
                return;
            case JsonValue v:
                switch (v.GetValueKind())
                {
                    case JsonValueKind.String: Str(sb, v.GetValue<string>()); return;
                    case JsonValueKind.True: sb.Append("true"); return;
                    case JsonValueKind.False: sb.Append("false"); return;
                    case JsonValueKind.Number:
                        var s = Py.Number(v);
                        sb.Append(s switch { "nan" => "NaN", "inf" => "Infinity", "-inf" => "-Infinity", _ => s });
                        return;
                    default: sb.Append("null"); return;
                }
        }
    }

    static void NewLine(StringBuilder sb, int? indent, int level)
    {
        if (indent is { } n) sb.Append('\n').Append(' ', n * level);
    }

    static void Str(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append(@"\\"); break;
                case '\n': sb.Append(@"\n"); break;
                case '\r': sb.Append(@"\r"); break;
                case '\t': sb.Append(@"\t"); break;
                case '\b': sb.Append(@"\b"); break;
                case '\f': sb.Append(@"\f"); break;
                default:
                    if (c < ' ' || c > '~') sb.Append(@"\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>Parses JSON text the way Python reads its files (a BOM is allowed).</summary>
    public static JsonNode? Parse(string text) => JsonNode.Parse(text.TrimStart('\uFEFF'));
}
