using System.Diagnostics;
using System.Reflection;

namespace Vesper.Voice.Tests;

/// <summary>
/// In the game, Vesper.Voice.dll is loaded with Assembly.LoadFrom from the plugin's folder by a process whose base
/// folder is the game's. This copies the files the plugin ships to a fresh folder and loads them from a separate host
/// process (Vesper.Voice.LoadHost) running elsewhere: sherpa-onnx must load, and its onnxruntime.dll must be ours,
/// not the game folder's or Windows' own (C:\Windows\System32 has an old one).
/// </summary>
public sealed class NativeLoadTests : IDisposable
{
    static readonly string[] Shipped =
    [
        "Vesper.Voice.dll", "Vesper.Companion.dll", "Vesper.Core.dll", "sherpa-onnx.dll", "NAudio.Core.dll", "NAudio.Wasapi.dll",
        "System.Numerics.Tensors.dll",
    ];

    static readonly string[] Natives = ["sherpa-onnx-c-api.dll", "onnxruntime.dll"];

    readonly string _root = Path.Combine(Path.GetTempPath(), "vesper-load-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    string Plugin(string nativeSubfolder = "")
    {
        var dir = Path.Combine(_root, "plugin");
        Directory.CreateDirectory(Path.Combine(dir, nativeSubfolder));
        foreach (var f in Shipped)
            File.Copy(Path.Combine(AppContext.BaseDirectory, f), Path.Combine(dir, f));
        foreach (var f in Natives)
            File.Copy(Path.Combine(AppContext.BaseDirectory, f), Path.Combine(dir, nativeSubfolder, f));
        return dir;
    }

    (int Code, string Output) Host(string plugin)
    {
        var host = typeof(NativeLoadTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "LoadHost").Value!;
        Assert.True(File.Exists(host), host);
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "game")).FullName;
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = elsewhere,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(host);
        psi.ArgumentList.Add(Path.Combine(plugin, "Vesper.Voice.dll"));
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        Assert.True(p.WaitForExit(60_000), "host timed out");
        return (p.ExitCode, output);
    }

    static string? Module(string output, string name) =>
        output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith($"module: {name}|"))?.Split('|')[1];

    [Theory]
    [InlineData("")] // the release layout: everything flat
    [InlineData(@"runtimes\win-x64\native")] // NuGet's layout
    public void Loads_sherpa_and_our_onnxruntime_from_the_plugin_folder(string nativeSubfolder)
    {
        var plugin = Plugin(nativeSubfolder);
        var (code, output) = Host(plugin);
        Assert.True(code == 0, output);
        Assert.Contains("describe: sherpa-onnx 2.0.3", output);
        Assert.Contains("onnxruntime 1.32.0", output);
        var natives = Path.Combine(plugin, nativeSubfolder);
        Assert.Equal(Path.Combine(natives, "onnxruntime.dll"), Module(output, "onnxruntime.dll"), ignoreCase: true);
        Assert.Equal(Path.Combine(natives, "sherpa-onnx-c-api.dll"), Module(output, "sherpa-onnx-c-api.dll"), ignoreCase: true);
        Assert.DoesNotContain(plugin, output.Split('\n').First(l => l.StartsWith("base: ")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Missing_natives_are_a_clear_error_not_a_crash()
    {
        var plugin = Plugin();
        foreach (var f in Natives)
            File.Delete(Path.Combine(plugin, f));
        var (code, output) = Host(plugin);
        Assert.Equal(1, code);
        Assert.Contains("sherpa-onnx-c-api.dll not found", output);
        Assert.Contains(plugin, output);
    }
}
