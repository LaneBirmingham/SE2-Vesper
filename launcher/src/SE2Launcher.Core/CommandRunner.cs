using System.Diagnostics;

namespace SE2Launcher.Core;

public sealed class CommandFailed(string message) : Exception(message);

public static class CommandRunner
{
    /// <summary>Runs a console program without a window, streaming its output lines to <paramref name="log"/>.</summary>
    public static Task RunAsync(string file, IEnumerable<string> args, string? workDir, Action<string> log, CancellationToken ct)
    {
        var psi = Start(file, workDir);
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        return RunAsync(psi, $"{Path.GetFileName(file)} {string.Join(' ', psi.ArgumentList)}", log, ct);
    }

    /// <summary>The same with a command line given as is (for cmd.exe, whose quoting rules are its own);
    /// <paramref name="display"/> is what the log shows.</summary>
    public static Task RunAsync(string file, string arguments, string display, string? workDir, Action<string> log, CancellationToken ct)
    {
        var psi = Start(file, workDir);
        psi.Arguments = arguments;
        return RunAsync(psi, display, log, ct);
    }

    private static ProcessStartInfo Start(string file, string? workDir) => new(file)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        WorkingDirectory = workDir ?? Environment.CurrentDirectory,
    };

    private static async Task RunAsync(ProcessStartInfo psi, string display, Action<string> log, CancellationToken ct)
    {
        string name = Path.GetFileName(psi.FileName);
        log($"> {display}");
        Process p;
        try
        {
            p = Process.Start(psi) ?? throw new CommandFailed($"could not start {name}");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new CommandFailed($"could not start {name}: {e.Message}");
        }
        using (p)
        {
            p.OutputDataReceived += (_, e) => { if (e.Data is { Length: > 0 }) log(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 }) log(e.Data); };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            try
            {
                await p.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }
            if (p.ExitCode != 0)
                throw new CommandFailed($"{display} exited with code {p.ExitCode}");
        }
    }

    /// <summary>A program on PATH (with PATHEXT), or null.</summary>
    public static string? Which(string name, IMachine m)
    {
        var exts = (m.Env("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (string dir in (m.Env("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string ext in exts.Prepend(""))
            {
                string cand = Path.Combine(dir.Trim('"'), name + ext);
                if (ext != "" && File.Exists(cand))
                    return cand;
            }
        }
        return null;
    }
}
