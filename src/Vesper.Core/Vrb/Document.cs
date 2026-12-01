namespace Vesper.Core.Vrb;

/// <summary>A whole VR3B archive as a decoded value tree (Python: se2_vesper/vrb/document.py).</summary>
public sealed class Document(TypeModel model, object? root, int rootType, List<Bundle> bundles, RawArchive raw,
    Dictionary<string, object?>? extraChunks = null)
{
    public TypeModel Model { get; } = model;
    /// <summary>The main chunk's value (an <see cref="Obj"/> for every archive Vesper edits).</summary>
    public object? Root { get; set; } = root;
    /// <summary>NameIndex of the main chunk's root type.</summary>
    public int RootType { get; } = rootType;
    public List<Bundle> Bundles { get; } = bundles;
    public RawArchive Raw { get; } = raw;
    /// <summary>Decoded values of the other chunks by name (delta encoded ones are kept as raw bytes).</summary>
    public Dictionary<string, object?> ExtraChunks { get; } = extraChunks ?? [];

    public int RootSchema => SchemaForName(Model, RootType);

    public string RootTypeName => Model.DisplayName(RootType);

    /// <summary>The <see cref="Root"/> as a composite (every archive Vesper edits has one).</summary>
    public Obj RootObj => Root as Obj ?? throw new CodecException($"the root of this archive is not an object ({RootTypeName})");

    /// <summary>Game version that wrote the file ("Game2" bundle), e.g. "2.3.0.2798", or null.</summary>
    public string? GameVersion => Bundles.FirstOrDefault(b => b.Name == "Game2")?.VersionString;

    public byte[] Encode()
    {
        var main = new Encoder(Model).WriteRoot(RootSchema, Root);
        var chunks = new List<Chunk>(Raw.Chunks.Count);
        foreach (var c in Raw.Chunks)
        {
            var data = c.Data;
            if (ExtraChunks.TryGetValue(c.Name, out var value))
                data = new Encoder(Model).WriteRoot(SchemaForName(Model, c.RootType), value);
            chunks.Add(new Chunk(c.Name, data, c.RootType, c.Compression, c.DeltaEncoded));
        }
        return Archive.Write(new RawArchive
        {
            Version = Raw.Version,
            Bundles = Bundles,
            TypeTable = Model.Serialize(),
            Main = new Chunk("[Main]", main, RootType, Raw.Main.Compression, Raw.Main.DeltaEncoded),
            Chunks = chunks,
            BundleCompression = Raw.BundleCompression,
            TypeCompression = Raw.TypeCompression,
            ChunkTableCompression = Raw.ChunkTableCompression,
        });
    }

    public void Save(string path) => File.WriteAllBytes(path, Encode());

    /// <summary>The schema of a root type: the first schema with that name, else one with the same display name.</summary>
    public static int SchemaForName(TypeModel model, int nameIndex)
    {
        foreach (var s in model.Schemas)
            if (s.Name == nameIndex) return s.Index;
        string want = model.DisplayName(nameIndex);
        return model.FindSchema(want) ?? throw new KeyNotFoundException($"no schema for root type {want}");
    }

    private static object? Read(TypeModel model, byte[] data, int rootType, bool deltaEncoded = false)
    {
        int schema = SchemaForName(model, rootType);
        try
        {
            return new Decoder(model, data, deltaEncoded, trackPath: false).ReadRoot(schema);
        }
        catch (CodecException)
        {
            // decode again tracking member paths, only to say where it failed
            new Decoder(model, data, deltaEncoded, trackPath: true).ReadRoot(schema);
            throw;
        }
    }

    /// <summary>Decodes archive bytes (Python: <c>decode</c>). Checksums are verified.</summary>
    public static Document Decode(byte[] data, bool decodeChunks = true)
    {
        var raw = Archive.Read(data);
        var model = TypeModel.Parse(raw.TypeTable);
        var root = Read(model, raw.Main.Data, raw.Main.RootType, raw.Main.DeltaEncoded);
        var extra = new Dictionary<string, object?>();
        if (decodeChunks)
        {
            foreach (var c in raw.Chunks)
                if (!c.DeltaEncoded) extra[c.Name] = Read(model, c.Data, c.RootType);
        }
        return new Document(model, root, raw.Main.RootType, [.. raw.Bundles], raw, extra);
    }

    /// <summary>Reads and decodes a .vrb file (Python: <c>load</c>).</summary>
    public static Document Load(string path) => Decode(File.ReadAllBytes(path));
}
