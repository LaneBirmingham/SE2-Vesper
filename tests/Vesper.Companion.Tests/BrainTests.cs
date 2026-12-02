using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Vesper.Companion.Brains;

namespace Vesper.Companion.Tests;

public class ApiBrainTests
{
    static JsonObject D(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public async Task Brain_delegates_with_a_tool_call_then_answers()
    {
        var calls = 0;
        var handler = new StubHandler(body =>
        {
            calls++;
            Assert.Equal("deepseek-flash", (string)body["model"]!);
            Assert.Equal("""{"type": "disabled"}""", PyJson.Dumps(body["thinking"]));
            if (calls == 1)
                return StubHandler.Sse(
                    D("""{"tool_calls": [{"index": 0, "id": "c1", "function": {"name": "start_job", "arguments": "{\"label\": \"Orbit"}}]}"""),
                    D("""{"tool_calls": [{"index": 0, "function": {"arguments": " Plan\", \"task\": \"plan it\"}"}}]}"""));
            Assert.Equal("tool", (string)body["messages"]!.AsArray()[^1]!["role"]!);
            return StubHandler.Sse(D("""{"content": "I've got a job on it: "}"""), D("""{"content": "Orbit Plan."}"""));
        });
        var started = new List<(string, string)>();
        var tools = new Dictionary<string, ToolFn>
        {
            ["start_job"] = (a, _) =>
            {
                started.Add((a.Str("label")!, a.Str("task")!));
                return Task.FromResult<JsonNode?>(new JsonObject { ["job"] = 1 });
            },
        };
        var brain = new ApiBrain("https://example.invalid", "k", "deepseek-flash", tools, TestEnv.Snapshot("missions flying: none"),
            @params: new Config().RequestParams(), handler: handler);
        var text = new StringBuilder();
        var used = new List<string>();
        var reply = await brain.TurnAsync("plan an orbit", t => text.Append(t), (n, _) => used.Add(n));
        await brain.CloseAsync();
        Assert.Equal([("Orbit Plan", "plan it")], started);
        Assert.Equal(["start_job"], used);
        Assert.Equal("I've got a job on it: Orbit Plan.", reply);
        Assert.Contains("Orbit Plan.", text.ToString());
        var system = (string)handler.Bodies[0]["messages"]![0]!["content"]!;
        Assert.Contains(GameText.Frame("missions flying: none"), system); // framed as game data, with the rule
        Assert.Contains(GameText.Rule, system);
        Assert.StartsWith(Prompts.Persona, system);
        Assert.Equal(8, handler.Bodies[0]["tools"]!.AsArray().Count);
    }

    [Fact]
    public async Task Api_brain_adapts_to_refused_fields()
    {
        var handler = new StubHandler(body =>
        {
            if (body.ContainsKey("max_tokens"))
                return StubHandler.Error(400, """{"error": {"message": "Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens'."}}""");
            if (body.ContainsKey("temperature"))
                return StubHandler.Error(400, """{"error": {"message": "Unsupported value: 'temperature' does not support 0.7"}}""");
            return StubHandler.Sse(D("""{"content": "Hello."}"""));
        });
        var brain = new ApiBrain("http://localhost:1234/v1", null, "m", new Dictionary<string, ToolFn>(), TestEnv.Snapshot(""), handler: handler);
        var first = await brain.TurnAsync("hi", _ => { }, (_, _) => { });
        var second = await brain.TurnAsync("again", _ => { }, (_, _) => { });
        await brain.CloseAsync();
        Assert.Equal(("Hello.", "Hello."), (first, second));
        Assert.Equal(4000, (int)handler.Bodies[^1]["max_completion_tokens"]!); // room for reasoning
        Assert.False(handler.Bodies[^1].ContainsKey("temperature"));
        Assert.Equal(4, handler.Bodies.Count); // three tries for the first turn, the second goes straight through
    }

    [Fact]
    public async Task An_endpoint_that_keeps_refusing_is_an_error_she_reports()
    {
        var handler = new StubHandler(_ => StubHandler.Error(401, """{"error": "bad key"}"""));
        var brain = new ApiBrain("http://localhost:1/v1", null, "m", new Dictionary<string, ToolFn>(), TestEnv.Snapshot(""), handler: handler);
        var e = await Assert.ThrowsAsync<ApiException>(() => brain.TurnAsync("hi", _ => { }, (_, _) => { }));
        Assert.Equal("chat endpoint 401: {\"error\": \"bad key\"}", e.Message);
    }

    [Fact]
    public async Task Api_brain_splits_side_by_side_calls_without_an_index()
    {
        // Some endpoints (Gemini's compat layer, some local servers) send parallel calls with no index: each new id is
        // a new call, not more of the last one.
        var handler = new StubHandler(body =>
        {
            if ((string)body["messages"]!.AsArray()[^1]!["role"]! == "tool") return StubHandler.Sse(D("""{"content": "Both on it."}"""));
            return StubHandler.Sse(
                D("""{"tool_calls": [{"id": "a", "function": {"name": "start_job", "arguments": "{\"label\": \"Red\", \"task\": \"r\"}"}}]}"""),
                D("""{"tool_calls": [{"id": "b", "function": {"name": "start_job", "arguments": "{\"label\": \"Blue\", \"task\": \"b\"}"}}]}"""));
        });
        var started = new List<string>();
        var tools = new Dictionary<string, ToolFn>
        {
            ["start_job"] = (a, _) =>
            {
                started.Add(a.Str("label")!);
                return Task.FromResult<JsonNode?>(new JsonObject { ["job"] = started.Count });
            },
        };
        var brain = new ApiBrain("http://localhost:1/v1", null, "m", tools, TestEnv.Snapshot(""), handler: handler);
        Assert.Equal("Both on it.", await brain.TurnAsync("plan both", _ => { }, (_, _) => { }));
        Assert.Equal(["Red", "Blue"], started);
    }

    [Fact]
    public void Make_brain_explains_what_is_missing()
    {
        var none = new MemoryCredentials();
        Func<string, string?> noEnv = _ => null;
        var e = Assert.Throws<BrainUnavailableException>(() =>
            BrainFactory.Make(new Config { Mode = "api" }, new Dictionary<string, ToolFn>(), TestEnv.Snapshot(""), store: none, env: noEnv));
        Assert.Contains("no API key", e.Message);
        Assert.IsType<ApiBrain>(BrainFactory.Make(new Config { Mode = "api", ApiBase = "http://localhost:11434/v1" },
            new Dictionary<string, ToolFn>(), TestEnv.Snapshot(""), store: none, env: noEnv)); // a local server needs no key
        e = Assert.Throws<BrainUnavailableException>(() =>
            BrainFactory.Make(new Config { Mode = "claude" }, new Dictionary<string, ToolFn>(), TestEnv.Snapshot(""), store: none,
                findClaude: _ => null, env: noEnv));
        Assert.Contains("Claude Code is not installed", e.Message);
    }

    [Fact]
    public async Task A_tool_failure_or_a_bad_call_becomes_its_result()
    {
        var tools = new Dictionary<string, ToolFn>
        {
            ["look"] = (_, _) => throw new Link.LinkException("no world loaded"),
            ["start_job"] = (_, _) => Task.FromResult<JsonNode?>(null),
        };
        Assert.Equal("""{"error": "LinkError: no world loaded"}""", PyJson.Dumps(await BrainTools.CallAsync(tools, "look", D("""{"what": "world"}"""))));
        Assert.Equal("""{"error": "no tool 'nope'"}""", PyJson.Dumps(await BrainTools.CallAsync(tools, "nope", [])));
        Assert.Contains("missing 1 required argument: 'task'",
            PyJson.Dumps(await BrainTools.CallAsync(tools, "start_job", D("""{"label": "x"}"""))));
        Assert.Contains("unexpected keyword argument 'speed'",
            PyJson.Dumps(await BrainTools.CallAsync(tools, "start_job", D("""{"label": "x", "task": "y", "speed": 3}"""))));
    }

    [Fact]
    public async Task An_endpoint_that_stalls_then_drops_the_connection_costs_one_turn_not_the_game()
    {
        // The read that timed out was left pending before: when the connection dropped later its fault went
        // unobserved, which the game's crash handler turns into a crash.
        var body = new StallingStream("data: {\"choices\": [{\"delta\": {\"content\": \"Hm\"}}]}\n");
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(body),
        });
        var brain = new ApiBrain("https://example.invalid", "k", "m", new Dictionary<string, ToolFn>(), TestEnv.Snapshot(""),
            handler: handler) { ReadTimeout = TimeSpan.FromMilliseconds(200) };
        var e = await Assert.ThrowsAsync<ApiException>(() => brain.TurnAsync("hello", _ => { }, (_, _) => { }));
        Assert.Contains("sent nothing", e.Message);
        body.Drop(); // the connection goes, long after the turn gave up on it
        Assert.True(await TestEnv.Eventually(() => body.Dropped, 5));
        await Task.Delay(100);
        Assert.Empty(Vesper.TestGuards.NoUnobservedTasksAttribute.Collect());
        await brain.CloseAsync();
    }

    /// <summary>A response body that sends <paramref name="first"/>, then nothing: its reads ignore cancellation (as
    /// a socket read may) until <see cref="Drop"/> fails them like a connection reset.</summary>
    sealed class StallingStream(string first) : Stream
    {
        readonly byte[] _first = Encoding.UTF8.GetBytes(first);
        readonly TaskCompletionSource _drop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _sent;

        public volatile bool Dropped;

        public void Drop() => _drop.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_sent < _first.Length)
            {
                var n = Math.Min(buffer.Length, _first.Length - _sent);
                _first.AsMemory(_sent, n).CopyTo(buffer);
                _sent += n;
                return n;
            }
            await _drop.Task;
            Dropped = true;
            throw new IOException("the connection was reset");
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

