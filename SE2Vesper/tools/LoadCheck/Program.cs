using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;

// Offline smoke test of the built plugin against the installed game, without starting the game.
//   1. Loads SE2Vesper.Loader.dll the way Keen.VRage.Core.Plugins.PluginHost does (LoadFrom, GetTypes, constructor),
//      which loads SE2Vesper.dll and creates VesperPlugin.
//   2. Does what the plugin's pump does once the engine is up (there is no engine here): Feature.InstallAll (declare,
//      check and patch every feature, against the real game assemblies) and VesperLink.Start (the pipe).
//   3. Talks to the plugin over its named pipe, then disposes it.
if (args.Length < 2)
{
    Console.Error.WriteLine("usage: VesperLink.LoadCheck <plugin dir> <Game2 dir> [hold seconds]");
    return 2;
}
string pluginDir = Path.GetFullPath(args[0]);
string gameDir = Path.GetFullPath(args[1]);
double hold = args.Length > 2 ? double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 0;
string runtimeDir = Path.Combine(Path.GetTempPath(), $"vesper-loadcheck-{Environment.ProcessId}");
Directory.CreateDirectory(runtimeDir);
Environment.SetEnvironmentVariable("SE2_VESPER_LINK", runtimeDir);
// Vesper herself stays off here (her switch): she would open the microphone, the keys and a Claude Code session. Her
// DLLs are checked below without starting her, and nothing of the player's data dir is touched.
File.WriteAllText(Path.Combine(runtimeDir, "no-companion"), "");
string companionHome = Path.Combine(runtimeDir, "home");
Environment.SetEnvironmentVariable("SE2_VESPER_HOME", companionHome);
int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
    if (!ok)
        failures++;
}

// The game's own assemblies resolve from Game2 (the app base when the game runs).
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    string p = Path.Combine(gameDir, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};
Assembly.LoadFrom(Path.Combine(gameDir, "SpaceEngineers2.dll"));

// PluginHost.TryAddFromAssembly: LoadFrom, a resolver for the plugin's folder, GetTypes (no try/catch), the constructor.
var loader = Assembly.LoadFrom(Path.Combine(pluginDir, "SE2Vesper.Loader.dll"));
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    string p = Path.Combine(Path.GetDirectoryName(loader.Location)!, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};
var iplugin = Type.GetType("Keen.VRage.Core.Plugins.IPlugin, VRage.Core", throwOnError: true)!;
var loaderType = loader.GetTypes().Single(t => iplugin.IsAssignableFrom(t) && !t.IsAbstract);
var plugin = (IDisposable)Activator.CreateInstance(loaderType, [null])!;
Check(true, $"constructed {loaderType.FullName}");
string loaderLog = Path.Combine(runtimeDir, "loader.log");
Check(!File.Exists(loaderLog), "the loader created the plugin" + (File.Exists(loaderLog) ? ":\n" + File.ReadAllText(loaderLog) : ""));

var vesper = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "SE2Vesper");
Check(vesper is not null, "SE2Vesper.dll loaded");
if (vesper is null)
    return 1;
const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
var log = vesper.GetType("SE2Core.Log", true)!;
var harmonyAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "0Harmony")
                 ?? Assembly.LoadFrom(Path.Combine(pluginDir, "0Harmony.dll"));
object harmony = Activator.CreateInstance(harmonyAsm.GetType("HarmonyLib.Harmony")!, ["se2.vesper.loadcheck"])!;
vesper.GetType("SE2Core.Feature", true)!.GetMethod("InstallAll", Any)!.Invoke(null, [harmony]);
vesper.GetType("SE2Vesper.Game.VesperLink", true)!.GetMethod("Start", Any)!.Invoke(null, ["loadcheck"]);

string ReadLog()
{
    log.GetMethod("Flush", Any)!.Invoke(null, null);
    string? path = (string?)log.GetProperty("Path", Any)!.GetValue(null);
    if (path is null || !File.Exists(path))
        return "";
    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    return new StreamReader(fs).ReadToEnd();
}
string text = ReadLog();
Console.WriteLine("---- plugin log ----\n" + text.TrimEnd() + "\n--------------------");
foreach (string feature in (string[])["Vesper Link (world, missions, pipe)", "Holo tables", "Vesper HUD", "Test autoload"])
    Check(text.Contains($"Feature \"{feature}\": ON"), $"feature \"{feature}\" on");
