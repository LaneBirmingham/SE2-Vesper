using System.Text;
using System.Text.Json;

namespace SE2Launcher.Core;

internal static class Json
{
    public static JsonElement? Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return doc.RootElement.Clone();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>A shared-memory JSON channel: UTF-8 text, then zero bytes.</summary>
    public static JsonElement? FromChannel(byte[]? bytes)
    {
        if (bytes is null)
            return null;
        int end = Array.IndexOf(bytes, (byte)0);
        if (end < 0)
            end = bytes.Length;
        if (end == 0)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(bytes, 0, end));
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>RFC 6901 pointer ("/a/b/0").</summary>
    public static JsonElement? Pointer(JsonElement root, string pointer)
    {
        if (pointer is "" or "/")
            return root;
        JsonElement cur = root;
        foreach (string raw in pointer.TrimStart('/').Split('/'))
        {
            string part = raw.Replace("~1", "/").Replace("~0", "~");
            if (cur.ValueKind == JsonValueKind.Object && cur.TryGetProperty(part, out var next))
                cur = next;
            else if (cur.ValueKind == JsonValueKind.Array && int.TryParse(part, out int i) && i >= 0 && i < cur.GetArrayLength())
                cur = cur[i];
            else
                return null;
        }
        return cur;
    }

    public static string? Str(this JsonElement e, string pointer) =>
        Pointer(e, pointer) is { } v ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => v.GetRawText(),
        } : null;

    public static long? Long(this JsonElement e, string pointer) =>
        Pointer(e, pointer) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out long n) ? n : null;

    public static bool? Bool(this JsonElement e, string pointer) =>
        Pointer(e, pointer) is { } v && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
}