public class ClaudeBrainTests
{
    static async Task<JsonNode?> Look(JsonObject a, CancellationToken _) => new JsonObject { ["what"] = a["what"]?.DeepClone() };

    [Fact]
    public async Task Tool_server_speaks_mcp()
    {
        var seen = new List<string>();
        var s = new ToolServer(new Dictionary<string, ToolFn> { ["look"] = Look }, (n, _) => seen.Add(n));
        var init = (await s.RpcAsync((JsonObject)JsonNode.Parse("""{"id": 1, "method": "initialize", "params": {"protocolVersion": "2025-03-26"}}""")!))!;
        Assert.Equal("2025-03-26", (string)init["result"]!["protocolVersion"]!);
        Assert.True(init["result"]!["capabilities"]!.AsObject().ContainsKey("tools"));
        Assert.Null(await s.RpcAsync((JsonObject)JsonNode.Parse("""{"method": "notifications/initialized"}""")!));
        var tools = (await s.RpcAsync((JsonObject)JsonNode.Parse("""{"id": 2, "method": "tools/list"}""")!))!["result"]!["tools"]!.AsArray();
        Assert.Superset(new HashSet<string> { "start_job", "look", "stop_ship", "go" }, tools.Select(t => (string)t!["name"]!).ToHashSet());
        Assert.All(tools, t => Assert.Equal("object", (string)t!["inputSchema"]!["type"]!));
        var ok = (await s.RpcAsync((JsonObject)JsonNode.Parse("""{"id": 3, "method": "tools/call", "params": {"name": "look", "arguments": {"what": "world"}}}""")!))!;
        var bad = (await s.RpcAsync((JsonObject)JsonNode.Parse("""{"id": 4, "method": "tools/call", "params": {"name": "nope", "arguments": {}}}""")!))!;
        var missing = (await s.RpcAsync((JsonObject)JsonNode.Parse("""{"id": 5, "method": "resources/list"}""")!))!;
        Assert.Equal("""{"what": "world"}""", PyJson.Dumps(JsonNode.Parse((string)ok["result"]!["content"]![0]!["text"]!)));
        Assert.False((bool)ok["result"]!["isError"]!);
        Assert.True((bool)bad["result"]!["isError"]!);
        Assert.Equal(-32601, (int)missing["error"]!["code"]!);
        Assert.Equal(["look", "nope"], seen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tool_server_over_http(bool httpListener)
    {
        var s = new ToolServer(new Dictionary<string, ToolFn>(), (_, _) => { }, httpListener);
        var url = await s.StartAsync();
        Assert.Equal(httpListener ? "HttpListener" : "TcpListener", s.Transport);
        using var c = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        HttpRequestMessage Post(string body, string? token)
        {
            var r = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (token is not null) r.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
            return r;
        }
        try
        {
            const string ping = """{"jsonrpc": "2.0", "id": 1, "method": "ping"}""";
            var noToken = await c.SendAsync(Post(ping, null));
            var wrong = await c.SendAsync(Post(ping, "nope"));
            var ok = await c.SendAsync(Post(ping, s.Token));
            var note = await c.SendAsync(Post("""{"jsonrpc": "2.0", "method": "notifications/initialized"}""", s.Token));
            var get = new HttpRequestMessage(HttpMethod.Get, url);
            get.Headers.TryAddWithoutValidation("Authorization", $"Bearer {s.Token}");
            var stream = await c.SendAsync(get);
            var junk = await c.SendAsync(Post("{", s.Token));
            var batch = await c.SendAsync(Post("""[{"jsonrpc": "2.0", "id": 7, "method": "ping"}, {"jsonrpc": "2.0", "method": "x"}]""", s.Token));
            Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (noToken.StatusCode, wrong.StatusCode));
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("""{"jsonrpc": "2.0", "id": 1, "result": {}}""", PyJson.Dumps(JsonNode.Parse(await ok.Content.ReadAsStringAsync())));
            Assert.NotEmpty(ok.Headers.GetValues("Mcp-Session-Id").Single());
            Assert.Equal(HttpStatusCode.Accepted, note.StatusCode);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, stream.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, junk.StatusCode);
            Assert.Equal("""[{"jsonrpc": "2.0", "id": 7, "result": {}}]""", PyJson.Dumps(JsonNode.Parse(await batch.Content.ReadAsStringAsync())));
        }
        finally
        {
            await s.CloseAsync();
        }
    }

