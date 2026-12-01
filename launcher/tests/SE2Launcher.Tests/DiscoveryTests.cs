using SE2Launcher.Core;

namespace SE2Launcher.Tests;

public class DiscoveryTests
{
    [Fact]
    public void Vdf_reads_nested_keys_case_insensitively_and_skips_comments()
    {
        var doc = Vdf.Parse("""
            "Root" { // comment
              "Apps" { "42" { "LaunchOptions" "-a \"b\"" } }
              "flag" "1" [$WIN32]
            }
            """);
        Assert.Equal("-a \"b\"", doc.Path("root", "apps", "42")!.Str("launchoptions"));
        Assert.Equal("1", doc.Node("Root")!.Str("FLAG"));
    }

    [Fact]
    public void Finds_the_game_in_a_second_steam_library_with_its_build()
    {
        using var w = new World();
        var steam = Steam.Find(w.Machine);
        Assert.NotNull(steam);
        var game = GameInstall.Find(w.Machine, steam, out string? problem);
        Assert.Null(problem);
        Assert.Equal(w.GameRoot, game!.Root);
        Assert.Equal("26536832", game.BuildId);
    }

    [Fact]
    public void SE2_INSTALL_DIR_wins_and_bad_values_are_reported()
    {
        using var w = new World();
        w.Machine.Vars["SE2_INSTALL_DIR"] = w.GameRoot;
        var game = GameInstall.Find(w.Machine, null, out _);
        Assert.Equal(w.GameRoot, game!.Root);
        Assert.Equal("26536832", game.BuildId); // manifest found from the library two levels up

        w.Machine.Vars["SE2_INSTALL_DIR"] = w.Root;
        Assert.Null(GameInstall.Find(w.Machine, null, out string? problem));
        Assert.Contains("does not look like", problem);
    }

    [Fact]
    public void No_steam_and_no_game_say_so()
    {
        using var w = new World();
        w.Machine.Registry.Clear();
        Assert.Null(Steam.Find(w.Machine));
        Assert.Null(GameInstall.Find(w.Machine, null, out string? problem));
        Assert.Contains("Steam", problem);
    }

    [Fact]
    public void Reads_steam_launch_options_from_the_latest_account()
    {
        using var w = new World();
        w.Write(@"Steam\userdata\111\config\localconfig.vdf", """
            "UserLocalConfigStore" { "Software" { "Valve" { "Steam" { "apps" { "1133870" { "LaunchOptions" "-plugins:old.dll" } } } } } }
            """);
        var steam = Steam.Find(w.Machine)!;
        Assert.Equal("-plugins:old.dll", steam.LaunchOptions(Steam.Se2AppId));
    }

    [Fact]
    public void Game_state_comes_from_the_process()
    {
        using var w = new World();
        Assert.False(GameState.Read(w.Machine).Running);
        w.Machine.Run("SpaceEngineers2", 77);
        var s = GameState.Read(w.Machine);
        Assert.True(s.Running);
        Assert.Equal(77, s.Pid);
    }

    [Fact]
    public void Settings_default_on_and_round_trip()
    {
        using var w = new World();
        string path = Path.Combine(w.Root, "s", "settings.json");
        var s = LauncherSettings.Load(path);
        Assert.True(s.IsOn("vbind"));
        s.Plugins["vbind"] = false;
        s.Save(path);
        var back = LauncherSettings.Load(path);
        Assert.False(back.IsOn("VBIND"));
        Assert.True(back.IsOn("vesper-link"));

        File.WriteAllText(path, "{ not json");
        Assert.True(LauncherSettings.Load(path).IsOn("vbind"));
    }
}
