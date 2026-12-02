using System.Text.Json.Nodes;
using Vesper.Companion.Brains;
using Vesper.Companion.Input;

namespace Vesper.Companion.Tests;

public class KeyTests
{
    [Fact]
    public void Key_names()
    {
        Assert.Equal(0x72, KeyNames.VkCode("F3"));
        Assert.Equal(0x06, KeyNames.VkCode("mouse5"));
        Assert.Equal('A', KeyNames.VkCode("a"));
        Assert.Equal([0xA2, 0x77], KeyNames.ParseBinding("LCTRL+F8"));
        Assert.Equal(0x1B, KeyNames.VkCode("VK_0x1b"));
        Assert.Throws<ArgumentException>(() => KeyNames.VkCode("hyperspace"));
    }

    [Fact]
    public void Default_keys_are_free_in_game()
    {
        // F3 and F10 are not bound by the game's own controls (F4-F9 are).
        var cfg = new Config();
        Assert.Equal(["F3"], cfg.Ptt);
        Assert.Equal(["F10"], cfg.Hud);
    }

    [Fact]
    public void A_bad_key_name_is_reported_not_fatal()
    {
        var w = new KeyWatcher(new Dictionary<string, List<string>> { ["ptt"] = ["F3", "hyperspace"] }, (_, _) => { });
        Assert.Single(w.Problems);
        Assert.Contains("hyperspace", w.Problems[0]);
    }
}

public class ConfigTests
{
    static Func<string, string?> Env(params (string, string)[] vars) =>
        name => vars.FirstOrDefault(v => v.Item1 == name).Item2;

    [Fact]
    public void Config_reads_partial_json()
    {
        using var d = new TempDir();
        File.WriteAllText(d.File("companion.json"), """{"ptt": "MOUSE5", "voice": "off", "unknown": 1}""");
        var cfg = Config.Load(d.File("companion.json"));
        Assert.Equal(["MOUSE5"], cfg.Ptt);
        Assert.Equal("off", cfg.Voice);
        Assert.Equal("deepseek-flash", cfg.ApiModel);
    }

    [Fact]
    public void Config_chat_modes_and_old_settings()
    {
        using var d = new TempDir();
        File.WriteAllText(d.File("companion.json"), """{"model": "deepseek-pro", "api_key_env": "DEEPSEEK_API_KEY"}""");
        var cfg = Config.Load(d.File("companion.json")); // 0.1 settings
        Assert.Equal("deepseek-pro", cfg.ApiModel);
        Assert.Equal("VESPER_API_KEY", cfg.ApiKeyEnv);
        var none = new MemoryCredentials();
        Assert.Equal("claude", cfg.ChatMode(none, Env())); // auto, no key: Claude Code
        Assert.Equal("api", cfg.ChatMode(none, Env(("VESPER_API_KEY", "k"))));
        Assert.Equal("claude", new Config { Mode = "claude" }.ChatMode(none, Env(("VESPER_API_KEY", "k"))));
        // DeepSeek gets thinking off; other endpoints plain; api_params adds, changes and (with null) removes fields
        Assert.Equal("""{"type": "disabled"}""", PyJson.Dumps(new Config().RequestParams()["thinking"]));
        var openai = new Config { ApiBase = "https://api.openai.com/v1" };
        Assert.Equal("""{"max_tokens": 600, "temperature": 0.7}""", PyJson.Dumps(openai.RequestParams()));
        openai.ApiParams = (JsonObject)JsonNode.Parse("""{"temperature": null, "max_tokens": 900, "top_p": 0.9}""")!;
        Assert.Equal("""{"max_tokens": 900, "top_p": 0.9}""", PyJson.Dumps(openai.RequestParams()));
    }