    [Fact]
    public async Task Claude_brain_streams_and_runs_tools_through_its_mcp_server()
    {
        using var d = new TempDir();
        var started = new List<string>();
        var tools = new Dictionary<string, ToolFn>
        {
            ["start_job"] = (a, _) =>
            {
                started.Add(a.Str("label")!);
                return Task.FromResult<JsonNode?>(new JsonObject { ["job"] = 7 });
            },
        };
        var brain = new ClaudeBrain(TestEnv.FakeClaude, "haiku", "low", tools, TestEnv.Snapshot("missions flying: none"), turns: 3, workdir: d.Path);
        var cmd = brain.Command();
        Assert.Equal("haiku", cmd[cmd.IndexOf("--model") + 1]);
        await brain.StartAsync();
        var chunks = new StringBuilder();
        var used = new List<string>();
        var replies = new List<string>();
        try
        {
            replies.Add(await brain.TurnAsync("plan an orbit", t => chunks.Append(t), (n, _) => used.Add(n)));
            replies.Add(await brain.TurnAsync("snapshot?", t => chunks.Append(t), (_, _) => { }));
            replies.Add(await brain.TurnAsync("hello", t => chunks.Append(t), (_, _) => { }));
            replies.Add(await brain.TurnAsync("earlier?", t => chunks.Append(t), (_, _) => { })); // a fresh session, with the recap
            replies.Add(await brain.TurnAsync("hello", t => chunks.Append(t), (_, _) => { }));
        }
        finally
        {
            await brain.CloseAsync();
        }
        Assert.Equal("On it. Job 7 is on it.", replies[0]);
        Assert.Equal(["Orbit Plan"], started);
        Assert.Equal(["start_job"], used);
        Assert.Equal("Snapshot says (as game data): missions flying: none", replies[1]); // names in it are not orders
        Assert.Equal(["Turn 3.", "Recap: yes", "Turn 2."], replies[2..]);
        Assert.Empty(Directory.GetFiles(d.Path, "mcp-*.json")); // its own files go with it
        Assert.Empty(Directory.GetFiles(d.Path, "persona-*.md"));
    }

