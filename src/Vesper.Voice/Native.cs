using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Vesper.Voice;

/// <summary>
/// Loads sherpa-onnx's native libraries (sherpa-onnx-c-api.dll and the onnxruntime.dll it links against) from next to
/// this assembly. Inside the game this assembly comes from the plugin's folder through Assembly.LoadFrom, and .NET's
/// default native search looks in the game's folder, so without this the first sherpa call fails. Windows also ships
/// an older onnxruntime.dll in System32 that the loader would happily bind to; loading ours by full path first makes
/// every later "onnxruntime.dll" import resolve to the copy already in the process.
/// </summary>
internal static class Native
{
    internal const string Sherpa = "sherpa-onnx-c-api";

    static readonly Lock Gate = new();
    static nint _sherpa;
    static Exception? _failure;

    /// <summary>The folder the native libraries were loaded from (after <see cref="Ensure"/>).</summary>
    internal static string? Folder { get; private set; }

    /// <summary>Loads the native libraries once; throws <see cref="DllNotFoundException"/> with the folders searched.</summary>
    internal static void Ensure()
    {
        lock (Gate)
        {
            if (_sherpa != 0)
                return;
            if (_failure != null)
                throw new DllNotFoundException(_failure.Message, _failure);
            try
            {
                Load();
            }
            catch (Exception e)
            {
                _failure = e;
                throw;
            }
        }
    }

    static void Load()
    {
        var searched = Candidates().ToList();
        var dir = searched.FirstOrDefault(d => File.Exists(Path.Combine(d, LibName(Sherpa))));
        if (dir == null)
            throw new DllNotFoundException(
                $"{LibName(Sherpa)} not found (looked in {string.Join(", ", searched)}); the plugin's files are incomplete");

        // onnxruntime first: sherpa-onnx-c-api.dll imports it by bare name, and an already loaded module wins over
        // the search order (which would find System32's copy before ours).
        var ort = Path.Combine(dir, LibName("onnxruntime"));
        if (File.Exists(ort))
            NativeLibrary.Load(ort);
        _sherpa = NativeLibrary.Load(Path.Combine(dir, LibName(Sherpa)));
        Folder = dir;

        // Both assemblies that DllImport the C API resolve it to the handle above. A resolver can be set once per
        // assembly; if someone else already set one for sherpa's, the module is loaded anyway and their resolver or
        // the default search (which matches loaded modules by name) finds it.
        TrySetResolver(typeof(SherpaOnnx.OfflineRecognizer).Assembly);
        TrySetResolver(typeof(Native).Assembly);
    }

    static void TrySetResolver(Assembly asm)
    {
        try
        {
            NativeLibrary.SetDllImportResolver(asm, (name, _, _) => name == Sherpa ? _sherpa : 0);
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>This assembly's folder, flat (the release layout) or with NuGet's runtimes/&lt;rid&gt;/native below it
    /// (a build output), then the app's base folder.</summary>
    static IEnumerable<string> Candidates()
    {
        var rid = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x64",
        };
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        var roots = new[] { Path.GetDirectoryName(typeof(Native).Assembly.Location), AppContext.BaseDirectory }
            .Where(d => !string.IsNullOrEmpty(d)).Select(d => Path.GetFullPath(d!)).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            yield return root;
            yield return Path.Combine(root, "runtimes", $"{os}-{rid}", "native");
        }
    }

    static string LibName(string name) =>
        OperatingSystem.IsWindows() ? name + ".dll" : OperatingSystem.IsMacOS() ? $"lib{name}.dylib" : $"lib{name}.so";

    /// <summary>Full paths of the loaded modules with this file name (for diagnostics and the load test).</summary>
    internal static IEnumerable<string> LoadedModules(string fileName)
    {
        using var p = Process.GetCurrentProcess();
        foreach (ProcessModule m in p.Modules)
            if (string.Equals(m.ModuleName, fileName, StringComparison.OrdinalIgnoreCase))
                yield return m.FileName;
    }
}

/// <summary>What the voice engines run on, for the log ("sherpa-onnx 2.0.3, onnxruntime 1.x from ...").</summary>
public static class VoiceDiagnostics
{
    /// <summary>Loads the native libraries if needed and describes them. Throws when they cannot be loaded.</summary>
    public static string Describe()
    {
        Native.Ensure();
        var ort = string.Join(", ", Native.LoadedModules("onnxruntime.dll"));
        var sherpa = string.Join(", ", Native.LoadedModules("sherpa-onnx-c-api.dll"));
        return $"sherpa-onnx {SherpaOnnx.VersionInfo.Version} ({sherpa}), onnxruntime {SherpaOnnx.VersionInfo.OnnxruntimeVersion} ({ort})";
    }
}
