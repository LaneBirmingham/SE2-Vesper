namespace SE2Vesper;

/// <summary>
/// Name matching for grids, blocks and asteroids as a person (or agent) types them. The game's default block names
/// use a no-break space ("Connector 1.5 m"), so every kind of whitespace counts as one plain space, and case is
/// ignored.
/// </summary>
public static class Names
{
    public static string Normalize(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return "";
        var sb = new System.Text.StringBuilder(s.Length);
        bool space = false;
        foreach (char c in s.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }
            if (space)
                sb.Append(' ');
            space = false;
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static bool Same(string? a, string? b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    public static bool Contains(string? name, string? part) =>
        Normalize(name).Contains(Normalize(part), StringComparison.OrdinalIgnoreCase);
}
