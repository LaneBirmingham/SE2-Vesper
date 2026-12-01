using System.Text;
using SE2Launcher.Core;

namespace SE2Launcher.Tests;

public sealed class FakeMachine : IMachine
{
    public Dictionary<string, string> Vars { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Registry { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<RunningProcess>> Procs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, byte[]> Shm { get; } = new();

    public required string LocalAppData { get; init; }
    public required string RoamingAppData { get; init; }
    public DateTimeOffset Now { get; set; } = new(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);

    public string? Env(string name) => Vars.GetValueOrDefault(name);
    public string? RegistryString(string key, string value) => Registry.GetValueOrDefault(key + "|" + value);
    public IReadOnlyList<RunningProcess> Processes(string name) => Procs.GetValueOrDefault(name) ?? [];
    public bool IsAlive(int pid) => Procs.Values.Any(l => l.Any(p => p.Pid == pid));
    public byte[]? ReadSharedMemory(string name, int size) => Shm.TryGetValue(name, out var b) ? b : null;

    public void Run(string name, int pid, DateTimeOffset? started = null) =>
        (Procs.TryGetValue(name, out var l) ? l : Procs[name] = []).Add(new RunningProcess(pid, started ?? Now.AddMinutes(-5)));

    public static byte[] Channel(string json, int size = 512)
    {
        var b = new byte[size];
        Encoding.UTF8.GetBytes(json).CopyTo(b, 0);
        return b;
    }
}

/// <summary>A throwaway PC: Steam with a second library holding SE2, VBind's AppData, a source checkout.</summary>
public sealed class World : IDisposable
{
    public World()
    {
        Root = Directory.CreateTempSubdirectory("se2launcher-").FullName;
        SteamRoot = Dir("Steam");
        Library = Dir("Library");
        GameRoot = Dir(@"Library\steamapps\common\SpaceEngineers2");
        Dir(@"Library\steamapps\common\SpaceEngineers2\GameData");
        Write(@"Library\steamapps\common\SpaceEngineers2\Game2\SpaceEngineers2.dll", "x");
        Write(@"Library\steamapps\common\SpaceEngineers2\Game2\SpaceEngineers2.runtimeconfig.json",
            """{"runtimeOptions":{"configProperties":{"DEV_PLUGINS":"..\\Game2.ContentBuilder\\Game2.ContentBuilder.csproj"}}}""");
        Write(@"Steam\steam.exe", "x");
        Write(@"Steam\steamapps\libraryfolders.vdf", $$"""
            "libraryfolders"
            {
                "0" { "path" "{{Esc(SteamRoot)}}" "apps" { "228980" "1" } }
                "1"
                {
                    "path"		"{{Esc(Library)}}"   // second drive
                    "apps" { "1133870" "123" }
                }
            }
            """);
        Write(@"Library\steamapps\appmanifest_1133870.acf", """
            "AppState"
            {
                "appid"		"1133870"
                "name"		"Space Engineers 2"
                "installdir"		"SpaceEngineers2"
                "buildid"		"26536832"
            }
            """);
        Machine = new FakeMachine { LocalAppData = Dir("Local"), RoamingAppData = Dir("Roaming") };
        Machine.Registry[@"HKCU\Software\Valve\Steam|SteamPath"] = SteamRoot.Replace('\\', '/');
        RepoRoot = Dir("repo");
        Write(@"repo\SE2Vesper\SE2Vesper.slnx", "<Solution />");
    }

    public string Root { get; }
    public string SteamRoot { get; }
    public string Library { get; }
    public string GameRoot { get; }
    public string RepoRoot { get; }
    public FakeMachine Machine { get; }

    public GameInstall Game => new(GameRoot, "26536832");

    public string Dir(string rel) => Directory.CreateDirectory(Path.Combine(Root, rel)).FullName;

    public string Write(string rel, string text)
    {
        string p = Path.Combine(Root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    public static string Esc(string s) => s.Replace("\\", "\\\\");

    public void InstallVesper()
    {
        foreach (string f in Core.Plugins.VesperLinkPlugin.Files)
            Write($@"repo\SE2Vesper\bin\Deploy\{f}", "dll " + f);
    }

    public string VBindIntegration(string? testedBuild = "26536832", string installedBuild = "26536832", bool installed = true)
    {
        Write(@"Local\VBind\vbind-app.exe", "x");
        string dir = Dir(@"Roaming\VBind\integrations\space-engineers-2");
        string tested = testedBuild is null ? "" : $"\"tested_builds\": [\"{testedBuild}\"],";
        File.WriteAllText(Path.Combine(dir, "integration.json"), $$"""
            {
              "vbind_integration": 1, "id": "space-engineers-2", "name": "Space Engineers 2",
              "game": { "name": "Space Engineers 2", "steam_app_id": 1133870, {{tested}} "exe": "SpaceEngineers2.exe" },
              "source": { "version": "0.4.3" },
              "channels": { "status": { "shared_memory": "Local\\Kontrol_AdapterStatus_space-engineers-2", "size": 512, "state": "/state",
                "ok_states": ["Active"], "updated_ms": "/timestampUnixMilliseconds", "stale_after_ms": 5000,
                "messages": ["/errorTitle", "/errorMessage"] } },
              "launch": { "args": ["-plugins:{game_dir}\\Game2\\Kontrol.Adapters.SpaceEngineers2.dll"] }
            }
            """);
        Write(@"Roaming\VBind\settings.json", """{"active_profile": "se2-hosas"}""");
        if (installed)
        {
            string adapter = Write(@"Library\steamapps\common\SpaceEngineers2\Game2\Kontrol.Adapters.SpaceEngineers2.dll", "x");
            string sdk = Write(@"Library\steamapps\common\SpaceEngineers2\Game2\Kontrol.Sdk.dll", "x");
            File.WriteAllText(Path.Combine(dir, "installed.json"), $$"""
                { "game_dir": "{{Esc(GameRoot)}}", "build_id": "{{installedBuild}}",
                  "files": [ { "path": "{{Esc(adapter)}}" }, { "path": "{{Esc(sdk)}}" } ] }
                """);
        }
        return dir;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, true);
        }
        catch (IOException)
        {
        }
    }
}
