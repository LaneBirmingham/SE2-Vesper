using SE2Launcher.Core;
using SE2Launcher.Core.Plugins;

namespace SE2Launcher.Tests;

public class VesperLinkTests
{
    private static PluginReport Inspect(World w, GameState? state = null, bool selected = true) =>
        new VesperLinkPlugin().Inspect(new LauncherContext(w.Machine, w.Game, w.RepoRoot), state ?? GameState.Closed, selected);

    [Fact]
    public void Not_built_cannot_load_and_offers_a_build()
    {
        using var w = new World();
        var r = Inspect(w);
        Assert.False(r.Loadable);
        Assert.Contains(r.Notes, n => n.Level == Level.Error);
        var a = Assert.Single(r.Actions);
        Assert.Equal("install", a.Id);
        Assert.True(a.NeedsGameClosed);
    }

    [Fact]
    public void Deployed_loads_the_loader_from_the_deploy_folder()
    {
        using var w = new World();
        w.InstallVesper();
        var r = Inspect(w);
        Assert.Equal(Path.Combine(w.RepoRoot, "SE2Vesper", "bin", "Deploy", "SE2Vesper.Loader.dll"), r.EntryDll);
        Assert.DoesNotContain(r.Notes, n => n.Level >= Level.Warn);
        Assert.Null(r.Live);
    }

    [Fact]
    public void The_old_install_in_the_game_folder_is_pointed_out()
    {
        using var w = new World();
        w.InstallVesper();
        w.Write(@"Library\steamapps\common\SpaceEngineers2\VesperLink\VesperLink.dll", "old");
        Assert.Contains(Inspect(w).Notes, n => n.Level == Level.Info && n.Text.Contains("old Vesper Link install"));
    }

    [Fact]
    public void Her_settings_page_shows_while_she_is_up_in_game()
    {
        using var w = new World();
        w.InstallVesper();
        string home = w.Dir("vesper-home");
        w.Machine.Vars["SE2_VESPER_HOME"] = home;
        Assert.DoesNotContain(Inspect(w).Actions, a => a.Id == "open-settings"); // the game is not running

        w.Machine.Run("SpaceEngineers2", 4242);
        var state = GameState.Read(w.Machine);
        File.WriteAllText(Path.Combine(home, "companion.pid"), """{"pid": 4242}""");
        string page = Path.Combine(home, "settings_page.json");
        File.WriteAllText(page, """{"url": "http://127.0.0.1:41987/abc/", "pid": 4242, "started": 1.0}""");
        var r = Inspect(w, state);
        Assert.Contains(r.Notes, n => n.Level == Level.Ok && n.Text.Contains("Vesper is up"));
        var open = Assert.Single(r.Actions, a => a.Id == "open-settings");
        Assert.False(open.NeedsGameClosed);
        Assert.Equal("http://127.0.0.1:41987/abc/", VesperLinkPlugin.SettingsPage(w.Machine));
        Assert.DoesNotContain(r.Notes, n => n.Text.Contains("outside the game")); // her pid is the game's

        File.WriteAllText(page, """{"url": "http://127.0.0.1:41987/abc/", "pid": 999}"""); // left by a crashed game
        Assert.DoesNotContain(Inspect(w, state).Actions, a => a.Id == "open-settings");
        File.WriteAllText(page, """{"url": "https://example.com/", "pid": 4242}"""); // only a page on this PC
        Assert.Null(VesperLinkPlugin.SettingsPage(w.Machine));
    }

    [Fact]
    public void A_companion_outside_the_game_is_pointed_out()
    {
        using var w = new World();
        w.InstallVesper();
        string home = w.Dir("vesper-home");
        w.Machine.Vars["SE2_VESPER_HOME"] = home;
        File.WriteAllText(Path.Combine(home, "companion.pid"), """{"pid": 777}""");
        Assert.DoesNotContain(Inspect(w).Notes, n => n.Text.Contains("outside the game")); // stale pid
        w.Machine.Run("vesper", 777);
        Assert.Contains(Inspect(w).Notes, n => n.Level == Level.Info && n.Text.Contains("outside the game"));
        Assert.Equal(777, VesperLinkPlugin.CompanionPid(w.Machine));
    }

