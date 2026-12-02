using Vesper.Core.Json;

namespace Vesper.Core.Tests;

/// <summary>The Python behaviors the model relies on, against values printed by CPython 3.13 (format(x, "g"),
/// shlex.split, fnmatch on Windows, str.format, repr).</summary>
public class PyTests
{
    [Theory]
    [InlineData(0.5, "0.5")]
    [InlineData(1.0, "1")]
    [InlineData(100.0, "100")]
    [InlineData(1e-5, "1e-05")]
    [InlineData(123456789.0, "1.23457e+08")]
    [InlineData(0.1 + 0.2, "0.3")]
    [InlineData(2.5, "2.5")]
    [InlineData(1e16, "1e+16")]
    [InlineData(1234567.0, "1.23457e+06")]
    [InlineData(-0.0, "-0")]
    [InlineData(double.PositiveInfinity, "inf")]
    [InlineData(0.000123456789, "0.000123457")]
    [InlineData(12345.6789, "12345.7")]
    public void FormatG(double x, string expected) => Assert.Equal(expected, Py.FormatG(x));

    [Theory]
    [InlineData(3.14159, 1, "3")]
    [InlineData(3.14159, 3, "3.14")]
    [InlineData(3.14159, 12, "3.14159")]
    [InlineData(0.000125, 1, "0.0001")] // half-even on the exact binary value
    [InlineData(0.000125, 3, "0.000125")]
    [InlineData(2.5e-07, 1, "2e-07")]
    [InlineData(2.5e-07, 12, "2.5e-07")]
    [InlineData(99999.5, 1, "1e+05")]
    [InlineData(99999.5, 3, "1e+05")]
    [InlineData(99999.5, 12, "99999.5")]
    public void FormatGPrecision(double x, int precision, string expected) => Assert.Equal(expected, Py.FormatG(x, precision));

    [Fact]
    public void ShlexSplit()
    {
        Assert.Equal(["type=hydrogen tank", "grid=0"], Py.ShlexSplit("type=\"hydrogen tank\" grid=0"));
        Assert.Equal(["a", "b c", "d e"], Py.ShlexSplit("a 'b c' d\\ e"));
        Assert.Equal(["name=Thruster*", "!grid=0"], Py.ShlexSplit("name=Thruster* !grid=0"));
        Assert.Equal(["x\"y", "z"], Py.ShlexSplit("\"x\\\"y\" z"));
        Assert.Equal([""], Py.ShlexSplit("''"));
    }

    [Theory]
    [InlineData("Thruster Up 1", "thruster*", true, false)]
    [InlineData("Light [2]", "light [[]2]", true, false)]
    [InlineData("abc", "a?c", true, true)]
    [InlineData("a/b", "a*", true, true)]
    [InlineData("ABC", "[!x]bc", true, false)]
    [InlineData("x.y", "*.Y", true, false)]
    public void Fnmatch(string name, string pattern, bool windows, bool caseSensitive)
    {
        Assert.Equal(windows, Py.Fnmatch(name, pattern)); // os.path.normcase on Windows: case-insensitive
        Assert.Equal(caseSensitive, Py.FnmatchCase(name, pattern));
    }

    [Theory]
    [InlineData("Thruster {thrust} {n}", "Thruster Up 3")]
    [InlineData("{type:>12}|{n:03}", "     Battery|003")]
    [InlineData("{n:<4}x{{lit}}", "3   x{lit}")]
    [InlineData("{name!r}", "\"a'b\"")]
    [InlineData("{n:+d}", "+3")]
    [InlineData("{name:.3}", "a'b")]
    [InlineData("{n:x}", "3")]
    public void Format(string template, string expected)
    {
        var kw = new Dictionary<string, object?> { ["thrust"] = "Up", ["n"] = 3L, ["type"] = "Battery", ["name"] = "a'b" };
        Assert.Equal(expected, Py.Format(template, kw));
        Assert.Equal("1,234,567", Py.Format("{n:,}", new Dictionary<string, object?> { ["n"] = 1234567L }));
        Assert.Equal("ff", Py.Format("{n:x}", new Dictionary<string, object?> { ["n"] = 255L }));
    }

