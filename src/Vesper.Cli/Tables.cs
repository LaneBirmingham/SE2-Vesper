using System.Text;

namespace Vesper.Cli;

// Widths count code points and lines are right-stripped as Python's str.ljust / str.rstrip do: the table layout
// agents and the skill were written against, a name with an emoji included.

/// <summary><c>raise SystemExit(message)</c>: the message on stderr, exit code 1 (never JSON).</summary>
public sealed class SystemExitError(string message, int code = 1) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>Text tables as vesper prints them.</summary>
public static class Tables
{
    /// <summary>Header, a dashed rule, columns padded to the widest cell, lines right-stripped.</summary>
    public static string Cli(List<List<object?>> rows, string[]? header = null)
    {
        var r = rows.Select(x => x.Select(c => c is null ? "" : Py.Str(c)).ToList()).ToList();
        if (header is not null) r.Insert(0, [.. header]);
        if (r.Count == 0) return "";
        int cols = r.Max(x => x.Count);
        var widths = Enumerable.Range(0, cols).Select(i => r.Where(x => i < x.Count).Max(x => Py.Len(x[i]))).ToArray();
        var lines = r.Select(x => Py.RStrip(string.Join("  ", x.Select((c, i) => Py.LJust(c, widths[i]))))).ToList();
        if (header is not null) lines.Insert(1, string.Join("  ", widths.Select(w => new string('-', w))));
        return string.Join("\n", lines);
    }

    /// <summary>Header and rows, no rule (the live and mission tables).</summary>
    public static string Link(List<List<object?>> rows, string[] header)
    {
        var cols = new List<List<string>> { header.ToList() };
        cols.AddRange(rows.Select(x => x.Select(Py.Str).ToList()));
        var widths = Enumerable.Range(0, header.Length).Select(i => cols.Max(x => Py.Len(x[i]))).ToArray();
        return string.Join("\n", cols.Select(x => Py.RStrip(string.Join("  ", x.Take(header.Length).Select((c, i) => Py.LJust(c, widths[i]))))));
    }
}

internal static class TextExt
{
    /// <summary>Python's <c>str.rstrip()</c>.</summary>
    public static string RStrip(this string s) => Py.RStrip(s);

    public static StringBuilder Line(this StringBuilder sb, string s) => sb.Append(sb.Length > 0 ? "\n" : "").Append(s);
}
