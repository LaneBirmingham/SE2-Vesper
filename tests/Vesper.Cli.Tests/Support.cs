using Vesper.Core.Json;
using Vesper.Core.Link;

namespace Vesper.Cli.Tests;

/// <summary>Tests that set environment variables (process-wide) run one at a time.</summary>
[CollectionDefinition("env", DisableParallelization = true)]
public sealed class EnvCollection;

/// <summary>A folder of its own for one test.</summary>
public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vesper-cli-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string this[string relative] => System.IO.Path.Combine(Path, relative);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Sets environment variables for one test (null removes one) and puts the old values back.</summary>
public sealed class EnvScope : IDisposable
{
    readonly Dictionary<string, string?> _old = [];

    public EnvScope Set(string name, string? value)
    {
        _old.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
        return this;
    }

    public void Dispose()
    {
        foreach (var (k, v) in _old) Environment.SetEnvironmentVariable(k, v);
    }
}

/// <summary>Answers requests like the plugin does, from a table of method -> result (a value, a function of the
/// params, or a <see cref="LinkException"/> whose text becomes the error).</summary>
public sealed class FakeTransport(Dictionary<string, object?> answers) : ILinkTransport
{
    public List<JsonDict> Requests { get; } = [];

    public string Request(string line, TimeSpan? timeout)
    {
        var req = (JsonDict)PyJson.Loads(line)!;
        Requests.Add(req);
        var ans = answers.GetValueOrDefault((string)req["method"]!);
        if (ans is Func<JsonDict, object?> f) ans = f((JsonDict)req["params"]!);
        if (ans is Exception e) return PyJson.Dumps(new JsonDict { ["id"] = req["id"], ["ok"] = false, ["error"] = e.Message });
        return PyJson.Dumps(new JsonDict { ["id"] = req["id"], ["ok"] = true, ["result"] = ans });
    }

    public void Dispose()
    {
    }
}

/// <summary>Runs the CLI in process: the exit code and what it printed.</summary>
public sealed record CliResult(int Code, string Out, string Err);

public static class CliRunner
{
    public static CliResult Run(string[] args, FakeTransport? link = null, string? stdin = null, Action<string>? openUrl = null)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var cli = new Cli(o, e, () => stdin ?? "", columns: 80)
        {
            NewLink = () => link is null ? new LinkClient() : new LinkClient(link),
            NewVoice = _ => null,
            OpenUrl = openUrl ?? (url => throw new InvalidOperationException($"a test opened {url}")),
        };
        var code = cli.Run(args);
        return new CliResult(code, o.ToString(), e.ToString());
    }

    /// <summary>Python-like literal for test data: dict(("a", 1), ("b", 2)).</summary>
    public static JsonDict D(params (string Key, object? Value)[] items)
    {
        var d = new JsonDict();
        foreach (var (k, v) in items) d[k] = v;
        return d;
    }

    public static List<object?> L(params object?[] items) => [.. items];
}
