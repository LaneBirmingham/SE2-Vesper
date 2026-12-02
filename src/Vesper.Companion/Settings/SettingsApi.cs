using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vesper.Companion.Brains;
using Vesper.Companion.Hosting;
using Vesper.Companion.Input;
using Vesper.Companion.Jobs;

namespace Vesper.Companion.Settings;

/// <summary>
/// The settings page's calls (behind <see cref="SettingsServer"/>'s guard), all JSON:
/// <list type="bullet">
/// <item>GET <c>api/state</c>: how she is (talks through, Claude Code, models, the game, jobs), the settings (never a
/// key: <c>api_key_set</c> and <c>claude_key_set</c> say whether one is stored), what waits for a restart of her</item>
/// <item>GET <c>api/options</c>: her voices and the microphones; GET <c>api/feed?after=N&amp;wait=S</c>: the
/// conversation after line N, waiting up to S seconds for the next one</item>
/// <item>POST <c>api/send</c> {text}; <c>api/live</c> {voice_volume, voice_rate, voice_muted, hud_linger_s};
/// <c>api/power</c> {on}; <c>api/settings</c> {mode, api_base, voice, ptt...}; <c>api/key</c> {api_base, key};
/// <c>api/claude_key</c> {key}; <c>api/test</c> {api_base, api_model, key}; <c>api/claude</c>; <c>api/restart</c></item>
/// </list>
/// Settings go through <see cref="Config"/> (the same file, keys and checks as <c>vesper companion setup</c>), keys
/// through <see cref="ApiKeys"/>.
/// </summary>
internal sealed class SettingsApi(CompanionHost host)
{
    public const int MaxLine = 2000;

    /// <summary>The settings the page changes that need a restart of her (the live ones go through api/live).</summary>
    internal static readonly string[] Editable =
        ["mode", "claude_model", "api_base", "api_model", "voice", "mic", "ptt", "hud", "read", "skip", "chat", "jobs_workspace", "vesper_cli"];

    static readonly string[] Live = ["voice_volume", "voice_rate", "voice_muted", "hud_linger_s"];

    readonly object _gate = new();
    (double At, List<string> Names) _mics = (-1, []);

    public async Task<HttpResponseData> HandleAsync(string method, string route, string query, byte[] body, CancellationToken ct)
    {
        try
        {
            if (method is "GET" or "HEAD")
            {
                return route switch
                {
                    "state" => Ok(await StateAsync(ct)),
                    "options" => Ok(await OptionsAsync()),
                    "feed" => Ok(await FeedAsync(query, ct)),
                    _ => Err(404, "no such call"),
                };
            }
            var args = Body(body);
            return route switch
            {
                "send" => Send(args),
                "live" => Ok(await LiveAsync(args)),
                "power" => Ok(await PowerAsync(args)),
                "settings" => Ok(SaveSettings(args)),
                "key" => Ok(StoreKey(args)),
                "claude_key" => Ok(StoreClaudeKey(args)),
                "test" => Ok(await TestAsync(args, ct)),
                "claude" => Ok(await host.ClaudeAsync(host.ConfigOnDisk().Agent, refresh: true, ct)),
                "restart" => Restart(),
                _ => Err(404, "no such call"),
            };
        }
        catch (Exception e) when (e is ArgumentException or FormatException or PyValueError or PyTypeError or JsonException or InvalidOperationException)
        {
            return Err(400, e.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Err(503, "the page is stopping");
        }
        catch (Exception e)
        {
            return Err(500, $"{ErrorNames.Of(e)}: {e.Message}");
        }
    }

    static HttpResponseData Ok(JsonNode body) => SettingsServer.Json(200, body);

    static HttpResponseData Err(int status, string message) => SettingsServer.Json(status, new JsonObject { ["error"] = message });

    static JsonObject Body(byte[] body)
    {
        if (body.Length == 0) return [];
        return JsonNode.Parse(body) as JsonObject ?? throw new ArgumentException("the body is a JSON object");
    }

    static string? Str(JsonObject a, string key) => a[key] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => throw new ArgumentException($"{key} must be text"),
    };