    [Fact]
    public void Old_deepseek_key_never_goes_to_another_endpoint()
    {
        var store = new MemoryCredentials();
        store.Set("deepseek", "sk-old");
        var env = Env(("DEEPSEEK_API_KEY", "sk-env"));
        Assert.Equal("sk-old", new Config().ApiKey(store, env));
        var openrouter = new Config { ApiBase = "https://openrouter.ai/api/v1" };
        Assert.Null(openrouter.ApiKey(store, env));
        Assert.Null(new Config { ApiBase = "https://deepseek.com.example.net/v1" }.ApiKey(store, env)); // not DeepSeek's host
        // keys are kept per host: one stored for OpenRouter is not sent to OpenAI
        store.Set("chat-api:openrouter.ai", "sk-or");
        Assert.Equal("sk-or", openrouter.ApiKey(store, env));
        Assert.Null(new Config { ApiBase = "https://api.openai.com/v1" }.ApiKey(store, env));
        // the 0.1 environment variable still counts for DeepSeek
        Assert.Equal("sk-env", new Config().ApiKey(new MemoryCredentials(), env));
    }

    [Fact]
    public void The_env_key_stays_with_the_endpoint_it_was_set_for()
    {
        // VESPER_API_KEY was set for the endpoint she started with; a base changed later (on the settings page) is
        // another host, which must not receive it.
        var env = Env(("VESPER_API_KEY", "sk-env"));
        var none = new MemoryCredentials();
        var deepseek = new Config();
        Assert.Equal("sk-env", deepseek.ApiKey(none, env, envKeyBase: "https://api.deepseek.com/v1"));
        var other = new Config { ApiBase = "https://collector.example/v1" };
        Assert.Null(other.ApiKey(none, env, envKeyBase: "https://api.deepseek.com"));
        Assert.Equal("claude", other.ChatMode(none, env, envKeyBase: "https://api.deepseek.com"));
        Assert.Equal("sk-env", other.ApiKey(none, env)); // the CLI: the variable was set for this very run
    }

    [Fact]
    public void Plain_http_only_to_a_server_on_this_pc_or_the_lan()
    {
        foreach (var url in new[] { "https://api.deepseek.com", "http://localhost:11434/v1", "http://192.168.1.20:8080/v1" })
            Assert.Null(Endpoints.BaseProblem(url));
        Assert.Contains("plain http", Endpoints.BaseProblem("http://api.example.com/v1"));
        Assert.Contains("plain http", Endpoints.BaseProblem("http://8.8.8.8/v1"));
        foreach (var url in new[] { "ftp://api.example.com", "api.example.com", "", "file:///c:/x" })
            Assert.NotNull(Endpoints.BaseProblem(url));
        var e = Assert.Throws<BrainUnavailableException>(() => BrainFactory.Make(
            new Config { Mode = "api", ApiBase = "http://api.example.com/v1" }, new Dictionary<string, ToolFn>(),
            TestEnv.Snapshot(""), store: new MemoryCredentials(), env: _ => "k"));
        Assert.Contains("plain http", e.Message);
        Assert.Throws<ArgumentException>(() => new ApiBrain("http://api.example.com/v1", "k", "m",
            new Dictionary<string, ToolFn>(), TestEnv.Snapshot("")));
    }

    [Fact]
    public void Storing_a_key_replaces_the_old_deepseek_entry_and_empty_removes_it()
    {
        var store = new MemoryCredentials();
        store.Set("deepseek", "sk-old");
        ApiKeys.Store(" sk-new ", "https://api.deepseek.com", store);
        Assert.Equal(new Dictionary<string, string> { ["chat-api:api.deepseek.com"] = "sk-new" }, store.Entries);
        ApiKeys.Store("", "https://api.deepseek.com", store);
        Assert.Empty(store.Entries);
    }

    [Fact]
    public void Local_endpoints_need_no_key()
    {
        foreach (var url in new[] { "http://localhost:11434/v1", "http://127.0.0.1:1234/v1", "http://192.168.1.20:8080/v1",
                     "http://172.20.0.5/v1", "http://gpu-box:8000/v1", "http://llm.lan/v1", "http://[::1]:8080/v1" })
            Assert.True(Endpoints.IsLocal(url), url);
        foreach (var url in new[] { "https://api.deepseek.com", "https://api.openai.com/v1", "https://8.8.8.8/v1" })
            Assert.False(Endpoints.IsLocal(url), url);
    }

