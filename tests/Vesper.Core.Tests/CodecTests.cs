using Vesper.Core.Json;
using Vesper.Core.Vrb;

namespace Vesper.Core.Tests;

/// <summary>Encoder and decoder corners the fixtures do not reach, on a small hand-made type model.</summary>
public class CodecTests
{
    private const int Point = 512, IntList = 513, StrLongDict = 514, Padded = 515, Thing = 516, Shared = 517;

    /// <summary>Test.Thing { A: int, B?: string, P: Point, L: List&lt;int&gt;, D: Dictionary&lt;string, long&gt;,
    /// O: object, Q: Padded, S: Shared (shared reference class) }.</summary>
    private static TypeModel Model()
    {
        var names = new List<TypeName>
        {
            new SimpleName("Test.Point", 1),
            new SimpleName("Test.Thing"),
            new GenericName(Predefined.List, [Predefined.Int32]),
            new GenericName(Predefined.Dictionary, [Predefined.String, Predefined.Int64]),
            new SimpleName("Test.Padded", 1),
            new SimpleName("Test.Shared"),
        };
        const int blitStruct = TypeFlags.ValueType | TypeFlags.DiskBlittable;
        var schemas = new List<Schema>
        {
            new CompositeSchema(Point, 512, blitStruct, 0, 8,
                [new Member("X", 0, 0, Predefined.Single), new Member("Y", 0, 4, Predefined.Int32)]),
            new ListSchema(IntList, 514, Predefined.Int32),
            new DictSchema(StrLongDict, 515, Predefined.String, Predefined.Int64),
            new CompositeSchema(Padded, 516, blitStruct, 0, 8,
                [new Member("A", 0, 0, Predefined.Byte), new Member("B", 0, 4, Predefined.Int32)]),
            new CompositeSchema(Thing, 513, 0, 0, -1,
            [
                new Member("A", 0, -1, Predefined.Int32),
                new Member("B", SerializerFlags.Optional, -1, Predefined.String),
                new Member("P", 0, -1, Point),
                new Member("L", 0, -1, IntList),
                new Member("D", 0, -1, StrLongDict),
                new Member("O", 0, -1, Predefined.Object),
                new Member("Q", 0, -1, Padded),
                new Member("S", 0, -1, Shared),
            ]),
            new CompositeSchema(Shared, 517, TypeFlags.SharedReference, 0, -1, [new Member("N", 0, -1, Predefined.Int64)]),
        };
        return new TypeModel(names, schemas);
    }

    private static Obj Sample() => new(Thing)
    {
        ["A"] = 5,
        ["P"] = new Obj(Point) { ["X"] = 1.5f, ["Y"] = -2 },
        ["L"] = new List<object?> { 1, 2, 3 },
        ["D"] = new Pairs { { "a", 1L }, { "b", -1L } },
        ["O"] = new Boxed(Predefined.Int32, 7),
        ["Q"] = new Obj(Padded) { ["A"] = (byte)1, ["B"] = 2 },
        ["S"] = new Obj(Shared, objectId: 3) { ["N"] = 9L },
    };

    private static byte[] Encode(TypeModel m, object? v) => new Encoder(m).WriteRoot(Thing, v);

    private static object? Decode(TypeModel m, byte[] data) => new Decoder(m, data).ReadRoot(Thing);

    [Fact]
    public void HandMadeModelSerializesAndRoundtrips()
    {
        var m = Model();
        var table = m.Serialize();
        Assert.Equal(table, TypeModel.Parse(table).Serialize());
        var data = Encode(m, Sample());
        var back = Decode(m, data);
        VrbTests.AssertSameTree(Sample(), back);
        Assert.Equal(data, Encode(m, back));
        Assert.Equal("System.Collections.Generic.Dictionary<System.String, System.Int64>", m.SchemaDisplay(StrLongDict));
    }

    [Fact]
    public void EncoderTakesAnyNumberThatFits()
    {
        var m = Model();
        var exact = Encode(m, Sample());
        var loose = Sample();
        loose["A"] = 5L;
        loose["P"] = new Dictionary<string, object?> { ["X"] = 1.5, ["Y"] = (short)-2 }; // a plain dictionary, not a typed value
        loose["L"] = new[] { 1L, 2L, 3L };
        loose["Q"] = new Obj(Padded) { ["A"] = 1, ["B"] = 2UL };
        loose["S"] = new Obj(Shared, objectId: 3) { ["N"] = 9 };
        Assert.Equal(exact, Encode(m, loose));
    }

