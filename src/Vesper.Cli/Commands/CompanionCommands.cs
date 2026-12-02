using System.Text;
using Vesper.Cli.Args;
using Vesper.Companion;
using Vesper.Companion.Brains;
using Vesper.Companion.Jobs;
using Vesper.Companion.Settings;
using Vesper.Companion.Speech;
using Vesper.Core.Json;
using PyJson = Vesper.Core.Json.PyJson;
using Vesper.Core.Link;
using Her = Vesper.Companion.Companion;
using Config = Vesper.Companion.Config;

namespace Vesper.Cli.Commands;

/// <summary><c>vesper companion</c>: run Vesper (push-to-talk, HUD, voice), set her up, or ask her something from the
/// terminal (Python: companion/commands.py).</summary>
public static class CompanionCommands
{
    internal static void Register(SubParsers sub)
    {
        var p = sub.Add("companion", "Vesper herself: push-to-talk voice companion with an in-game HUD",
            "Vesper, the voice companion: hold the talk key in game, speak; she answers and puts real work on labelled " +
            "background jobs (shown on the in-game HUD).");
        var g = p.AddSubparsers("companion_cmd", "ACTION");

        var sp = g.Add("run", "start Vesper (microphone, voice, HUD); also reads typed lines");
        sp.Add("--ptt", help: "push-to-talk key for this run (default from settings: F3)");
        sp.Add("--voice", help: "her voice (vesper companion voices lists them), or off");
        sp.Add("--no-voice", kind: ArgKind.StoreTrue, help: "HUD text only");
        sp.Add("--no-mic", kind: ArgKind.StoreTrue, help: "typed input only");
        sp.SetDefault("fn", (CommandFn)Run);

        sp = g.Add("ask", "say something to Vesper from the terminal and wait for her (and her jobs)");
        sp.Add("text", nargs: Nargs.OneOrMore);
        sp.Add("--speak", kind: ArgKind.StoreTrue, help: "also speak the answer");
        sp.SetDefault("fn", (CommandFn)Ask);

        sp = g.Add("setup", "how she talks (Claude Code or an API), keys, voice, microphone",
            "Shows or changes Vesper's settings. She talks through Claude Code on your Anthropic API key (--mode claude " +
            "--claude-key) or any OpenAI-compatible chat endpoint (--mode api --api-base URL --api-model NAME --key).");
        sp.Add("--mode", choices: [.. Config.ChatModes], help: "claude: Claude Code; api: an OpenAI-compatible " +
                                                                "endpoint; auto: the endpoint when its key is set");
        sp.Add("--api-base", help: "the endpoint's base URL, e.g. https://api.deepseek.com, https://api.openai.com/v1, " +
                                   "http://localhost:11434/v1");
        sp.Add("--api-model", help: "the endpoint's model name (e.g. deepseek-flash)");
        sp.Add("--claude-model", help: "Claude Code model for her chat (default haiku: the quickest)");
        sp.Add("--key", kind: ArgKind.StoreTrue, help: "prompt for the endpoint's API key (kept in the credential store)");
        sp.Add("--key-file", help: "read the endpoint's API key from a file (an empty file removes it)");
        sp.Add("--claude-key", kind: ArgKind.StoreTrue, help: "prompt for the Anthropic API key Claude Code runs on for her " +
                                                              "chat and jobs (kept in the credential store)");
        sp.Add("--claude-key-file", help: "read the Anthropic API key from a file (an empty file removes it)");
        sp.Add("--json", kind: ArgKind.StoreTrue, help: "print how she talks and what is missing, as JSON");
        sp.Add("--ptt", help: "push-to-talk key(s), comma separated (e.g. F8,MOUSE5)");
        sp.Add("--hud", help: "HUD pin key(s)");
        sp.Add("--read", help: "key(s) that show the full conversation over the screen");
        sp.Add("--skip", help: "key(s) that stop her talking");
        sp.Add("--chat", help: "key that opens a line to type to her in game (one key, no combos)");
        sp.Add("--voice", help: "her voice (vesper companion voices), or off");
        sp.Add("--mic", help: "microphone name (part of it); empty for the default");
        sp.Add("--models", kind: ArgKind.StoreTrue, help: "download the voice and speech-to-text models now");
        sp.SetDefault("fn", (CommandFn)Setup);

        sp = g.Add("window", "the Vesper window: the conversation, type to her, volume and speaking speed");
        sp.Add("--shortcut", kind: ArgKind.StoreTrue, help: "add a 'Vesper Window' Start menu entry instead");
        sp.SetDefault("fn", (CommandFn)Window);

        sp = g.Add("keys", "key names for push-to-talk");
        sp.SetDefault("fn", (CommandFn)Keys);
        sp = g.Add("voices", "list voices");
        sp.Add("--locale", @default: "en-");
        sp.SetDefault("fn", (CommandFn)Voices);
    }

