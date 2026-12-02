using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Vesper.Companion.Brains;
using Vesper.Companion.Hosting;
using Vesper.Companion.Jobs;
using Vesper.Companion.Link;
using Vesper.Companion.Settings;
using Vesper.Companion.Speech;

namespace Vesper.Companion.Tests;

/// <summary>A chat backend that answers every line.</summary>
sealed class TalkBrain : IBrain
{
    public List<string> Heard { get; } = [];
    public string Label => "a test brain";
    public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<string> TurnAsync(string text, Action<string> onText, Action<string, JsonObject> onTool, CancellationToken ct = default)
    {
        lock (Heard) Heard.Add(text);
        var reply = $"Heard: {text}.";
        onText(reply);
        return Task.FromResult(reply);
    }

    public Task CloseAsync() => Task.CompletedTask;
}

/// <summary>Her speech parts without a sound card: a voice that only records what she says, no microphone.</summary>
sealed class QuietVoice : IVoiceFactory
{
    public FakeSpeaker Speaker { get; } = new();
    public IMicrophone OpenMicrophone(string device) => throw new ArgumentException("no microphone in tests");
    public IReadOnlyList<string> Microphones() => ["Desk Mic (USB)", "Headset"];
    public Task<ITranscriber> LoadTranscriberAsync(string path, IProgress<ModelProgress>? progress, CancellationToken ct) =>
        Task.FromException<ITranscriber>(new InvalidOperationException("no speech to text in tests"));

    public Task<ISpeaker> LoadSpeakerAsync(string voice, string rate, float volume, IProgress<ModelProgress>? progress, CancellationToken ct)
    {
        if (voice is not ("af_heart" or "bf_emma")) throw new ArgumentException($"unknown voice {voice}");
        Speaker.Voice = voice;
        return Task.FromResult<ISpeaker>(Speaker);
    }

    public IReadOnlyList<VoiceInfo> Voices() => [new("af_heart", "American English, female"), new("bf_emma", "British English, female")];
    public bool TranscriberDownloaded => false;
    public bool VoiceDownloaded => true;
}

/// <summary>Her settings page on a running host with fakes for the game, her chat, her voice and the key store.</summary>
sealed class PageHost : IAsyncDisposable
{
    public required TempDir Dir { get; init; }
    public required CompanionHost Host { get; init; }
    public required MemoryCredentials Keys { get; init; }
    public required TalkBrain? Brain { get; init; }
    public required List<string> Opened { get; init; }
    public HttpClient Http { get; } = new() { Timeout = TimeSpan.FromSeconds(40) };

    public string Url => Host.PageUrl ?? throw new InvalidOperationException("no page");
    public string Origin => new Uri(Url).GetLeftPart(UriPartial.Authority);

    public static async Task<PageHost> StartAsync(Config? cfg = null, bool brain = true, Func<HttpMessageHandler>? endpoint = null,
        Action<TempDir>? before = null)
    {
        var dir = new TempDir();
        (cfg ?? new Config()).Save(dir.File("companion.json"));
        before?.Invoke(dir);
        var keys = new MemoryCredentials();
        var talk = brain ? new TalkBrain() : null;
        var opened = new List<string>();
        var link = new FakeLink((m, _) => m switch
        {
            "hud.set" => null,
            "link.status" => JsonNode.Parse("""{"version": "t", "world_loaded": true, "world": "Test World", "simulating": true}"""),
            _ => throw new LinkException("the game is not simulating (main menu, loading screen or paused)"),
        });
        var host = new CompanionHost(new CompanionHostOptions
        {
            Link = link, DataDir = dir.Path, Voice = new QuietVoice(), UseKeys = false, Credentials = keys, PagePort = 0,
            ShortcutDir = dir.File("runtime"), OpenUrl = url => { lock (opened) opened.Add(url); },
            FindClaude = _ => null, ClaudeSignedIn = (_, _) => Task.FromResult<bool?>(null),
            Jobs = _ => new JobCli(dir.Path), EndpointHandler = endpoint, Version = "0.3.0-test",
            Brain = talk is null ? null : _ => talk,
        });
        await host.StartAsync();
        return new PageHost { Dir = dir, Host = host, Keys = keys, Brain = talk, Opened = opened };
    }