    [Fact]
    public void EncoderErrorsSayWhereAndWhy()
    {
        var m = Model();
        var v = Sample();
        v["A"] = 1L << 40;
        var e = Assert.Throws<CodecException>(() => Encode(m, v));
        Assert.Contains("bad value", e.Message);
        Assert.Contains("path A", e.Message);

        v = Sample();
        v["A"] = 1.5;
        Assert.Contains("not an integer", Assert.Throws<CodecException>(() => Encode(m, v)).Message);

        v = Sample();
        v["Nope"] = 1;
        Assert.Contains("unknown member(s) ['Nope'] for Test.Thing", Assert.Throws<CodecException>(() => Encode(m, v)).Message);

        v = Sample();
        v.Remove("P");
        Assert.Contains("missing required member 'P'", Assert.Throws<CodecException>(() => Encode(m, v)).Message);

        v = Sample();
        v["O"] = 7;
        Assert.Contains("polymorphic slot needs a typed value", Assert.Throws<CodecException>(() => Encode(m, v)).Message);

        v = Sample();
        ((Obj)v["S"]!).ObjectId = null;
        Assert.Contains("missing its object id", Assert.Throws<CodecException>(() => Encode(m, v)).Message);

        v = Sample();
        ((Obj)v["P"]!)["X"] = 1e300;
        Assert.Contains("float too large", Assert.Throws<CodecException>(() => Encode(m, v)).Message);
    }

    [Fact]
    public void OptionalMembersAreMissingKeys()
    {
        var m = Model();
        var v = Sample();
        var without = Encode(m, v);
        Assert.False(((Obj)Decode(m, without)!).ContainsKey("B"));
        v["B"] = "hi";
        var with = Encode(m, v);
        Assert.Equal("hi", ((Obj)Decode(m, with)!)["B"]);
        v["B"] = null;
        Assert.Null(((Obj)Decode(m, Encode(m, v))!)["B"]);
        Assert.Equal(without.Length + 1 + 4 + 4, with.Length); // presence byte, then prefix + length + 2 chars
    }

    [Fact]
    public void BlittablePaddingSurvives()
    {
        var m = Model();
        var v = Sample();
        ((Obj)v["Q"]!).Pad = [1, 0xAA, 0xBB, 0xCC, 2, 0, 0, 0];
        var data = Encode(m, v);
        var q = (Obj)((Obj)Decode(m, data)!)["Q"]!;
        Assert.Equal(new byte[] { 1, 0xAA, 0xBB, 0xCC, 2, 0, 0, 0 }, q.Pad);
        var j = JsonView.ToJson(m, Thing, Decode(m, data));
        Assert.Contains("\"$pad\": \"01aabbcc02000000\"", PyJson.Dumps(j));
        Assert.Equal(data, Encode(m, JsonView.FromJson(m, Thing, PyJson.Loads(PyJson.Dumps(j)))));
        // zero padding is not worth remembering
        Assert.Null(((Obj)((Obj)Decode(m, Encode(m, Sample()))!)["Q"]!).Pad);
    }

    [Fact]
    public void DecoderReportsBadData()
    {
        var m = Model();
        var data = Encode(m, Sample());
        var longer = data.Concat(new byte[] { 0 }).ToArray();
        Assert.Contains("1 trailing bytes after root value", Assert.Throws<CodecException>(() => Decode(m, longer)).Message);
        var shorter = data[..^3];
        var e = Assert.Throws<CodecException>(() => Decode(m, shorter));
        Assert.Contains("unexpected end of data", e.Message);
        Assert.Contains("(path S.N)", e.Message);
        Assert.Throws<CodecException>(() => new Decoder(m, data, deltaEncoded: true));
    }

    [Fact]
    public void NonFiniteFloatsGoThroughJsonLikePython()
    {
        var m = Model();
        var v = Sample();
        ((Obj)v["P"]!)["X"] = float.NaN;
        var j = (JsonDict)JsonView.ToJson(m, Thing, v)!;
        Assert.Equal("{\"$float\": \"nan\"}", PyJson.Dumps(((JsonDict)j["P"]!)["X"]));
        var data = Encode(m, JsonView.FromJson(m, Thing, PyJson.Loads(PyJson.Dumps(j))));
        // Python's math.nan packed as a float: 0x7fc00000 (.NET's double.NaN would give 0xffc00000)
        var back = (float)((Obj)((Obj)Decode(m, data)!)["P"]!)["X"]!;
        Assert.Equal(0x7fc00000, BitConverter.SingleToInt32Bits(back));
    }

