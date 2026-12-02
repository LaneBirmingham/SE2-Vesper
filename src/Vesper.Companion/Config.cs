using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vesper.Companion;

/// <summary>
/// Her settings: <c>~/.se2-vesper/companion.json</c>, every key optional. Same keys,
/// defaults and legacy handling as earlier versions, so a file they wrote reads as it did; secrets live in the
/// credential store, never here.
/// </summary>
public sealed class Config
{
    public const string KeyringService = "se2-vesper";
    public const string KeyringApi = "chat-api"; // + ":<host>": an OpenAI-compatible endpoint's key, kept per host
    public const string KeyringLegacy = "deepseek"; // where 0.1 kept it (still read)
    public const string LegacyKeyEnv = "DEEPSEEK_API_KEY";
    public const string KeyringAnthropic = "anthropic"; // the Anthropic API key Claude Code runs on (chat and jobs)
    public const string AnthropicKeyEnv = "ANTHROPIC_API_KEY"; // what Claude Code reads it from
    public static readonly IReadOnlyList<string> ChatModes = ["auto", "claude", "api"];

    /// <summary>What the settings page and the typed /commands may change while she runs (the rest needs a restart).</summary>
    public static readonly IReadOnlyList<string> LiveSettings = ["voice_volume", "voice_rate", "voice_muted", "hud_linger_s", "paused"];

    // Keys (Windows virtual key names, see KeyNames): hold `ptt` to talk; `hud` pins the HUD up or hides it.
    public List<string> Ptt { get; set; } = ["F3"];
    public List<string> Hud { get; set; } = ["F10"];
    // The game binds every F key but F3 and F10 (and none of Insert/Home/End/PageUp/PageDown/ScrollLock). The chat key
    // was ScrollLock, which many keyboards (compact ones, laptops) do not have; PageUp nearly all do.
    public List<string> Read { get; set; } = ["HOME"]; // the full conversation over the screen, on/off
    public List<string> Skip { get; set; } = ["END"]; // stop her talking (the rest of this reply)
    // Type to her in game: the key opens a line on the HUD, Enter sends, Esc cancels. While it is open the keys go to
    // the line, not the game (the mouse still flies). One key, no combos (it also closes the line).
    public List<string> Chat { get; set; } = ["PAGEUP"];
    // Who Vesper talks through. "claude": Claude Code on this PC (the same agent runs her background jobs), on the
    // player's Anthropic API key when one is stored (ClaudeKey), else however Claude Code is signed in. "api": any
    // OpenAI-compatible chat completions endpoint. "auto": the endpoint when its key is set, else Claude Code.
    public string Mode { get; set; } = "auto";
    public string ClaudeModel { get; set; } = "haiku"; // an alias or a full model name; the fastest keeps her quick
    public string ClaudeEffort { get; set; } = "low"; // empty: the model's default
    public string ApiBase { get; set; } = "https://api.deepseek.com";
    public string ApiModel { get; set; } = "deepseek-flash";
    public string ApiKeyEnv { get; set; } = "VESPER_API_KEY"; // used when set, else the credential store
    // Extra fields for each request (merged over max_tokens/temperature; null removes one). Null: the endpoint's
    // known needs (DeepSeek: thinking off, so she answers at once).
    public JsonObject? ApiParams { get; set; }
    public int History { get; set; } = 40; // messages kept in the conversation
    // Speech.
    public string SttModel { get; set; } = "nemo-parakeet-tdt-0.6b-v3";
    public string SttPath { get; set; } = ""; // a local copy of the model; empty: downloaded once
    public string Mic { get; set; } = ""; // input device name (part of it); empty: the Windows default
    // Kokoro voice (af_heart, af_bella, bf_emma...); "" or "off": no speech, HUD text only.
    public string Voice { get; set; } = "af_heart";
    public string VoiceRate { get; set; } = "+8%"; // speaking speed, -50%..+100%
    public string VoicePitch { get; set; } = "+0Hz";
    public double VoiceVolume { get; set; } = 1.0; // 0..1.5
    public bool VoiceMuted { get; set; } // HUD text only, without unloading the voice
    // Switched off for a performance test (`vesper perf off`, `/off`): no voice, no HUD, no keys but the chat key.
    public bool Paused { get; set; }
    // Background jobs: a coding agent run headless with the vesper CLI.
    public string Agent { get; set; } = "claude";
    public string AgentModel { get; set; } = "claude-opus-5-5"; // empty: the agent's default
    public string AgentEffort { get; set; } = "low"; // low/medium/high/xhigh/max; empty: the agent's default
    public List<string> AgentBuiltinTools { get; set; } = ["Bash", "Read", "Write", "Edit", "Grep", "Glob", "Skill"]; // --tools
    public List<string> AgentTools { get; set; } = // allowed without asking (--allowedTools)
        ["Bash(vesper:*)", "Read", "Grep", "Glob", "Write", "Edit", "Skill"];
    public int MaxJobs { get; set; } = 3;
    public int JobTimeoutS { get; set; } = 1800;
    // HUD: seconds it stays up after the last activity (talking, a reply, a job change).
    public double HudLingerS { get; set; } = 12.0;
    // Inside the game plugin. False: she stays off in game (run her with `vesper companion run` instead).
    public bool InGame { get; set; } = true;
    // Where her jobs run (a folder with AGENTS.md and the se2-vesper skill); empty: found (JobSetup).
    public string JobsWorkspace { get; set; } = "";
    // vesper.exe for her jobs, or the folder holding it; empty: found (JobSetup).
    public string VesperCli { get; set; } = "";
    // Her settings page on 127.0.0.1; when the port is taken, the next free one.
    public int PagePort { get; set; } = DefaultPagePort;

