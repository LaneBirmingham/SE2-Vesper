using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Vesper.Core.Json;

namespace Vesper.Cli.Args;

// A port of the parts of Python 3.13's argparse the vesper command uses: the same parsing algorithm (the O/A pattern
// matching, abbreviated long options, negative numbers, "--"), the same error messages and exit code 2, and the same
// help and usage layout. Agents and the skill read this output, and they were written against the Python vesper, so
// parse errors and help text stay character for character what argparse prints. Only what vesper needs is here: no
// mutually exclusive groups, argument groups, nargs=N, REMAINDER, fromfile or intermixed parsing.

public enum Nargs { One, Optional, ZeroOrMore, OneOrMore, Parser, Zero }

public enum ArgKind { Store, StoreTrue, Append, Help, Version, Parsers }

/// <summary>What converts a command line string (Python's <c>type=</c>); null: the string itself.</summary>
public sealed record ArgType(string Name, Func<string, object> Convert)
{
    public static readonly ArgType Float = new("float", s => PyNumbers.ParseFloat(s));
    public static readonly ArgType Int = new("int", s => PyNumbers.ParseInt(s));
}

/// <summary>One argument (Python: <c>Action</c>).</summary>
public class ArgAction
{
    public required List<string> OptionStrings { get; init; }
    public required string Dest { get; init; }
    public ArgKind Kind { get; init; }
    public Nargs Nargs { get; init; }
    public object? Const { get; init; }
    public object? Default { get; set; }
    public ArgType? Type { get; init; }
    public IReadOnlyList<string>? Choices { get; set; }
    public bool Required { get; init; }
    public string? Help { get; init; }
    public string? Metavar { get; init; }

    internal bool HelpSuppressed => Help == ArgParser.Suppress;
}

/// <summary>The subcommands of a parser (Python: <c>_SubParsersAction</c>).</summary>
public sealed class SubParsers : ArgAction
{
    internal string ProgPrefix = "";
    internal readonly Dictionary<string, ArgParser> Map = new(StringComparer.Ordinal);
    internal readonly List<ArgAction> ChoiceActions = [];
    internal readonly List<string> Names = [];

    /// <summary><c>add_parser</c>. A null description stays null (as in Python, where only <c>help=</c> is given).</summary>
    public ArgParser Add(string name, string? help = null, string? description = null, string? epilog = null,
        bool raw = false)
    {
        if (Map.ContainsKey(name)) throw new ArgumentException($"conflicting subparser: {name}");
        if (help is not null)
            ChoiceActions.Add(new ArgAction { OptionStrings = [], Dest = name, Help = help, Metavar = name });
        var p = new ArgParser($"{ProgPrefix} {name}", description, epilog, raw);
        Map[name] = p;
        Names.Add(name);
        Choices = Names;
        return p;
    }
}

/// <summary>A bad command line (Python: <c>ArgumentError</c>): "argument NAME: message".</summary>
public sealed class ArgumentError(ArgAction? action, string message) : Exception(message)
{
    public string? ArgumentName { get; } = ArgParser.ActionName(action);

    public override string ToString() => ArgumentName is null ? Message : $"argument {ArgumentName}: {Message}";
}

/// <summary>The parse ended the program (help, version, or an error already printed): exit with this code.</summary>
public sealed class ParserExit(int code) : Exception($"exit {code}")
{
    public int Code { get; } = code;
}

/// <summary>Where a parser prints help and errors, and how wide its text may be.</summary>
public sealed class ParserIO(TextWriter stdout, TextWriter stderr, int columns)
{
    public TextWriter Out { get; } = stdout;
    public TextWriter Err { get; } = stderr;

    /// <summary>The terminal width argparse would see (<c>shutil.get_terminal_size().columns</c>).</summary>
    public int Columns { get; } = columns;

    /// <summary>COLUMNS when set, else the console's width when standard output is a console, else 80.</summary>
    public static int TerminalColumns()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("COLUMNS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) && c > 0)
            return c;
        try
        {
            if (!Console.IsOutputRedirected && Console.WindowWidth > 0) return Console.WindowWidth;
        }
        catch (Exception e) when (e is IOException or PlatformNotSupportedException or InvalidOperationException)
        {
            // no console
        }
        return 80;
    }
}

/// <summary>Python's <c>argparse.ArgumentParser</c> (see the file comment for what is covered).</summary>
public sealed class ArgParser
{
    public const string Suppress = "==SUPPRESS==";