Check(text.Contains("binding self_check: ok"), "binding self-check (every binding method JIT-compiles against this game build)");
Check(text.Contains("listening on"), "the link started");
Check(!text.Contains("failed to start"), "no start failure");

// Vesper herself: her switch keeps her off here, and every DLL she needs resolves from the plugin's folder (the
// loader's LoadFrom context), the native speech libraries included.
for (int i = 0; i < 50 && !ReadLog().Contains("the companion stays off"); i++)
    await Task.Delay(100);
text = ReadLog();
Check(text.Contains("the companion stays off: the no-companion switch"), "the companion stays off with its switch");
Check(!text.Contains("the companion is off this session"), "no companion failure");
try
{
    var deps = (string)vesper.GetType("SE2Vesper.Hosting.GameCompanion", true)!.GetMethod("CheckDependencies", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
    Console.WriteLine("---- companion dependencies ----\n" + deps + "\n--------------------------------");
    foreach (string name in (string[])["Vesper.Companion", "Vesper.Voice", "Vesper.Core", "NAudio.Core", "NAudio.Wasapi", "System.Numerics.Tensors", "sherpa-onnx"])
    {
        var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
        string where = asm is null ? "" : Path.GetDirectoryName(asm.Location) ?? "";
        Check(asm is not null && string.Equals(Path.GetFullPath(where), pluginDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase),
            $"{name} loaded from the plugin's folder ({(asm is null ? "not loaded" : asm.Location)})");
    }
    Check(deps.Contains("onnxruntime") && deps.Contains(pluginDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase),
        "the native speech libraries loaded from the plugin's folder");
}
catch (Exception e)
{
    Check(false, $"the companion's dependencies: {(e as TargetInvocationException)?.InnerException ?? e}");
}

var tick = Type.GetType("Keen.Game2.InProcessServerWorldTickComponent, SpaceEngineers2")!.GetMethod("TickServerInternal", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
var info = harmonyAsm.GetType("HarmonyLib.Harmony")!.GetMethod("GetPatchInfo")!.Invoke(null, [tick]);
object? postfixes = info?.GetType().GetField("Postfixes")?.GetValue(info) ?? info?.GetType().GetProperty("Postfixes")?.GetValue(info);
int count = postfixes is System.Collections.IEnumerable list ? list.Cast<object>().Count() : -1;
Check(count == 1, $"TickServerInternal carries exactly one postfix ({count})");

async Task<JsonElement> Call(StreamReader r, StreamWriter w, string line)
{
    await w.WriteLineAsync(line);
    return JsonDocument.Parse((await r.ReadLineAsync())!).RootElement.Clone();
}

using (var client = new NamedPipeClientStream(".", "se2-vesper-link", PipeDirection.InOut, PipeOptions.Asynchronous))
{
    await client.ConnectAsync(5000);
    using var reader = new StreamReader(client, new UTF8Encoding(false), false, 4096, leaveOpen: true);
    using var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
    var ping = await Call(reader, writer, """{"id": 1, "method": "link.ping"}""");
    Check(ping.GetProperty("ok").GetBoolean(), $"pipe: link.ping -> {ping}");
    var status = await Call(reader, writer, """{"id": 2, "method": "link.status"}""");
    Check(status.GetProperty("ok").GetBoolean() && !status.GetProperty("result").GetProperty("simulating").GetBoolean(), $"pipe: link.status -> {status}");
    var world = await Call(reader, writer, """{"id": 3, "method": "world.info"}""");
    Check(!world.GetProperty("ok").GetBoolean() && world.GetProperty("error").GetString()!.Contains("not simulating"), $"pipe: world.info without a game tick -> {world}");
}

if (hold > 0)
{
    Console.WriteLine($"holding the pipe open for {hold:0} s (try `vesper link status`)");
    await Task.Delay(TimeSpan.FromSeconds(hold));
}

string before = ReadLog();
plugin.Dispose();
// Dispose closed the log: read the file directly.
string? logPath = (string?)log.GetProperty("Path", Any)!.GetValue(null);
string after = logPath is not null && File.Exists(logPath) ? File.ReadAllText(logPath) : before;
Check(after.Contains("Vesper Link stopped"), "clean shutdown");
try
{
    Directory.Delete(runtimeDir, true);
    if (logPath is not null)
        File.Delete(logPath);
}
catch
{
    // a file still open somewhere: leave it
}
Console.WriteLine(failures == 0 ? "LOAD CHECK PASSED" : $"LOAD CHECK FAILED ({failures})");
return failures == 0 ? 0 : 1;