    // ------------------------------------------------------------------ reading

    async Task<JsonObject> StateAsync(CancellationToken ct)
    {
        var cfg = host.ConfigOnDisk();
        var her = host.Current;
        JsonObject? live = null;
        if (her is not null)
        {
            try
            {
                // if she does not answer in time, her answer is observed whenever it comes (unobserved, a late fault
                // would end the game)
                live = await her.StatusAsync().WaitOrAbandonAsync(TimeSpan.FromSeconds(2), null, ct);
            }
            catch (Exception e) when (e is TimeoutException or ObjectDisposedException or InvalidOperationException)
            {
                // she is busy or just stopped: the rest still shows
            }
        }
        var claudeTask = host.ClaudeAsync(cfg.Agent, refresh: false, ct);
        var linkTask = host.LinkAsync(ct);
        var chat = Setup.ChatState(cfg, host.Credentials, host.Options.FindClaude, envKeyBase: host.EnvKeyBase);
        var claude = await claudeTask;
        var link = await linkTask;
        link["hud"] = live?["hud_connected"]?.DeepClone();

        var settings = cfg.ToJson();
        settings["api_key_set"] = cfg.ApiKey(host.Credentials, envKeyBase: host.EnvKeyBase) is not null; // whether, never what
        settings["claude_key_set"] = Config.ClaudeKeySet(host.Credentials);
        var jobs = her?.Jobs.Cli ?? (host.Options.Jobs ?? (c => JobSetup.Resolve(c, host.Options.AppDir)))(cfg);
        var voice = host.Options.Voice;
        JsonNode? L(string k) => live?[k]?.DeepClone();
        return new JsonObject
        {
            ["version"] = host.Options.Version,
            ["vesper"] = new JsonObject
            {
                ["state"] = host.State, ["why"] = host.Why, ["not_set_up"] = L("not_set_up"),
                ["talks_through"] = L("talks_through") ?? chat["talks_through"]!.DeepClone(),
                ["problems"] = chat["problems"]!.DeepClone(),
                ["mode"] = L("mode") ?? "offline", ["heard"] = L("heard") ?? "", ["reply"] = L("reply") ?? "",
                ["note"] = L("note") ?? "", ["paused"] = L("paused") ?? cfg.Paused,
            },
            ["claude"] = claude,
            ["speech"] = new JsonObject
            {
                ["available"] = voice is not null,
                ["voice"] = L("voice"), ["voice_wanted"] = L("voice_wanted") ?? false,
                ["voice_downloaded"] = Safe(() => voice?.VoiceDownloaded),
                ["microphone"] = L("microphone"), ["microphone_wanted"] = L("microphone_wanted") ?? false,
                ["speech_to_text"] = L("speech_to_text") ?? false,
                ["speech_to_text_downloaded"] = Safe(() => voice?.TranscriberDownloaded),
                ["models"] = L("models") ?? new JsonArray(),
            },
            ["link"] = link,
            ["jobs"] = new JsonObject
            {
                ["available"] = jobs.Unavailable is null, ["why"] = jobs.Unavailable ?? "",
                ["workspace"] = jobs.Workspace, ["cli"] = jobs.Command, ["cli_dir"] = jobs.PathDir,
                ["list"] = L("jobs") ?? new JsonArray(),
            },
            ["settings"] = settings,
            ["restart_needed"] = new JsonArray(host.RestartNeeded(cfg).Select(k => (JsonNode?)k).ToArray()),
            ["files"] = new JsonObject
            {
                ["data_dir"] = host.Paths.DataDir, ["settings"] = host.Paths.ConfigFile, ["log"] = host.Paths.LogFile,
            },
        };
    }

    static bool? Safe(Func<bool?> f)
    {
        try
        {
            return f();
        }
        catch (Exception)
        {
            return null;
        }
    }

