using System.Diagnostics;

namespace SE2Launcher.Core;

public sealed class CommandFailed(string message) : Exception(message);

public static class CommandRunner
{
    /// <summary>Runs a console program without a window, streaming its output lines to <paramref name="log"/>.</summary>
    public static async Task RunAsync(string file, IEnumerable<string> args, string? workDir, Action<string> log, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workDir ?? Environment.CurrentDirectory,
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        log($"> {Path.GetFileName(file)} {string.Join(' ', psi.ArgumentList)}");
        Process p;
        try
        {
            p = Process.Start(psi) ?? throw new CommandFailed($"could not start {file}");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new CommandFailed($"could not start {file}: {e.Message}");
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
                throw new CommandFailed($"{Path.GetFileName(file)} exited with code {p.ExitCode}");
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
