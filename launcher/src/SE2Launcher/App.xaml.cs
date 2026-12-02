using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SE2Launcher.Core;
using SE2Launcher.Core.Plugins;

namespace SE2Launcher;

/// <summary>
/// SE2Launcher.exe                       the launcher
/// SE2Launcher.exe --render out.png      draw the window to a PNG without showing it (real checks, read-only)
/// SE2Launcher.exe --render out.png --sample   the same with made-up states (game running, warnings, live status)
/// </summary>
public partial class App : Application
{
    private Mutex? _single;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;
        int r = Array.IndexOf(args, "--render");
        if (r >= 0 && r + 1 < args.Length)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                await Render(args[r + 1], args.Contains("--sample"));
                Shutdown(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(args[r + 1] + ".error.txt", ex.ToString());
                Shutdown(1);
            }
            return;
        }

        _single = new Mutex(true, @"Local\SE2Launcher", out bool first);
        if (!first)
        {
            Shutdown(0);
            return;
        }
        var vm = new MainViewModel(new RealMachine(), RepoRoot());
        var w = new MainWindow(vm);
        MainWindow = w;
        w.Show();
        vm.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _single?.Dispose();
        base.OnExit(e);
    }

    /// <summary>The SE2-Vesper checkout this was built from, when it is still there.</summary>
    public static string? RepoRoot()
    {
        string? env = Environment.GetEnvironmentVariable("SE2_VESPER_REPO");
        string? built = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "RepoRoot")?.Value;
        foreach (string? c in new[] { env, built })
        {
            if (c is { Length: > 0 } && File.Exists(Path.Combine(c, "SE2Vesper", "SE2Vesper.slnx")))
                return c;
        }
        return null;
    }

    private static async Task Render(string png, bool sample)
    {
        var machine = new RealMachine();
        string settings = Path.Combine(Path.GetTempPath(), "se2launcher-render-settings.json");
        var vm = new MainViewModel(machine, RepoRoot(), sample ? settings : null);
        if (sample)
            vm.Apply(Sample(machine));
        else
            await vm.RefreshAsync(force: true);
        if (sample)
        {
            vm.AddLog("Started VBind");
            vm.AddLog("Launching Space Engineers 2 with SE2Vesper.Loader.dll, Kontrol.Adapters.SpaceEngineers2.dll");
        }

        var w = new MainWindow(vm);
        var root = (FrameworkElement)w.Content;
        w.Content = null;
        root.DataContext = vm;
        var size = new Size(w.Width, w.Height);
        for (int i = 0; i < 3; i++)
        {
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        }
        const double scale = 1.25;
        var bmp = new RenderTargetBitmap((int)(size.Width * scale), (int)(size.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(png);
        enc.Save(fs);
    }

    private static Snapshot Sample(IMachine m)
    {
        var game = new GameInstall(@"F:\SteamLibrary\steamapps\common\SpaceEngineers2", "26536832");
        var state = new GameState(true, 4242, m.Now.AddMinutes(-12));
        var vesper = new PluginReport { Id = "vesper-link", EntryDll = @"E:\Dev\SE2-Vesper\SE2Vesper\bin\Deploy\SE2Vesper.Loader.dll", Version = "0.3.0" };
        vesper.Notes.Add(new Note(Level.Ok, "Built today 14:02"));
        vesper.Notes.Add(new Note(Level.Info, "A newer build from 3 min ago is ready to deploy"));
        vesper.Notes.Add(new Note(Level.Ok, "Vesper is up (F3 to talk, ScrollLock to type)"));
        vesper.Actions.Add(new PluginAction("install", "Update", NeedsGameClosed: true, Primary: true));
        vesper.Actions.Add(new PluginAction("open-settings", "Her settings page"));
        vesper.Live = new Note(Level.Ok, "Linked to \"Asteroid Outpost\" - 1 mission running");
        var vbind = new PluginReport { Id = "vbind", EntryDll = @"F:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2\Kontrol.Adapters.SpaceEngineers2.dll", Version = "0.4.3" };
        vbind.Notes.Add(new Note(Level.Ok, "Kontrol adapter 0.4.3 installed"));
        vbind.Notes.Add(new Note(Level.Warn, "Not tested with game build 26600000: a game update can stop it until the adapter is updated"));
        vbind.Notes.Add(new Note(Level.Ok, "VBind is running - profile space-engineers-2-hosas"));
        vbind.Live = new Note(Level.Ok, "Adapter active: sticks drive the cockpit");
        var steam = Steam.Find(m);
        return new Snapshot(steam, game, null, state, new Dictionary<string, PluginReport> { ["vesper-link"] = vesper, ["vbind"] = vbind }, null);
    }
}