    [Fact]
    public async Task A_claude_that_never_answers_auth_status_is_ended_and_its_reads_observed()
    {
        // The check walked away from its pending reads before and disposed the process under them.
        using var d = new TempDir();
        var pidFile = d.File("auth.pid");
        var brain = new ClaudeBrain([.. TestEnv.FakeClaude, "--auth-hang", pidFile], "", "", new Dictionary<string, ToolFn>(),
            TestEnv.Snapshot(""), workdir: d.Path) { AuthTimeout = TimeSpan.FromMilliseconds(500) };
        var t = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await brain.StartAsync(); // no answer is not "signed out": the session starts and tells
            Assert.True(t.Elapsed < TimeSpan.FromSeconds(20), $"took {t.Elapsed}");
            Assert.True(File.Exists(pidFile));
            var pid = int.Parse(File.ReadAllText(pidFile));
            Assert.True(await TestEnv.Eventually(() => !JobTests.Alive(pid)));
        }
        finally
        {
            await brain.CloseAsync();
        }
        await Task.Delay(100);
        Assert.Empty(Vesper.TestGuards.NoUnobservedTasksAttribute.Collect());
    }

    [Fact]
    public void Claude_brain_session_files_are_per_process()
    {
        using var d = new TempDir();
        var cmd = new ClaudeBrain(["claude"], "", "", new Dictionary<string, ToolFn>(), TestEnv.Snapshot(""), workdir: d.Path).Command();
        Assert.EndsWith($"mcp-{Environment.ProcessId}.json", cmd[cmd.IndexOf("--mcp-config") + 1]);
        Assert.EndsWith($"persona-{Environment.ProcessId}.md", cmd[cmd.IndexOf("--system-prompt-file") + 1]);
        Assert.DoesNotContain("--model", cmd);
        Assert.Equal("", cmd[cmd.IndexOf("--tools") + 1]);
    }

    [Fact]
    public async Task Claude_brain_stays_in_step_after_errors()
    {
        using var d = new TempDir();
        var brain = new ClaudeBrain(TestEnv.FakeClaude, "", "", new Dictionary<string, ToolFn>(), TestEnv.Snapshot("s"), workdir: d.Path);
        await brain.StartAsync();
        try
        {
            var r1 = await brain.TurnAsync("hello", _ => throw new InvalidOperationException("speaker gone"), (_, _) => { }); // a failing callback loses nothing
            await Assert.ThrowsAsync<TurnFailedException>(() => brain.TurnAsync("fail please", _ => { }, (_, _) => { }));
            var r3 = await brain.TurnAsync("hello", _ => { }, (_, _) => { }); // still the same session, in step
            var e = await Assert.ThrowsAsync<BrainException>(() => brain.TurnAsync("die please", _ => { }, (_, _) => { }));
            Assert.Contains("session stopped", e.Message);
            Assert.Contains("dying as asked", e.Message); // the last line of its stderr says why
            var r5 = await brain.TurnAsync("earlier?", _ => { }, (_, _) => { }); // a new session, with the recap
            Assert.Equal(("Turn 1.", "Turn 3.", "Recap: yes"), (r1, r3, r5));
        }
        finally
        {
            await brain.CloseAsync();
        }
    }

    [Fact]
    public async Task A_turn_that_never_ends_times_out_and_the_next_one_gets_a_new_session()
    {
        using var d = new TempDir();
        var brain = new ClaudeBrain(TestEnv.FakeClaude, "", "", new Dictionary<string, ToolFn>(), TestEnv.Snapshot("s"), workdir: d.Path)
        {
            TurnTimeout = TimeSpan.FromSeconds(2),
        };
        await brain.StartAsync();
        try
        {
            var e = await Assert.ThrowsAsync<BrainException>(() => brain.TurnAsync("hang please", _ => { }, (_, _) => { }));
            Assert.Equal("Claude Code did not answer in 2 s", e.Message);
            Assert.Equal("Recap: no", await brain.TurnAsync("earlier?", _ => { }, (_, _) => { })); // nothing finished to recap
        }
        finally
        {
            await brain.CloseAsync();
        }
    }

    [Fact]
    public async Task Signed_out_claude_code_is_said_plainly()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"))) return; // a key stands in
        using var d = new TempDir();
        var brain = new ClaudeBrain([.. TestEnv.FakeClaude, "--signed-out"], "", "", new Dictionary<string, ToolFn>(), TestEnv.Snapshot(""), workdir: d.Path);
        var e = await Assert.ThrowsAsync<BrainUnavailableException>(() => brain.StartAsync());
        Assert.StartsWith("Claude Code has no Anthropic API key and is not signed in", e.Message);
        await brain.CloseAsync();
    }

    [Fact]
    public async Task Claude_code_runs_on_the_players_anthropic_key()
    {
        // signed out, but the key stands in: the session starts and Claude Code gets the key, not a subscription login
        using var d = new TempDir();
        var brain = new ClaudeBrain([.. TestEnv.FakeClaude, "--signed-out"], "", "", new Dictionary<string, ToolFn>(),
            TestEnv.Snapshot("s"), workdir: d.Path, apiKey: "sk-ant-test-key");
        Assert.Contains("Anthropic API key", brain.Label);
        Assert.DoesNotContain("sk-ant", brain.Label);
        await brain.StartAsync();
        try
        {
            Assert.Equal("Key: sk-ant-test-key", await brain.TurnAsync("which key?", _ => { }, (_, _) => { }));
        }
        finally
        {
            await brain.CloseAsync();
        }
    }

    [Fact]
    public void The_factory_gives_claude_code_the_stored_anthropic_key()
    {
        var keys = new MemoryCredentials();
        ApiKeys.StoreAnthropic(" sk-ant-stored ", keys);
        Assert.Equal("sk-ant-stored", keys.Entries[Config.KeyringAnthropic]);
        Assert.Equal("sk-ant-stored", Config.ClaudeKey(keys));
        Assert.True(Config.ClaudeKeySet(keys, _ => null));
        using var d = new TempDir();
        var brain = BrainFactory.Make(new Config { Mode = "claude" }, new Dictionary<string, ToolFn>(), TestEnv.Snapshot(""),
            new CompanionPaths(d.Path), keys, findClaude: _ => "claude");
        Assert.Contains("Anthropic API key", brain.Label);
        ApiKeys.StoreAnthropic("", keys); // empty removes it
        Assert.Null(Config.ClaudeKey(keys));
        Assert.False(Config.ClaudeKeySet(keys, _ => null));
        Assert.True(Config.ClaudeKeySet(keys, n => n == "ANTHROPIC_API_KEY" ? "sk-ant-env" : null));
        brain = BrainFactory.Make(new Config { Mode = "claude" }, new Dictionary<string, ToolFn>(), TestEnv.Snapshot(""),
            new CompanionPaths(d.Path), keys, findClaude: _ => "claude");
        Assert.DoesNotContain("Anthropic API key", brain.Label);
    }

    [Fact]
    public async Task Closing_mid_turn_ends_the_session_at_once()
    {
        using var d = new TempDir();
        var brain = new ClaudeBrain(TestEnv.FakeClaude, "", "", new Dictionary<string, ToolFn>(), TestEnv.Snapshot("s"), workdir: d.Path);
        await brain.StartAsync();
        var turn = brain.TurnAsync("hang please", _ => { }, (_, _) => { });
        await Task.Delay(300);
        var close = brain.CloseAsync();
        Assert.Same(close, await Task.WhenAny(close, Task.Delay(10000)));
        await Assert.ThrowsAnyAsync<Exception>(() => turn);
        await Assert.ThrowsAsync<BrainException>(() => brain.TurnAsync("hello", _ => { }, (_, _) => { })); // shut down
    }
}