    [Fact]
    public void A_deploy_without_her_dlls_loads_but_says_she_stays_off()
    {
        using var w = new World();
        w.InstallVesper();
        File.Delete(Path.Combine(w.RepoRoot, "SE2Vesper", "bin", "Deploy", "Vesper.Companion.dll"));
        var r = Inspect(w);
        Assert.True(r.Loadable);
        Assert.Contains(r.Notes, n => n.Level == Level.Warn && n.Text.Contains("Vesper.Companion.dll"));
        Assert.Contains(VesperLinkPlugin.Files, f => f == "sherpa-onnx-c-api.dll");
    }

    [Fact]
    public void SE2_VESPER_PLUGIN_moves_the_plugin_folder()
    {
        using var w = new World();
        string other = w.Dir("elsewhere");
        foreach (string f in VesperLinkPlugin.Files)
            File.WriteAllText(Path.Combine(other, f), "x");
        w.Machine.Vars["SE2_VESPER_PLUGIN"] = other;
        Assert.Equal(Path.Combine(other, "SE2Vesper.Loader.dll"), Inspect(w).EntryDll);
    }

    [Fact]
    public void Kill_switch_and_dev_plugins_are_flagged()
    {
        using var w = new World();
        w.InstallVesper();
        w.Write(@"Roaming\SpaceEngineers2\Vesper\disabled", "x");
        string old = Path.Combine(w.GameRoot, "VesperLink", "VesperLink.dll");
        File.WriteAllText(w.Game.RuntimeConfig,
            """{"runtimeOptions":{"configProperties":{"DEV_PLUGINS":"..\\Game2.ContentBuilder\\Game2.ContentBuilder.csproj;""" + World.Esc(old) + "\"}}}");
        var r = Inspect(w);
        Assert.Equal(2, r.Notes.Count(n => n.Level == Level.Warn));
        Assert.Contains(r.Actions, a => a.Id == "kill-switch-off");
        Assert.Contains(r.Actions, a => a.Id == "dev-plugins-off");
    }

    [Fact]
    public void A_newer_build_offers_an_update()
    {
        using var w = new World();
        w.InstallVesper();
        string build = VesperLinkPlugin.BuildDir(w.RepoRoot)!;
        Directory.CreateDirectory(build);
        foreach (string f in VesperLinkPlugin.Files)
        {
            File.WriteAllText(Path.Combine(build, f), "newer build " + f);
            File.SetLastWriteTimeUtc(Path.Combine(build, f), DateTime.UtcNow.AddMinutes(5));
        }
        var r = Inspect(w);
        Assert.Contains(r.Actions, a => a is { Id: "install", Label: "Update", Primary: true });

        // the deployed copy is the build: nothing to update
        foreach (string f in VesperLinkPlugin.Files)
            File.Copy(Path.Combine(build, f), Path.Combine(w.RepoRoot, "SE2Vesper", "bin", "Deploy", f), true);
        Assert.Contains(Inspect(w).Actions, a => a is { Id: "install", Label: "Rebuild" });
    }

    [Fact]
    public void Live_status_reads_the_plugin_status_file()
    {
        using var w = new World();
        w.InstallVesper();
        w.Machine.Run("SpaceEngineers2", 4242);
        var state = GameState.Read(w.Machine);
        string status = Path.Combine(w.Dir(@"Roaming\SpaceEngineers2\Vesper"), "status.json");

        Assert.Equal("Not loaded in this game session", Inspect(w, state).Live!.Text); // 5 min in and no status file
        Assert.Equal(Level.Info, Inspect(w, state, selected: false).Live!.Level); // expected when switched off
        File.WriteAllText(status, """{"version":"0.1.0","pid":4242,"world_loaded":false,"ticks":10}""");
        Assert.Equal("Loaded - waiting for a world", Inspect(w, state).Live!.Text);
        File.WriteAllText(status, """{"pid":4242,"world_loaded":true,"world":"Outpost","missions":[{"state":"running"},{"state":"completed"}]}""");
        Assert.Equal("Linked to \"Outpost\" - 1 mission running", Inspect(w, state).Live!.Text);

        // a status file left by a crashed session does not count
        File.WriteAllText(status, """{"pid":999,"world_loaded":true}""");
        Assert.NotEqual(Level.Ok, Inspect(w, state).Live!.Level);
    }