    static readonly Regex NegativeNumber = new(@"^-\d+$|^-\d*\.\d+$", RegexOptions.CultureInvariant);

    readonly List<ArgAction> _actions = [];
    readonly List<ArgAction> _positionalGroup = [];
    readonly List<ArgAction> _optionalGroup = [];
    readonly Dictionary<string, ArgAction> _optionMap = new(StringComparer.Ordinal);
    readonly List<string> _optionOrder = []; // dict insertion order, for abbreviation matches
    readonly Dictionary<string, object?> _defaults = new(StringComparer.Ordinal);
    SubParsers? _subparsers;

    public ArgParser(string prog, string? description = null, string? epilog = null, bool raw = false)
    {
        Prog = prog;
        Description = description;
        Epilog = epilog;
        RawDescription = raw;
        Add("-h", "--help", kind: ArgKind.Help, help: "show this help message and exit");
    }

    public string Prog { get; }
    public string? Description { get; }
    public string? Epilog { get; }

    /// <summary><c>formatter_class=RawDescriptionHelpFormatter</c>: description and epilog keep their lines.</summary>
    public bool RawDescription { get; }

    /// <summary>Text of <c>action="version"</c>.</summary>
    public string? Version { get; set; }

    /// <summary><c>add_argument</c>. Names starting with "-" make an option, one plain name a positional.</summary>
    public ArgAction Add(string name, string? name2 = null, ArgKind kind = ArgKind.Store, Nargs? nargs = null,
        object? @default = null, ArgType? type = null, string[]? choices = null, string? help = null,
        string? metavar = null, string? dest = null, object? @const = null)
    {
        var names = name2 is null ? new List<string> { name } : [name, name2];
        bool optional = name.StartsWith('-');
        string d;
        if (optional)
        {
            var longName = names.FirstOrDefault(n => n.Length > 1 && n[1] == '-');
            d = dest ?? (longName ?? names[0]).TrimStart('-').Replace('-', '_');
        }
        else
        {
            d = name;
            names = [];
        }
        var n = nargs ?? (kind is ArgKind.StoreTrue or ArgKind.Help or ArgKind.Version ? Nargs.Zero : Nargs.One);
        object? def = @default;
        if (kind == ArgKind.StoreTrue && @default is null) def = false;
        if (kind is ArgKind.Help or ArgKind.Version) def = Suppress;
        if (@default is null && _defaults.TryGetValue(d, out var pd)) def = pd;
        var action = new ArgAction
        {
            OptionStrings = names,
            Dest = kind is ArgKind.Help or ArgKind.Version ? Suppress : d,
            Kind = kind,
            Nargs = n,
            Default = def,
            Type = type,
            Choices = choices,
            Required = !optional && n is not (Nargs.Optional or Nargs.ZeroOrMore),
            Help = kind == ArgKind.Version && help is null ? "show program's version number and exit" : help,
            Metavar = metavar,
            Const = kind == ArgKind.StoreTrue ? true : @const,
        };
        return AddAction(action);
    }

    ArgAction AddAction(ArgAction action)
    {
        foreach (var s in action.OptionStrings)
            if (_optionMap.ContainsKey(s)) throw new ArgumentException($"conflicting option string: {s}");
        _actions.Add(action);
        foreach (var s in action.OptionStrings)
        {
            _optionMap[s] = action;
            _optionOrder.Add(s);
        }
        (action.OptionStrings.Count > 0 ? _optionalGroup : _positionalGroup).Add(action);
        return action;
    }

    /// <summary><c>add_subparsers(dest=..., required=True, metavar=...)</c>.</summary>
    public SubParsers AddSubparsers(string dest, string metavar, bool required = true)
    {
        if (_subparsers is not null) throw new ArgumentException("cannot have multiple subparser arguments");
        // prog: this parser's usage without the options (Python formats it with the positionals so far)
        var f = new HelpFormatter(Prog, 80);
        f.AddUsage(_actions.Where(a => a.OptionStrings.Count == 0).ToList(), "");
        var prog = f.FormatHelp().Trim();
        var sp = new SubParsers
        {
            OptionStrings = [], Dest = dest, Kind = ArgKind.Parsers, Nargs = Nargs.Parser, Required = required,
            Metavar = metavar,
        };
        sp.ProgPrefix = prog;
        sp.Choices = sp.Names;
        _subparsers = sp;
        AddAction(sp);
        return sp;
    }

