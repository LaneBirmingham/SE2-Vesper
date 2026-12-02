using Vesper.Cli.Args;
using Vesper.Core.Json;
using Vesper.Core.Link;
using Vesper.Core.Vrb;

namespace Vesper.Cli.Commands;

/// <summary><c>vesper vrb dump|pack</c>: raw VR3B archive access (any .vrb file).</summary>
internal static class VrbCommands
{
    public static void Register(SubParsers sub)
    {
        var vsub = sub.Add("vrb", "raw VR3B archive access (any .vrb file)").AddSubparsers("vrb_cmd", "ACTION");
        var sp = vsub.Add("dump", "decode an archive to lossless JSON");
        sp.SetDefault("fn", (CommandFn)Dump);
        sp.Add("file");
        sp.Add("-o", "--output");
        sp = vsub.Add("pack", "encode an edited JSON dump back into an archive");
        sp.SetDefault("fn", (CommandFn)Pack);
        sp.Add("original", help: "the archive the dump came from (provides the type table)");
        sp.Add("dump", help: "the edited JSON dump (from vrb dump)");
        sp.Add("output");
    }

    static Document Load(string path)
    {
        if (!File.Exists(path)) throw new PyFileNotFoundException(path);
        return Document.Load(path);
    }

    static void Dump(ArgValues a, Cli cli)
    {
        var doc = Load(a.Str("file")!);
        var text = PyJson.Dumps(JsonView.DumpObject(doc), indent: 1, ensureAscii: false);
        if (a.Str("output") is { } output)
        {
            PyPath.WriteText(output, text);
            cli.Log($"wrote {output}");
        }
        else
        {
            cli.Print(text);
        }
    }

    /// <summary>Re-encodes an edited JSON dump into the original archive (type table and bundles are kept).</summary>
    static void Pack(ArgValues a, Cli cli)
    {
        var doc = Load(a.Str("original")!);
        var j = PyJson.Loads(PyPath.ReadText(a.Str("dump")!));
        JsonView.Pack(doc, j);
        var data = doc.Encode();
        Document.Decode(data);
        var output = a.Str("output")!;
        File.WriteAllBytes(output, data);
        cli.Emit(new JsonDict { ["written"] = output, ["bytes"] = (long)data.Length }, $"wrote {output} ({data.Length} bytes)");
    }
}