    [Fact]
    public void Status_is_quiet_while_the_game_starts_and_reports_failures()
    {
        using var w = new World();
        w.InstallVesper();
        w.Machine.Run("SpaceEngineers2", 1, w.Machine.Now.AddSeconds(-20));
        var state = GameState.Read(w.Machine);
        Assert.Equal("Waiting for the plugin to start", Inspect(w, state).Live!.Text);

        w.Machine.Procs.Clear();
        w.Machine.Run("SpaceEngineers2", 1, DateTimeOffset.Now.AddMinutes(-10));
        w.Machine.Now = DateTimeOffset.Now;
        state = GameState.Read(w.Machine);
        w.Write(@"Roaming\SpaceEngineers2\Vesper\Vesper_20261201_120000_1.log", "x\nVesper Link failed to start, it is off for this session:\n");
        var live = Inspect(w, state).Live!;
        Assert.Equal(Level.Error, live.Level);
        Assert.Contains("Vesper_20261201_120000_1.log", live.Text);

        w.Write(@"Roaming\SpaceEngineers2\Vesper\loader.log", "x [loader] Vesper failed to load and is off for this session:\n");
        Assert.Contains("loader.log", Inspect(w, state).Live!.Text);
    }

    [Fact]
    public async Task The_checkouts_vesper_cmd_runs_from_any_folder_name()
    {
        // Build / Update / Rebuild run <repo>\vesper.cmd through cmd.exe: a stand-in that echoes its arguments
        using var w = new World();
        string repo = w.Dir(@"Program Files (x86)\R&D checkout");
        string shim = Path.Combine(repo, "vesper.cmd");
        File.WriteAllText(shim, "@echo off\r\necho args: %*\r\nexit /b 3\r\n");
        var lines = new List<string>();
        var e = await Assert.ThrowsAsync<CommandFailed>(() =>
            CommandRunner.RunAsync("cmd.exe", VesperLinkPlugin.CmdLine(shim, "link install --no-enable"), "vesper.cmd link install --no-enable", repo, lines.Add, CancellationToken.None));
        Assert.Contains("args: link install --no-enable", lines);
        Assert.Contains("exited with code 3", e.Message);
    }
}

public class VBindTests
{
    private const string StatusShm = @"Local\Kontrol_AdapterStatus_space-engineers-2";

    private static PluginReport Inspect(World w, GameState? state = null) =>
        new VBindPlugin().Inspect(new LauncherContext(w.Machine, w.Game, w.RepoRoot), state ?? GameState.Closed, true);

    [Fact]
    public void Without_vbind_it_cannot_load()
    {
        using var w = new World();
        var r = Inspect(w);
        Assert.False(r.Loadable);
        Assert.Contains("not installed", r.Notes.Single().Text);
    }

    [Fact]
    public void Entry_dll_comes_from_the_integration_launch_args()
    {
        using var w = new World();
        w.VBindIntegration();
        var r = Inspect(w);
        Assert.Equal(Path.Combine(w.GameRoot, "Game2", "Kontrol.Adapters.SpaceEngineers2.dll"), r.EntryDll);
        Assert.Equal("0.4.3", r.Version);
        Assert.DoesNotContain(r.Notes, n => n.Level >= Level.Warn);
        Assert.Contains(r.Actions, a => a.Id == "start-vbind"); // VBind app not running
    }

    [Fact]
    public void Adapter_not_in_the_game_offers_install()
    {
        using var w = new World();
        w.VBindIntegration(installed: false);
        var r = Inspect(w);
        Assert.False(r.Loadable);
        Assert.Contains(r.Actions, a => a is { Id: "install", NeedsGameClosed: true });
    }

    [Fact]
    public void Game_updates_are_flagged()
    {
        using var w = new World();
        w.VBindIntegration(testedBuild: "1", installedBuild: "2");
        var r = Inspect(w);
        Assert.Equal(2, r.Notes.Count(n => n.Level == Level.Warn));
        Assert.Contains(r.Actions, a => a.Label == "Reinstall adapter");
        Assert.True(r.Loadable); // still loads: it may well work
    }

    [Fact]
    public void Running_vbind_shows_the_profile()
    {
        using var w = new World();
        w.VBindIntegration();
        w.Machine.Run("vbind-app", 5);
        var r = Inspect(w);
        Assert.Contains(r.Notes, n => n.Text.Contains("se2-hosas"));
        Assert.DoesNotContain(r.Actions, a => a.Id == "start-vbind");
    }

