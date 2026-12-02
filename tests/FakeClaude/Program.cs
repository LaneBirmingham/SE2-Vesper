// A stand-in for `claude -p --output-format stream-json`: enough of Claude Code for the companion's tests.
//
// Chat session (--input-format stream-json, as ClaudeBrain runs it): reads one user message per line and answers
// with stream events and a result. A player line containing "plan an orbit" makes
// it call the start_job tool through the MCP server in --mcp-config first, the way Claude Code would (only that
// phrase: a job's report mentions "plan" too). It says the turn number, so a test can see when the session was
// replaced.
//
// Job (the brief on stdin, as JobManager runs it): one tool use, then a result. The brief steers it: "FAIL" ends
// with an error result, "EXIT" exits without one, "SLEEP" starts a child of its own and hangs (for cancel and
// timeout tests). FAKE_CLAUDE_RECORD names a file where it writes what it was started with.
//
// `auth status` answers signed in, or signed out when started with --signed-out (or FAKE_CLAUDE_SIGNED_OUT set);
// with --auth-hang <file> it never answers.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));

void Emit(JsonNode ev) => stdout.WriteLine(ev.ToJsonString());

var auth = Array.IndexOf(args, "auth");
if (auth >= 0 && auth + 1 < args.Length && args[auth + 1] == "status")
{
    // --auth-hang <file>: writes its pid there and never answers (a Claude Code stuck starting up)
    if (Array.IndexOf(args, "--auth-hang") is var hang and >= 0 && hang + 1 < args.Length)
    {
        File.WriteAllText(args[hang + 1], Environment.ProcessId.ToString());
        Thread.Sleep(TimeSpan.FromSeconds(60));
        return 0;
    }
    var signedOut = args.Contains("--signed-out") || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FAKE_CLAUDE_SIGNED_OUT"));
    Emit(new JsonObject { ["loggedIn"] = !signedOut, ["authMethod"] = "claude.ai" });
    return 0;
}
if (args.Length >= 1 && args[0] == "sleep-child")
{
    Thread.Sleep(TimeSpan.FromSeconds(60));
    return 0;
}

string? Arg(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

if (Arg("--input-format") != "stream-json") return Job();

var mcp = JsonNode.Parse(File.ReadAllText(Arg("--mcp-config")!))!["mcpServers"]!["vesper"]!;
using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });

JsonNode Rpc(string method, JsonObject prms, int id = 1)
{
    var req = new HttpRequestMessage(HttpMethod.Post, (string)mcp["url"]!)
    {
        Content = new StringContent(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = prms }.ToJsonString(),
            Encoding.UTF8, "application/json"),
    };
    foreach (var (k, v) in mcp["headers"]!.AsObject()) req.Headers.TryAddWithoutValidation(k, (string)v!);
    req.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
    var res = http.Send(req);
    res.EnsureSuccessStatusCode();
    return JsonNode.Parse(res.Content.ReadAsStringAsync().Result)!;
}

void TextBlock(string text)
{
    Emit(new JsonObject { ["type"] = "stream_event", ["event"] = new JsonObject { ["type"] = "content_block_start", ["content_block"] = new JsonObject { ["type"] = "text" } } });
    foreach (var word in text.Split(' '))
        Emit(new JsonObject
        {
            ["type"] = "stream_event",
            ["event"] = new JsonObject { ["type"] = "content_block_delta", ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = word + " " } },
        });
}