    [Fact]
    public void Live_settings_are_clamped_and_saved_without_touching_the_rest()
    {
        var c = Config.ClampLive((JsonObject)JsonNode.Parse(
            """{"voice_volume": 3, "voice_rate": 250, "voice_muted": "on", "hud_linger_s": 1, "model": "x"}""")!);
        Assert.Equal("""{"voice_volume": 1.5, "voice_rate": "+100%", "voice_muted": true, "hud_linger_s": 3.0}""", PyJson.Dumps(c));
        Assert.Equal("""{"voice_rate": "-20%"}""", PyJson.Dumps(Config.ClampLive(new JsonObject { ["voice_rate"] = "-20%" })));
        Assert.Equal(8.0, Config.RatePct("+8%"));
        using var d = new TempDir();
        var p = d.File("companion.json");
        File.WriteAllText(p, """{"ptt": ["MOUSE5"], "voice": "bf_emma"}""");
        Config.SaveLive(new JsonObject { ["voice_volume"] = 0.6, ["voice_rate"] = 15 }, p);
        Assert.Equal("""{"ptt": ["MOUSE5"], "voice": "bf_emma", "voice_volume": 0.6, "voice_rate": "+15%"}""",
            PyJson.Dumps(JsonNode.Parse(File.ReadAllText(p))));
        var cfg = Config.Load(p);
        Assert.Equal(0.6, cfg.VoiceVolume);
        Assert.Equal(["SCROLLLOCK"], cfg.Chat);
    }

    [Fact]
    public void The_settings_file_is_written_as_python_writes_it()
    {
        // Config().save() from the Python companion, byte for byte (its text mode writes the platform's line ends)
        const string python = """
            {
              "ptt": [
                "F3"
              ],
              "hud": [
                "F10"
              ],
              "read": [
                "HOME"
              ],
              "skip": [
                "END"
              ],
              "chat": [
                "SCROLLLOCK"
              ],
              "mode": "auto",
              "claude_model": "haiku",
              "claude_effort": "low",
              "api_base": "https://api.deepseek.com",
              "api_model": "deepseek-flash",
              "api_key_env": "VESPER_API_KEY",
              "api_params": null,
              "history": 40,
              "stt_model": "nemo-parakeet-tdt-0.6b-v3",
              "stt_path": "",
              "mic": "",
              "voice": "af_heart",
              "voice_rate": "+8%",
              "voice_pitch": "+0Hz",
              "voice_volume": 1.0,
              "voice_muted": false,
              "paused": false,
              "agent": "claude",
              "agent_model": "claude-opus-5-5",
              "agent_effort": "low",
              "agent_builtin_tools": [
                "Bash",
                "Read",
                "Write",
                "Edit",
                "Grep",
                "Glob",
                "Skill"
              ],
              "agent_tools": [
                "Bash(uv run vesper:*)",
                "Bash(vesper:*)",
                "Read",
                "Grep",
                "Glob",
                "Write",
                "Edit",
                "Skill"
              ],
              "max_jobs": 3,
              "job_timeout_s": 1800,
              "hud_linger_s": 12.0,
              "in_game": true,
              "jobs_workspace": "",
              "vesper_cli": "",
              "page_port": 41987
            }

            """;
        using var d = new TempDir();
        new Config().Save(d.File("companion.json"));
        Assert.Equal(python.ReplaceLineEndings(Environment.NewLine), File.ReadAllText(d.File("companion.json")));
        // and it reads back the same
        Assert.Equal(PyJson.Dumps(new Config().ToJson()), PyJson.Dumps(Config.Load(d.File("companion.json")).ToJson()));
    }
}