    [Fact]
    public void Live_status_reads_the_adapter_shared_memory()
    {
        using var w = new World();
        w.VBindIntegration();
        w.Machine.Run("SpaceEngineers2", 1);
        var state = GameState.Read(w.Machine);
        long now = w.Machine.Now.ToUnixTimeMilliseconds();

        Assert.Equal(Level.Info, Inspect(w, state).Live!.Level);
        w.Machine.Shm[StatusShm] = FakeMachine.Channel($$"""{"state":"Active","timestampUnixMilliseconds":{{now}}}""");
        Assert.Equal(Level.Ok, Inspect(w, state).Live!.Level);
        w.Machine.Shm[StatusShm] = FakeMachine.Channel($$"""{"state":"WaitingForCockpit","timestampUnixMilliseconds":{{now}},"errorTitle":""}""");
        Assert.Equal("Adapter: waiting for cockpit", Inspect(w, state).Live!.Text);
        w.Machine.Shm[StatusShm] = FakeMachine.Channel($$"""{"state":"Error","timestampUnixMilliseconds":{{now}},"errorTitle":"Hook failed","errorMessage":"cockpit type changed"}""");
        var err = Inspect(w, state).Live!;
        Assert.Equal(Level.Error, err.Level);
        Assert.Contains("Hook failed. cockpit type changed", err.Text);
        w.Machine.Shm[StatusShm] = FakeMachine.Channel($$"""{"state":"Active","timestampUnixMilliseconds":{{now - 60_000}}}""");
        Assert.Equal("Adapter idle", Inspect(w, state).Live!.Text);
    }

    [Fact]
    public void Real_shared_memory_is_read_back()
    {
        string name = $@"Local\SE2Launcher_Test_{Environment.ProcessId}";
        Assert.Null(new RealMachine().ReadSharedMemory(name, 16));
        using var mmf = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(name, 16);
        using (var v = mmf.CreateViewAccessor())
            v.WriteArray(0, new byte[] { 123, 125 }, 0, 2);
        Assert.Equal("{}", System.Text.Encoding.UTF8.GetString(new RealMachine().ReadSharedMemory(name, 16)!, 0, 2));
    }
}

public class LaunchPlanTests
{
    private static PluginReport Loadable(string id, string dll) => new() { Id = id, EntryDll = dll };

    [Fact]
    public void All_plugins_ride_in_one_plugins_argument()
    {
        using var w = new World();
        var steam = Steam.Find(w.Machine)!;
        var plan = LaunchPlan.Build(steam, w.Game, GameState.Closed,
            [Loadable("vesper-link", @"E:\SE2-Vesper\SE2Vesper\bin\Deploy\SE2Vesper.Loader.dll"), Loadable("vbind", @"F:\SE2\Game2\Kontrol.dll")], null);
        Assert.True(plan.CanLaunch);
        Assert.Equal(steam.Exe, plan.FileName);
        Assert.Equal(["-applaunch", "1133870", @"-plugins:E:\SE2-Vesper\SE2Vesper\bin\Deploy\SE2Vesper.Loader.dll;F:\SE2\Game2\Kontrol.dll"], plan.Args);
    }

    [Fact]
    public void No_plugins_is_a_plain_steam_launch()
    {
        using var w = new World();
        var plan = LaunchPlan.Build(Steam.Find(w.Machine), w.Game, GameState.Closed, [], null);
        Assert.Equal(["-applaunch", "1133870"], plan.Args);
        Assert.Equal("steam -applaunch 1133870", plan.CommandLine);
    }

    [Fact]
    public void Blocks_a_second_launch_missing_steam_and_unloadable_plugins()
    {
        using var w = new World();
        var running = new GameState(true, 1, null);
        Assert.False(LaunchPlan.Build(Steam.Find(w.Machine), w.Game, running, [], null).CanLaunch);
        Assert.False(LaunchPlan.Build(null, w.Game, GameState.Closed, [], null).CanLaunch);
        Assert.False(LaunchPlan.Build(Steam.Find(w.Machine), w.Game, GameState.Closed, [new PluginReport { Id = "x" }], null).CanLaunch);
    }

    [Fact]
    public void Duplicates_collapse_and_steam_plugins_option_warns()
    {
        using var w = new World();
        var plan = LaunchPlan.Build(Steam.Find(w.Machine), w.Game, GameState.Closed,
            [Loadable("a", @"C:\x\a.dll;C:\x\b.dll"), Loadable("b", @"c:\X\A.dll")], "-plugins:old.dll -skipintro");
        Assert.Equal(2, plan.Plugins.Count);
        Assert.Single(plan.Warnings);
        Assert.True(plan.CanLaunch);
    }
}
