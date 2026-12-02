using System.Text.Json.Nodes;

namespace Vesper.Companion.Brains;

/// <summary>One of her tools: the call's arguments in, a JSON-able result out (an exception becomes the result's
/// "error", which she then tells the player about).</summary>
public delegate Task<JsonNode?> ToolFn(JsonObject args, CancellationToken ct);

/// <summary>A chat backend: a turn streams her reply as text chunks and runs the tools she calls (Python:
/// <c>brain.Brain</c>). Two of them, the same persona and tools: <see cref="ClaudeBrain"/> (Claude Code with the
/// player's login) and <see cref="ApiBrain"/> (any OpenAI-compatible endpoint).</summary>
public interface IBrain
{
    string Label { get; }

    Task StartAsync(CancellationToken ct = default);

    /// <summary>One exchange: the player's words (or a job report), her reply streamed through
    /// <paramref name="onText"/>; <paramref name="onTool"/> hears about each tool call before it runs.</summary>
    Task<string> TurnAsync(string text, Action<string> onText, Action<string, JsonObject> onTool, CancellationToken ct = default);

    Task CloseAsync();
}

/// <summary>Neither chat backend can run: the message says what to do about it.</summary>
public sealed class BrainUnavailableException(string message) : Exception(message);

/// <summary>Stands in while she cannot talk (no Claude Code, no endpoint key) in a host that keeps her up anyway
/// (<see cref="CompanionOptions.KeepRunningWithoutBrain"/>): the HUD, the models and the settings page work, and
/// every line gets the same answer, how to set her up.</summary>
public sealed class UnavailableBrain(string why) : IBrain
{
    public const string Answer = "I can't talk yet: I need Claude Code or a chat endpoint. Type /settings to set me up.";

    /// <summary>What is missing (<see cref="BrainUnavailableException"/>'s message).</summary>
    public string Why { get; } = why;

    public string Label => "nobody yet (not set up)";

    public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<string> TurnAsync(string text, Action<string> onText, Action<string, JsonObject> onTool,
        CancellationToken ct = default)
    {
        onText(Answer);
        return Task.FromResult(Answer);
    }

    public Task CloseAsync() => Task.CompletedTask;
}

/// <summary>The chat failed in a way the player should hear about (Python: RuntimeError).</summary>
public class BrainException(string message) : Exception(message);

/// <summary>The chat endpoint refused the request.</summary>
public sealed class ApiException(string message) : BrainException(message);

/// <summary>Claude Code finished the turn with an error (the session is still in step and stays open).</summary>
public sealed class TurnFailedException(string message) : BrainException(message);

/// <summary>Her tools, as the chat backends declare them, and how one runs.</summary>
public static class BrainTools
{
    // JSON nodes are not safe to read from several threads (they build themselves on first use), and tools are
    // called from the MCP server's threads: each caller gets its own parse, and the argument check uses plain sets.
    static JsonArray Parse() => (JsonArray)JsonNode.Parse(Prompts.ToolsJson)!;

    sealed record Signature(string[] Required, HashSet<string> Takes);

    static readonly Dictionary<string, Signature> Signatures = Parse().ToDictionary(
        t => (string)t!["function"]!["name"]!,
        t => new Signature(
            (t!["function"]!["parameters"]!["required"] as JsonArray ?? []).Select(r => (string)r!).ToArray(),
            (t["function"]!["parameters"]!["properties"] as JsonObject ?? []).Select(kv => kv.Key).ToHashSet()));

    /// <summary>OpenAI function declarations (Python: <c>brain.TOOLS</c>); a fresh copy each time.</summary>
    public static JsonArray Functions() => Parse();

    public static IReadOnlyCollection<string> Names => Signatures.Keys;

    /// <summary>The same tools as MCP lists them (name, description, inputSchema).</summary>
    public static JsonArray McpTools() => new(Parse().Select(t => (JsonNode?)new JsonObject
    {
        ["name"] = t!["function"]!["name"]!.DeepClone(),
        ["description"] = t["function"]!["description"]!.DeepClone(),
        ["inputSchema"] = t["function"]!["parameters"]!.DeepClone(),
    }).ToArray());

    /// <summary>Runs one of her tools; a failure becomes the tool's result (she says so) instead of ending the turn.
    /// Arguments are checked against the declaration as Python's keyword call did (a missing required one, or one it
    /// does not take, is an error she sees).</summary>
    public static async Task<JsonNode?> CallAsync(IReadOnlyDictionary<string, ToolFn> tools, string name, JsonObject args,
        CancellationToken ct = default)
    {
        if (!tools.TryGetValue(name, out var fn)) return Error($"no tool {Py.Repr(name)}");
        if (Signatures.TryGetValue(name, out var sig))
        {
            foreach (var r in sig.Required)
            {
                if (!args.ContainsKey(r))
                    return Error($"TypeError: {name}() missing 1 required argument: {Py.Repr(r)}");
            }
            foreach (var (k, _) in args)
            {
                if (!sig.Takes.Contains(k))
                    return Error($"TypeError: {name}() got an unexpected keyword argument {Py.Repr(k)}");
            }
        }
        try
        {
            return await fn(args, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            return Error($"{ErrorNames.Of(e)}: {e.Message}");
        }
    }

    static JsonObject Error(string text) => new() { ["error"] = text };

    // ------------------------------------------------------------------ argument helpers for tool functions

    /// <summary>A text argument (<c>str</c> of what came), or null when absent or null.</summary>
    public static string? Str(this JsonObject args, string key) => args[key] is { } v ? Py.Str(v) : null;

    /// <summary>A number argument (<c>float(x)</c>), or null when absent or null.</summary>
    public static double? Num(this JsonObject args, string key) => args[key] is { } v ? Py.Float(v) : null;

    /// <summary>A yes/no argument (Python truthiness), or null when absent or null.</summary>
    public static bool? Flag(this JsonObject args, string key) => args[key] is { } v ? Py.Truthy(v) : null;
}