    async Task<JsonObject> OptionsAsync()
    {
        var f = host.Options.Voice;
        List<string> mics;
        lock (_gate) mics = Py.Now() - _mics.At < 10 ? _mics.Names : [];
        if (f is not null && mics.Count == 0)
        {
            try
            {
                // the audio devices are a COM call: on the pool, and not for long (a call that hangs is left to
                // finish, observed, so a late failure of it cannot end the game)
                mics = (await Task.Run(f.Microphones).WaitOrAbandonAsync(TimeSpan.FromSeconds(3), null)).ToList();
                lock (_gate) _mics = (Py.Now(), mics);
            }
            catch (Exception)
            {
                mics = [];
            }
        }
        IReadOnlyList<Speech.VoiceInfo> voices;
        try
        {
            voices = f?.Voices() ?? [];
        }
        catch (Exception)
        {
            voices = [];
        }
        return new JsonObject
        {
            ["voices"] = new JsonArray(voices.Select(v => (JsonNode?)new JsonObject { ["id"] = v.Id, ["description"] = v.Description }).ToArray()),
            ["microphones"] = new JsonArray(mics.Select(m => (JsonNode?)m).ToArray()),
        };
    }

    async Task<JsonObject> FeedAsync(string query, CancellationToken ct)
    {
        var q = Query(query);
        long after = q.TryGetValue("after", out var a) && long.TryParse(a, out var n) ? n : 0;
        double wait = q.TryGetValue("wait", out var w) && double.TryParse(w, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var s) ? Math.Clamp(s, 0, 25) : 0;
        var (lines, next) = wait > 0
            ? await host.Feed.WaitAsync(after, TimeSpan.FromSeconds(wait), ct)
            : host.Feed.After(after);
        return new JsonObject
        {
            ["lines"] = new JsonArray(lines.Select(l => (JsonNode?)l.ToJson()).ToArray()),
            ["next"] = next,
        };
    }

    static Dictionary<string, string> Query(string query)
    {
        var o = new Dictionary<string, string>();
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var k = Uri.UnescapeDataString(eq < 0 ? part : part[..eq]);
            o[k] = eq < 0 ? "" : Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return o;
    }

    // ------------------------------------------------------------------ changing

    HttpResponseData Send(JsonObject a)
    {
        var text = (Str(a, "text") ?? "").Trim();
        if (text.Length == 0) throw new ArgumentException("nothing to send");
        if (text.Length > MaxLine) throw new ArgumentException($"at most {MaxLine} characters");
        if (host.Current is not { } her) return Err(409, "Vesper is not running: restart her first");
        her.Send(text);
        return Ok(new JsonObject { ["sent"] = true });
    }

    async Task<JsonObject> LiveAsync(JsonObject a)
    {
        var changes = new JsonObject();
        foreach (var (k, v) in a)
        {
            if (!Live.Contains(k)) throw new ArgumentException($"{k} is not a live setting");
            if (v is not null) changes[k] = v.DeepClone();
        }
        Config.ClampLive(changes); // a value that is not a number is refused here, before anything changes
        JsonObject changed;
        if (host.Current is { } her) changed = await her.ChangeSettingsAsync(changes);
        else
        {
            Config.SaveLive(changes, host.Paths.ConfigFile);
            changed = Config.ClampLive(changes);
        }
        return new JsonObject { ["changed"] = changed };
    }

    async Task<JsonObject> PowerAsync(JsonObject a)
    {
        if (a["on"] is not JsonValue v || !v.TryGetValue<bool>(out var on)) throw new ArgumentException("on must be true or false");
        if (host.Current is { } her) return new JsonObject { ["note"] = await her.SwitchAsync(on) };
        Config.SaveLive(new JsonObject { ["paused"] = !on }, host.Paths.ConfigFile);
        return new JsonObject { ["note"] = on ? "Vesper on (when she runs)" : "Vesper off (when she runs)" };
    }

