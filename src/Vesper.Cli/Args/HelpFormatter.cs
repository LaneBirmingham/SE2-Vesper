using System.Text;
using System.Text.RegularExpressions;

namespace Vesper.Cli.Args;

/// <summary>
/// Python 3.13's <c>argparse.HelpFormatter</c> (and <c>RawDescriptionHelpFormatter</c> when
/// <paramref name="raw"/>): usage lines, sections, the help column, wrapping. Items are formatted lazily, as in
/// Python, because the help column depends on every argument added before formatting starts.
/// </summary>
internal sealed class HelpFormatter
{
    const int IndentIncrement = 2;
    static readonly Regex Whitespace = new(@"[ \t\n\r\f\v]+", RegexOptions.CultureInvariant);
    static readonly Regex LongBreak = new(@"\n\n\n+", RegexOptions.CultureInvariant);

    readonly string _prog;
    readonly int _width;
    readonly int _maxHelpPosition;
    readonly bool _raw;
    int _currentIndent;
    int _actionMaxLength;
    readonly Section _root;
    Section _current;

    sealed class Section(HelpFormatter f, Section? parent, string? heading)
    {
        public readonly Section? Parent = parent;
        public readonly List<Func<string>> Items = [];

        public string Format()
        {
            if (Parent is not null) f.Indent();
            var itemHelp = string.Concat(Items.Select(i => i()));
            if (Parent is not null) f.Dedent();
            if (itemHelp.Length == 0) return "";
            var head = heading is not null ? new string(' ', f._currentIndent) + heading + ":\n" : "";
            return "\n" + head + itemHelp + "\n";
        }
    }

    public HelpFormatter(string prog, int width, bool raw = false)
    {
        _prog = prog;
        _width = width;
        _raw = raw;
        _maxHelpPosition = Math.Min(24, Math.Max(width - 20, IndentIncrement * 2));
        _root = new Section(this, null, null);
        _current = _root;
    }

    void Indent() => _currentIndent += IndentIncrement;

    void Dedent() => _currentIndent -= IndentIncrement;

    public void StartSection(string heading)
    {
        Indent();
        var s = new Section(this, _current, heading);
        _current.Items.Add(s.Format);
        _current = s;
    }

    public void EndSection()
    {
        _current = _current.Parent!;
        Dedent();
    }

    public void AddText(string? text)
    {
        if (text is not null && text != ArgParser.Suppress) _current.Items.Add(() => FormatText(text));
    }

    public void AddUsage(List<ArgAction> actions, string? prefix = null) =>
        _current.Items.Add(() => FormatUsage(actions, prefix));

    public void AddArguments(IEnumerable<ArgAction> actions)
    {
        foreach (var a in actions) AddArgument(a);
    }

    void AddArgument(ArgAction action)
    {
        if (action.HelpSuppressed) return;
        var lengths = new List<int> { Invocation(action).Length + _currentIndent };
        foreach (var sub in Subactions(action))
            lengths.Add(Invocation(sub).Length + _currentIndent);
        _actionMaxLength = Math.Max(_actionMaxLength, lengths.Max());
        _current.Items.Add(() => FormatAction(action));
    }

    // Python's _iter_indented_subactions: the subcommands of a parsers action, indented one step while iterated
    IEnumerable<ArgAction> Subactions(ArgAction action)
    {
        if (action is not SubParsers sp) yield break;
        Indent();
        foreach (var a in sp.ChoiceActions) yield return a;
        Dedent();
    }

    public string FormatHelp()
    {
        var help = _root.Format();
        if (help.Length == 0) return help;
        help = LongBreak.Replace(help, "\n\n");
        return help.Trim('\n') + "\n";
    }

    // ------------------------------------------------------------------ usage

