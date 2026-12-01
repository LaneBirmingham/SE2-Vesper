using Vesper.Core.Json;
using Vesper.Core.Vrb;

namespace Vesper.Core.Tests;

/// <summary>VR3B archive + reflected type model codec: byte-exact round trips (Python: tests/test_vrb.py).</summary>
public class VrbTests
{
    public static IEnumerable<object[]> Fixtures => TestPaths.Fixtures;

    [Fact]
    public void FixturesAreThere() => Assert.Equal(2, TestPaths.FixtureFiles.Length);

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void ArchiveRoundtrip(string name)
    {
        var data = File.ReadAllBytes(TestPaths.Fixture(name));
        var raw = Archive.Read(data);
        var again = Archive.Read(Archive.Write(raw));
        Assert.Equal(raw.Main, again.Main);
        Assert.Equal(raw.TypeTable, again.TypeTable);
        Assert.Equal(raw.Bundles.Select(b => b.Name), again.Bundles.Select(b => b.Name));
        Assert.Equal(raw.Bundles, again.Bundles);
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void TypeTableRoundtrip(string name)
    {
        var raw = Archive.Read(File.ReadAllBytes(TestPaths.Fixture(name)));
        Assert.Equal(raw.TypeTable, TypeModel.Parse(raw.TypeTable).Serialize());
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void ValueRoundtripIsByteExact(string name)
    {
        var path = TestPaths.Fixture(name);
        var doc = Document.Load(path);
        var raw = Archive.Read(File.ReadAllBytes(path));
        Assert.Equal(raw.Main, Archive.Read(doc.Encode()).Main);
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void JsonViewRoundtrip(string name)
    {
        var path = TestPaths.Fixture(name);
        var doc = Document.Load(path);
        var j = JsonView.ToJson(doc.Model, doc.RootSchema, doc.Root);
        j = PyJson.Loads(PyJson.Dumps(j)); // must be plain JSON
        doc.Root = JsonView.FromJson(doc.Model, doc.RootSchema, j);
        Assert.Equal(Archive.Read(File.ReadAllBytes(path)).Main, Archive.Read(doc.Encode()).Main);
    }

    [Fact]
    public void JsonViewRejectsUnknownMembers()
    {
        var doc = Document.Load(TestPaths.FixtureFiles[0]);
        var j = (JsonDict)JsonView.ToJson(doc.Model, doc.RootSchema, doc.Root)!;
        j["NotAMember"] = 1L;
        var e = Assert.ThrowsAny<Exception>(() => JsonView.FromJson(doc.Model, doc.RootSchema, j));
        Assert.Contains("NotAMember", e.Message);
    }

    [Fact]
    public void CorruptArchiveDetected()
    {
        var data = File.ReadAllBytes(TestPaths.FixtureFiles[0]);
        data[^5] ^= 0xFF;
        Assert.ThrowsAny<Exception>(() => Document.Decode(data));
    }

    /// <summary>What <c>vesper vrb dump</c> then <c>vesper vrb pack</c> do (Python: test_cli_dump_then_pack_keeps_the_value;
    /// the CLI itself is ported later, this is the library path it takes).</summary>
    [Fact]
    public void DumpThenPackKeepsTheValue()
    {
        var src = TestPaths.FixtureFiles[0];
        var sw = new StringWriter();
        JsonView.WriteDump(Document.Load(src), sw);
        var doc = Document.Load(src);
        JsonView.Pack(doc, PyJson.Loads(sw.ToString()));
        var data = doc.Encode();
        Document.Decode(data);
        Assert.Equal(Archive.Read(File.ReadAllBytes(src)).Main, Archive.Read(data).Main);
    }

    // --- beyond test_vrb.py ---------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void JsonViewOfTheJsonViewIsTheSame(string name)
    {
        // FromJson gives numbers their schema's CLR type, so its tree is the decoder's tree
        var doc = Document.Load(TestPaths.Fixture(name));
        var text = PyJson.Dumps(JsonView.ToJson(doc.Model, doc.RootSchema, doc.Root), indent: 1, ensureAscii: false);
        var back = JsonView.FromJson(doc.Model, doc.RootSchema, PyJson.Loads(text));
        Assert.Equal(text, PyJson.Dumps(JsonView.ToJson(doc.Model, doc.RootSchema, back), indent: 1, ensureAscii: false));
        AssertSameTree(doc.Root, back);
    }

    internal static void AssertSameTree(object? a, object? b, string path = "$")
    {
        switch (a)
        {
            case null:
                Assert.True(b is null, path);
                return;
            case Obj oa:
            {
                var ob = Assert.IsType<Obj>(b);
                Assert.True(oa.Type == ob.Type, path);
                Assert.True(oa.ObjectId == ob.ObjectId, path);
                Assert.Equal(oa.Keys.Order(), ob.Keys.Order());
                foreach (var (k, v) in oa) AssertSameTree(v, ob[k], $"{path}.{k}");
                return;
            }
            case Pairs pa:
            {
                var pb = Assert.IsType<Pairs>(b);
                Assert.True(pa.ObjectId == pb.ObjectId, path);
                Assert.True(pa.Count == pb.Count, path);
                for (int i = 0; i < pa.Count; i++)
                {
                    AssertSameTree(pa[i].Key, pb[i].Key, $"{path}[{i}].key");
                    AssertSameTree(pa[i].Value, pb[i].Value, $"{path}[{i}]");
                }
                return;
            }
            case List<object?> la:
            {
                var lb = Assert.IsAssignableFrom<List<object?>>(b);
                Assert.True(la.GetType() == lb.GetType(), path);
                Assert.True((la as Lst)?.ObjectId == (lb as Lst)?.ObjectId, path);
                Assert.True(la.Count == lb.Count, path);
                for (int i = 0; i < la.Count; i++) AssertSameTree(la[i], lb[i], $"{path}[{i}]");
                return;
            }
            case Boxed xa:
            {
                var xb = Assert.IsType<Boxed>(b);
                Assert.True(xa.Type == xb.Type && xa.ObjectId == xb.ObjectId, path);
                AssertSameTree(xa.Value, xb.Value, path + ".$value");
                return;
            }
            case byte[] ba:
                Assert.Equal(ba, Assert.IsType<byte[]>(b));
                return;
            default:
                Assert.True(b is not null && a.GetType() == b.GetType(), $"{path}: {a.GetType().Name} vs {b?.GetType().Name}");
                Assert.True(a.Equals(b), $"{path}: {a} vs {b}");
                return;
        }
    }

    [Fact]
    public void ValueTypesAreTheExactClrTypes()
    {
        var doc = Document.Load(TestPaths.Fixture("Grasshopper 1"));
        var root = doc.RootObj;
        Assert.IsType<int>(root["Roots"]);
        var entities = Assert.IsAssignableFrom<List<object?>>(root["Entities"]);
        var first = Assert.IsType<Name>(entities[0]);
        Assert.Equal(new Name(0), first);
        Assert.Equal(new Name(0L), first); // names compare by value, like Python ints
        Assert.Equal(new Name(0L).GetHashCode(), first.GetHashCode());
        var builders = Assert.IsAssignableFrom<List<object?>>(root["Builders"]);
        var grid = Assert.IsType<Obj>(builders[0]);
        Assert.Equal(0, grid.ObjectId);
        Assert.IsType<Name>(grid["Definition"]);
        Assert.IsType<Guid>(((Name)grid["Definition"]!).Value);
        var comps = Assert.IsType<List<object?>>(grid["ObjectBuilders"]);
        var transform = (Obj)((Obj)comps[0]!)["Value"]!;
        Assert.EndsWith("WorldTransformComponentObjectBuilder", doc.Model.SchemaDisplay(transform.Type));
        var pos = (IDictionary<string, object?>)((Obj)((Obj)transform["TransformWithEulerHint"]!)["Transform"]!)["Position"]!;
        Assert.IsType<double>(pos["X"]);
        Assert.Equal("2.3.0.2798", doc.GameVersion);
        Assert.Equal("VRage:Keen.VRage.Core.Game.Systems.EntityBundle", doc.RootTypeName);
    }

    [Fact]
    public void DocumentWithChunksRoundtrips()
    {
        // the fixtures have no extra chunks; give one the main payload as a second chunk and a delta encoded third
        var path = TestPaths.FixtureFiles[0];
        var raw = Archive.Read(File.ReadAllBytes(path));
        var withChunks = new RawArchive
        {
            Version = raw.Version,
            Bundles = raw.Bundles,
            TypeTable = raw.TypeTable,
            Main = raw.Main,
            Chunks =
            [
                new Chunk("Second", raw.Main.Data, raw.Main.RootType, Archive.CompressionZlib),
                new Chunk("Opaque", [1, 2, 3], raw.Main.RootType, Archive.CompressionNone, deltaEncoded: true),
            ],
        };
        var doc = Document.Decode(Archive.Write(withChunks));
        Assert.Single(doc.ExtraChunks);
        Assert.IsType<Obj>(doc.ExtraChunks["Second"]);
        var again = Archive.Read(doc.Encode());
        Assert.Equal(withChunks.Main, again.Main);
        Assert.Equal(withChunks.Chunks, again.Chunks);
        Assert.Equal(Archive.CompressionZlib, again.Chunks[0].Compression);
    }

    [Fact]
    public void ArchiveHeaderIsChecked()
    {
        var data = File.ReadAllBytes(TestPaths.FixtureFiles[0]);
        Assert.True(Archive.IsArchive(data));
        var bad = (byte[])data.Clone();
        bad[180] ^= 1; // header padding: only the checksum notices
        Assert.Contains("header checksum", Assert.Throws<ArchiveException>(() => Archive.Read(bad)).Message);
        Archive.Read(bad, verify: false);
        Assert.Contains("bad magic", Assert.Throws<ArchiveException>(() => Archive.Read(new byte[200])).Message);
        Assert.Contains("too small", Assert.Throws<ArchiveException>(() => Archive.Read(new byte[10])).Message);
    }

    [Fact]
    public void XxHash64MatchesPython()
    {
        var lines = File.ReadAllLines(TestPaths.Data("xxh64.txt")).Where(l => !l.StartsWith('#')).ToArray();
        var data = Convert.FromHexString(lines[0]);
        foreach (var line in lines.Skip(1))
        {
            var parts = line.Split(' ');
            int n = int.Parse(parts[0]);
            Assert.Equal(Convert.ToUInt64(parts[1], 16), Archive.Checksum(data.AsSpan(0, n)));
            Assert.Equal(Convert.ToUInt64(parts[2], 16), XxHash64.Hash(data.AsSpan(0, n), 0));
        }
    }
}
