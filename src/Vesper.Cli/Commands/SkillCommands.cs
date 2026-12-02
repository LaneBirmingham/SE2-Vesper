using Vesper.Cli.Args;
using Vesper.Core.Json;
using Vesper.Core.Link;

namespace Vesper.Cli.Commands;

/// <summary><c>vesper install-skill</c>: the se2-vesper agent skill, for the user's coding agent or this checkout.</summary>
public static class SkillCommands
{
    public const string SkillName = "se2-vesper";

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The user-level skills folder of each agent.</summary>
    public static readonly IReadOnlyDictionary<string, string> Targets = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
        ["claude"] = Path.Combine(Home, ".claude", "skills"),
        ["codex"] = Path.Combine(Home, ".codex", "skills"),
        ["agents"] = Path.Combine(Home, ".agents", "skills"),
    };

    internal static void Register(SubParsers sub)
    {
        var sp = Cli.Command(sub, "install-skill", InstallSkill, "install the Vesper agent skill for your coding agent", target: false);
        sp.Add("--agent", kind: ArgKind.Append, choices: [.. Targets.Keys],
            help: "user-level skills folder of this agent (default: claude; repeatable)");
        sp.Add("--dir", help: "install into this skills folder instead");
        sp.Add("--project", kind: ArgKind.StoreTrue, help: "refresh the copies inside this repository");
    }

    /// <summary>The skill's source in this checkout (skill/se2-vesper), or null outside one.</summary>
    public static string? SourceDir() =>
        Vesper.Core.Link.Install.RepoRoot() is { } r && Directory.Exists(Path.Combine(r, "skill", SkillName))
            ? Path.Combine(r, "skill", SkillName)
            : null;

    /// <summary>The skill's files (relative path with "/", bytes): the checkout's source when vesper runs from one,
    /// else the copy built into vesper.exe.</summary>
    public static List<(string Path, byte[] Data)> Files()
    {
        if (SourceDir() is { } src)
        {
            return Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories)
                .Select(f => (Path.GetRelativePath(src, f).Replace('\\', '/'), File.ReadAllBytes(f)))
                .OrderBy(f => f.Item1, StringComparer.Ordinal)
                .ToList();
        }
        var asm = typeof(SkillCommands).Assembly;
        return asm.GetManifestResourceNames()
            .Where(n => n.StartsWith("skill/", StringComparison.Ordinal))
            .Select(n =>
            {
                using var s = asm.GetManifestResourceStream(n)!;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return (n["skill/".Length..].Replace('\\', '/'), ms.ToArray());
            })
            .OrderBy(f => f.Item1, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Copies the skill to <paramref name="destRoot"/>/se2-vesper (replacing what is there); the note, when
    /// given, goes where SKILL.md says <c>&lt;!-- vesper-command --&gt;</c>.</summary>
    public static string InstallTo(string destRoot, string? commandNote)
    {
        var dest = Path.Combine(destRoot, SkillName);
        if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true);
        foreach (var (rel, data) in Files())
        {
            var path = Path.Combine(dest, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, data);
        }
        if (commandNote is not null)
        {
            var md = Path.Combine(dest, "SKILL.md");
            PyPath.WriteText(md, PyPath.ReadText(md).Replace("<!-- vesper-command -->", commandNote));
        }
        return dest;
    }

    static void InstallSkill(ArgValues a, Cli cli)
    {
        var repo = Vesper.Core.Link.Install.RepoRoot();
        List<string> dests;
        string? note;
        if (a.Flag("project"))
        {
            if (repo is null) throw new Vesper.Core.Model.BlueprintException("--project needs a source checkout of SE2-Vesper");
            dests = [Path.Combine(repo, ".claude", "skills"), Path.Combine(repo, ".agents", "skills")];
            note = null; // inside the repo the agent finds vesper itself
        }
        else
        {
            dests = a.Str("dir") is { } dir ? [dir] : (a.Strs("agent") is { Count: > 0 } agents ? agents : ["claude"]).Select(x => Targets[x]).ToList();
            note = CommandNote();
        }
        var done = dests.Select(d => InstallTo(d, note)).ToList();
        cli.Emit(new JsonDict { ["installed"] = Py.List(done) }, string.Join("\n", done.Select(d => $"installed skill to {d}")));
    }

    /// <summary>How agents on this machine run vesper: by name when this vesper.exe is the one on PATH, through the
    /// checkout's vesper.cmd when it runs from a checkout (that keeps it built), else by its full path (another vesper
    /// on PATH may be older or not this build).</summary>
    internal static string CommandNote()
    {
        var exe = Environment.ProcessPath;
        var isVesper = exe is not null && Path.GetFileNameWithoutExtension(exe).Equals("vesper", StringComparison.OrdinalIgnoreCase);
        if (isVesper && Plugin.Which("vesper") is { } found
            && string.Equals(Path.GetFullPath(found), Path.GetFullPath(exe!), StringComparison.OrdinalIgnoreCase))
            return "On this machine `vesper` is on PATH.";
        if (Install.RepoRoot() is { } repo && File.Exists(Path.Combine(repo, "vesper.cmd")))
            return $"On this machine run it as: `\"{Path.Combine(repo, "vesper.cmd")}\" <command>` (it builds vesper.exe from that checkout when its sources changed)";
        return isVesper
            ? $"On this machine run it as: `\"{exe}\" <command>`"
            : "On this machine run it as: `vesper <command>` from the folder holding vesper.exe";
    }
}
