using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vesper.Core.Json;

namespace Vesper.Core.Tests;

/// <summary>PyJson against reference output from CPython (Data/*.txt, Data/*.json; regenerate them with CPython, never
/// by hand).</summary>
public class PyJsonTests
{
    /// <summary>float_repr.txt: edge cases and random doubles and floats; float_repr_pow2.txt: every power of two and
    /// its neighbours, where .NET 9's own shortest formatting is wrong twice (2^-25, 2^-958).</summary>
    [Theory]
    [InlineData("float_repr.txt", 2000)]
    [InlineData("float_repr_pow2.txt", 6000)]
    public void FloatReprMatchesPython(string file, int atLeast)
    {
        int n = 0;
        var bad = new List<string>();
        foreach (var line in File.ReadLines(TestPaths.Data(file)))
        {
            if (line.StartsWith('#')) continue;
            var parts = line.Split(' ');
            double d = BitConverter.Int64BitsToDouble(unchecked((long)Convert.ToUInt64(parts[0], 16)));
            string got = PyJson.FloatRepr(d);
            if (got != parts[1]) bad.Add($"{parts[0]}: python {parts[1]}, ours {got}");
            n++;
        }
        Assert.True(n > atLeast, $"only {n} values");
        Assert.Empty(bad);
    }

    [Theory]
    [InlineData(1.0, "1.0")]
    [InlineData(1e-05, "1e-05")]
    [InlineData(0.1, "0.1")]
    [InlineData(1e16, "1e+16")]
    [InlineData(1e15, "1000000000000000.0")]
    [InlineData(-0.0, "-0.0")]
    [InlineData(0.0001, "0.0001")]
    [InlineData(1.5e300, "1.5e+300")]
    [InlineData(2.98023223876953125e-08, "2.9802322387695312e-08")] // 2^-25: .NET's "R" says 2.980232238769531E-08
    [InlineData(double.NaN, "nan")]
    [InlineData(double.NegativeInfinity, "-inf")]
    public void FloatReprExamples(double d, string expected) => Assert.Equal(expected, PyJson.FloatRepr(d));

    [Fact]
    public void FloatWidenedFromSingleLikePython()
    {
        // a Single read from a file is a double in Python before it is printed
        Assert.Equal("0.10000000149011612", PyJson.Dumps(0.1f));
        Assert.Equal("0.574999988079071", PyJson.Dumps(0.57499998807907104f));
    }

    public static IEnumerable<object[]> DumpCases()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(TestPaths.Data("json_dumps.json")));
        int i = 0;
        foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray())
            yield return [i++, c.GetProperty("input").GetString()!];
    }

    [Theory]
    [MemberData(nameof(DumpCases))]
    public void LoadsThenDumpsMatchesPython(int index, string input)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(TestPaths.Data("json_dumps.json")));
        var outputs = doc.RootElement.GetProperty("cases")[index].GetProperty("outputs");
        var v = PyJson.Loads(input);
        Assert.Equal(outputs.GetProperty("none_ascii").GetString(), PyJson.Dumps(v));
        Assert.Equal(outputs.GetProperty("none_utf8").GetString(), PyJson.Dumps(v, ensureAscii: false));
        Assert.Equal(outputs.GetProperty("1_ascii").GetString(), PyJson.Dumps(v, indent: 1));
        Assert.Equal(outputs.GetProperty("1_utf8").GetString(), PyJson.Dumps(v, indent: 1, ensureAscii: false));
        Assert.Equal(outputs.GetProperty("2_utf8").GetString(), PyJson.Dumps(v, indent: 2, ensureAscii: false));
        Assert.Equal(outputs.GetProperty("0_ascii").GetString(), PyJson.Dumps(v, indent: 0));
    }

    [Fact]
    public void LoadErrorsMatchPython()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(TestPaths.Data("json_dumps.json")));
        foreach (var c in doc.RootElement.GetProperty("errors").EnumerateArray())
        {
            var input = c.GetProperty("input").GetString()!;
            var expected = c.GetProperty("error").GetString();
            var e = Assert.Throws<PyJsonDecodeException>(() => PyJson.Loads(input));
            Assert.Equal(expected, e.Message);
        }
    }

    [Fact]
    public void LoadsGivesPythonTypes()
    {
        var v = (JsonDict)PyJson.Loads("{\"i\": 1, \"f\": 1.0, \"big\": 18446744073709551615, \"huge\": 123456789012345678901234567890, \"n\": null, \"l\": [true]}")!;
        Assert.IsType<long>(v["i"]);
        Assert.IsType<double>(v["f"]);
        Assert.IsType<ulong>(v["big"]);
        Assert.IsType<BigInteger>(v["huge"]);
        Assert.Null(v["n"]);
        Assert.Equal(new List<object?> { true }, v["l"]);
        Assert.Equal(new[] { "i", "f", "big", "huge", "n", "l" }, v.Keys);
    }

    [Fact]
    public void JsonDictKeepsOrderAfterRemoval()
    {
        var d = new JsonDict { ["a"] = 1L, ["b"] = 2L, ["c"] = 3L };
        d.Remove("a");
        d["a"] = 4L;
        d["b"] = 5L;
        Assert.Equal("{\"b\": 5, \"c\": 3, \"a\": 4}", PyJson.Dumps(d));
    }

    [Fact]
    public void DumpsTakesOtherClrShapes()
    {
        var o = new Dictionary<string, object?>
        {
            ["node"] = JsonNode.Parse("{\"x\": [1, 2.50, \"s\"], \"y\": null}"),
            ["arr"] = new[] { 1, 2 },
            ["c"] = 'q',
            [""] = new Dictionary<int, bool> { [3] = true },
        };
        Assert.Equal("{\"node\": {\"x\": [1, 2.5, \"s\"], \"y\": null}, \"arr\": [1, 2], \"c\": \"q\", \"\": {\"3\": true}}",
            PyJson.Dumps(o));
        Assert.Throws<ArgumentException>(() => PyJson.Dumps(new object()));
        Assert.Equal("\"System.Object\"", PyJson.Dumps(new object(), @default: x => x.ToString()));
    }

    [Fact]
    public void LoneSurrogatesSurviveTheRoundTrip()
    {
        // Python could not even write this text without ensure_ascii; we escape it and read it back
        var s = "a\ud800b";
        Assert.Equal("\"a\\ud800b\"", PyJson.Dumps(s, ensureAscii: false));
        Assert.Equal(s, PyJson.Loads(PyJson.Dumps(s, ensureAscii: false)));
        Assert.Equal("\"\U0001F680\"", PyJson.Dumps("\U0001F680", ensureAscii: false));
    }
}
