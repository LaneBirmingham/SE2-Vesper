using System.Text;
using System.Text.RegularExpressions;

namespace Vesper.Cli.Args;

/// <summary>
/// Python's <c>textwrap.wrap</c>/<c>fill</c> with the default options (expand tabs, whitespace to spaces, break long
/// words and on hyphens, drop whitespace at line ends), so help text wraps where argparse wraps it.
/// </summary>
internal static class TextWrap
{
    const string Ws = "\t\n\x0b\x0c\r ";

    // textwrap.TextWrapper.wordsep_re, with .NET's \z for Python's \Z (end of string)
    static readonly Regex WordSep = new(
        @"( [\t\n\x0b\x0c\r ]+" +
        @"| (?<=[\w!""'&.,?]) -{2,} (?=\w)" +
        @"| [^\t\n\x0b\x0c\r ]+? (?:" +
        @"     -(?: (?<=[^\d\W]{2}-) | (?<=[^\d\W]-[^\d\W]-))" +
        @"     (?= [^\d\W] -? [^\d\W])" +
        @"   | (?=[\t\n\x0b\x0c\r ]|\z)" +
        @"   | (?<=[\w!""'&.,?]) (?=-{2,}\w)" +
        @"  )" +
        @")", RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant);

    public static List<string> Wrap(string text, int width, string initialIndent = "", string subsequentIndent = "")
    {
        var chunks = WordSep.Split(Munge(text)).Where(c => c.Length > 0).ToList();
        return WrapChunks(chunks, width, initialIndent, subsequentIndent);
    }

    public static string Fill(string text, int width, string initialIndent = "", string subsequentIndent = "") =>
        string.Join("\n", Wrap(text, width, initialIndent, subsequentIndent));

    static string Munge(string text)
    {
        var sb = new StringBuilder(text.Length);
        int col = 0;
        foreach (var c in text)
        {
            if (c == '\t')
            {
                int n = 8 - col % 8;
                sb.Append(' ', n);
                col += n;
            }
            else if (c is '\n' or '\r')
            {
                sb.Append(' ');
                col = 0;
            }
            else
            {
                sb.Append(Ws.Contains(c) ? ' ' : c);
                col++;
            }
        }
        return sb.ToString();
    }

    static bool Blank(string s) => string.IsNullOrWhiteSpace(s);

    static List<string> WrapChunks(List<string> chunks, int width, string initialIndent, string subsequentIndent)
    {
        var lines = new List<string>();
        if (width <= 0) throw new ArgumentException($"invalid width {width} (must be > 0)");
        chunks.Reverse();
        while (chunks.Count > 0)
        {
            var cur = new List<string>();
            int curLen = 0;
            var indent = lines.Count > 0 ? subsequentIndent : initialIndent;
            int w = width - indent.Length;
            if (Blank(chunks[^1]) && lines.Count > 0) chunks.RemoveAt(chunks.Count - 1);
            while (chunks.Count > 0)
            {
                int l = chunks[^1].Length;
                if (curLen + l <= w)
                {
                    cur.Add(chunks[^1]);
                    chunks.RemoveAt(chunks.Count - 1);
                    curLen += l;
                }
                else break;
            }
            if (chunks.Count > 0 && chunks[^1].Length > w)
            {
                HandleLongWord(chunks, cur, curLen, w);
                curLen = cur.Sum(c => c.Length);
            }
            if (cur.Count > 0 && Blank(cur[^1]))
            {
                curLen -= cur[^1].Length;
                cur.RemoveAt(cur.Count - 1);
            }
            if (cur.Count > 0) lines.Add(indent + string.Concat(cur));
        }
        return lines;
    }

    static void HandleLongWord(List<string> reversed, List<string> cur, int curLen, int width)
    {
        int spaceLeft = width < 1 ? 1 : width - curLen;
        if (spaceLeft > 0)
        {
            int end = spaceLeft;
            var chunk = reversed[^1];
            if (chunk.Length > spaceLeft)
            {
                int hyphen = chunk.LastIndexOf('-', spaceLeft - 1, spaceLeft);
                if (hyphen > 0 && chunk[..hyphen].Any(c => c != '-')) end = hyphen + 1;
            }
            cur.Add(chunk[..end]);
            reversed[^1] = chunk[end..];
        }
        else if (cur.Count == 0)
        {
            cur.Add(reversed[^1]);
            reversed.RemoveAt(reversed.Count - 1);
        }
    }
}