    public const int DefaultPagePort = 41987;

    /// <summary>Held while this process rewrites the settings file (her live settings and the settings page both
    /// read, change and write it).</summary>
    internal static readonly object FileGate = new();

    public Config Clone()
    {
        var c = (Config)MemberwiseClone();
        c.Ptt = [.. Ptt];
        c.Hud = [.. Hud];
        c.Read = [.. Read];
        c.Skip = [.. Skip];
        c.Chat = [.. Chat];
        c.AgentBuiltinTools = [.. AgentBuiltinTools];
        c.AgentTools = [.. AgentTools];
        c.ApiParams = (JsonObject?)ApiParams?.DeepClone();
        return c;
    }

    // ------------------------------------------------------------------ the file

    /// <summary>Reads the settings; missing keys keep their defaults, unknown keys are ignored. 0.1 settings
    /// (<c>model</c>, <c>api_key_env: DEEPSEEK_API_KEY</c>) still work.</summary>
    public static Config Load(string? path = null)
    {
        var p = path ?? CompanionPaths.Default().ConfigFile;
        var cfg = new Config();
        if (!File.Exists(p)) return cfg;
        if (PyJson.Parse(TextFiles.Read(p)) is not JsonObject raw) return cfg;
        if (raw.ContainsKey("model") && !raw.ContainsKey("api_model")) raw["api_model"] = raw["model"]?.DeepClone();
        if (raw["api_key_env"] is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() == LegacyKeyEnv)
            raw.Remove("api_key_env"); // 0.1's default: still read as the fallback
        foreach (var (k, node) in raw)
            cfg.Set(k, node);
        return cfg;
    }

