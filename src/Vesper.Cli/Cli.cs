using System.Reflection;
using System.Text;
using Vesper.Cli.Args;
using Vesper.Cli.Commands;
using Vesper.Core;
using Vesper.Core.Json;
using Vesper.Core.Link;
using Vesper.Core.Vrb;

namespace Vesper.Cli;

/// <summary>A command's handler (Python: the <c>fn</c> each subparser sets).</summary>
public delegate void CommandFn(ArgValues a, Cli cli);

/// <summary>The parsed command line (Python's <c>argparse.Namespace</c>).</summary>
public sealed class ArgValues(Dictionary<string, object?> ns)
{
    public object? this[string key] => ns.TryGetValue(key, out var v) ? v : null;
    public string? Str(string key) => this[key] as string;
    public bool Flag(string key) => this[key] is true;
    public double? Float(string key) => this[key] switch { double d => d, long l => l, _ => null };
    public long? Int(string key) => this[key] as long?;
    public List<string> Strs(string key) => (this[key] as List<object?>)?.Select(x => (string)x!).ToList() ?? [];
    public bool IsSet(string key) => this[key] is not null;
}

/// <summary>
/// <c>vesper</c>: command line companion for Space Engineers 2 blueprints and ships in world saves, and (through the
/// Vesper Link game plugin) the live game: ship state and autonomous drone missions (Python: <c>cli.py</c>).
///
/// Read commands print compact text (or JSON with <c>--json</c>, accepted anywhere on the line). Errors print
/// <c>error: message</c> on stderr and exit 1 (with --json: <c>{"error", "type"}</c> on stdout); a bad command line
/// prints the usage and exits 2, as argparse does.
/// </summary>
public sealed class Cli
{
    public Cli(TextWriter stdout, TextWriter stderr, Func<string>? stdin = null, int? columns = null)
    {
        Out = stdout;
        Err = stderr;
        ReadStdin = stdin ?? ReadConsoleIn;
        Columns = columns ?? ParserIO.TerminalColumns();
    }

    public TextWriter Out { get; }
    public TextWriter Err { get; }

    /// <summary>All of standard input (for "-" as a spec file).</summary>
    public Func<string> ReadStdin { get; }

    public int Columns { get; }

    /// <summary><c>--json</c> was given.</summary>
    public bool Json { get; private set; }

    /// <summary>Opens a Vesper Link client (the pipe; tests hand in a fake transport).</summary>
    public Func<LinkClient> NewLink { get; init; } = () => new LinkClient();

    /// <summary>The voice (Vesper.Voice) for <c>vesper companion</c>; tests stand in.</summary>
    public Func<Action<string>, Vesper.Companion.Speech.IVoiceFactory?> NewVoice { get; init; } = VoiceHookup.Create;

    /// <summary>Opens a URL in the default browser (Python: <c>webbrowser.open</c>); tests stand in.</summary>
    public Action<string> OpenUrl { get; init; } = url =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();

    /// <summary><c>print(text)</c>.</summary>
    public void Print(string text) => Out.Write(text + "\n");

    /// <summary><c>print(text, file=sys.stderr)</c>.</summary>
    public void Log(string text) => Err.Write(text + "\n");

    /// <summary>Python's <c>Out.emit</c>: the data as JSON (indent 1, non-ASCII kept) with --json, else the text.</summary>
    public void Emit(object? data, string? text)
    {
        if (Json) Print(PyJson.Dumps(data, indent: 1, ensureAscii: false, @default: o => o.ToString()));
        else if (text is not null) Print(text);
    }

    static string ReadConsoleIn()
    {
        using var s = Console.OpenStandardInput();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        // Python decodes stdin with the ANSI code page; UTF-8 like every file vesper reads is what agents send
        return new UTF8Encoding(false, true).GetString(ms.ToArray()).Replace("\r\n", "\n").Replace('\r', '\n');
    }

    // ------------------------------------------------------------------ the parser

    public static string Version =>
        typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    public static string Epilog => HelpTexts.Epilog;

    /// <summary>The whole command line, in the Python order (help and "invalid choice" list them in this order).</summary>
    public static ArgParser BuildParser()
    {
        var p = new ArgParser("vesper", "Space Engineers 2 ship companion (blueprints and world saves)", Epilog, raw: true)
        {
            Version = $"vesper {Version}",
        };
        p.Add("--json", kind: ArgKind.StoreTrue, help: "machine-readable output");
        p.Add("--version", kind: ArgKind.Version);
        var sub = p.AddSubparsers("cmd", "COMMAND");

        BlueprintCommands.RegisterListing(sub);   // blueprints, worlds, ships
        GameCommands.Register(sub);               // game
        BlueprintCommands.RegisterReading(sub);   // info, blocks, actions, groups, validate, suggest
        BlueprintCommands.RegisterEditing(sub);   // apply, group, toolbar, rename, rename-grid, rename-blueprint
        BlueprintCommands.RegisterFiles(sub);     // backups, restore, catalog, spec-help
        SkillCommands.Register(sub);              // install-skill
        LinkCommands.Register(sub);               // link, launcher
        LiveCommands.Register(sub);               // live
        MissionCommands.Register(sub);            // mission
        HoloCommands.Register(sub);               // holo
        CompanionCommands.Register(sub);          // companion
        PerfCommands.Register(sub);               // perf
        VrbCommands.Register(sub);                // vrb
        return p;
    }