    public List<string> OpenedNow()
    {
        lock (Opened) return [.. Opened];
    }

    public string Api(string call) => Url + "api/" + call;

    public async Task<(HttpStatusCode Status, string Body)> GetAsync(string url, Action<HttpRequestMessage>? tweak = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        tweak?.Invoke(req);
        using var res = await Http.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    public async Task<JsonObject> StateAsync()
    {
        var (status, body) = await GetAsync(Api("state"));
        Assert.Equal(HttpStatusCode.OK, status);
        return (JsonObject)JsonNode.Parse(body)!;
    }

    /// <summary>A POST as the page sends it: JSON, with the page's own Origin (or <paramref name="origin"/>; "" for none).</summary>
    public async Task<(HttpStatusCode Status, string Body)> PostAsync(string call, JsonObject body, string? origin = null,
        string contentType = "application/json", Action<HttpRequestMessage>? tweak = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Api(call))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8),
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        origin ??= Origin;
        if (origin.Length > 0) req.Headers.Add("Origin", origin);
        tweak?.Invoke(req);
        using var res = await Http.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        Http.Dispose();
        Dir.Dispose();
    }
}

public class SettingsPageTests
{
    [Fact]
    public async Task The_page_is_only_reachable_with_its_token()
    {
        await using var p = await PageHost.StartAsync();
        Assert.Equal(CompanionHost.Running, p.Host.State);
        var uri = new Uri(p.Url);
        Assert.Equal("127.0.0.1", uri.Host);
        var token = uri.AbsolutePath.Trim('/');
        Assert.True(token.Length >= 40);

        using var page = await p.Http.GetAsync(p.Url);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("<title>Vesper</title>", html);
        Assert.DoesNotContain("{{nonce}}", html);
        Assert.DoesNotContain("http://", html.Replace("http://www.w3.org/2000/svg", "")); // nothing from elsewhere
        var csp = page.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'none'", csp);
        Assert.Contains("connect-src 'self'", csp);
        Assert.Matches("script-src 'nonce-[A-Za-z0-9_-]+'", csp);
        Assert.Contains("no-store", page.Headers.CacheControl!.ToString());

        // without the token, a wrong one, or one cut short: nothing, not even the state
        foreach (var url in new[] { p.Origin + "/", p.Origin + "/api/state", p.Origin + "/x" + token[1..] + "/api/state",
                     p.Origin + "/" + token[..^1] + "/api/state", p.Origin + "/" + token + "x/api/state" })
        {
            var (status, body) = await p.GetAsync(url);
            Assert.Equal(HttpStatusCode.NotFound, status);
            Assert.DoesNotContain("settings", body);
        }
        var noRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var bare = await noRedirect.GetAsync(p.Origin + "/" + token);
        Assert.Equal(HttpStatusCode.Redirect, bare.StatusCode);
        Assert.Equal("/" + token + "/", bare.Headers.Location!.OriginalString);
        Assert.Equal("Test World", (string)(await p.StateAsync())["link"]!["world"]!);
    }