Emit(new JsonObject { ["type"] = "system", ["subtype"] = "init" });
var turn = 0;
while (stdin.ReadLine() is { } line)
{
    var msg = (string)JsonNode.Parse(line)!["message"]!["content"]!;
    turn++;
    var at = msg.IndexOf("[player] ", StringComparison.Ordinal);
    var player = at >= 0 ? msg[(at + 9)..] : msg;
    if (player.Contains("plan an orbit"))
    {
        var init = Rpc("initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" })["result"]!;
        var names = Rpc("tools/list", [], 2)["result"]!["tools"]!.AsArray().Select(t => (string)t!["name"]!).ToList();
        if ((string)init["protocolVersion"]! != "2025-06-18" || !names.Contains("start_job")) return 9;
        TextBlock("On it.");
        var o = Rpc("tools/call", new JsonObject { ["name"] = "start_job", ["arguments"] = new JsonObject { ["label"] = "Orbit Plan", ["task"] = "plan it" } }, 3);
        var job = JsonNode.Parse((string)o["result"]!["content"]![0]!["text"]!)!;
        TextBlock($"Job {job["job"]} is on it.");
    }
    else if (player.Contains("fail please"))
    {
        Emit(new JsonObject { ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true, ["result"] = "overloaded" });
        continue;
    }
    else if (player.Contains("die please"))
    {
        TextBlock("Going");
        Console.Error.WriteLine("fake claude: dying as asked");
        return 3;
    }
    else if (player.Contains("hang please"))
    {
        TextBlock("Thinking");
        Thread.Sleep(TimeSpan.FromSeconds(60));
    }
    else if (player.Contains("snapshot?"))
    {
        // the snapshot comes framed as game data: say so, and what is inside
        var lines = msg.Split('\n');
        TextBlock(lines[1].StartsWith("<<<GAME DATA", StringComparison.Ordinal)
            ? "Snapshot says (as game data): " + lines[2]
            : "Snapshot says: " + lines[1]);
    }
    else if (player.Contains("which key?"))
    {
        TextBlock("Key: " + (Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") is { Length: > 0 } k ? k : "none"));
    }
    else if (player.Contains("earlier?"))
    {
        TextBlock("Recap: " + (msg.StartsWith("Earlier in this conversation", StringComparison.Ordinal) ? "yes" : "no"));
    }
    else
    {
        TextBlock($"Turn {turn}.");
    }
    Emit(new JsonObject { ["type"] = "result", ["subtype"] = "success", ["is_error"] = false, ["result"] = "(final)" });
}
return 0;

int Job()
{
    var brief = stdin.ReadToEnd();
    if (Environment.GetEnvironmentVariable("FAKE_CLAUDE_RECORD") is { Length: > 0 } record)
    {
        File.WriteAllText(record, new JsonObject
        {
            ["args"] = new JsonArray(args.Select(a => (JsonNode?)a).ToArray()),
            ["cwd"] = Environment.CurrentDirectory,
            ["path_first"] = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)[0],
            ["claudecode"] = Environment.GetEnvironmentVariable("CLAUDECODE"),
            ["anthropic_key"] = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"),
            ["brief"] = brief,
        }.ToJsonString());
    }
    Emit(new JsonObject { ["type"] = "system", ["subtype"] = "init" });
    Emit(new JsonObject
    {
        ["type"] = "assistant",
        ["message"] = new JsonObject
        {
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = "Checking the plan." },
                new JsonObject { ["type"] = "tool_use", ["name"] = "Bash", ["input"] = new JsonObject { ["command"] = "cd /x && vesper mission check C:/tmp/a.json" } }),
        },
    });
    Console.Error.WriteLine("fake claude: a line on stderr");
    if (brief.Contains("SLEEP"))
    {
        var self = Environment.ProcessPath!;
        var psi = new ProcessStartInfo(self) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add(Environment.GetCommandLineArgs()[0]); // run as `dotnet FakeClaude.dll`
        psi.ArgumentList.Add("sleep-child");
        var child = Process.Start(psi)!;
        if (Environment.GetEnvironmentVariable("FAKE_CLAUDE_PIDS") is { Length: > 0 } pids)
            File.WriteAllText(pids, $"{Environment.ProcessId} {child.Id}");
        Thread.Sleep(TimeSpan.FromSeconds(60));
        return 0;
    }
    if (brief.Contains("EXIT")) return 2;
    if (brief.Contains("FAIL"))
    {
        Emit(new JsonObject { ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true, ["result"] = "it broke" });
        return 1;
    }
    Emit(new JsonObject
    {
        ["type"] = "result", ["subtype"] = "success", ["is_error"] = false,
        ["result"] = "The plan is on the table, waiting for your go.", ["total_cost_usd"] = 0.02,
    });
    return 0;
}