    string FormatUsage(List<ArgAction> actions, string? prefix)
    {
        prefix ??= "usage: ";
        string usage;
        if (actions.Count == 0)
        {
            usage = _prog;
        }
        else
        {
            var optionals = actions.Where(a => a.OptionStrings.Count > 0).ToList();
            var positionals = actions.Where(a => a.OptionStrings.Count == 0).ToList();
            var all = optionals.Concat(positionals).ToList();
            var (parts, posStart) = UsageParts(all, optionals.Count);
            var actionUsage = string.Join(' ', parts);
            usage = string.Join(' ', new[] { _prog, actionUsage }.Where(s => s.Length > 0));
            int textWidth = _width - _currentIndent;
            if (prefix.Length + usage.Length > textWidth)
            {
                var optParts = parts.Take(posStart).ToList();
                var posParts = parts.Skip(posStart).ToList();

                List<string> GetLines(List<string> ps, string indent, string? pre = null)
                {
                    var lines = new List<string>();
                    var line = new List<string>();
                    int lineLen = pre is not null ? pre.Length - 1 : indent.Length - 1;
                    foreach (var part in ps)
                    {
                        if (lineLen + 1 + part.Length > textWidth && line.Count > 0)
                        {
                            lines.Add(indent + string.Join(' ', line));
                            line = [];
                            lineLen = indent.Length - 1;
                        }
                        line.Add(part);
                        lineLen += part.Length + 1;
                    }
                    if (line.Count > 0) lines.Add(indent + string.Join(' ', line));
                    if (pre is not null) lines[0] = lines[0][indent.Length..];
                    return lines;
                }

                List<string> result;
                if (prefix.Length + _prog.Length <= 0.75 * textWidth)
                {
                    var indent = new string(' ', prefix.Length + _prog.Length + 1);
                    if (optParts.Count > 0)
                    {
                        result = GetLines([_prog, .. optParts], indent, prefix);
                        result.AddRange(GetLines(posParts, indent));
                    }
                    else if (posParts.Count > 0)
                    {
                        result = GetLines([_prog, .. posParts], indent, prefix);
                    }
                    else
                    {
                        result = [_prog];
                    }
                }
                else
                {
                    var indent = new string(' ', prefix.Length);
                    result = GetLines([.. optParts, .. posParts], indent);
                    if (result.Count > 1)
                    {
                        result = GetLines(optParts, indent);
                        result.AddRange(GetLines(posParts, indent));
                    }
                    result.Insert(0, _prog);
                }
                usage = string.Join('\n', result);
            }
        }
        return prefix + usage + "\n\n";
    }

    (List<string> Parts, int PosStart) UsageParts(List<ArgAction> actions, int optCount)
    {
        var parts = new List<string?>();
        foreach (var a in actions)
        {
            string? part;
            if (a.HelpSuppressed)
            {
                part = null;
            }
            else if (a.OptionStrings.Count == 0)
            {
                part = FormatArgs(a, a.Dest);
            }
            else
            {
                var opt = a.OptionStrings[0];
                part = a.Nargs == Nargs.Zero ? opt : $"{opt} {FormatArgs(a, a.Dest.ToUpperInvariant())}";
                if (!a.Required) part = $"[{part}]";
            }
            parts.Add(part);
        }
        int posStart = parts.Take(optCount).Count(p => p is not null);
        return (parts.Where(p => p is not null).Select(p => p!).ToList(), posStart);
    }

    // ------------------------------------------------------------------ text and arguments

    string FormatText(string text)
    {
        int textWidth = Math.Max(_width - _currentIndent, 11);
        var indent = new string(' ', _currentIndent);
        return FillText(text, textWidth, indent) + "\n\n";
    }

    string FillText(string text, int width, string indent)
    {
        if (_raw)
        {
            // ''.join(indent + line for line in text.splitlines(keepends=True))
            var sb = new StringBuilder();
            foreach (var line in SplitLinesKeepEnds(text)) sb.Append(indent).Append(line);
            return sb.ToString();
        }
        return TextWrap.Fill(Whitespace.Replace(text, " ").Trim(), width, indent, indent);
    }