    /// <summary><c>cmd(...)</c> of cli.py: a subcommand whose description is its help, with the selector epilog.</summary>
    internal static ArgParser Command(SubParsers sub, string name, CommandFn fn, string help, bool target = true)
    {
        var sp = sub.Add(name, help, help, Epilog, raw: true);
        sp.SetDefault("fn", fn);
        if (target) sp.Add("blueprint", metavar: "target", help: "blueprint (name, folder, path) or <world>/<ship>");
        return sp;
    }

    /// <summary>link/commands.py's <c>group()</c>: a command with actions under it.</summary>
    internal static SubParsers Group(SubParsers sub, string name, string help) =>
        sub.Add(name, help, help).AddSubparsers($"{name}_cmd", "ACTION");

    /// <summary>link/commands.py's <c>action()</c>.</summary>
    internal static ArgParser Action(SubParsers group, string name, CommandFn fn, string help)
    {
        var sp = group.Add(name, help, help, raw: true);
        sp.SetDefault("fn", fn);
        return sp;
    }

    // ------------------------------------------------------------------ running

    /// <summary>Runs one command line; returns the exit code. Unexpected exceptions propagate (Python's traceback).</summary>
    public int Run(IReadOnlyList<string> argv)
    {
        Json = argv.Contains("--json"); // accepted anywhere on the command line
        var args = argv.Where(a => a != "--json").ToList();
        Dictionary<string, object?> ns;
        try
        {
            ns = BuildParser().ParseArgs(args, new ParserIO(Out, Err, Columns));
        }
        catch (ParserExit e)
        {
            return e.Code;
        }
        var fn = (CommandFn)ns["fn"]!;
        try
        {
            fn(new ArgValues(ns), this);
        }
        catch (SystemExitError e)
        {
            Err.Write(e.Message + "\n");
            return e.Code;
        }
        catch (Exception e) when (ErrorName(e) is { } type)
        {
            var msg = ErrorMessage(e);
            if (Json) Print(PyJson.Dumps(new JsonDict { ["error"] = msg, ["type"] = type }));
            else Err.Write($"error: {msg}\n");
            return 1;
        }
        return 0;
    }

    static readonly List<(Type Type, string Name)> KnownErrors =
    [
        (typeof(Vesper.Core.Model.BlueprintException), "BlueprintError"),
        (typeof(PyKeyError), "KeyError"),
        (typeof(PyUnicodeDecodeError), "UnicodeDecodeError"), // a ValueError: before it
        (typeof(PyValueError), "ValueError"),
        (typeof(LinkNotConnectedException), "NotConnected"),
        (typeof(LinkException), "LinkError"),
        (typeof(PluginException), "PluginError"),
        (typeof(NotFoundException), "NotFound"),
        (typeof(PyFileNotFoundException), "FileNotFoundError"),
        (typeof(FileNotFoundException), "FileNotFoundError"),
        (typeof(DirectoryNotFoundException), "FileNotFoundError"),
        (typeof(JsonViewException), "JsonViewError"),
        (typeof(CodecException), "CodecError"),
        (typeof(ArchiveException), "ArchiveError"),
        (typeof(PyJsonDecodeException), "JSONDecodeError"),
        (typeof(KeyNotFoundException), "KeyError"),
        (typeof(DecoderFallbackException), "UnicodeDecodeError"),
    ];

    /// <summary>Makes errors of <typeparamref name="T"/> print as <c>error: message</c> with Python's class name
    /// <paramref name="pythonName"/>. Later registrations win.</summary>
    public static void RegisterError<T>(string pythonName) where T : Exception =>
        KnownErrors.Insert(0, (typeof(T), pythonName));

    /// <summary>The Python class name of an error main() catches (BlueprintError, ArchiveError, CodecError, KeyError,
    /// ValueError, FileNotFoundError, LinkError, PluginError, NotFound), or null for anything else.</summary>
    internal static string? ErrorName(Exception e)
    {
        foreach (var (t, name) in KnownErrors)
            if (t.IsInstanceOfType(e)) return name;
        return null;
    }

    internal static string ErrorMessage(Exception e) => e switch
    {
        PyFileNotFoundException f => f.Message,
        FileNotFoundException { FileName: { } f } => new PyFileNotFoundException(f).Message,
        _ => e.Message,
    };

    /// <summary>The vesper.exe entry point.</summary>
    public static int Main(string[] argv)
    {
        var cli = new Cli(StdWriter.Stdout(), StdWriter.Stderr());
        try
        {
            return cli.Run(argv);
        }
        catch (Exception e)
        {
            // Python prints a traceback for anything main() does not expect, and exits 1
            cli.Err.Write($"Traceback (most recent call last):\n{e.ToString().ReplaceLineEndings("\n")}\n");
            return 1;
        }
    }
}