    /// <summary><c>set_defaults(**kwargs)</c>.</summary>
    public void SetDefault(string dest, object? value)
    {
        _defaults[dest] = value;
        foreach (var a in _actions)
            if (a.Dest == dest) a.Default = value;
    }

    // ------------------------------------------------------------------ parsing

    /// <summary><c>parse_args</c>: the namespace, or <see cref="ParserExit"/> after printing help or an error.</summary>
    public Dictionary<string, object?> ParseArgs(IReadOnlyList<string> args, ParserIO io)
    {
        var (ns, extras) = ParseKnownArgs(args, io);
        if (extras.Count > 0) Error(io, $"unrecognized arguments: {string.Join(' ', extras)}");
        return ns;
    }

    const string Unrecognized = "_unrecognized_args";

    (Dictionary<string, object?> Ns, List<string> Extras) ParseKnownArgs(IReadOnlyList<string> args, ParserIO io)
    {
        var ns = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var a in _actions)
            if (a.Dest != Suppress && !ns.ContainsKey(a.Dest) && !Equals(a.Default, Suppress))
                ns[a.Dest] = a.Default;
        foreach (var (k, v) in _defaults)
            ns.TryAdd(k, v);
        List<string> extras;
        try
        {
            extras = Parse([.. args], ns, io);
        }
        catch (ArgumentError e)
        {
            Error(io, e.ToString());
            throw; // not reached
        }
        if (ns.Remove(Unrecognized, out var more) && more is List<string> m) extras.AddRange(m);
        return (ns, extras);
    }

    sealed record OptionTuple(ArgAction? Action, string OptionString, string? Sep, string? ExplicitArg);

    List<string> Parse(List<string> argStrings, Dictionary<string, object?> ns, ParserIO io)
    {
        var optionIndices = new Dictionary<int, List<OptionTuple>>();
        var pattern = new StringBuilder();
        for (int i = 0; i < argStrings.Count; i++)
        {
            if (argStrings[i] == "--")
            {
                pattern.Append('-');
                for (i++; i < argStrings.Count; i++) pattern.Append('A');
                break;
            }
            var tuples = ParseOptional(argStrings[i]);
            if (tuples is null) pattern.Append('A');
            else
            {
                optionIndices[i] = tuples;
                pattern.Append('O');
            }
        }
        var argPattern = pattern.ToString();
        var seen = new HashSet<ArgAction>();
        var extras = new List<string>();
        var positionals = _actions.Where(a => a.OptionStrings.Count == 0).ToList();

        void TakeAction(ArgAction action, List<string> strings, string? optionString = null)
        {
            seen.Add(action);
            var values = GetValues(action, strings);
            if (!Equals(values, Suppress)) Invoke(action, ns, values, io);
        }

        int ConsumeOptional(int startIndex)
        {
            var tuples = optionIndices[startIndex];
            if (tuples.Count > 1)
            {
                var options = string.Join(", ", tuples.Select(t => t.OptionString));
                throw new ArgumentError(null, $"ambiguous option: {argStrings[startIndex]} could match {options}");
            }
            var (action, optionString, sep, explicitArg) = tuples[0];
            var actionTuples = new List<(ArgAction, List<string>, string)>();
            int stop;
            while (true)
            {
                if (action is null)
                {
                    extras.Add(argStrings[startIndex]);
                    return startIndex + 1;
                }
                if (explicitArg is not null)
                {
                    int argCount = MatchArgument(action, "A");
                    if (argCount == 0 && optionString[1] != '-' && explicitArg != "")
                    {
                        if (!string.IsNullOrEmpty(sep) || explicitArg[0] == '-')
                            throw new ArgumentError(action, $"ignored explicit argument {PyJson.ReprString(explicitArg)}");
                        actionTuples.Add((action, [], optionString));
                        char ch = optionString[0];
                        optionString = $"{ch}{explicitArg[0]}";
                        if (_optionMap.TryGetValue(optionString, out var next))
                        {
                            action = next;
                            explicitArg = explicitArg[1..];
                            if (explicitArg.Length == 0) sep = explicitArg = null;
                            else if (explicitArg[0] == '=')
                            {
                                sep = "=";
                                explicitArg = explicitArg[1..];
                            }
                            else sep = "";
                        }
                        else
                        {
                            extras.Add(ch + explicitArg);
                            stop = startIndex + 1;
                            break;
                        }
                    }
                    else if (argCount == 1)
                    {
                        stop = startIndex + 1;
                        actionTuples.Add((action, [explicitArg], optionString));
                        break;
                    }
                    else
                    {
                        throw new ArgumentError(action, $"ignored explicit argument {PyJson.ReprString(explicitArg)}");
                    }
                }
                else
                {
                    int start = startIndex + 1;
                    int argCount = MatchArgument(action, argPattern[start..]);
                    stop = start + argCount;
                    actionTuples.Add((action, argStrings.GetRange(start, argCount), optionString));
                    break;
                }
            }
            foreach (var (a, strings, os) in actionTuples) TakeAction(a, strings, os);
            return stop;
        }

        int ConsumePositionals(int startIndex)
        {
            var selected = argPattern[startIndex..];
            var counts = MatchArgumentsPartial(positionals, selected);
            for (int k = 0; k < counts.Count; k++)
            {
                var action = positionals[k];
                int count = counts[k];
                var strings = argStrings.GetRange(startIndex, count);
                if (action.Nargs == Nargs.Parser)
                {
                    if (argPattern[startIndex] == '-') strings.Remove("--");
                }
                else if (argPattern.IndexOf('-', startIndex, count) >= 0)
                {
                    strings.Remove("--");
                }
                startIndex += count;
                TakeAction(action, strings);
            }
            positionals.RemoveRange(0, counts.Count);
            return startIndex;
        }

        int index = 0;
        int maxOption = optionIndices.Count > 0 ? optionIndices.Keys.Max() : -1;
        while (index <= maxOption)
        {
            int nextOption = index;
            while (nextOption <= maxOption && !optionIndices.ContainsKey(nextOption)) nextOption++;
            if (index != nextOption)
            {
                int end = ConsumePositionals(index);
                if (end > index)
                {
                    index = end;
                    continue;
                }
                index = end;
            }
            if (!optionIndices.ContainsKey(index))
            {
                extras.AddRange(argStrings.GetRange(index, nextOption - index));
                index = nextOption;
            }
            index = ConsumeOptional(index);
        }
        int stopIndex = ConsumePositionals(index);
        extras.AddRange(argStrings.Skip(stopIndex));

        var required = new List<string>();
        foreach (var a in _actions)
        {
            if (seen.Contains(a)) continue;
            if (a.Required) required.Add(ActionName(a)!);
            else if (a.Default is string s && a.Type is not null && ns.TryGetValue(a.Dest, out var cur)
                     && ReferenceEquals(cur, s))
                ns[a.Dest] = GetValue(a, s);
        }
        if (required.Count > 0)
            throw new ArgumentError(null, $"the following arguments are required: {string.Join(", ", required)}");
        return extras;
    }

    void Invoke(ArgAction action, Dictionary<string, object?> ns, object? values, ParserIO io)
    {
        switch (action.Kind)
        {
            case ArgKind.Store:
                ns[action.Dest] = values;
                break;
            case ArgKind.StoreTrue:
                ns[action.Dest] = action.Const;
                break;
            case ArgKind.Append:
                var items = ns.TryGetValue(action.Dest, out var had) && had is List<object?> l ? new List<object?>(l) : [];
                items.Add(values);
                ns[action.Dest] = items;
                break;
            case ArgKind.Help:
                io.Out.Write(FormatHelp(io.Columns));
                throw new ParserExit(0);
            case ArgKind.Version:
                var f = Formatter(io.Columns);
                f.AddText(Version);
                io.Out.Write(f.FormatHelp());
                throw new ParserExit(0);
            case ArgKind.Parsers:
                var sp = (SubParsers)action;
                var list = (List<object?>)values!;
                var name = (string)list[0]!;
                if (sp.Dest != Suppress) ns[sp.Dest] = name;
                if (!sp.Map.TryGetValue(name, out var sub))
                    throw new ArgumentError(action, $"unknown parser {PyJson.ReprString(name)} (choices: {string.Join(", ", sp.Names)})");
                var (subNs, rest) = sub.ParseKnownArgs(list.Skip(1).Select(x => (string)x!).ToList(), io);
                foreach (var (k, v) in subNs) ns[k] = v;
                if (rest.Count > 0)
                {
                    if (!ns.TryGetValue(Unrecognized, out var u) || u is not List<string> ul) ns[Unrecognized] = ul = [];
                    ul.AddRange(rest);
                }
                break;
        }
    }

    List<OptionTuple>? ParseOptional(string arg)
    {
        if (arg.Length == 0 || arg[0] != '-') return null;
        if (_optionMap.TryGetValue(arg, out var exact)) return [new(exact, arg, null, null)];
        if (arg.Length == 1) return null;
        int eq = arg.IndexOf('=');
        if (eq >= 0 && _optionMap.TryGetValue(arg[..eq], out var withArg))
            return [new(withArg, arg[..eq], "=", arg[(eq + 1)..])];
        var tuples = OptionTuples(arg);
        if (tuples.Count > 0) return tuples;
        if (NegativeNumber.IsMatch(arg) && !_optionOrder.Any(o => NegativeNumber.IsMatch(o))) return null;
        if (arg.Contains(' ')) return null;
        return [new(null, arg, null, null)];
    }

    List<OptionTuple> OptionTuples(string optionString)
    {
        var result = new List<OptionTuple>();
        int eq = optionString.IndexOf('=');
        var prefix = eq >= 0 ? optionString[..eq] : optionString;
        string? sep = eq >= 0 ? "=" : null;
        string? explicitArg = eq >= 0 ? optionString[(eq + 1)..] : null;
        if (optionString[1] == '-')
        {
            foreach (var o in _optionOrder)
                if (o.StartsWith(prefix, StringComparison.Ordinal)) result.Add(new(_optionMap[o], o, sep, explicitArg));
        }
        else
        {
            var shortPrefix = optionString[..2];
            var shortExplicit = optionString[2..];
            foreach (var o in _optionOrder)
            {
                if (o == shortPrefix) result.Add(new(_optionMap[o], o, "", shortExplicit));
                else if (o.StartsWith(prefix, StringComparison.Ordinal)) result.Add(new(_optionMap[o], o, sep, explicitArg));
            }
        }
        return result;
    }

    static string NargsPattern(ArgAction a)
    {
        bool option = a.OptionStrings.Count > 0;
        return a.Nargs switch
        {
            Nargs.One => option ? "([A])" : "(-*A-*)",
            Nargs.Optional => option ? "(A?)" : "(-*A?-*)",
            Nargs.ZeroOrMore => option ? "(A*)" : "(-*[A-]*)",
            Nargs.OneOrMore => option ? "(A+)" : "(-*A[A-]*)",
            Nargs.Parser => option ? "(A[AO]*)" : "(-*A[-AO]*)",
            _ => option ? "()" : "(-*)", // nargs=0 flags
        };
    }

    static int MatchArgument(ArgAction action, string pattern)
    {
        var m = Regex.Match(pattern, "^" + NargsPattern(action));
        if (!m.Success)
        {
            throw new ArgumentError(action, action.Nargs switch
            {
                Nargs.One => "expected one argument",
                Nargs.Optional => "expected at most one argument",
                Nargs.OneOrMore => "expected at least one argument",
                _ => "expected 0 arguments",
            });
        }
        return m.Groups[1].Length;
    }

    static List<int> MatchArgumentsPartial(List<ArgAction> actions, string pattern)
    {
        for (int i = actions.Count; i > 0; i--)
        {
            var p = "^" + string.Concat(actions.Take(i).Select(NargsPattern));
            var m = Regex.Match(pattern, p);
            if (!m.Success) continue;
            var result = Enumerable.Range(1, i).Select(g => m.Groups[g].Length).ToList();
            int end = m.Index + m.Length;
            if (end < pattern.Length && pattern[end] == 'O')
                while (result.Count > 0 && result[^1] == 0) result.RemoveAt(result.Count - 1);
            return result;
        }
        return [];
    }

    object? GetValues(ArgAction action, List<string> strings)
    {
        object? value;
        if (strings.Count == 0 && action.Nargs == Nargs.Optional)
        {
            value = action.OptionStrings.Count > 0 ? action.Const : action.Default;
            if (value is string s && s != Suppress)
            {
                value = GetValue(action, s);
                CheckValue(action, value);
            }
        }
        else if (strings.Count == 0 && action.Nargs == Nargs.ZeroOrMore && action.OptionStrings.Count == 0)
        {
            if (action.Default is not null)
            {
                value = action.Default;
                CheckValue(action, value);
            }
            else value = new List<object?>();
        }
        else if (strings.Count == 1 && action.Nargs is Nargs.One or Nargs.Optional)
        {
            value = GetValue(action, strings[0]);
            CheckValue(action, value);
        }
        else if (action.Nargs == Nargs.Parser)
        {
            var l = strings.Select(x => GetValue(action, x)).ToList();
            CheckValue(action, l[0]);
            value = l;
        }
        else
        {
            var l = strings.Select(x => GetValue(action, x)).ToList();
            foreach (var v in l) CheckValue(action, v);
            value = l;
        }
        return value;
    }

    static object? GetValue(ArgAction action, string s)
    {
        if (action.Type is null) return s;
        try
        {
            return action.Type.Convert(s);
        }
        catch (FormatException)
        {
            throw new ArgumentError(action, $"invalid {action.Type.Name} value: {PyJson.ReprString(s)}");
        }
    }

    static void CheckValue(ArgAction action, object? value)
    {
        if (action.Choices is null) return;
        if (value is string v && action.Choices.Contains(v)) return;
        var str = PyNumbers.Str(value);
        var choices = string.Join(", ", action.Choices.Select(c => PyJson.ReprString(c)));
        throw new ArgumentError(action, $"invalid choice: {PyJson.ReprString(str)} (choose from {choices})");
    }

    // ------------------------------------------------------------------ help and errors

    /// <summary>Python's <c>_get_action_name</c>.</summary>
    internal static string? ActionName(ArgAction? a)
    {
        if (a is null) return null;
        if (a.OptionStrings.Count > 0) return string.Join('/', a.OptionStrings);
        if (a.Metavar is not null && a.Metavar != Suppress) return a.Metavar;
        if (a.Dest != Suppress) return a.Dest;
        if (a.Choices is { Count: > 0 } c) return "{" + string.Join(',', c) + "}";
        return null;
    }

    HelpFormatter Formatter(int columns) => new(Prog, columns - 2, RawDescription);

    public string FormatUsage(int columns)
    {
        var f = Formatter(columns);
        f.AddUsage(_actions);
        return f.FormatHelp();
    }

    public string FormatHelp(int columns)
    {
        var f = Formatter(columns);
        f.AddUsage(_actions);
        f.AddText(Description);
        foreach (var (title, group) in new[] { ("positional arguments", _positionalGroup), ("options", _optionalGroup) })
        {
            f.StartSection(title);
            f.AddArguments(group);
            f.EndSection();
        }
        f.AddText(Epilog);
        return f.FormatHelp();
    }

    /// <summary><c>parser.error</c>: usage and "prog: error: message" on stderr, exit 2.</summary>
    public void Error(ParserIO io, string message)
    {
        io.Err.Write(FormatUsage(io.Columns));
        io.Err.Write($"{Prog}: error: {message}\n");
        throw new ParserExit(2);
    }
}