    static IEnumerable<string> SplitLinesKeepEnds(string text)
    {
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '\n' or '\r' or '\v' or '\f' or '\x1c' or '\x1d' or '\x1e' or '\x85' or (char)0x2028 or (char)0x2029)
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                yield return text[start..(i + 1)];
                start = i + 1;
            }
        }
        if (start < text.Length) yield return text[start..];
    }

    string FormatAction(ArgAction action)
    {
        int helpPosition = Math.Min(_actionMaxLength + 2, _maxHelpPosition);
        int helpWidth = Math.Max(_width - helpPosition, 11);
        int actionWidth = helpPosition - _currentIndent - 2;
        var header = Invocation(action);
        int indentFirst = 0;
        var indent = new string(' ', _currentIndent);
        if (string.IsNullOrEmpty(action.Help))
        {
            header = indent + header + "\n";
        }
        else if (header.Length <= actionWidth)
        {
            header = indent + header.PadRight(actionWidth) + "  ";
        }
        else
        {
            header = indent + header + "\n";
            indentFirst = helpPosition;
        }
        var sb = new StringBuilder(header);
        if (!string.IsNullOrEmpty(action.Help) && action.Help.Trim().Length > 0)
        {
            var helpText = ExpandHelp(action);
            if (helpText.Length > 0)
            {
                var lines = TextWrap.Wrap(Whitespace.Replace(helpText, " ").Trim(), helpWidth);
                sb.Append(new string(' ', indentFirst)).Append(lines[0]).Append('\n');
                foreach (var line in lines.Skip(1)) sb.Append(new string(' ', helpPosition)).Append(line).Append('\n');
            }
        }
        else if (!header.EndsWith('\n'))
        {
            sb.Append('\n');
        }
        foreach (var sub in Subactions(action)) sb.Append(FormatAction(sub));
        return sb.ToString();
    }

    string Invocation(ArgAction action)
    {
        if (action.OptionStrings.Count == 0) return Metavar(action, action.Dest);
        if (action.Nargs == Nargs.Zero) return string.Join(", ", action.OptionStrings);
        return string.Join(", ", action.OptionStrings) + " " + FormatArgs(action, action.Dest.ToUpperInvariant());
    }

    static string Metavar(ArgAction a, string defaultMetavar) =>
        a.Metavar ?? (a.Choices is { } c ? "{" + string.Join(',', c) + "}" : defaultMetavar);

    static string FormatArgs(ArgAction a, string defaultMetavar)
    {
        var m = Metavar(a, defaultMetavar);
        return a.Nargs switch
        {
            Nargs.One => m,
            Nargs.Optional => $"[{m}]",
            Nargs.ZeroOrMore => $"[{m} ...]",
            Nargs.OneOrMore => $"{m} [{m} ...]",
            Nargs.Parser => $"{m} ...",
            _ => "",
        };
    }

    // Python's _expand_help: help % dict(vars(action), prog=...); vesper's help strings only use %% and %(name)s.
    string ExpandHelp(ArgAction a)
    {
        var help = a.Help!;
        var sb = new StringBuilder(help.Length);
        for (int i = 0; i < help.Length; i++)
        {
            if (help[i] != '%')
            {
                sb.Append(help[i]);
                continue;
            }
            if (i + 1 < help.Length && help[i + 1] == '%')
            {
                sb.Append('%');
                i++;
                continue;
            }
            int close = help.IndexOf(")s", i, StringComparison.Ordinal);
            if (i + 1 < help.Length && help[i + 1] == '(' && close > 0)
            {
                var key = help[(i + 2)..close];
                sb.Append(key switch
                {
                    "prog" => _prog,
                    "default" => PyNumbers.Str(a.Default),
                    "dest" => a.Dest,
                    "metavar" => a.Metavar ?? "None",
                    "choices" => a.Choices is null ? "None" : string.Join(", ", a.Choices),
                    _ => throw new KeyNotFoundException(key),
                });
                i = close + 1;
                continue;
            }
            throw new FormatException($"bad help string {help}");
        }
        return sb.ToString();
    }
}