    /// <summary>Where her background jobs run their coding agent and how they call vesper: the settings
    /// (jobs_workspace, vesper_cli), else found from this vesper.exe's folder, the same way the companion inside the
    /// game finds them.</summary>
    static JobCli Jobs(Config cfg) => JobSetup.Resolve(cfg, Install.BaseDir);

    static Action<string, string> Echo(Cli cli) => (who, text) => cli.Print($"{who,8}: {text}");

    /// <summary>Waits for her to stop; a backend that cannot start is Python's SystemExit with its message.</summary>
    static void Wait(Her comp)
    {
        try
        {
            comp.Completion.GetAwaiter().GetResult();
        }
        catch (BrainUnavailableException e)
        {
            throw new SystemExitError(e.Message);
        }
    }

    static void Run(ArgValues a, Cli cli)
    {
        var cfg = Config.Load();
        if (a.Str("ptt") is { } ptt) cfg.Ptt = [ptt];
        if (a.Str("voice") is { } voice) cfg.Voice = voice;
        var echo = Echo(cli);
        var useVoice = !a.Flag("no_voice");
        var useMic = !a.Flag("no_mic");
        using var link = new PipeLink(() => cli.NewLink());
        var comp = new Her(new CompanionOptions
        {
            Config = cfg,
            Link = link,
            Voice = useVoice || useMic ? cli.NewVoice(m => echo("system", m)) : null,
            UseVoice = useVoice,
            UseMicrophone = useMic,
            UseKeys = useMic,
            ReadConsole = true,
            ClaimInstance = true,
            Jobs = Jobs(cfg),
            Log = echo,
        });
        try
        {
            comp.Start();
        }
        catch (AlreadyRunningException e)
        {
            comp.Dispose();
            throw new SystemExitError(e.Message);
        }
        cli.Print("Vesper companion: type to talk too, Ctrl+C to quit");
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true; // a clean stop: her jobs and the Claude Code session end with her
            _ = comp.StopAsync();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            Wait(comp);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            comp.Dispose();
        }
    }

    /// <summary>One exchange from the terminal (no microphone): waits for any job it starts and her answer about it.</summary>
    static void Ask(ArgValues a, Cli cli)
    {
        var cfg = Config.Load();
        var speak = a.Flag("speak");
        var echo = Echo(cli);
        using var link = new PipeLink(() => cli.NewLink());
        var comp = new Her(new CompanionOptions
        {
            Config = cfg,
            Link = link,
            Voice = speak ? cli.NewVoice(m => echo("system", m)) : null,
            UseVoice = speak,
            UseMicrophone = false,
            UseKeys = false,
            Jobs = Jobs(cfg),
            Log = echo,
        });
        try
        {
            comp.StartAsk(string.Join(' ', a.Strs("text")));
            Wait(comp);
        }
        finally
        {
            comp.Dispose();
        }
    }

    static readonly string[] KeySettings = ["ptt", "hud", "read", "skip", "chat"];

    static void Setup(ArgValues a, Cli cli)
    {
        var cfg = Config.Load();
        string[] chat = ["mode", "api_base", "api_model", "claude_model"];
        var changing = a.Flag("key") || a.Str("key_file") is not null || a.Str("mic") is not null || Py.Truthy(a.Str("voice"))
                       || KeySettings.Any(n => Py.Truthy(a.Str(n))) || chat.Any(n => a.Str(n) is not null);
        if (a.Flag("models") && !changing)
        {
            FetchModels(cli, cfg); // --models alone: no settings to show or save
            return;
        }
        // before a key is stored for it: the key goes with every request, so never to a plain-http internet host
        if (a.Str("api_base") is { } apiBase && Endpoints.BaseProblem(apiBase.Trim()) is { } bad) throw new PyValueError(bad);
        foreach (var name in chat)
            if (a.Str(name) is { } v) cfg.Set(name, v.Trim());
        if (a.Str("key_file") is { } keyFile)
        {
            var key = keyFile.Length > 0 ? PyPath.ReadText(keyFile).Trim() : "";
            ApiKeys.Store(key, cfg.ApiBase);
            cli.Print($"API key for {cfg.ApiBase} " + (key.Length > 0 ? "stored in the Windows credential store" : "removed"));
        }
        else if (a.Flag("key"))
        {
            ApiKeys.Store(GetPass(cli, $"API key for {cfg.ApiBase}: "), cfg.ApiBase);
            cli.Print($"API key for {cfg.ApiBase} stored in the Windows credential store");
        }
        if (a.Str("claude_key_file") is { } claudeKeyFile)
        {
            var key = claudeKeyFile.Length > 0 ? PyPath.ReadText(claudeKeyFile).Trim() : "";
            ApiKeys.StoreAnthropic(key);
            cli.Print("Anthropic API key for Claude Code " + (key.Length > 0 ? "stored in the Windows credential store" : "removed"));
        }
        else if (a.Flag("claude_key"))
        {
            ApiKeys.StoreAnthropic(GetPass(cli, "Anthropic API key for Claude Code: "));
            cli.Print("Anthropic API key for Claude Code stored in the Windows credential store");
        }
        foreach (var name in KeySettings)
            if (a.Str(name) is { Length: > 0 } v) cfg.Set(name, new System.Text.Json.Nodes.JsonArray(v.Split(',').Select(k => (System.Text.Json.Nodes.JsonNode?)k.Trim()).ToArray()));
        if (Py.Truthy(a.Str("voice"))) cfg.Voice = a.Str("voice")!;
        if (a.Str("mic") is { } mic) cfg.Mic = mic;
        var path = changing ? cfg.Save() : CompanionPaths.Default().ConfigFile;
        if (a.Flag("models")) FetchModels(cli, cfg);
        var state = (JsonDict)PyJson.Loads(Vesper.Companion.Setup.ChatState(cfg).ToJsonString())!;
        // where her background jobs run and the vesper they call, found from this vesper.exe's folder as the
        // companion in the game finds them from the plugin's (the same folder in the release zip)
        var jobs = Jobs(cfg);
        var jobsCli = jobs.PathDir is { } dir ? Path.Combine(dir, OperatingSystem.IsWindows() ? jobs.Command + ".exe" : jobs.Command) : null;
        state["jobs"] = new JsonDict { ["workspace"] = jobs.Workspace, ["cli"] = jobsCli, ["unavailable"] = jobs.Unavailable };
        if (cli.Json)
        {
            cli.Print(PyJson.Dumps(state, indent: 1));
            return;
        }
        cli.Print($"settings: {path}");
        cli.Print(PyJson.Dumps(new JsonDict
        {
            ["ptt"] = Py.List(cfg.Ptt), ["hud"] = Py.List(cfg.Hud), ["read"] = Py.List(cfg.Read), ["skip"] = Py.List(cfg.Skip),
            ["chat"] = Py.List(cfg.Chat), ["voice"] = cfg.Voice, ["voice_volume"] = cfg.VoiceVolume, ["voice_rate"] = cfg.VoiceRate,
            ["voice_muted"] = cfg.VoiceMuted, ["mic"] = cfg.Mic,
        }, indent: 1));
        cli.Print($"talks through: {Py.Str(Py.Item(state, "talks_through"))}");
        foreach (var problem in Py.Items(Py.Item(state, "problems"))) cli.Print($"  ! {Py.Str(problem)}");
        if (jobs.Unavailable is { } why) cli.Print($"  ! background jobs: {why}");
        else cli.Print($"background jobs: run in {jobs.Workspace} with {jobsCli ?? jobs.Command}");
    }

    /// <summary><c>getpass.getpass</c>: the prompt, then a line typed without echo (a piped line when there is no
    /// console).</summary>
    static string GetPass(Cli cli, string prompt)
    {
        cli.Err.Write(prompt);
        if (Console.IsInputRedirected) return (Console.In.ReadLine() ?? "").TrimEnd('\r', '\n');
        var sb = new StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0) sb.Length--;
            }
            else if (k.KeyChar != '\0')
            {
                sb.Append(k.KeyChar);
            }
        }
        cli.Err.Write("\n");
        return sb.ToString();
    }

    /// <summary>Downloads what speech needs once, so the first push-to-talk in game does not wait: her voice (about
    /// 130 MB) and speech to text (about 490 MB).</summary>
    static void FetchModels(Cli cli, Config cfg)
    {
        var voice = cli.NewVoice(_ => { });
        if (voice is null)
        {
            cli.Print("speech models: not available on this system; typing to her still works");
            return;
        }
        if (cfg.Voice is not ("" or "off"))
        {
            var ok = Load(() => voice.LoadSpeakerAsync(KnownVoice(voice, cfg.Voice), cfg.VoiceRate, (float)cfg.VoiceVolume, null, CancellationToken.None));
            cli.Print("voice model: " + (ok is null ? "ready" : "download failed (she shows text only until it works)"));
        }
        cli.Print("speech-to-text model: loading (downloads once)...");
        var err = Load(() => voice.LoadTranscriberAsync(cfg.SttPath, null, CancellationToken.None));
        cli.Print(err is null ? "speech-to-text model: ready" : $"speech-to-text model: failed ({err.GetType().Name}: {err.Message}); typing to her still works");
    }

    static string KnownVoice(IVoiceFactory f, string voice) =>
        f.Voices().Any(v => string.Equals(v.Id, voice.Trim(), StringComparison.OrdinalIgnoreCase)) ? voice : Her.DefaultVoice;

    static Exception? Load<T>(Func<Task<T>> load) where T : IDisposable
    {
        try
        {
            load().GetAwaiter().GetResult().Dispose();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    static void Window(ArgValues a, Cli cli)
    {
        if (a.Flag("shortcut"))
        {
            cli.Print($"shortcut: {MakeWindowShortcut()}");
            return;
        }
        // Her window is the settings page the companion inside the game serves (the conversation and every setting
        // Python's window had). Only a page on this PC is opened: the file could have been written by anything.
        if (SettingsPageInfo.Read(CompanionPaths.Default()) is { } url && url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal))
        {
            cli.Print($"Vesper's settings page: {url}");
            cli.OpenUrl(url);
            return;
        }
        // Python fell back to its own window here; the C# companion has only the page, so say why there is none
        throw new SystemExitError("Vesper is not running in the game, so her settings page is not up: start the game " +
                                  "with Vesper Link (`vesper link status` says what is missing), or talk to her with " +
                                  "`vesper companion run`");
    }

    /// <summary>A "Vesper Window" Start menu entry running <c>vesper companion window</c> (minimized: the console only
    /// opens the page).</summary>
    static string MakeWindowShortcut()
    {
        var appData = Environment.GetEnvironmentVariable("APPDATA") ?? throw new KeyNotFoundException("APPDATA");
        var lnk = Path.Combine(appData, "Microsoft", "Windows", "Start Menu", "Programs", "Vesper Window.lnk");
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("cannot tell where vesper.exe is");
        // the values go through the environment, so no quoting of paths inside the script
        const string ps = "$s=(New-Object -ComObject WScript.Shell).CreateShortcut($env:LNK); $s.TargetPath=$env:TGT; " +
                          "$s.Arguments=$env:ARGS; $s.WorkingDirectory=$env:WD; $s.WindowStyle=7; " +
                          "$s.Description='Vesper: chat and voice settings'; $s.Save()";
        var psi = new System.Diagnostics.ProcessStartInfo("powershell") { UseShellExecute = false };
        foreach (var x in new[] { "-NoProfile", "-Command", ps }) psi.ArgumentList.Add(x);
        psi.Environment["LNK"] = lnk;
        psi.Environment["TGT"] = exe;
        psi.Environment["ARGS"] = "companion window";
        psi.Environment["WD"] = Path.GetDirectoryName(exe);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"Command '['powershell', '-NoProfile', '-Command', ...]' returned non-zero exit status {p.ExitCode}.");
        return lnk;
    }

    static void Keys(ArgValues a, Cli cli)
    {
        cli.Print(HelpTexts.KeysDoc);
        var c = Config.Load();
        cli.Print($"current: talk {Py.Repr(c.Ptt)}, pin HUD {Py.Repr(c.Hud)}, full text {Py.Repr(c.Read)}, skip voice {Py.Repr(c.Skip)}, " +
                  $"type {Py.Repr(c.Chat)}  ({CompanionPaths.Default().ConfigFile})");
    }

    static void Voices(ArgValues a, Cli cli)
    {
        var f = cli.NewVoice(_ => { });
        var names = (f?.Voices() ?? []).Select(v => v.Id).Order(StringComparer.Ordinal);
        cli.Print("Kokoro (local, quick; a=American b=British, f/m=female/male):");
        cli.Print("  " + string.Join(", ", names.Where(n => n.Length > 0 && n[0] is 'a' or 'b')));
    }
}
