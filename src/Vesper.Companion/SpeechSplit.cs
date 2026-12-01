using System.Text.RegularExpressions;

namespace Vesper.Companion;

/// <summary>Cutting her streamed reply into pieces for the voice (Python: <c>app.split_speech</c>).</summary>
public static class SpeechSplit
{
    static readonly Regex SentenceEnd = new(@"(?<=[.!?])\s+");
    static readonly Regex ClauseEnd = new(@"(?<=[,;:])\s+|\s+[-\u2013\u2014]\s+");

    /// <summary>The first words go to the voice at a comma once this long: she starts talking sooner.</summary>
    public const int FirstClauseChars = 24;

    /// <summary>Whole sentences ready to speak, and the rest still coming. The first piece of a reply may be a clause.</summary>
    public static (List<string> Ready, string Remainder) Split(string pending, bool first)
    {
        var parts = SentenceEnd.Split(pending);
        var ready = parts[..^1].Where(p => p.Trim().Length > 0).ToList();
        var rest = parts[^1];
        if (first && ready.Count == 0 && Py.Len(rest) >= FirstClauseChars)
        {
            foreach (Match m in ClauseEnd.Matches(rest))
            {
                if (m.Index >= FirstClauseChars) return ([rest[..m.Index]], rest[(m.Index + m.Length)..]);
            }
        }
        return (ready, rest);
    }
}