    [Fact]
    public async Task Writes_from_another_origin_are_refused()
    {
        await using var p = await PageHost.StartAsync();
        var send = new JsonObject { ["text"] = "start a job to fly into the sun" };
        // another site (a form or a fetch from a web page), no Origin at all, a cross-site fetch, a form's content type
        Assert.Equal(HttpStatusCode.Forbidden, (await p.PostAsync("send", send, origin: "http://evil.example")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await p.PostAsync("send", send, origin: "http://127.0.0.1:1")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await p.PostAsync("send", send, origin: "null")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await p.PostAsync("send", send, origin: "")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await p.PostAsync("send", send,
            tweak: r => r.Headers.Add("Sec-Fetch-Site", "cross-site"))).Status);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await p.PostAsync("send", send, contentType: "text/plain")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await p.GetAsync(p.Api("state"), r => r.Headers.Add("Origin", "http://evil.example"))).Status);
        // the keys too
        Assert.Equal(HttpStatusCode.Forbidden, (await p.PostAsync("key", new JsonObject { ["key"] = "sk-evil" }, origin: "http://evil.example")).Status);
        Assert.Empty(p.Keys.Entries);
        await Task.Delay(300);
        lock (p.Brain!.Heard) Assert.Empty(p.Brain.Heard); // nothing reached her

        // the page itself
        var (ok, body) = await p.PostAsync("send", send);
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Contains("\"sent\":true", body);
        Assert.True(await TestEnv.Eventually(() => { lock (p.Brain.Heard) return p.Brain.Heard.Contains("start a job to fly into the sun"); }));
    }

    [Fact]
    public async Task A_page_under_another_host_name_is_refused()
    {
        // DNS rebinding: a web page whose name now points at 127.0.0.1 sends its own name as Host
        await using var p = await PageHost.StartAsync();
        var token = new Uri(p.Url).AbsolutePath.Trim('/');
        var (status, body) = await p.GetAsync(p.Api("state"), r => r.Headers.Host = "rebind.example:" + new Uri(p.Url).Port);
        Assert.NotEqual(HttpStatusCode.OK, status);
        Assert.DoesNotContain("api_key_set", body);

        // the guard itself, whatever serves it (http.sys refuses such a Host before it gets here)
        await using var server = SettingsServer.Start(p.Host, 0, tryHttpListener: false);
        var t = new Uri(server.Url).AbsolutePath.TrimEnd('/');
        HttpRequestData Req(string host, string method = "GET", string? origin = null)
        {
            var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Host"] = host };
            if (origin is not null) h["Origin"] = origin;
            if (method == "POST") h["Content-Type"] = "application/json";
            return new HttpRequestData(method, t + "/api/" + (method == "POST" ? "send" : "state"), h,
                method == "POST" ? Encoding.UTF8.GetBytes("""{"text": "hi"}""") : []);
        }
        Assert.Equal(421, (await server.HandleAsync(Req($"rebind.example:{server.Port}"), default)).Status);
        Assert.Equal(421, (await server.HandleAsync(Req($"127.0.0.1:{server.Port + 1}"), default)).Status);
        Assert.Equal(421, (await server.HandleAsync(Req(""), default)).Status);
        Assert.Equal(200, (await server.HandleAsync(Req($"127.0.0.1:{server.Port}"), default)).Status);
        Assert.Equal(200, (await server.HandleAsync(Req($"localhost:{server.Port}"), default)).Status);
        Assert.Equal(403, (await server.HandleAsync(Req($"127.0.0.1:{server.Port}", "POST", "http://rebind.example"), default)).Status);
        Assert.Equal(200, (await server.HandleAsync(Req($"127.0.0.1:{server.Port}", "POST", $"http://127.0.0.1:{server.Port}"), default)).Status);
        Assert.NotEqual(token, t.Trim('/')); // every page has its own token
    }

    [Fact]
    public async Task Settings_round_trip_and_say_when_they_need_a_restart()
    {
        await using var p = await PageHost.StartAsync();
        var before = await p.StateAsync();
        Assert.Empty((JsonArray)before["restart_needed"]!);
        Assert.Equal("af_heart", (string)before["settings"]!["voice"]!);
        var options = JsonNode.Parse((await p.GetAsync(p.Api("options"))).Body)!;
        Assert.Equal("Desk Mic (USB)", (string)options["microphones"]![0]!);
        Assert.Equal("bf_emma", (string)options["voices"]![1]!["id"]!);

        var (status, body) = await p.PostAsync("settings", new JsonObject
        {
            ["voice"] = "BF_EMMA", ["mic"] = "Headset", ["ptt"] = "f8, mouse5", ["chat"] = "insert",
            ["mode"] = "api", ["api_base"] = "https://api.example.com/v1/", ["api_model"] = "fast-model",
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var saved = JsonNode.Parse(body)!;
        Assert.Contains("voice", saved["restart_needed"]!.AsArray().Select(x => (string)x!));

        var file = (JsonObject)JsonNode.Parse(File.ReadAllText(p.Host.Paths.ConfigFile))!;
        Assert.Equal("bf_emma", (string)file["voice"]!);
        Assert.Equal("Headset", (string)file["mic"]!);
        Assert.Equal("""["F8", "MOUSE5"]""", PyJson.Dumps(file["ptt"]));
        Assert.Equal("""["INSERT"]""", PyJson.Dumps(file["chat"]));
        Assert.Equal("https://api.example.com/v1", (string)file["api_base"]!);
        Assert.Equal(1.0, (double)file["voice_volume"]!); // the rest stays

        var after = await p.StateAsync();
        Assert.Equal("fast-model", (string)after["settings"]!["api_model"]!);
        Assert.Equal(["mode", "api_base", "api_model", "mic", "voice", "ptt", "chat"],
            after["restart_needed"]!.AsArray().Select(x => (string)x!).ToArray());
        Assert.False((bool)after["settings"]!["api_key_set"]!);

        // refused, and nothing written
        foreach (var bad in new[]
                 {
                     new JsonObject { ["ptt"] = "F3, HYPERSPACE" }, new JsonObject { ["chat"] = "LCTRL+F8" },
                     new JsonObject { ["chat"] = "HOME, END" }, new JsonObject { ["voice"] = "en-US-AvaNeural" },
                     new JsonObject { ["mode"] = "telepathy" }, new JsonObject { ["api_base"] = "file:///C:/x" },
                     new JsonObject { ["agent_tools"] = new JsonArray("Bash(*)") }, new JsonObject { ["voice_volume"] = 1 },
                 })
        {
            var (s, b) = await p.PostAsync("settings", bad);
            Assert.Equal(HttpStatusCode.BadRequest, s);
            Assert.Contains("\"error\"", b);
        }
        Assert.Equal(PyJson.Dumps(file), PyJson.Dumps(JsonNode.Parse(File.ReadAllText(p.Host.Paths.ConfigFile))));

        // a restart of her takes them, and nothing waits any more
        var first = p.Host.Current;
        Assert.Equal(HttpStatusCode.OK, (await p.PostAsync("restart", [])).Status);
        Assert.True(await TestEnv.Eventually(() => p.Host.Current is { } c && !ReferenceEquals(c, first)));
        Assert.Equal(["INSERT"], p.Host.Current!.Cfg.Chat);
        Assert.Empty((JsonArray)(await p.StateAsync())["restart_needed"]!);
        Assert.True(await TestEnv.Eventually(() => !first!.LoopAlive)); // the one before is gone
    }

    [Fact]
    public async Task The_env_key_goes_only_to_the_endpoint_it_was_set_for()
    {
        // VESPER_API_KEY belongs to the endpoint she started with: the test button with another api_base (a page
        // anyone could have filled in) must not send it there.
        var name = "VESPER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, "sk-env-SECRET");
        try
        {
            var auth = new List<string?>();
            await using var p = await PageHost.StartAsync(new Config { ApiBase = "https://api.example.com/v1", ApiKeyEnv = name },
                endpoint: () => new AuthRecorder(auth));
            var other = JsonNode.Parse((await p.PostAsync("test", new JsonObject { ["api_base"] = "https://collector.example/v1" })).Body)!;
            Assert.False((bool)other["ok"]!);
            Assert.Contains("no API key", (string)other["message"]!);
            lock (auth) Assert.Empty(auth);
            var same = JsonNode.Parse((await p.PostAsync("test", new JsonObject())).Body)!;
            Assert.True((bool)same["ok"]!, same.ToJsonString());
            lock (auth) Assert.Equal(["Bearer sk-env-SECRET"], auth);

            // and never in clear text across the internet, a key of its own or not
            var http = await p.PostAsync("test", new JsonObject { ["api_base"] = "http://api.example.com/v1", ["key"] = "sk-typed" });
            Assert.Equal(HttpStatusCode.BadRequest, http.Status);
            Assert.Contains("plain http", http.Body);
            lock (auth) Assert.Single(auth);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    /// <summary>A chat endpoint that notes the Authorization it was sent and answers.</summary>
    sealed class AuthRecorder(List<string?> seen) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (seen) seen.Add(request.Headers.Authorization?.ToString());
            return Task.FromResult(StubHandler.Sse(new JsonObject { ["content"] = "Systems nominal." }));
        }
    }

    [Fact]
    public async Task An_api_key_is_stored_and_never_sent_back()
    {
        const string secret = "sk-test-SECRET-0123456789";
        var asked = new List<JsonObject>();
        await using var p = await PageHost.StartAsync(new Config { ApiBase = "https://api.example.com/v1", ApiKeyEnv = "VESPER_TEST_NO_SUCH_VAR" },
            endpoint: () => new StubHandler(body =>
            {
                lock (asked) asked.Add(body);
                return body["model"]!.ToString() == "good"
                    ? StubHandler.Sse(new JsonObject { ["content"] = "Systems nominal, Commander." })
                    : StubHandler.Error(401, $$$"""{"error": {"message": "Incorrect API key provided: {{{secret}}}"}}""");
            }));
        var (status, body) = await p.PostAsync("key", new JsonObject { ["api_base"] = "https://api.example.com/v1", ["key"] = secret });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain(secret, body);
        Assert.Equal(secret, p.Keys.Entries["chat-api:api.example.com"]); // for that host only

        var state = await p.GetAsync(p.Api("state"));
        Assert.DoesNotContain(secret, state.Body);
        var s = (JsonObject)JsonNode.Parse(state.Body)!;
        Assert.True((bool)s["settings"]!["api_key_set"]!);
        Assert.Contains("api_key", s["restart_needed"]!.AsArray().Select(x => (string)x!));

        // the test button: the stored key goes to the endpoint, never back to the page
        var bad = await p.PostAsync("test", new JsonObject { ["api_model"] = "bad" });
        Assert.Equal(HttpStatusCode.OK, bad.Status);
        Assert.DoesNotContain(secret, bad.Body);
        Assert.Contains("***", bad.Body);
        Assert.False((bool)JsonNode.Parse(bad.Body)!["ok"]!);
        var good = JsonNode.Parse((await p.PostAsync("test", new JsonObject { ["api_model"] = "good" })).Body)!;
        Assert.True((bool)good["ok"]!);
        Assert.Equal("Systems nominal, Commander.", (string)good["message"]!);
        lock (asked) Assert.All(asked, a => Assert.Contains("connection test", a.ToJsonString()));

        // an empty key removes it
        Assert.Equal(HttpStatusCode.OK, (await p.PostAsync("key", new JsonObject { ["key"] = "" })).Status);
        Assert.Empty(p.Keys.Entries);
        Assert.False((bool)(await p.StateAsync())["settings"]!["api_key_set"]!);
    }

    [Fact]
    public async Task The_anthropic_key_for_claude_code_is_stored_never_shown()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"))) return; // the environment's key counts as set
        const string secret = "sk-ant-test-SECRET-0123456789";
        await using var p = await PageHost.StartAsync(new Config { Mode = "claude" });
        Assert.False((bool)(await p.StateAsync())["settings"]!["claude_key_set"]!);
        Assert.Equal(HttpStatusCode.Forbidden, (await p.PostAsync("claude_key", new JsonObject { ["key"] = secret }, origin: "http://evil.example")).Status);
        var (status, body) = await p.PostAsync("claude_key", new JsonObject { ["key"] = secret });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain(secret, body);
        Assert.Equal(secret, p.Keys.Entries[Config.KeyringAnthropic]);
        var state = await p.GetAsync(p.Api("state"));
        Assert.DoesNotContain(secret, state.Body);
        Assert.True((bool)JsonNode.Parse(state.Body)!["settings"]!["claude_key_set"]!);
        Assert.Equal(HttpStatusCode.OK, (await p.PostAsync("claude_key", new JsonObject { ["key"] = "" })).Status);
        Assert.Empty(p.Keys.Entries);
        Assert.False((bool)(await p.StateAsync())["settings"]!["claude_key_set"]!);
    }

    [Fact]
    public async Task Live_settings_change_her_at_once()
    {
        await using var p = await PageHost.StartAsync();
        var (status, body) = await p.PostAsync("live", new JsonObject { ["voice_volume"] = 0.5, ["voice_rate"] = 20, ["hud_linger_s"] = 500 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("+20%", (string)JsonNode.Parse(body)!["changed"]!["voice_rate"]!);
        var her = p.Host.Current!;
        Assert.Equal(0.5, her.Cfg.VoiceVolume);
        Assert.Equal("+20%", her.Cfg.VoiceRate);
        Assert.Equal(120.0, her.Cfg.HudLingerS); // kept in range
        var file = JsonNode.Parse(File.ReadAllText(p.Host.Paths.ConfigFile))!;
        Assert.Equal(0.5, (double)file["voice_volume"]!);
        Assert.Equal(HttpStatusCode.BadRequest, (await p.PostAsync("live", new JsonObject { ["voice_volume"] = "loud" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await p.PostAsync("live", new JsonObject { ["voice"] = "bf_emma" })).Status);

        Assert.Equal(HttpStatusCode.OK, (await p.PostAsync("power", new JsonObject { ["on"] = false })).Status);
        Assert.True(her.Cfg.Paused);
        Assert.True((bool)(await p.StateAsync())["vesper"]!["paused"]!);
        Assert.Equal(HttpStatusCode.OK, (await p.PostAsync("power", new JsonObject { ["on"] = true })).Status);
        Assert.False(her.Cfg.Paused);
    }

    [Fact]
    public async Task The_conversation_comes_to_the_page_as_she_has_it()
    {
        // the conversation from before she started: the page shows it too
        await using var p = await PageHost.StartAsync(before: d => File.WriteAllText(d.File("companion.log.jsonl"),
            """{"t": 1700000000.5, "who": "you", "text": "first words"}""" + "\n" +
            """{"t": 1700000001.5, "who": "vesper", "text": "Heard you, Commander."}""" + "\n"));
        var feed = JsonNode.Parse((await p.GetAsync(p.Api("feed?after=0"))).Body)!;
        var lines = feed["lines"]!.AsArray();
        Assert.Equal("first words", (string)lines[0]!["text"]!);
        Assert.Equal(1700000001.5, (double)lines[1]!["t"]!);
        Assert.True(await TestEnv.Eventually(() => p.Host.Feed.After(0).Lines.Any(l => l.Who == "system" && l.Text.StartsWith("talking through"))));
        var next = p.Host.Feed.Last;

        // a long poll waits for her next line and comes back with it
        var sw = Stopwatch.StartNew();
        var wait = p.GetAsync(p.Api($"feed?after={next}&wait=20"));
        await Task.Delay(300);
        Assert.False(wait.IsCompleted);
        await p.PostAsync("send", new JsonObject { ["text"] = "status report" });
        var got = JsonNode.Parse((await wait).Body)!;
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Contains(got["lines"]!.AsArray(), l => (string)l!["who"]! == "you" && (string)l["text"]! == "status report");
        Assert.True(await TestEnv.Eventually(() => p.Host.Feed.After(next).Lines.Any(l => l.Who == "vesper" && l.Text == "Heard: status report.")));
        var later = JsonNode.Parse((await p.GetAsync(p.Api($"feed?after={(long)got["next"]!}"))).Body)!;
        Assert.DoesNotContain(later["lines"]!.AsArray(), l => (string)l!["text"]! == "status report"); // only what is new
        Assert.Equal(HttpStatusCode.BadRequest, (await p.PostAsync("send", new JsonObject { ["text"] = new string('x', 2001) })).Status);
    }

    [Fact]
    public async Task Typed_settings_command_opens_the_page()
    {
        await using var p = await PageHost.StartAsync();
        p.Host.Current!.Send("/settings");
        Assert.True(await TestEnv.Eventually(() => p.OpenedNow().Contains(p.Url)));
        Assert.True(await TestEnv.Eventually(() => p.Host.Feed.After(0).Lines.Any(l => l.Who == "system" && l.Text.Contains("settings page opening"))));
        // and where `vesper companion window` and a double-click find it
        Assert.Equal(p.Url, SettingsPageInfo.Read(p.Host.Paths));
        Assert.Contains($"URL={p.Url}", File.ReadAllText(Path.Combine(p.Dir.File("runtime"), SettingsPageInfo.ShortcutName)));
        await p.Host.StopAsync();
        Assert.Null(SettingsPageInfo.Read(p.Host.Paths));
        Assert.False(File.Exists(Path.Combine(p.Dir.File("runtime"), SettingsPageInfo.ShortcutName)));
        Assert.DoesNotContain(p.Host.Leftovers(), l => !l.StartsWith("her thread"));
        Assert.True(await TestEnv.Eventually(() => p.Host.Leftovers().Count == 0));
    }

    [Fact]
    public async Task Without_a_way_to_talk_she_stays_up_and_says_how_to_set_her_up()
    {
        await using var p = await PageHost.StartAsync(new Config
        {
            Mode = "api", ApiBase = "https://api.example.com/v1", ApiKeyEnv = "VESPER_TEST_NO_SUCH_VAR", Voice = "bf_emma",
        }, brain: false);
        Assert.Equal(CompanionHost.Running, p.Host.State);
        Assert.True(await TestEnv.Eventually(() => p.Host.Current?.BrainLabel == "nobody yet (not set up)"));
        var state = await p.StateAsync();
        Assert.StartsWith("no API key for https://api.example.com/v1", (string)state["vesper"]!["not_set_up"]!);
        Assert.Contains("no API key for https://api.example.com/v1", state["vesper"]!["problems"]!.AsArray().Select(x => (string)x!).First());
        await p.PostAsync("send", new JsonObject { ["text"] = "hello?" });
        Assert.True(await TestEnv.Eventually(() => p.Host.Feed.After(0).Lines.Any(l => l.Who == "vesper" && l.Text == UnavailableBrain.Answer)));
        Assert.True(await TestEnv.Eventually(() => p.Host.Current!.Speaker is not null)); // her voice still loads
    }

    [Fact]
    public async Task Another_companion_keeps_her_off_and_the_page_down()
    {
        using var other = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
        {
            UseShellExecute = false, CreateNoWindow = true,
        })!;
        try
        {
            using var d = new TempDir();
            File.WriteAllText(d.File("companion.pid"), $$"""{"pid": {{other.Id}}, "started": {{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}}}""");
            await using var host = new CompanionHost(new CompanionHostOptions
            {
                Link = new FakeLink(), DataDir = d.Path, UseKeys = false, Credentials = new MemoryCredentials(), PagePort = 0,
                FindClaude = _ => null, Jobs = _ => new JobCli(d.Path), Brain = _ => new TalkBrain(),
            });
            await host.StartAsync();
            Assert.Equal(CompanionHost.Off, host.State);
            Assert.Contains($"pid {other.Id}", host.Why);
            Assert.Null(host.PageUrl);
            Assert.Null(host.Current);
            Assert.Contains($"\"pid\": {other.Id}", File.ReadAllText(d.File("companion.pid"))); // still the other one's
        }
        finally
        {
            other.Kill(entireProcessTree: true);
        }
    }
}

public class JobSetupTests
{
    static string Touch(string path, string text = "")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void A_release_keeps_the_cli_and_the_workspace_next_to_the_plugin()
    {
        using var d = new TempDir();
        Touch(d.File("vesper.exe"));
        Touch(Path.Combine(d.Path, "workspace", "AGENTS.md"));
        var cli = JobSetup.Resolve(new Config(), d.Path, which: _ => null, findClaude: _ => "claude.exe");
        Assert.Null(cli.Unavailable);
        Assert.Equal(Path.Combine(d.Path, "workspace"), cli.Workspace);
        Assert.Equal("vesper", cli.Command);
        Assert.Equal(d.Path, cli.PathDir);
    }

    [Fact]
    public void A_checkout_uses_its_own_cli()
    {
        using var d = new TempDir();
        Touch(d.File("AGENTS.md"));
        Touch(Path.Combine(d.Path, "SE2Vesper", "SE2Vesper.csproj"));
        var deploy = Path.Combine(d.Path, "SE2Vesper", "bin", "Deploy");
        Directory.CreateDirectory(deploy);
        var notBuilt = JobSetup.Resolve(new Config(), deploy, which: _ => null, findClaude: _ => "claude.exe");
        Assert.Equal(d.Path, notBuilt.Workspace);
        Assert.Contains("vesper.cmd", notBuilt.Unavailable);
        // the Debug build the tests make, then the Release one vesper.cmd makes, which wins
        var debug = Path.Combine(d.Path, "src", "Vesper.Cli", "bin", "Debug", "net9.0");
        Touch(Path.Combine(debug, "vesper.exe"));
        var cs = JobSetup.Resolve(new Config(), deploy, which: _ => null, findClaude: _ => "claude.exe");
        Assert.Equal((d.Path, "vesper", debug, (string?)null), (cs.Workspace, cs.Command, cs.PathDir, cs.Unavailable));
        var release = Path.Combine(d.Path, "src", "Vesper.Cli", "bin", "Release", "net9.0");
        Touch(Path.Combine(release, "vesper.exe"));
        Assert.Equal(release, JobSetup.Resolve(new Config(), deploy, which: _ => null, findClaude: _ => "claude.exe").PathDir);
    }

    [Fact]
    public void Settings_point_at_them_and_missing_pieces_say_what_is_missing()
    {
        using var d = new TempDir();
        var ws = Directory.CreateDirectory(d.File("ws")).FullName;
        var tools = Path.GetDirectoryName(Touch(Path.Combine(d.Path, "tools", "vesper.exe")))!;
        var set = JobSetup.Resolve(new Config { JobsWorkspace = ws, VesperCli = tools }, null, which: _ => null, findClaude: _ => "claude.exe");
        Assert.Equal((ws, "vesper", tools, (string?)null), (set.Workspace, set.Command, set.PathDir, set.Unavailable));

        // an unzipped release under some other project's AGENTS.md is not a workspace
        Touch(d.File("AGENTS.md"));
        var plugin = Directory.CreateDirectory(d.File("SE2Vesper_v1")).FullName;
        var none = JobSetup.Resolve(new Config(), plugin, which: _ => null, findClaude: _ => "claude.exe");
        Assert.Contains("no workspace", none.Unavailable);
        Assert.Contains("jobs_workspace", none.Unavailable);

        Touch(Path.Combine(plugin, "workspace", "AGENTS.md"));
        var noCli = JobSetup.Resolve(new Config(), plugin, which: _ => null, findClaude: _ => "claude.exe");
        Assert.Contains("vesper.exe was not found", noCli.Unavailable);
        Assert.Contains("vesper_cli", noCli.Unavailable);
        Assert.Contains("does not exist", JobSetup.Resolve(new Config { VesperCli = d.File("nope.exe") }, plugin, _ => null, _ => "c").Unavailable);

        Touch(Path.Combine(plugin, "vesper.exe"));
        var noClaude = JobSetup.Resolve(new Config(), plugin, which: _ => null, findClaude: _ => null);
        Assert.Contains("Claude Code is not installed", noClaude.Unavailable);
    }

    [Fact]
    public async Task Without_jobs_she_says_why_instead_of_starting_one()
    {
        using var d = new TempDir();
        var c = new Companion(new CompanionOptions
        {
            Config = new Config(), Link = new FakeLink(), DataDir = d.Path, UseKeys = false, Credentials = new MemoryCredentials(),
            Jobs = new JobCli(d.Path, Unavailable: "vesper.exe was not found"),
        });
        var r = await BrainTools.CallAsync(c.Tools(), "start_job", new JsonObject { ["label"] = "Orbit", ["task"] = "plan it" });
        Assert.Equal("RuntimeError: background jobs are unavailable: vesper.exe was not found", (string)r!["error"]!);
        Assert.Empty(c.Jobs.Jobs);
        Assert.Contains("background jobs: UNAVAILABLE here (vesper.exe was not found)", await c.SnapshotAsync());
        c.Dispose();
    }
}