    JsonObject SaveSettings(JsonObject a)
    {
        var voices = host.Options.Voice is { } f ? Safe(f.Voices) : null;
        var changes = new JsonObject();
        foreach (var (k, v) in a)
        {
            if (!Editable.Contains(k)) throw new ArgumentException($"{k} is not a setting the page changes");
            changes[k] = Check(k, v, voices);
        }
        if (changes.Count > 0) Config.SaveKeys(changes, host.Paths.ConfigFile);
        var cfg = host.ConfigOnDisk();
        return new JsonObject
        {
            ["saved"] = new JsonArray(changes.Select(kv => (JsonNode?)kv.Key).ToArray()),
            ["restart_needed"] = new JsonArray(host.RestartNeeded(cfg).Select(k => (JsonNode?)k).ToArray()),
        };
    }

    static IReadOnlyList<Speech.VoiceInfo>? Safe(Func<IReadOnlyList<Speech.VoiceInfo>> f)
    {
        try
        {
            return f();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>One setting from the page, checked and as the file keeps it.</summary>
    internal static JsonNode? Check(string key, JsonNode? v, IReadOnlyList<Speech.VoiceInfo>? voices = null)
    {
        string Text(int max, bool empty = true)
        {
            var s = v is JsonValue j && j.TryGetValue<string>(out var t) ? t.Trim() : throw new ArgumentException($"{key} must be text");
            if (!empty && s.Length == 0) throw new ArgumentException($"{key} must not be empty");
            if (s.Length > max || s.Any(char.IsControl)) throw new ArgumentException($"{key} is not a usable value");
            return s;
        }
        switch (key)
        {
            case "mode":
                var mode = Text(10);
                return Config.ChatModes.Contains(mode) ? mode : throw new ArgumentException($"mode is one of {string.Join(", ", Config.ChatModes)}");
            case "api_base":
                var url = Text(500, empty: false);
                return Endpoints.BaseProblem(url) is { } bad ? throw new ArgumentException(bad) : url.TrimEnd('/');
            case "api_model":
                return Text(200, empty: false);
            case "claude_model":
            case "mic":
                return Text(200);
            case "jobs_workspace":
            case "vesper_cli":
                return Text(1000);
            case "voice":
                var voice = Text(60);
                if (voice is "" or "off") return "off";
                if (voices is { Count: > 0 })
                {
                    return voices.FirstOrDefault(x => string.Equals(x.Id, voice, StringComparison.OrdinalIgnoreCase))?.Id
                           ?? throw new ArgumentException($"unknown voice {voice}");
                }
                return voice;
            case "ptt":
            case "hud":
            case "read":
            case "skip":
            case "chat":
                var keys = (v switch
                {
                    JsonArray arr => arr.Select(x => x is JsonValue xv && xv.TryGetValue<string>(out var s) ? s : throw new ArgumentException($"{key} must be key names")),
                    JsonValue sv when sv.TryGetValue<string>(out var s) => s.Split(','),
                    _ => throw new ArgumentException($"{key} must be key names"),
                }).Select(k => k.Trim().ToUpperInvariant()).Where(k => k.Length > 0).ToList();
                if (keys.Count == 0) throw new ArgumentException($"{key} needs a key");
                foreach (var k in keys)
                {
                    try
                    {
                        KeyNames.ParseBinding(k);
                    }
                    catch (ArgumentException)
                    {
                        throw new ArgumentException($"{key}: unknown key {k} (names like F3, HOME, MOUSE5, LCTRL+F8)");
                    }
                }
                if (key == "chat" && (keys.Count > 1 || keys[0].Contains('+')))
                    throw new ArgumentException("chat is one key, no combination (it also closes the line)");
                return new JsonArray(keys.Select(k => (JsonNode?)k).ToArray());
            default:
                throw new ArgumentException($"{key} is not a setting the page changes");
        }
    }

    JsonObject StoreKey(JsonObject a)
    {
        var cfg = host.ConfigOnDisk();
        var apiBase = Str(a, "api_base") is { Length: > 0 } b ? (string)Check("api_base", b)! : cfg.ApiBase;
        var key = Str(a, "key") ?? throw new ArgumentException("key is missing (empty removes the stored one)");
        if (key.Length > 1000 || key.Any(char.IsControl)) throw new ArgumentException("that does not look like an API key");
        ApiKeys.Store(key, apiBase, host.Credentials);
        host.KeyChanged();
        cfg.ApiBase = apiBase;
        return new JsonObject { ["api_base"] = apiBase, ["api_key_set"] = cfg.ApiKey(host.Credentials, envKeyBase: host.EnvKeyBase) is not null };
    }

    /// <summary>Stores (or, empty, removes) the Anthropic API key Claude Code runs on for her chat and jobs.</summary>
    JsonObject StoreClaudeKey(JsonObject a)
    {
        var key = Str(a, "key") ?? throw new ArgumentException("key is missing (empty removes the stored one)");
        if (key.Length > 1000 || key.Any(char.IsControl)) throw new ArgumentException("that does not look like an API key");
        ApiKeys.StoreAnthropic(key, host.Credentials);
        host.KeyChanged();
        return new JsonObject { ["claude_key_set"] = Config.ClaudeKeySet(host.Credentials) };
    }

    /// <summary>One real turn against the endpoint (the same request she sends, persona included), with the key given
    /// or the one stored for that host (the environment's key only when it is the host she started with). The answer,
    /// or the endpoint's error, comes back without the key in it.</summary>
    async Task<JsonObject> TestAsync(JsonObject a, CancellationToken ct)
    {
        var cfg = host.ConfigOnDisk();
        if (Str(a, "api_base") is { Length: > 0 } b) cfg.ApiBase = (string)Check("api_base", b)!;
        if (Str(a, "api_model") is { Length: > 0 } m) cfg.ApiModel = (string)Check("api_model", m)!;
        var given = Str(a, "key")?.Trim();
        if (Endpoints.BaseProblem(cfg.ApiBase) is { } bad) return new JsonObject { ["ok"] = false, ["message"] = bad };
        var key = string.IsNullOrEmpty(given) ? cfg.ApiKey(host.Credentials, envKeyBase: host.EnvKeyBase) : given;
        if (key is null && !Endpoints.IsLocal(cfg.ApiBase))
            return new JsonObject { ["ok"] = false, ["message"] = $"no API key for {cfg.ApiBase}: paste one first" };
        string Scrub(string s) => key is { Length: >= 4 } k ? s.Replace(k, "***", StringComparison.Ordinal) : s;
        var brain = new ApiBrain(cfg.ApiBase, key, cfg.ApiModel, new Dictionary<string, ToolFn>(),
            _ => Task.FromResult("(a connection test from the settings page: no game data)"), 4, cfg.RequestParams(),
            host.Options.EndpointHandler?.Invoke());
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            var reply = await brain.TurnAsync("This is a connection test from your settings page: answer in one short sentence.",
                _ => { }, (_, _) => { }, cts.Token);
            return new JsonObject
            {
                ["ok"] = true, ["message"] = Scrub(Py.Head(reply.Length > 0 ? reply : "(an empty answer)", 300)),
                ["seconds"] = Py.Round(sw.Elapsed.TotalSeconds, 1), ["talks_through"] = brain.Label,
            };
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var why = e is OperationCanceledException ? "no answer within 30 s" : $"{ErrorNames.Of(e)}: {e.Message}";
            return new JsonObject { ["ok"] = false, ["message"] = Scrub(Py.Head(why, 400)), ["seconds"] = Py.Round(sw.Elapsed.TotalSeconds, 1) };
        }
        finally
        {
            await brain.CloseAsync();
        }
    }

    HttpResponseData Restart()
    {
        host.RestartAsync().Forget();
        return Ok(new JsonObject { ["state"] = CompanionHost.Starting });
    }
}