/// <summary>Python's <c>float()</c> and <c>int()</c> on command line strings, and <c>str()</c> of what they give.</summary>
public static class PyNumbers
{
    static readonly Regex FloatSyntax = new(
        @"^[+-]?(?:(?:\d(?:_?\d)*)?\.\d(?:_?\d)*|\d(?:_?\d)*\.?)(?:[eE][+-]?\d(?:_?\d)*)?$", RegexOptions.CultureInvariant);

    static readonly Regex IntSyntax = new(@"^[+-]?\d(?:_?\d)*$", RegexOptions.CultureInvariant);

    public static double ParseFloat(string s)
    {
        var t = s.Trim();
        switch (t.ToLowerInvariant())
        {
            case "inf" or "+inf" or "infinity" or "+infinity": return double.PositiveInfinity;
            case "-inf" or "-infinity": return double.NegativeInfinity;
            case "nan" or "+nan" or "-nan": return double.NaN;
        }
        if (!FloatSyntax.IsMatch(t)) throw new FormatException($"could not convert string to float: {PyJson.ReprString(s)}");
        return double.Parse(t.Replace("_", ""), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    public static long ParseInt(string s)
    {
        var t = s.Trim();
        if (!IntSyntax.IsMatch(t)) throw new FormatException($"invalid literal for int() with base 10: {PyJson.ReprString(s)}");
        return long.Parse(t.Replace("_", ""), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
    }

    /// <summary><c>str(value)</c> for parsed arguments.</summary>
    public static string Str(object? v) => v switch
    {
        null => "None",
        string s => s,
        double d => PyJson.FloatRepr(d),
        long l => l.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "True" : "False",
        _ => v.ToString() ?? "",
    };
}
