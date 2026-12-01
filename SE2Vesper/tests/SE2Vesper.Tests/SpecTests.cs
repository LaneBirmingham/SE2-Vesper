using SE2Vesper.Flight;
using SE2Vesper.Math;
using SE2Vesper.Missions;

namespace SE2Vesper.Tests;

public class SpecTests
{
    public const string Example = """
        {
          "name": "Survey the nearest asteroid",
          "drone": "Scout",
          "home": "auto",
          "limits": {"max_speed": 40, "min_battery": 0.25, "safe_distance": 30},
          "on_pilot": "pause",
          "mark_finds": true,
          "steps": [
            {"do": "undock"},
            {"do": "goto", "to": {"asteroid": "nearest", "distance": 400}, "speed": 35},
            {"do": "survey", "asteroid": "nearest", "standoff": 120, "cap": 120, "dwell": 1},
            {"do": "scan", "seconds": 5},
            {"do": "mark", "name": "Survey end"},
            {"do": "goto", "to": [100, 20, -300], "face": "keep"},
            {"do": "return_home"},
            {"do": "dock"}
          ]
        }
        """;

    [Fact]
    public void Parses_the_documented_example()
    {
        var spec = MissionSpec.Parse(Example, out var errors);
        Assert.Empty(errors);
        Assert.NotNull(spec);
        Assert.Equal("Scout", spec!.Drone);
        Assert.Equal(0.25, spec.Limits.MinBattery);
        Assert.Equal(40, spec.Limits.MaxSpeed);
        Assert.Equal(8, spec.Steps.Count);
        var survey = Assert.IsType<StepSpec.Survey>(spec.Steps[2]);
        Assert.Equal(120, survey.Standoff);
        Assert.Equal(120, survey.Cap);
        var go = Assert.IsType<StepSpec.Goto>(spec.Steps[5]);
        Assert.Equal(new V3(100, 20, -300), Assert.IsType<TargetSpec.Point>(go.To).Position);
        Assert.Equal(FaceMode.Keep, go.Face);
        Assert.IsType<StepSpec.Dock>(spec.Steps[7]);
    }

    [Theory]
    [InlineData("""{"drone": "x", "steps": [{"do": "wait", "seconds": 1}], "limits": {"max_sped": 3}}""", "limits.max_sped: unknown key")]
    [InlineData("""{"drone": "x", "steps": [{"do": "wait", "seconds": 1}, {"do": "goto", "to": [1, 2]}]}""", "steps[1].to: must be a position")]
    [InlineData("""{"drone": "x", "steps": [{"do": "warp"}]}""", "steps[0].do: unknown step \"warp\"")]
    [InlineData("""{"drone": "x", "steps": [{"do": "wait"}]}""", "steps[0].seconds: is required")]
    [InlineData("""{"steps": [{"do": "scan"}]}""", "drone: is required")]
    [InlineData("""{"drone": "x", "steps": []}""", "steps: must be a non-empty list")]
    [InlineData("""{"drone": "x", "steps": [{"do": "survey", "center": [0, 0, 0]}]}""", "steps[0].radius: is required")]
    [InlineData("""{"drone": "x", "steps": [{"do": "goto", "to": [0, 0, 0], "speed": -4}]}""", "steps[0].speed: must be > 0.5")]
    [InlineData("""{"drone": "x", "on_pilot": "ignore", "steps": [{"do": "scan"}]}""", "on_pilot: must be one of")]
    [InlineData("""{"drone": "x", "steps": [{"do": "scan"}],}""", null)]
    [InlineData("""{"drone": "x" "steps": []}""", "not valid JSON")]
    public void Reports_mistakes_with_their_path(string json, string? expected)
    {
        var spec = MissionSpec.Parse(json, out var errors);
        if (expected is null)
        {
            Assert.Empty(errors);
            Assert.NotNull(spec);
            return;
        }
        Assert.Null(spec);
        Assert.Contains(errors, e => e.Contains(expected));
    }
}

public class NamesTests
{
    [Fact]
    public void Game_names_with_no_break_spaces_match_typed_names()
    {
        Assert.True(SE2Vesper.Names.Same("Connector 1.5\u00A0m", "connector 1.5 m"));
        Assert.True(SE2Vesper.Names.Same("  Blue   Fighter ", "blue fighter"));
        Assert.False(SE2Vesper.Names.Same("Connector 1.5 m", "Connector 2.5 m"));
        Assert.True(SE2Vesper.Names.Contains("Keen - Blue\u00A0Miner", "blue miner"));
    }
}
