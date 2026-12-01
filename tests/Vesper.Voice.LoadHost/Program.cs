using System.Diagnostics;
using System.Reflection;

// Usage: Vesper.Voice.LoadHost <path to Vesper.Voice.dll>
// Loads it the way the game loads the plugin, asks it to load sherpa-onnx, and prints where every native module came
// from. Exit code 0 when it worked.
if (args.Length != 1)
{
    Console.Error.WriteLine("usage: Vesper.Voice.LoadHost <Vesper.Voice.dll>");
    return 2;
}
try
{
    var asm = Assembly.LoadFrom(Path.GetFullPath(args[0]));
    var describe = asm.GetType("Vesper.Voice.VoiceDiagnostics", throwOnError: true)!
        .GetMethod("Describe", BindingFlags.Public | BindingFlags.Static)!;
    Console.WriteLine("describe: " + describe.Invoke(null, null));
    using var p = Process.GetCurrentProcess();
    foreach (ProcessModule m in p.Modules)
        if (m.ModuleName.Equals("onnxruntime.dll", StringComparison.OrdinalIgnoreCase)
            || m.ModuleName.Equals("sherpa-onnx-c-api.dll", StringComparison.OrdinalIgnoreCase))
            Console.WriteLine($"module: {m.ModuleName}|{m.FileName}");
    Console.WriteLine("base: " + AppContext.BaseDirectory);
    return 0;
}
catch (Exception e)
{
    Console.WriteLine("error: " + (e is TargetInvocationException { InnerException: { } inner } ? inner : e));
    return 1;
}