    [Fact]
    public void JsonViewConventions()
    {
        var m = Model();
        var j = (JsonDict)JsonView.ToJson(m, Thing, Sample())!;
        Assert.Equal("{\"$type\": \"System.Int32\", \"$value\": 7}", PyJson.Dumps(j["O"]));
        Assert.Equal("[[\"a\", 1], [\"b\", -1]]", PyJson.Dumps(j["D"]));
        Assert.Equal("{\"$id\": 3, \"N\": 9}", PyJson.Dumps(j["S"]));
        Assert.Equal("{\"X\": 1.5, \"Y\": -2}", PyJson.Dumps(j["P"]));
        j["Q"] = new JsonDict { ["A"] = 1L, ["B"] = 2L, ["Extra"] = 0L };
        var e = Assert.Throws<JsonViewException>(() => JsonView.FromJson(m, Thing, j));
        Assert.Contains("unknown member(s) ['Extra'] for Test.Padded; valid: ['A', 'B'] (path Q)", e.Message);
        j["Q"] = new JsonDict { ["A"] = 1L, ["B"] = 2L };
        j["O"] = new JsonDict { ["$type"] = "Test.Nope", ["$value"] = 1L };
        Assert.Contains("type 'Test.Nope' is not in this archive's type model",
            Assert.Throws<JsonViewException>(() => JsonView.FromJson(m, Thing, j)).Message);
    }

    [Fact]
    public void ObjIsAnOrderedDict()
    {
        var o = new Obj(7) { ["b"] = 1, ["a"] = 2, ["c"] = 3 };
        Assert.Equal(new[] { "b", "a", "c" }, o.Keys);
        o.Remove("b");
        o["b"] = 4; // back at the end, like a Python dict
        o["a"] = 5; // in place
        Assert.Equal(new[] { "a", "c", "b" }, o.Keys);
        Assert.Equal(new object?[] { 5, 3, 4 }, o.Values);
        Assert.Null(o.Get("zz"));
        Assert.Throws<KeyNotFoundException>(() => o["zz"]);
        Assert.Throws<ArgumentException>(() => o.Add("a", 1));
        Assert.Throws<InvalidOperationException>(() =>
        {
            foreach (var kv in o) o["new"] = 1;
        });
        Assert.Equal("{\"a\": 5, \"c\": 3, \"b\": 4, \"new\": 1}", PyJson.Dumps(o));
    }

    [Fact]
    public void DecodedObjectsCopyTheirKeysBeforeChanging()
    {
        // two decoded structs share their schema's key array; changing one must not touch the other
        var m = Model();
        var v = Sample();
        v["L"] = new List<object?> { 1 };
        var back1 = (Obj)Decode(m, Encode(m, v))!;
        var back2 = (Obj)Decode(m, Encode(m, v))!;
        var p1 = (Obj)back1["P"]!;
        var p2 = (Obj)back2["P"]!;
        p1.Remove("X");
        p1["Z"] = 1;
        Assert.Equal(new[] { "Y", "Z" }, p1.Keys);
        Assert.Equal(new[] { "X", "Y" }, p2.Keys);
        Assert.Equal(1.5f, p2["X"]);
        p1.Remove("Z");
        p1["X"] = 1.5f;
        Assert.Equal(Encode(m, back2), Encode(m, back1)); // member order in the object does not matter to the encoder
    }

    [Fact]
    public void ValueEquality()
    {
        Assert.Equal(new Name(5), new Name(5UL));
        Assert.NotEqual(new Name(5), new Name("5"));
        Assert.Equal(new Name(Guid.Empty), new Name(Guid.Empty));
        Assert.Equal(new Raw([1, 2]), new Raw([1, 2]));
        Assert.Equal(new TypeRef(600), new TypeRef(600));
        Assert.True(VrbValues.ValueEquals((byte)3, 3L));
    }

    [Fact]
    public void ImportSchemaCopiesWhatItNeeds()
    {
        var src = Model();
        var dst = new TypeModel();
        int idx = dst.ImportSchema(src, Thing);
        Assert.Equal("Test.Thing", dst.SchemaDisplay(idx));
        Assert.Equal(idx, dst.ImportSchema(src, Thing)); // known by display name
        // every schema it uses came along, and a value written with the source model reads with the copy
        var data = Encode(src, Sample());
        var back = new Decoder(dst, data).ReadRoot(idx);
        Assert.Equal(PyJson.Dumps(JsonView.ToJson(src, Thing, Sample())), PyJson.Dumps(JsonView.ToJson(dst, idx, back)));
        Assert.Equal(dst.Serialize(), TypeModel.Parse(dst.Serialize()).Serialize());
    }
}