    /// <summary>Thousands of templates and format specs (Differential/format_reference.py wrote Data/py_format.json).</summary>
    [Fact]
    public void FormatMatchesCPython()
    {
        var cases = ((List<object?>)PyJson.Loads(File.ReadAllText(TestPaths.Data("py_format.json")))!).Cast<List<object?>>().ToList();
        var failures = new List<string>();
        foreach (var c in cases)
        {
            var t = (string)c[0]!;
            var n = (long)c[1]!;
            var kw = new Dictionary<string, object?>
            {
                ["n"] = n, ["w"] = 3L, ["name"] = "Battery 1.5 m", ["type"] = "é☃", ["thrust"] = "", ["facing"] = "Up",
            };
            string got;
            try
            {
                got = Py.Format(t, kw);
            }
            catch (Exception e)
            {
                var kind = e switch
                {
                    PyKeyError => "KeyError",
                    PyIndexError => "IndexError",
                    PyValueError => "ValueError",
                    PyTypeError => "TypeError",
                    OverflowException => "OverflowError",
                    _ => e.GetType().Name,
                };
                got = $"{kind}: {e.Message}";
            }
            var want = c[2] is JsonDict d ? $"{d["error"]}: {d["message"]}" : (string)c[2]!;
            if (got != want) failures.Add($"{PyJson.ReprString(t)} n={n}: python {PyJson.ReprString(want)}, C# {PyJson.ReprString(got)}");
        }
        Assert.True(failures.Count == 0, $"{failures.Count} of {cases.Count} differ:\n" + string.Join("\n", failures.Take(60)));
    }

    [Fact]
    public void FormatErrors()
    {
        var kw = new Dictionary<string, object?> { ["n"] = 1L };
        Assert.Equal("nope", Assert.Throws<PyKeyError>(() => Py.Format("X {nope}", kw)).Message);
        Assert.Equal("Single '{' encountered in format string", Assert.Throws<PyValueError>(() => Py.Format("X {", kw)).Message);
        Assert.Equal("unmatched '{' in format spec", Assert.Throws<PyValueError>(() => Py.Format("{n:d", kw)).Message);
        Assert.Equal("Replacement index 0 out of range for positional args tuple", Assert.Throws<PyIndexError>(() => Py.Format("{0}", kw)).Message);
        Assert.Equal("Single '}' encountered in format string", Assert.Throws<PyValueError>(() => Py.Format("}", kw)).Message);
    }

    [Fact]
    public void Repr()
    {
        Assert.Equal("1.0", Py.Repr(1.0));
        Assert.Equal("0.1", Py.Repr(0.1));
        Assert.Equal("1e+22", Py.Repr(1e22));
        Assert.Equal("1e-07", Py.Repr(1e-7));
        Assert.Equal("\"a'b\"", Py.Repr("a'b"));
        Assert.Equal("'a\"b'", Py.Repr("a\"b"));
        Assert.Equal("'x\\ny'", Py.Repr("x\ny"));
        // what str.isprintable rejects is escaped (a lone surrogate too); CPython 3.13 prints this for the same text
        int[] codePoints = ['a', 0xA0, 'b', 0x200B, 'c', 0x1F600, 0xE0001, 0xE000, 0x7F, 0x85, 0x2028, 0x378, 0xDC80, 0xE9];
        var text = string.Concat(codePoints.Select(c => c > 0xFFFF ? char.ConvertFromUtf32(c) : ((char)c).ToString()));
        var python = ("'a/xa0b/u200bc" + char.ConvertFromUtf32(0x1F600) + "/U000e0001/ue000/x7f/x85/u2028/u0378/udc80"
                      + (char)0xE9 + "'").Replace('/', '\\');
        Assert.Equal(python, Py.Repr(text));
        Assert.Equal("None", Py.Repr(null));
        Assert.Equal("True", Py.Repr(true));
        Assert.Equal("[1, 'a']", Py.Repr(new List<object?> { 1L, "a" }));
    }

    [Fact]
    public void IsoNowLooksLikePython()
    {
        // datetime.now().astimezone().isoformat(): microseconds and a +hh:mm offset
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d{6})?[+-]\d\d:\d\d$", Py.IsoNow());
    }
}
