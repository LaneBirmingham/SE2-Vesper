using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vesper.Companion.Brains;

namespace Vesper.Companion;

/// <summary>What <c>vesper companion setup</c> and the settings page need besides <see cref="Config"/>.</summary>
public static class Setup
{
    /// <summary>How she will talk and what is missing for it (setup prints it, <c>--json</c> as is).</summary>
    /// <param name="envKeyBase">The endpoint the key in the environment is for (<see cref="Config.ApiKey"/>).</param>
    public static JsonObject ChatState(Config cfg, ICredentialStore? store = null, Func<string, string?>? findClaude = null,
        Func<string, string?>? env = null, string? envKeyBase = null)
    {
        var mode = cfg.ChatMode(store, env, envKeyBase);
        var claude = (findClaude ?? BrainFactory.FindClaude)(cfg.Agent);
        var key = cfg.ApiKey(store, env, envKeyBase) is not null;
        var problems = new JsonArray();
        if (mode == "api" && Endpoints.BaseProblem(cfg.ApiBase) is { } bad)
            problems.Add(bad);
        else if (mode == "api" && !key && !Endpoints.IsLocal(cfg.ApiBase))
            problems.Add($"no API key for {cfg.ApiBase}: vesper companion setup --key");
        if (claude is null)
            problems.Add("Claude Code is not installed: " + (mode == "claude" ? "she cannot talk, and " : "")
                         + "background jobs need it (https://claude.com/claude-code)");
        var claudeKey = Config.ClaudeKeySet(store, env);
        var through = mode == "claude"
            ? $"Claude Code, model {(cfg.ClaudeModel.Length > 0 ? cfg.ClaudeModel : "default")} " +
              (claudeKey ? "(your Anthropic API key)" : "(no Anthropic API key: Claude Code's own sign-in)")
            : $"{cfg.ApiModel} at {cfg.ApiBase}";
        return new JsonObject
        {
            ["mode"] = cfg.Mode, ["resolved"] = mode, ["talks_through"] = through, ["api_base"] = cfg.ApiBase,
            ["api_model"] = cfg.ApiModel, ["api_key"] = key, ["claude"] = claude, ["claude_key"] = claudeKey, ["problems"] = problems,
        };
    }
}

/// <summary>The files a settings page shares with a running companion:
/// typed lines go into inbox.jsonl, the conversation comes out of companion.log.jsonl.</summary>
public static class CompanionFiles
{
    /// <summary>Hands a typed line to the running companion.</summary>
    public static void SendToInbox(CompanionPaths paths, string text)
    {
        Directory.CreateDirectory(paths.DataDir);
        var line = PyJson.Dumps(new JsonObject { ["t"] = Py.Now(), ["text"] = text }) + Environment.NewLine;
        using var f = new FileStream(paths.InboxFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var bytes = Encoding.UTF8.GetBytes(line);
        f.Write(bytes);
    }

    /// <summary>The last <paramref name="n"/> conversation lines of the log (you, vesper, job, error; system too when
    /// asked) and the byte offset to read on from.</summary>
    public static (List<JsonObject> Lines, long Offset) RecentLines(string logFile, int n = 60, bool showSystem = false)
    {
        if (!File.Exists(logFile)) return ([], 0);
        byte[] data;
        using (var f = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            data = new byte[f.Length];
            f.ReadExactly(data);
        }
        var end = Array.LastIndexOf(data, (byte)'\n') + 1;
        var from = Math.Max(0, end - 400_000);
        var lines = Parse(data.AsSpan(from, end - from)).Where(e => Shown(e, showSystem)).ToList();
        return (lines.Skip(Math.Max(0, lines.Count - n)).ToList(), end);
    }

    /// <summary>The entries in a piece of the log (bad lines skipped).</summary>
    public static List<JsonObject> Parse(ReadOnlySpan<byte> data)
    {
        var o = new List<JsonObject>();
        foreach (var line in Encoding.UTF8.GetString(data).Split('\n'))
        {
            try
            {
                if (JsonNode.Parse(line.Trim()) is JsonObject e && Py.Truthy(e["text"])) o.Add(e);
            }
            catch (JsonException)
            {
                // a line cut in half or not JSON
            }
        }
        return o;
    }

    public static bool Shown(JsonObject e, bool showSystem)
    {
        var who = e["who"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : "";
        return who is "you" or "vesper" or "job" or "error" || (showSystem && who == "system");
    }
}
