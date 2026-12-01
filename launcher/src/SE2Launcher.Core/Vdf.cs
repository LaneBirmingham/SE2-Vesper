using System.Text;

namespace SE2Launcher.Core;

/// <summary>Valve KeyValues text (libraryfolders.vdf, appmanifest_*.acf, localconfig.vdf). Keys are case-insensitive,
/// as Steam treats them.</summary>
public sealed class VdfNode
{
    private readonly Dictionary<string, object> _items = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<KeyValuePair<string, object>> Items => _items;

    public string? Str(string key) => _items.TryGetValue(key, out var v) ? v as string : null;

    public VdfNode? Node(string key) => _items.TryGetValue(key, out var v) ? v as VdfNode : null;

    /// <summary>Follows a path of nested keys; null when any step is missing.</summary>
    public VdfNode? Path(params string[] keys)
    {
        VdfNode? n = this;
        foreach (string k in keys)
            n = n?.Node(k);
        return n;
    }

    internal void Set(string key, object value) => _items[key] = value;
}

public static class Vdf
{
    public static VdfNode Parse(string text)
    {
        var tokens = Tokenize(text).GetEnumerator();
        var root = new VdfNode();
        ReadPairs(tokens, root, nested: false);
        return root;
    }

    public static VdfNode? TryLoad(string path)
    {
        try
        {
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void ReadPairs(IEnumerator<string> tokens, VdfNode into, bool nested)
    {
        while (tokens.MoveNext())
        {
            string key = tokens.Current;
            if (key == "}")
            {
                if (nested)
                    return;
                continue; // stray brace: tolerate
            }
            if (key == "{")
                continue;
            if (!tokens.MoveNext())
                return;
            string value = tokens.Current;
            if (value == "{")
            {
                var child = new VdfNode();
                ReadPairs(tokens, child, nested: true);
                into.Set(key, child);
            }
            else if (value != "}")
            {
                into.Set(key, value);
            }
            else if (nested)
            {
                return;
            }
        }
    }

    private static IEnumerable<string> Tokenize(string s)
    {
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n')
                    i++;
            }
            else if (c is '{' or '}')
            {
                i++;
                yield return c.ToString();
            }
            else if (c == '[')
            {
                // conditional like [$WIN32]: ignored
                while (i < s.Length && s[i] != ']')
                    i++;
                i++;
            }
            else if (c == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (i < s.Length && s[i] != '"')
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        i++;
                        sb.Append(s[i] switch { 'n' => '\n', 't' => '\t', _ => s[i] });
                    }
                    else
                    {
                        sb.Append(s[i]);
                    }
                    i++;
                }
                i++;
                yield return sb.ToString();
            }
            else
            {
                int start = i;
                while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] is not ('{' or '}' or '"'))
                    i++;
                yield return s[start..i];
            }
        }
    }
}