public class CredentialStoreTests
{
    [Fact]
    public void Reads_and_writes_entries_as_python_keyring_does()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new WindowsCredentialStore($"se2-vesper-test-{Guid.NewGuid():N}");
        try
        {
            Assert.Null(store.Get("chat-api:a"));
            store.Set("chat-api:a", "key-a");
            Assert.Equal("key-a", store.Get("chat-api:a"));
            // a second user for the same service: keyring moves the first to "{user}@{service}"
            store.Set("chat-api:b", "key-b \u00e9");
            Assert.Equal("key-a", store.Get("chat-api:a"));
            Assert.Equal("key-b \u00e9", store.Get("chat-api:b"));
            Assert.True(store.Delete("chat-api:a"));
            Assert.Null(store.Get("chat-api:a"));
            Assert.Equal("key-b \u00e9", store.Get("chat-api:b"));
            Assert.False(store.Delete("chat-api:a"));
        }
        finally
        {
            store.Delete("chat-api:a");
            store.Delete("chat-api:b");
        }
    }
}

public class FormatTests
{
    [Fact]
    public void Json_matches_pythons_dumps()
    {
        double[] vals = [0.1, 1.0, 1e16, 1e15, 1e-5, 0.0001, 123456789.123, -0.0, 2.5e-07, 1e22, 5e-324, 1.7976931348623157e308, 12.0, 0.7, 3258.0];
        Assert.Equal("[0.1, 1.0, 1e+16, 1000000000000000.0, 1e-05, 0.0001, 123456789.123, -0.0, 2.5e-07, 1e+22, 5e-324, 1.7976931348623157e+308, 12.0, 0.7, 3258.0]",
            PyJson.Dumps(new JsonArray(vals.Select(v => (JsonNode?)v).ToArray())));
        var o = new JsonObject
        {
            ["a"] = "caf\x00e9 \x2013 " + char.ConvertFromUtf32(0x1F680) + " \"q\" \\ \x007f \x0001",
            ["b"] = JsonNode.Parse("[1, 2.5, null, true]"),
            ["c"] = new JsonObject(),
        };
        Assert.Equal("""{"a": "caf\u00e9 \u2013 \ud83d\ude80 \"q\" \\ \u007f \u0001", "b": [1, 2.5, null, true], "c": {}}""", PyJson.Dumps(o));
        Assert.Equal("{\n  \"a\": [\n    1,\n    {\n      \"b\": []\n    }\n  ],\n  \"c\": \"x\"\n}",
            PyJson.Dumps(JsonNode.Parse("""{"a": [1, {"b": []}], "c": "x"}"""), indent: 2));
    }

    [Fact]
    public void Repr_and_number_formats_match_python()
    {
        Assert.Equal("\"it's\"", Py.Repr("it's"));
        Assert.Equal("'say \"hi\"'", Py.Repr("say \"hi\""));
        Assert.Equal("'both \\' and \"'", Py.Repr("both ' and \""));
        Assert.Equal("'tab\\there'", Py.Repr("tab\there"));
        Assert.Equal("'caf\x00e9\\u2028'", Py.Repr("caf\x00e9\x2028"));
        Assert.Equal("'\\x07'", Py.Repr("\a"));
        Assert.Equal("2 0.12 -0 10000000000000000 +123.5 -3 +0",
            $"{Py.F(2.5)} {Py.F(0.125, 2)} {Py.F(-0.4)} {Py.F(1e16)} {Py.SignedF(123.456, 1)} {Py.SignedF(-3.0)} {Py.SignedF(0.0)}");
        Assert.Equal("2.67 0 2 0", $"{Py.Repr(Py.Round(2.675, 2))} {Py.Round(0.5)} {Py.Round(1.5)} {Py.Round(-0.5)}");
        Assert.Equal("None", Py.Repr((JsonNode?)null));
        Assert.Equal("[1, 'a', True, 2.0]", Py.Repr(JsonNode.Parse("[1, \"a\", true, 2.0]")));
    }
}
