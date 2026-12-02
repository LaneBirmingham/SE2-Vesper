using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vesper.Core.Vrb;
using Xunit.Abstractions;

namespace Vesper.Core.Tests;

/// <summary>Skipped unless the Python Vesper can run here: a source checkout and <c>uv</c> on PATH.</summary>
public sealed class PythonFactAttribute : FactAttribute
{
    public PythonFactAttribute()
    {
        if (Differential.PythonMissing() is { } why) Skip = why;
    }
}

/// <summary>Opt-in (it reads every .vrb in a folder and takes minutes): set the environment variable to "1" for the
/// default folder or to a folder path. Skipped when the folder is absent or Python cannot run.</summary>
public sealed class DataFactAttribute : FactAttribute
{
    public DataFactAttribute(string variable, string what)
    {
        if (Differential.PythonMissing() is { } why) Skip = why;
        else if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 }) Skip = $"set {variable}=1 (or a folder) to compare {what}";
    }
}

/// <summary>
/// The C# codec against the Python one on real files: same decode success, a byte-exact re-encode of every chunk,
/// the same re-encoded main payload, the same <c>vesper vrb dump</c> text and the same type table after importing
/// the toolbar types. The Python side is Differential/vrb_reference.py, run with <c>uv run</c> from the checkout.
/// User files are only read.
/// </summary>
public class DifferentialTests(ITestOutputHelper output)
{
    [PythonFact]
    public void FixturesMatchPython()
    {
        var dumps = TestPaths.Temp();
        var report = Differential.Run(TestPaths.FixtureFiles, dumps, output);
        Directory.Delete(dumps, recursive: true);
        Assert.Equal(TestPaths.FixtureFiles.Length, report.Same);
        Assert.Equal(report.Compared, report.FullArchiveSame); // the fixtures were written by Python's brotli settings
    }

