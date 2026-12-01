using SE2Vesper.Missions;
using SE2Vesper.Ships;
using SE2Vesper.Tests.Sim;

namespace SE2Vesper.Tests;

/// <summary>The game's top speed (300 m/s in SE2) and the cockpit speed limiter.</summary>
public class SpeedTests
{
    [Fact]
    public void The_game_top_speed_is_300_and_caps_every_step()
    {
        var sc = new Scenario(docked: false);
        Assert.Equal(300, IWorld.GameMaxSpeed);
        var spec = Scenario.Spec("""{"drone": "Scout", "limits": {"max_speed": 450}, "steps": [{"do": "goto", "to": [0, 0, 9000], "speed": 450}]}""");
        var ctx = new MissionContext { Spec = spec, Drone = sc.Drone, World = sc.World, Flight = new() };
        Assert.Equal(300, ctx.CruiseSpeed(450));
        Assert.Equal(300, ctx.CruiseSpeed(null));
        var report = MissionCheck.Run(spec, sc.Drone, sc.World);
        Assert.Contains(report.Warnings, w => w.Contains("above the game's top speed of 300 m/s"));
    }

    [Fact]
    public void Check_says_the_cockpit_limiter_is_lifted_for_the_flight()
    {
        var sc = new Scenario(docked: false);
        sc.Drone.SpeedLimit = 20;
        var fast = MissionCheck.Run(Scenario.Spec("""{"drone": "Scout", "limits": {"max_speed": 120}, "steps": [{"do": "goto", "to": [0, 0, 3000]}]}"""), sc.Drone, sc.World);
        Assert.Contains(fast.Warnings, w => w.Contains("speed limiter is on at 20 m/s"));
        var slow = MissionCheck.Run(Scenario.Spec("""{"drone": "Scout", "limits": {"max_speed": 15}, "steps": [{"do": "goto", "to": [0, 0, 3000]}]}"""), sc.Drone, sc.World);
        Assert.DoesNotContain(slow.Warnings, w => w.Contains("speed limiter"));
    }

    [Fact]
    public void A_ship_without_working_thrusters_cannot_be_planned_to_move()
    {
        var sc = new Scenario(docked: false);
        sc.Drone.Thrust = Thrust6.None; // e.g. pasted in survival: thrusters not built, or off
        var go = MissionCheck.Run(Scenario.Spec("""{"drone": "Scout", "steps": [{"do": "goto", "to": [0, 300, 0]}]}"""), sc.Drone, sc.World);
        Assert.False(go.Ok);
        Assert.Contains(go.Errors, e => e.Contains("no working thrusters"));
        var scan = MissionCheck.Run(Scenario.Spec("""{"drone": "Scout", "steps": [{"do": "scan", "seconds": 5}]}"""), sc.Drone, sc.World);
        Assert.DoesNotContain(scan.Errors, e => e.Contains("thrusters"));
    }
}