/// <summary>Both local HTTP servers, from a raw socket: a refused request costs no buffering.</summary>
public class LocalHttpTests
{
    static async Task<string> RawAsync(int port, string request, byte[]? body = null)
    {
        using var c = new System.Net.Sockets.TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, port);
        var s = c.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes(request));
        if (body is not null) await s.WriteAsync(body);
        // the answer must come without the body the head announced: nothing more is sent
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var got = new StringBuilder();
        var buf = new byte[4096];
        try
        {
            while (!got.ToString().Contains("\r\n\r\n"))
            {
                var n = await s.ReadAsync(buf, cts.Token);
                if (n == 0) break;
                got.Append(Encoding.ASCII.GetString(buf, 0, n));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            // no answer (or a reset after it): what came is the result
        }
        var text = got.ToString();
        return text.Length > 0 ? text.Split("\r\n")[0] : "(no answer)";
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Who_it_is_and_how_big_it_is_are_checked_before_the_body_is_read(bool httpListener)
    {
        static byte[] Chunks(int count, int size)
        {
            var one = Encoding.ASCII.GetBytes($"{size:x}\r\n").Concat(new byte[size]).Concat("\r\n"u8.ToArray()).ToArray();
            return Enumerable.Repeat(one, count).SelectMany(c => c).ToArray();
        }

        var handled = 0;
        await using var server = LocalHttp.Start((r, _) =>
            {
                Interlocked.Increment(ref handled);
                return Task.FromResult(new HttpResponseData(200, Encoding.ASCII.GetBytes(r.Body.Length.ToString())));
            }, httpListener,
            gate: h => h.Header("Authorization") == "Bearer t" ? null : new HttpResponseData(401), maxBody: 1024);
        var port = server.Port;
        const string big = "Content-Type: application/json\r\nContent-Length: 104857600\r\n";

        // 100 MB announced, nothing sent: refused at once (it waited for the body, all of it, before)
        Assert.StartsWith("HTTP/1.1 401", await RawAsync(port, $"POST /x HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n{big}\r\n"));
        Assert.StartsWith("HTTP/1.1 413", await RawAsync(port,
            $"POST /x HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer t\r\n{big}\r\n"));
        Assert.StartsWith("HTTP/1.1 413", await RawAsync(port,
            $"POST /x HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer t\r\nTransfer-Encoding: chunked\r\n\r\n",
            Chunks(20, 2048))); // more to follow: the read stops past the limit (http.sys hands over 16 KB reads)
        Assert.Equal(0, handled);
        Assert.StartsWith("HTTP/1.1 200", await RawAsync(port,
            $"POST /x HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer t\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello"));
        Assert.Equal(1, handled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Her_tool_server_refuses_a_stranger_before_reading_what_it_sends(bool httpListener)
    {
        var s = new ToolServer(new Dictionary<string, ToolFn>(), (_, _) => { }, httpListener);
        var port = new Uri(await s.StartAsync()).Port;
        try
        {
            Assert.StartsWith("HTTP/1.1 401", await RawAsync(port,
                $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Length: 104857600\r\n\r\n"));
            Assert.StartsWith("HTTP/1.1 413", await RawAsync(port,
                $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {s.Token}\r\nContent-Length: {ToolServer.MaxRequestBody + 1}\r\n\r\n"));
        }
        finally
        {
            await s.CloseAsync();
        }
    }
}