    /// <summary><c>VESPER_DIFF_USERDATA=1</c> compares every .vrb under %APPDATA%\SpaceEngineers2 (blueprints, saves,
    /// backups). <c>VESPER_DIFF_REF</c> may point at a reference .jsonl made earlier by the Python script for the
    /// same files, to skip the slow Python run.</summary>
    [DataFact("VESPER_DIFF_USERDATA", "the game data folder")]
    public void UserDataMatchesPython() => CompareFolder("VESPER_DIFF_USERDATA",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2"));

    /// <summary><c>VESPER_DIFF_GAME=&lt;install folder&gt;</c> compares the .vrb files the game ships (definitions,
    /// content cache, worlds).</summary>
    [DataFact("VESPER_DIFF_GAME", "the game install")]
    public void GameFilesMatchPython() => CompareFolder("VESPER_DIFF_GAME", null);

    private void CompareFolder(string variable, string? defaultFolder)
    {
        var v = Environment.GetEnvironmentVariable(variable)!;
        var folder = v == "1" ? defaultFolder : v;
        if (folder is null || !Directory.Exists(folder))
        {
            output.WriteLine($"no folder {folder}; nothing to compare");
            return;
        }
        var files = Directory.EnumerateFiles(folder, "*.vrb", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        var report = Differential.Run(files, null, output, Environment.GetEnvironmentVariable("VESPER_DIFF_REF"));
        Assert.Empty(report.Mismatches);
    }
}

internal sealed class DiffReport
{
    public int Compared, Same, BothFailed, Changed, NotInReference, FullArchiveSame;
    public long Bytes;
    public List<string> Mismatches { get; } = [];
}

internal static class Differential
{
    private static readonly string[] ImportTypes =
    [
        "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Actions.ToolbarActionTile",
        "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Targets.ToolbarActionBlock",
        "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Targets.ToolbarActionGroup",
        "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Actions.DetailModelToggleToolbarAction",
        "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Actions.DetailModelButtonToolbarAction",
        "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Actions.DetailModelSetToolbarAction",
        "Game2:Keen.Game2.Simulation.WorldObjects.CubeBlocks.GridGroup",
        "Game2:Keen.Game2.Simulation.GameSystems.Toolbars.Targets.ToolbarActionTargetKind",
        "Game2:Keen.Game2.Simulation.WorldObjects.CubeBlocks.Tools.DrillBlockToolAction",
    ];

    public static string? PythonMissing()
    {
        if (TestPaths.RepoRoot is null) return "not in a source checkout (no Python Vesper to compare with)";
        if (Uv() is null) return "uv is not on PATH";
        return null;
    }

    internal static string? Uv()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            foreach (var name in (string[])["uv.exe", "uv"])
            {
                try
                {
                    var p = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(p)) return p;
                }
                catch (ArgumentException)
                {
                }
            }
        }
        return null;
    }

    private static string Sha(ReadOnlySpan<byte> b) => Convert.ToHexStringLower(SHA256.HashData(b));

    /// <summary>Runs the Python reference over <paramref name="files"/> (or reads <paramref name="referenceFile"/>),
    /// then the C# side, and compares.</summary>
    public static DiffReport Run(IReadOnlyList<string> files, string? dumpsDir, ITestOutputHelper output, string? referenceFile = null)
    {
        var work = TestPaths.Temp();
        var refPath = referenceFile;
        if (refPath is null)
        {
            var list = Path.Combine(work, "files.txt");
            File.WriteAllLines(list, files);
            refPath = Path.Combine(work, "reference.jsonl");
            var script = Path.Combine(TestPaths.RepoRoot!, "tests", "Vesper.Core.Tests", "Differential", "vrb_reference.py");
            var args = new List<string> { "run", "--quiet", "python", script, list, refPath, "--imports" };
            if (dumpsDir is not null) args.AddRange(["--dumps", dumpsDir]);
            RunProcess(Uv()!, args, TestPaths.RepoRoot!);
        }
        var reference = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var line in File.ReadLines(refPath))
        {
            if (line.Length == 0) continue;
            var e = JsonDocument.Parse(line).RootElement;
            var p = e.GetProperty("path").GetString()!;
            reference[Path.GetFullPath(p)] = e;
            order.Add(p);
        }

        var report = new DiffReport();
        for (int i = 0; i < files.Count; i++)
        {
            var file = files[i];
            if (!reference.TryGetValue(Path.GetFullPath(file), out var py))
            {
                report.NotInReference++;
                continue;
            }
            var dumpText = dumpsDir is not null ? Path.Combine(dumpsDir, $"{order.IndexOf(file)}.json") : null;
            Compare(file, py, report, dumpText);
        }
        var summary = $"{files.Count} files: {report.Compared} compared ({report.Bytes / 1024 / 1024.0:F1} MB), " +
            $"{report.Same} identical, {report.BothFailed} rejected by both, {report.Changed} changed between runs, " +
            $"{report.NotInReference} not in the reference, {report.Mismatches.Count} mismatches; whole archive bytes " +
            $"identical to Python's encode for {report.FullArchiveSame} of {report.Same}";
        output.WriteLine(summary);
        foreach (var m in report.Mismatches) output.WriteLine("MISMATCH " + m);
        File.WriteAllLines(Path.Combine(work, "report.txt"), [summary, .. report.Mismatches]);
        output.WriteLine($"report: {Path.Combine(work, "report.txt")}");
        return report;
    }

    private static void RunProcess(string exe, IEnumerable<string> args, string cwd)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var outText = p.StandardOutput.ReadToEndAsync();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"python reference failed ({p.ExitCode}): {err.Result}{outText.Result}");
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static void Compare(string file, JsonElement py, DiffReport report, string? pythonDumpFile)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(file);
        }
        catch (IOException)
        {
            report.Changed++; // the game rotates autosaves while it runs
            return;
        }
        if (Sha(bytes) != Str(py, "input_sha256"))
        {
            report.Changed++;
            return;
        }
        report.Compared++;
        report.Bytes += bytes.Length;
        bool pyOk = py.GetProperty("ok").GetBoolean();
        string? pyStage = Str(py, "stage");
        string name = file;

        Document doc;
        try
        {
            doc = Document.Decode(bytes);
        }
        catch (Exception e)
        {
            if (!pyOk && pyStage is null) report.BothFailed++;
            else report.Mismatches.Add($"{name}: C# cannot decode ({e.GetType().Name}: {e.Message}), Python can");
            return;
        }
        if (!pyOk && pyStage is null)
        {
            report.Mismatches.Add($"{name}: C# decodes, Python cannot ({Str(py, "error_type")}: {Str(py, "error")})");
            return;
        }

        var problems = new List<string>();
        byte[] data;
        try
        {
            data = doc.Encode();
        }
        catch (Exception e)
        {
            if (pyStage == "encode") report.BothFailed++;
            else report.Mismatches.Add($"{name}: C# cannot encode ({e.GetType().Name}: {e.Message})");
            return;
        }
        var orig = Archive.Read(bytes);
        var again = Archive.Read(data);
        if (!again.Main.Data.AsSpan().SequenceEqual(orig.Main.Data)) problems.Add("main payload is not byte exact");
        if (!again.TypeTable.AsSpan().SequenceEqual(orig.TypeTable)) problems.Add("type table is not byte exact");
        if (again.Chunks.Count != orig.Chunks.Count || again.Chunks.Zip(orig.Chunks).Any(c => !c.First.Equals(c.Second)))
            problems.Add("chunks are not byte exact");
        if (Sha(again.Main.Data) != Str(py, "main_sha256")) problems.Add("main payload differs from Python's encode");
        bool fullSame = Sha(data) == Str(py, "encode_sha256");

        // the dump text, hashed as it streams (some dumps are hundreds of MB)
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var sink = new HashStream(hash);
            // Python writes the dump with Path.write_text: UTF-8, and os.linesep for every newline
            using (var w = new StreamWriter(sink, new UTF8Encoding(false), 1 << 16, leaveOpen: true))
                JsonView.WriteDump(doc, new LinesepWriter(w));
            var dumpSha = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (dumpSha != Str(py, "dump_sha256"))
            {
                problems.Add($"dump text differs ({sink.Length} bytes, Python {py.GetProperty("dump_len")})");
                if (pythonDumpFile is not null && File.Exists(pythonDumpFile))
                {
                    var sw = new StringWriter();
                    JsonView.WriteDump(doc, sw);
                    var ours = sw.ToString();
                    var theirs = File.ReadAllText(pythonDumpFile).Replace("\r\n", "\n");
                    int at = 0;
                    while (at < ours.Length && at < theirs.Length && ours[at] == theirs[at]) at++;
                    problems.Add($"first difference at char {at}: ours ...{Around(ours, at)}... python ...{Around(theirs, at)}...");
                }
            }
        }

        var lib = new SchemaLibrary([("shipped", SchemaLibrary.Shipped())]);
        foreach (var t in ImportTypes)
        {
            try
            {
                lib.Ensure(doc.Model, t);
            }
            catch (KeyNotFoundException)
            {
            }
        }
        if (Sha(doc.Model.Serialize()) != Str(py, "imports_sha256")) problems.Add("type table after imports differs");

        if (problems.Count > 0) report.Mismatches.Add($"{name}: {string.Join("; ", problems)}");
        else
        {
            report.Same++;
            if (fullSame) report.FullArchiveSame++;
        }
    }

    private static string Around(string s, int at) => s.Substring(Math.Max(0, at - 40), Math.Min(80, s.Length - Math.Max(0, at - 40)));

    /// <summary>Python's text mode: every newline written becomes the platform's line end.</summary>
    private sealed class LinesepWriter(TextWriter inner) : TextWriter
    {
        public override Encoding Encoding => inner.Encoding;
        public override void Write(char value)
        {
            if (value == '\n') inner.Write(Environment.NewLine);
            else inner.Write(value);
        }
        public override void Write(ReadOnlySpan<char> buffer)
        {
            while (buffer.Length > 0)
            {
                int nl = buffer.IndexOf('\n');
                if (nl < 0)
                {
                    inner.Write(buffer);
                    return;
                }
                inner.Write(buffer[..nl]);
                inner.Write(Environment.NewLine);
                buffer = buffer[(nl + 1)..];
            }
        }
        public override void Write(string? value) => Write(value.AsSpan());
        public override void Flush() => inner.Flush();
    }

    /// <summary>A write-only stream that hashes what goes through it.</summary>
    private sealed class HashStream(IncrementalHash hash) : Stream
    {
        public override long Length => _length;
        private long _length;
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            hash.AppendData(buffer);
            _length += buffer.Length;
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