    /// <summary>Writes every setting (the layout earlier versions wrote: <c>json.dumps</c> with indent 2, in declaration order).</summary>
    public string Save(string? path = null)
    {
        var p = path ?? CompanionPaths.Default().ConfigFile;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(p))!);
        TextFiles.Write(p, PyJson.Dumps(ToJson(), indent: 2) + "\n");
        return p;
    }

    /// <summary>Every setting under its file key, in the file's order.</summary>
    public JsonObject ToJson() => new()
    {
        ["ptt"] = Strs(Ptt), ["hud"] = Strs(Hud), ["read"] = Strs(Read), ["skip"] = Strs(Skip), ["chat"] = Strs(Chat),
        ["mode"] = Mode, ["claude_model"] = ClaudeModel, ["claude_effort"] = ClaudeEffort, ["api_base"] = ApiBase,
        ["api_model"] = ApiModel, ["api_key_env"] = ApiKeyEnv, ["api_params"] = ApiParams?.DeepClone(),
        ["history"] = History, ["stt_model"] = SttModel, ["stt_path"] = SttPath, ["mic"] = Mic, ["voice"] = Voice,
        ["voice_rate"] = VoiceRate, ["voice_pitch"] = VoicePitch, ["voice_volume"] = VoiceVolume,
        ["voice_muted"] = VoiceMuted, ["paused"] = Paused, ["agent"] = Agent, ["agent_model"] = AgentModel,
        ["agent_effort"] = AgentEffort, ["agent_builtin_tools"] = Strs(AgentBuiltinTools),
        ["agent_tools"] = Strs(AgentTools), ["max_jobs"] = MaxJobs, ["job_timeout_s"] = JobTimeoutS,
        ["hud_linger_s"] = HudLingerS, ["in_game"] = InGame, ["jobs_workspace"] = JobsWorkspace,
        ["vesper_cli"] = VesperCli, ["page_port"] = PagePort,
    };

    static JsonArray Strs(List<string> l) => new(l.Select(s => (JsonNode?)s).ToArray());

    /// <summary>Sets one setting by its file key (a value of the wrong kind is ignored). False for an unknown key.</summary>
    public bool Set(string key, JsonNode? v)
    {
        try
        {
            switch (key)
            {
                case "ptt": Ptt = Keys(v) ?? Ptt; break;
                case "hud": Hud = Keys(v) ?? Hud; break;
                case "read": Read = Keys(v) ?? Read; break;
                case "skip": Skip = Keys(v) ?? Skip; break;
                case "chat": Chat = Keys(v) ?? Chat; break;
                case "mode": Mode = Text(v) ?? Mode; break;
                case "claude_model": ClaudeModel = Text(v) ?? ClaudeModel; break;
                case "claude_effort": ClaudeEffort = Text(v) ?? ClaudeEffort; break;
                case "api_base": ApiBase = Text(v) ?? ApiBase; break;
                case "api_model": ApiModel = Text(v) ?? ApiModel; break;
                case "api_key_env": ApiKeyEnv = Text(v) ?? ApiKeyEnv; break;
                case "api_params": ApiParams = v is JsonObject o ? (JsonObject)o.DeepClone() : null; break;
                case "history": History = (int)Py.Float(v); break;
                case "stt_model": SttModel = Text(v) ?? SttModel; break;
                case "stt_path": SttPath = Text(v) ?? SttPath; break;
                case "mic": Mic = Text(v) ?? Mic; break;
                case "voice": Voice = Text(v) ?? Voice; break;
                case "voice_rate": VoiceRate = v is JsonValue r && r.GetValueKind() == JsonValueKind.Number ? Py.Str(v) : Text(v) ?? VoiceRate; break;
                case "voice_pitch": VoicePitch = Text(v) ?? VoicePitch; break;
                case "voice_volume": VoiceVolume = Py.Float(v); break;
                case "voice_muted": VoiceMuted = Py.Truthy(v); break;
                case "paused": Paused = Py.Truthy(v); break;
                case "agent": Agent = Text(v) ?? Agent; break;
                case "agent_model": AgentModel = Text(v) ?? AgentModel; break;
                case "agent_effort": AgentEffort = Text(v) ?? AgentEffort; break;
                case "agent_builtin_tools": AgentBuiltinTools = Keys(v) ?? AgentBuiltinTools; break;
                case "agent_tools": AgentTools = Keys(v) ?? AgentTools; break;
                case "max_jobs": MaxJobs = (int)Py.Float(v); break;
                case "job_timeout_s": JobTimeoutS = (int)Py.Float(v); break;
                case "hud_linger_s": HudLingerS = Py.Float(v); break;
                case "in_game": InGame = Py.Truthy(v); break;
                case "jobs_workspace": JobsWorkspace = Text(v) ?? JobsWorkspace; break;
                case "vesper_cli": VesperCli = Text(v) ?? VesperCli; break;
                case "page_port": PagePort = (int)Py.Float(v); break;
                default: return false;
            }
        }
        catch (Exception e) when (e is PyValueError or PyTypeError)
        {
            // the wrong kind of value: the setting keeps what it had
        }
        return true;
    }

    static string? Text(JsonNode? v) => v is JsonValue s && s.GetValueKind() == JsonValueKind.String ? s.GetValue<string>() : null;

    // A key list may be written as one string ("ptt": "MOUSE5").
    static List<string>? Keys(JsonNode? v) => v switch
    {
        JsonArray a => a.Select(Py.Str).ToList(),
        JsonValue s when s.GetValueKind() == JsonValueKind.String => [s.GetValue<string>()],
        _ => null,
    };

    // ------------------------------------------------------------------ how she talks

    /// <summary>The endpoint's key: the environment variable, else the credential store's key for this endpoint's
    /// host. A key stored for one host is never sent to another; 0.1's DeepSeek key (its credential entry,
    /// DEEPSEEK_API_KEY) counts only while the endpoint is DeepSeek's.</summary>
    /// <param name="envKeyBase">The endpoint the environment variable's key is for: the api_base she started with.
    /// The variable names no host, so it follows the same rule as a stored key: it goes only to that endpoint's host,
    /// never to another base a settings change (or the settings page's test) points at. Null: this config's own.</param>
    public string? ApiKey(ICredentialStore? store = null, Func<string, string?>? env = null, string? envKeyBase = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        if (!string.IsNullOrEmpty(ApiKeyEnv) && env(ApiKeyEnv) is { Length: > 0 } k
            && (envKeyBase is null || Endpoints.SameHost(envKeyBase, ApiBase))) return k;
        var deepseek = Endpoints.IsDeepseek(ApiBase);
        try
        {
            store ??= WindowsCredentialStore.Default;
            string[] users = deepseek ? [Endpoints.KeyUser(ApiBase), KeyringLegacy] : [Endpoints.KeyUser(ApiBase)];
            foreach (var user in users)
                if (store.Get(user) is { Length: > 0 } stored) return stored;
        }
        catch (Exception)
        {
            // no credential store here (not Windows, a broken vault): the environment still counts
        }
        return deepseek && env(LegacyKeyEnv) is { Length: > 0 } legacy ? legacy : null;
    }

    /// <summary>The Anthropic API key Claude Code runs on, for her chat and her jobs: the one stored in the credential
    /// store, else null (Claude Code then uses ANTHROPIC_API_KEY from the environment, or its own sign-in).
    /// Anthropic's terms ask third-party apps to use an API key rather than a Claude subscription.</summary>
    public static string? ClaudeKey(ICredentialStore? store = null)
    {
        try
        {
            return (store ?? WindowsCredentialStore.Default).Get(KeyringAnthropic) is { Length: > 0 } k ? k : null;
        }
        catch (Exception)
        {
            return null; // no credential store here (not Windows, a broken vault)
        }
    }

    /// <summary>Whether Claude Code has an Anthropic API key to run on: a stored one or ANTHROPIC_API_KEY.</summary>
    public static bool ClaudeKeySet(ICredentialStore? store = null, Func<string, string?>? env = null) =>
        ClaudeKey(store) is not null || !string.IsNullOrEmpty((env ?? Environment.GetEnvironmentVariable)(AnthropicKeyEnv));

    /// <summary>"claude" or "api": what <see cref="Mode"/> means now ("auto" picks the endpoint only when its key is set).</summary>
    public string ChatMode(ICredentialStore? store = null, Func<string, string?>? env = null, string? envKeyBase = null) =>
        Mode is "claude" or "api" ? Mode : ApiKey(store, env, envKeyBase) is null ? "claude" : "api";

    /// <summary>The fields every chat request carries besides the model, messages and tools.</summary>
    public JsonObject RequestParams()
    {
        var p = new JsonObject { ["max_tokens"] = 600, ["temperature"] = 0.7 };
        var extra = ApiParams ?? (ApiBase.Contains("deepseek", StringComparison.OrdinalIgnoreCase)
            ? new JsonObject { ["thinking"] = new JsonObject { ["type"] = "disabled" } }
            : new JsonObject());
        foreach (var (k, v) in extra)
        {
            if (v is null) p.Remove(k);
            else p[k] = v.DeepClone();
        }
        return p;
    }

    /// <summary>The speech-to-text model folder to use: <see cref="SttPath"/>, or Voice Operator's copy when it is
    /// there and the model is the default one; null: the model store's own copy.</summary>
    public string? ResolvedSttPath()
    {
        if (SttPath.Length > 0) return SttPath;
        var vo = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", "VoiceOperator", "models",
            "parakeet-tdt-0.6b-v3-int8");
        return SttModel == "nemo-parakeet-tdt-0.6b-v3" && File.Exists(Path.Combine(vo, "encoder-model.int8.onnx")) ? vo : null;
    }

    // ------------------------------------------------------------------ live settings

    /// <summary>The live settings in <paramref name="changes"/>, checked and kept in range (<c>voice_rate</c> as
    /// "+N%"), in the order given. Throws <see cref="PyValueError"/> or <see cref="PyTypeError"/> for a value that is not a number.</summary>
    public static JsonObject ClampLive(IEnumerable<KeyValuePair<string, JsonNode?>> changes)
    {
        var o = new JsonObject();
        foreach (var (k, v) in changes)
        {
            if (!LiveSettings.Contains(k) || v is null) continue;
            switch (k)
            {
                case "voice_volume":
                    o[k] = Py.Round(Math.Max(0.0, Math.Min(1.5, Py.Float(v))), 2);
                    break;
                case "voice_rate":
                    var pct = v is JsonValue n && n.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False
                        ? Py.Float(v)
                        : Py.Float(Py.Str(v).Trim().TrimEnd('%'));
                    var r = Py.Round(Math.Max(-50.0, Math.Min(100.0, pct)));
                    o[k] = (r >= 0 ? "+" : "") + r.ToString(CultureInfo.InvariantCulture) + "%";
                    break;
                case "voice_muted" or "paused":
                    o[k] = v is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False
                        ? b.GetValue<bool>()
                        : Py.Str(v).ToLowerInvariant() is "1" or "true" or "yes" or "on";
                    break;
                case "hud_linger_s":
                    o[k] = Py.Round(Math.Max(3.0, Math.Min(120.0, Py.Float(v))), 1);
                    break;
            }
        }
        return o;
    }

    /// <summary>"+8%" -> 8.0 (0 when it is not a number).</summary>
    public static double RatePct(string rate)
    {
        try
        {
            return Py.Float(rate.Trim().TrimEnd('%'));
        }
        catch (PyValueError)
        {
            return 0.0;
        }
    }

    /// <summary>Writes only these live settings into the settings file (keeps whatever else is there).</summary>
    public static string SaveLive(IEnumerable<KeyValuePair<string, JsonNode?>> changes, string? path = null)
    {
        var p = path ?? CompanionPaths.Default().ConfigFile;
        lock (FileGate)
        {
            JsonObject raw = [];
            if (File.Exists(p))
            {
                try
                {
                    raw = PyJson.Parse(TextFiles.Read(p)) as JsonObject ?? [];
                }
                catch (JsonException)
                {
                    raw = [];
                }
            }
            foreach (var (k, v) in ClampLive(changes))
                raw[k] = v?.DeepClone();
            WriteRaw(raw, p);
        }
        return p;
    }

    /// <summary>Changes settings by their file key in the settings file and keeps every other key there (unknown
    /// ones too), as <see cref="SaveLive"/> does for the live ones. Values are taken as <see cref="Set"/> takes them;
    /// check them first.</summary>
    public static string SaveKeys(IEnumerable<KeyValuePair<string, JsonNode?>> changes, string? path = null)
    {
        var p = path ?? CompanionPaths.Default().ConfigFile;
        lock (FileGate)
        {
            JsonObject raw = [];
            if (File.Exists(p))
            {
                try
                {
                    raw = PyJson.Parse(TextFiles.Read(p)) as JsonObject ?? [];
                }
                catch (JsonException)
                {
                    raw = [];
                }
            }
            var known = new Config().ToJson();
            foreach (var (k, v) in changes)
            {
                if (!known.ContainsKey(k)) throw new ArgumentException($"unknown setting {Py.Repr(k)}");
                raw[k] = v?.DeepClone();
            }
            WriteRaw(raw, p);
        }
        return p;
    }

    static void WriteRaw(JsonObject raw, string p)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(p))!);
        var tmp = Path.ChangeExtension(p, ".json.tmp");
        TextFiles.Write(tmp, PyJson.Dumps(raw, indent: 2) + "\n");
        File.Move(tmp, p, overwrite: true);
    }

    /// <summary>The value of a live setting now (for "changed?" checks), by its file key.</summary>
    internal JsonNode? Live(string key) => key switch
    {
        "voice_volume" => VoiceVolume,
        "voice_rate" => VoiceRate,
        "voice_muted" => VoiceMuted,
        "hud_linger_s" => HudLingerS,
        "paused" => Paused,
        _ => null,
    };
}

/// <summary>Chat endpoints: hosts, which credential entry holds a key, which need none.</summary>
public static class Endpoints
{
    /// <summary>The URL's host name in lower case ("" when it has none), like <c>urlparse(url).hostname</c>.</summary>
    public static string Host(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.IsFile || string.IsNullOrEmpty(u.Host)) return "";
        return u.Host.Trim('[', ']').ToLowerInvariant();
    }

    /// <summary>Both URLs name the same host (where a key may go).</summary>
    public static bool SameHost(string a, string b)
    {
        var ha = Host(a);
        return ha.Length > 0 && ha == Host(b);
    }

    /// <summary>Why <paramref name="url"/> cannot be her chat endpoint, or null. An http(s) URL with a host, and https
    /// unless the server is on this PC or the LAN: the key and the conversation go with every request, never in
    /// clear text across the internet.</summary>
    public static string? BaseProblem(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Host.Length == 0)
            return "api_base is an http(s) URL, e.g. https://api.deepseek.com";
        if (u.Scheme == "http" && !IsLocal(url))
            return $"api_base {url} is plain http: the key would cross the internet in clear text (use https; http only " +
                   "for a server on this PC or your network)";
        return null;
    }

    public static bool IsDeepseek(string url)
    {
        var host = Host(url);
        return host == "deepseek.com" || host.EndsWith(".deepseek.com", StringComparison.Ordinal);
    }

    /// <summary>The credential entry of an endpoint's key: one per host.</summary>
    public static string KeyUser(string apiBase)
    {
        var host = Host(apiBase);
        return $"{Config.KeyringApi}:{(host.Length > 0 ? host : apiBase)}";
    }

    /// <summary>A server on this PC or the LAN (Ollama, LM Studio, llama.cpp...): those usually take no key.</summary>
    public static bool IsLocal(string url)
    {
        var host = Host(url);
        if (Ip(host) is { } ip) return PrivateOrLocal(ip);
        return host == "localhost" || host.EndsWith(".local") || host.EndsWith(".lan") || host.EndsWith(".internal")
               || (host.Length > 0 && !host.Contains('.'));
    }

    static readonly Regex Dotted = new(@"^\d{1,3}(\.\d{1,3}){3}$");

    // Python's ip_address takes only a dotted quad or an IPv6 address ("1234" is a host name to it).
    static IPAddress? Ip(string host) =>
        (Dotted.IsMatch(host) || host.Contains(':')) && IPAddress.TryParse(host, out var ip) ? ip : null;

    // ipaddress's is_private, is_loopback or is_link_local.
    static bool PrivateOrLocal(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        if (b.Length == 4)
        {
            return b[0] is 0 or 10 or 127 || b[0] >= 240
                   || (b[0] == 169 && b[1] == 254) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                   || (b[0] == 192 && b[1] == 168) || (b[0] == 192 && b[1] == 0 && b[2] == 2)
                   || (b[0] == 192 && b[1] == 0 && b[2] == 0 && (b[3] < 8 || b[3] is 170 or 171))
                   || (b[0] == 198 && (b[1] & 0xFE) == 18) || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                   || (b[0] == 203 && b[1] == 0 && b[2] == 113);
        }
        return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.Equals(IPAddress.IPv6None)
               || (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8); // 2001:db8::/32, documentation
    }
}
