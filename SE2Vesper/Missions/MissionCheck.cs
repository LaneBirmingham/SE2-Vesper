using SE2Vesper.Flight;
using SE2Vesper.Math;
using SE2Vesper.Planning;
using SE2Vesper.Ships;

namespace SE2Vesper.Missions;

public sealed record StepPlan
{
    public required int Step { get; init; }
    public required string Kind { get; init; }
    public required string Summary { get; init; }
    public double Distance { get; init; }
    public double Seconds { get; init; }
    public int? Waypoints { get; init; }
    public V3? EndsAt { get; init; }
}

public sealed record MissionCheckReport
{
    public required bool Ok { get; init; }
    public required IReadOnlyList<string> Errors { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
    public string? Drone { get; init; }
    public string? DroneId { get; init; }
    public string? Home { get; init; }
    /// <summary>The holo table scanning nearest the ship and its scan range ("the holo table on Base, 20 km").</summary>
    public string? Scan { get; init; }
    /// <summary>Meters of the plan through uncharted space (nothing known there: it avoids nothing).</summary>
    public double Uncharted { get; init; }
    public IReadOnlyList<StepPlan> Steps { get; init; } = [];
    public double Distance { get; init; }
    public double Seconds { get; init; }
    /// <summary>Where the plan goes (for the hologram); not part of the JSON answer.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public PlanGeometry? Geometry { get; init; }
}

/// <summary>
/// Dry run of a mission against the live world: resolves every target, plans the routes and the survey patterns and
/// estimates distance and time, without moving anything. The plan the runner flies can differ where it measures the
/// real asteroid surface.
/// </summary>
public static class MissionCheck
{
    /// <param name="world">The world as Vesper knows it (a <see cref="KnownWorld"/> from the link host).</param>
    /// <param name="knowledge">What is charted: flying outside it is a warning (null: the world is all known).</param>
    public static MissionCheckReport Run(MissionSpec spec, IDrone drone, IWorld world, Knowledge? knowledge = null)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var ctx = new MissionContext { Spec = spec, Drone = drone, World = world, Flight = new FlightController() };
        ShipState s = drone.Read();
        ctx.Heading = MissionContext.HeadingFrame(s);

        var home = MissionRunner.ResolveHome(ctx, s, out var homeError);
        if (home is null)
            errors.Add(homeError ?? "home not found");
        ctx.Home = home;

        if (s.Piloted)
            warnings.Add($"{s.Name} has a pilot: the mission waits paused until they leave the seat and it is resumed (mission resume)");
        if (s.IsStatic)
            errors.Add($"{s.Name} is static and cannot fly");
        bool moves = spec.Steps.Any(st => st.Kind is not ("scan" or "wait" or "mark"));
        if (moves && s.MaxThrust.Positive.LengthSquared + s.MaxThrust.Negative.LengthSquared <= 0)
            errors.Add($"{s.Name} has no working thrusters: it cannot fly (check they are built, turned on and powered)");
        else if (s.MaxThrust.Weakest <= 0)
            warnings.Add($"{s.Name} cannot thrust in every direction ({ThrustGaps(s.MaxThrust)}): it may fail to stop or turn");
        if (s.MaxTorque <= 0)
            warnings.Add($"{s.Name} has no working gyroscopes: it cannot turn");
        if (s.Battery is { } b && b < spec.Limits.MinBattery)
            errors.Add($"battery at {b * 100:0.#}% is already below min_battery {spec.Limits.MinBattery * 100:0.#}%");
        if (s.Hydrogen is { } h && h < spec.Limits.MinHydrogen)
            errors.Add($"hydrogen at {h * 100:0.#}% is already below min_hydrogen {spec.Limits.MinHydrogen * 100:0.#}%");
        if (!world.CanRaycast)
            warnings.Add("raycasts are unavailable: no look-ahead collision checks, surveys stay outside bounding spheres");
        if (spec.Limits.MaxSpeed > world.MaxSpeed + 0.5)
            warnings.Add($"max_speed {spec.Limits.MaxSpeed:0} m/s is above the game's top speed of {world.MaxSpeed:0} m/s: it flies at up to {world.MaxSpeed:0}");
        if (s.SpeedLimit is { } lim && lim + 0.5 < System.Math.Min(spec.Limits.MaxSpeed, world.MaxSpeed))
            warnings.Add($"{s.Name}'s cockpit speed limiter is on at {lim:0} m/s: the mission lifts it while it flies and puts it back after");

        var steps = new List<StepPlan>();
        V3 pos = s.Position;
        var geo = new PlanGeometry { DroneId = drone.Id, Start = s.Position };
        if (home is not null)
            geo.Points.Add(new PlanPoint(0, PlanPointKind.Home, home.Position, "home"));
        double accel = System.Math.Max(0.2, s.MaxThrust.Weakest / System.Math.Max(s.Mass, 1));
        double strongAccel = System.Math.Max(accel, s.MaxThrust.InDirection(StopStep.StrongestPush(s.MaxThrust)) / System.Math.Max(s.Mass, 1));
        bool docked = drone.Connectors().Any(c => c.Status == ConnectorStatus.Connected);
        // The velocity a step hands to the next one (end_speed, or a coast), and the dampeners it flew with.
        V3 vel = !docked && s.LinearVelocity.Length > 0.5 ? s.LinearVelocity : V3.Zero;
        bool damp = true;
        int lastMoving = 0;

        for (int i = 0; i < spec.Steps.Count; i++)
        {
            var step = spec.Steps[i];
            string where = $"step {i + 1} ({step.Kind})";
            damp = spec.DampenersFor(step, damp);
            ctx.Dampeners = damp;
            V3 velIn = vel;
            if (step is not (StepSpec.Mark or StepSpec.Coast) && !(step is StepSpec.Wait && !damp))
                vel = V3.Zero;
            try
            {
                switch (step)
                {
                    case StepSpec.Undock u:
                    {
                        if (!docked)
                            warnings.Add($"{where}: {s.Name} is not docked, nothing to undock");
                        double d = docked ? u.Clearance ?? s.Radius + 10 : 0;
                        if (docked && drone.Connectors().FirstOrDefault(c => c.Status == ConnectorStatus.Connected) is { } dc)
                        {
                            V3 back = pos - dc.Forward.Normalized() * d;
                            geo.Legs.Add(new PlanLeg(i + 1, PlanLegKind.Undock, [pos, back]));
                            pos = back;
                        }
                        steps.Add(new StepPlan { Step = i + 1, Kind = step.Kind, Summary = docked ? $"unlock and back out {d:0} m" : "not docked", Distance = d, Seconds = d / 3 + 3 });
                        docked = false;
                        break;
                    }
                    case StepSpec.Goto g:
                    {
                        var to = ctx.ResolveTarget(g.To, pos, out var err, out var approach);
                        if (to is null)
                        {
                            errors.Add($"{where}: {err}");
                            break;
                        }
                        if (g.FaceAt is { } fa && ctx.ResolveFace(fa, pos, null, out var faceErr) is null)
                            errors.Add($"{where}: {faceErr}");
                        var route = PathPlanner.Plan(pos, to.Value, ctx.ObstaclesAround(pos, to.Value), ctx.Clearance(s), approach);
                        double d = PathPlanner.Length(pos, route);
                        double v = ctx.CruiseSpeed(g.Speed);
                        RangeCheck(ctx, to.Value, where, errors);
                        if (g.EndSpeed > 0)
                        {
                            // Facing its travel (the default) it accelerates with its main thrusters.
                            double a = g.Face == FaceMode.Travel && g.FaceAt is null ? strongAccel : accel;
                            double reachable = System.Math.Sqrt(velIn.LengthSquared + 2 * a * d);
                            EndSpeedCheck(g.EndSpeed, v, reachable, where, errors, warnings);
                            V3 from = route.Count > 1 ? route[^2] : pos;
                            vel = (to.Value - from).Normalized() * System.Math.Min(System.Math.Min(g.EndSpeed, v), reachable);
                            lastMoving = i + 1;
                        }
                        geo.Legs.Add(new PlanLeg(i + 1, PlanLegKind.Transit, [pos, .. route]));
                        geo.Points.Add(new PlanPoint(i + 1, PlanPointKind.Target, to.Value, step.Label));
                        if (g.To is TargetSpec.Asteroid ta && ctx.FindAsteroid(ta.Reference, pos) is { } rock)
                            geo.Bodies.Add(new PlanBody(i + 1, rock.Name ?? rock.Id, rock.Center, rock.Radius, rock.HalfExtents));
                        steps.Add(new StepPlan { Step = i + 1, Kind = step.Kind, Summary = $"fly {d:0} m to {to.Value}{(route.Count > 1 ? $" ({route.Count - 1} detour points)" : "")}{Motion(g.EndSpeed, damp)}", Distance = d, Seconds = LegTime(d, v, accel), EndsAt = to });
                        pos = to.Value;
                        break;
                    }
                    case StepSpec.Path or StepSpec.Orbit:
                    {
                        var runner = (CurveStep)StepRunner.Create(step);
                        // Plan from where the previous step ends, at rest there (the first step: as the ship is now).
                        var shifted = pos == s.Position ? s : s with { Position = pos, LinearVelocity = velIn };
                        var err = runner.Start(ctx, shifted);
                        if (err is not null)
                        {
                            errors.Add($"{where}: {err}");
                            break;
                        }
                        var curve = runner.Curve!;
                        double entryD = 0, entryT = 0;
                        V3 from = pos;
                        if (runner.EntryPoint is { } e)
                        {
                            var route = PathPlanner.Plan(pos, e, ctx.ObstaclesAround(pos, e), ctx.Clearance(s));
                            entryD = PathPlanner.Length(pos, route);
                            entryT = LegTime(entryD, ctx.CruiseSpeed(null), accel);
                            geo.Legs.Add(new PlanLeg(i + 1, PlanLegKind.Approach, [pos, .. route]));
                            from = e;
                        }
                        var pts = curve.Decimate();
                        geo.Legs.Add(new PlanLeg(i + 1, PlanLegKind.Transit, V3.Distance(from, pts[0]) > 1 ? [from, .. pts] : pts));
                        double top = 0;
                        for (int k = 0; k < curve.Count; k++)
                            top = System.Math.Max(top, curve.Limit(k));
                        string summary;
                        if (step is StepSpec.Orbit ob && runner is OrbitStep os && os.Shape is { } shape)
                        {
                            OrbitStep.Resolve(ctx, ob, pos, out var c, out _, out var what);
                            if (ob.Asteroid is not null && ctx.FindAsteroid(ob.Asteroid, pos) is { } rock)
                                geo.Bodies.Add(new PlanBody(i + 1, rock.Name ?? rock.Id, rock.Center, rock.Radius, rock.HalfExtents));
                            geo.Points.Add(new PlanPoint(i + 1, PlanPointKind.Target, shape.EntryPoint, step.Label));
                            summary = $"orbit {what} {ob.Loops:0.##}x at {shape.Radius:0} m from its center, plane turning {ob.Turn:0} deg a loop, up to {top:0} m/s";
                        }
                        else
                        {
                            var ps = (StepSpec.Path)step;
                            foreach (var q in ps.Points)
                                geo.Points.Add(new PlanPoint(i + 1, PlanPointKind.Waypoint, q));
                            geo.Points.Add(new PlanPoint(i + 1, PlanPointKind.Target, ps.Points[^1], step.Label));
                            summary = $"fly a {curve.Length:0} m continuous path through {ps.Points.Count} points, up to {top:0} m/s";
                        }
                        if (runner.EntryPoint is not null)
                            summary += $" (entered by a {entryD:0} m routed leg)";
                        double requested = ctx.CruiseSpeed(step is StepSpec.Orbit o2 ? o2.Speed : ((StepSpec.Path)step).Speed);
                        if (top < requested - 1)
                            warnings.Add($"{where}: the curve is too tight for {requested:0} m/s with this ship's thrust, it flies at up to {top:0} m/s");
                        if (step is StepSpec.Path { EndSpeed: > 0 } pe)
                        {
                            EndSpeedCheck(pe.EndSpeed, requested, curve.ReachableEndSpeed(accel, velIn.Length), where, errors, warnings);
                            vel = curve.Tangent(curve.Length) * System.Math.Min(pe.EndSpeed, requested);
                            lastMoving = i + 1;
                            summary += Motion(pe.EndSpeed, damp);
                        }
                        else if (!damp)
                            summary += Motion(0, damp);
                        steps.Add(new StepPlan
                        {
                            Step = i + 1, Kind = step.Kind, Summary = summary, Distance = entryD + curve.Length,
                            Seconds = entryT + curve.EstimateSeconds(accel), EndsAt = curve.End,
                        });
                        RangeCheck(ctx, curve.End, where, errors);
                        pos = curve.End;
                        break;
                    }
                    case StepSpec.Survey sv:
                    {
                        var shifted = s with { Position = pos };
                        var err = SurveyStep.Resolve(ctx, sv, shifted, out var center, out var radius, out var range, out var standoff, out var name);
                        if (err is not null)
                        {
                            errors.Add($"{where}: {err}");
                            break;
                        }
                        if (standoff >= range * SurveyPlanner.RangeMargin)
                            errors.Add($"{where}: standoff {standoff:0} m must be below the detector range ({range:0} m)");
                        V3 pole = (sv.Facing ?? pos) - center;
                        // The real surface is inside the bounding sphere; the runner measures it, plan on the sphere.
                        var pattern = SurveyPlanner.Plan(center, radius, standoff, range, center + pole, sv.Cap, sv.MaxWaypoints);
                        if (pattern.Warning is { } w)
                            warnings.Add($"{where}: {w}");
                        double v = ctx.CruiseSpeed(sv.Speed ?? 20);
                        double approachD = System.Math.Max(0, V3.Distance(pos, center) - pattern.ShellRadius);
                        double tour = SurveyPlanner.TourLength(pattern);
                        double seconds = LegTime(approachD, ctx.CruiseSpeed(null), accel) + tour / v * 1.3 + pattern.Directions.Count * (sv.Dwell + 4);
                        RangeCheck(ctx, center, where, errors);
                        if (pattern.Directions.Count > 0)
                        {
                            V3 first = pattern.Waypoint(0);
                            var approachRoute = PathPlanner.Plan(pos, first, ctx.ObstaclesAround(pos, first), ctx.Clearance(s), first - center);
                            geo.Legs.Add(new PlanLeg(i + 1, PlanLegKind.Approach, [pos, .. approachRoute]));
                            var tourPts = new List<V3> { first };
                            for (int k = 0; k < pattern.Directions.Count; k++)
                            {
                                if (k > 0)
                                    tourPts.AddRange(PlanGeometry.Arc(center, pattern.Waypoint(k - 1), pattern.Waypoint(k)));
                                geo.Points.Add(new PlanPoint(i + 1, PlanPointKind.Waypoint, pattern.Waypoint(k)));
                            }
                            geo.Legs.Add(new PlanLeg(i + 1, PlanLegKind.Survey, tourPts));
                        }
                        geo.Bodies.Add(new PlanBody(i + 1, name, center, radius,
                            world.Obstacles(center, 1, null).Where(o => V3.Distance(o.Center, center) < 1).Select(o => o.HalfExtents).FirstOrDefault()));
                        steps.Add(new StepPlan
                        {
                            Step = i + 1, Kind = step.Kind, Waypoints = pattern.Directions.Count, Distance = approachD + tour, Seconds = seconds,
                            Summary = $"survey {name} (radius {radius:0} m): {pattern.Directions.Count} waypoints {standoff:0} m up, ~{pattern.Coverage * 100:0.#}% of a {sv.Cap:0} deg cap, detector {range:0} m",
                            EndsAt = pattern.Waypoint(pattern.Directions.Count - 1),
                        });
                        pos = pattern.Waypoint(pattern.Directions.Count - 1);
                        break;
                    }
                    case StepSpec.Scan sc:
                        if (drone.OreDetectors().Count == 0)
                            warnings.Add($"{where}: {s.Name} has no ore detector");
                        geo.Points.Add(new PlanPoint(i + 1, PlanPointKind.Hold, pos, "scan"));
                        steps.Add(new StepPlan { Step = i + 1, Kind = step.Kind, Summary = $"hold {sc.Seconds:0} s scanning", Seconds = sc.Seconds });
                        break;
                    case StepSpec.Wait wt when !damp && vel.LengthSquared > 0.01:
                    {
                        // Coasting: it carries on at the speed the step before left it at.
                        V3 end = pos + vel * wt.Seconds;
                        geo.Legs.Add(new PlanLeg(i + 1, PlanLegKind.Coast, [pos, end]));
                        CoastHazards(world, drone, s, pos, vel, vel.Length * wt.Seconds, where, warnings);
                        steps.Add(new StepPlan { Step = i + 1, Kind = step.Kind, Summary = $"coast {wt.Seconds:0} s at {vel.Length:0} m/s ({vel.Length * wt.Seconds:0} m), dampeners off", Distance = vel.Length * wt.Seconds, Seconds = wt.Seconds, EndsAt = end });
                        pos = end;
                        lastMoving = i + 1;
                        break;
                    }
                    case StepSpec.Wait wt:
                        geo.Points.Add(new PlanPoint(i + 1, PlanPointKind.Hold, pos, damp ? "hold" : "drift"));
                        steps.Add(new StepPlan { Step = i + 1, Kind = step.Kind, Summary = damp ? $"hold {wt.Seconds:0} s" : $"drift {wt.Seconds:0} s, dampeners off (no braking, no holding up)", Seconds = wt.Seconds });
                        if (!damp && s.Gravity.LengthSquared > 0.01)
                            warnings.Add($"{where}: drifting in {s.Gravity.Length:0.0} m/s² gravity with dampeners off: it falls (nothing holds it up)");
                        break;
                    case StepSpec.Coast cs:
                    {
                        double v = vel.Length;
                        if (v < 0.5)
                        {
                            errors.Add($"{where}: nothing to coast with: the ship is still here (give the step before an \"end_speed\")");
                            break;
                        }
                        double d = cs.Distance ?? v * cs.Seconds!.Value;
                        V3 end = pos + vel / v * d;
                        geo.Legs.Add(new PlanLeg(i + 1, PlanLegKind.Coast, [pos, end]));
                        CoastHazards(world, drone, s, pos, vel, d, where, warnings);
                        steps.Add(new StepPlan { Step = i + 1, Kind = step.Kind, Summary = $"coast {Knowledge.Km(d)} at {v:0} m/s ({d / v:0} s), dampeners off, engines idle", Distance = d, Seconds = d / v, EndsAt = end });
                        pos = end;
                        lastMoving = i + 1;
                        break;
                    }
                    case StepSpec.Stop sp:
                    {
                        double v = velIn.Length;
                        if (v < 0.5)
                        {
                            steps.Add(new StepPlan { Step = i + 1, Kind = step.Kind, Summary = "already still: nothing to brake" });
                            break;
                        }
                        V3 dir = velIn / v;
                        // Braking: the strongest thrusters once turned (retrograde), else whatever pushes against the motion.
                        double brakeForce = sp.Retrograde ? strongAccel * System.Math.Max(s.Mass, 1) : s.MaxThrust.InDirection(s.ToLocal(-dir));
                        // Thrust against the motion counts double in the game (ThrusterBrakingPowerMultiplierMin = 2).
                        double a = System.Math.Max(0.05, 2 * brakeForce / System.Math.Max(s.Mass, 1));
                        // Turning at about 0.5 rad/s while the other thrusters already brake.
                        double turn = sp.Retrograde ? Q.Angle(s.Orientation, StopStep.BrakeAttitude(s, velIn)) / 0.5 : 0;
                        double d = v * turn * 0.25 + v * v / (2 * a);
                        V3 end = pos + dir * d;
                        geo.Legs.Add(new PlanLeg(i + 1, PlanLegKind.Transit, [pos, end]));
                        geo.Points.Add(new PlanPoint(i + 1, PlanPointKind.Hold, end, step.Label ?? "stop"));
                        steps.Add(new StepPlan
                        {
                            Step = i + 1, Kind = step.Kind, Distance = d, Seconds = turn + v / a, EndsAt = end,
                            Summary = $"{(sp.Retrograde ? "turn around and brake" : "brake")} from {v:0} m/s to a stop in about {Knowledge.Km(d)} ({turn + v / a:0} s at {a:0.#} m/s²)",
                        });
                        pos = end;
                        break;
                    }
                    case StepSpec.Mark m:
                        geo.Points.Add(new PlanPoint(i + 1, PlanPointKind.Mark, pos, m.Name));
                        steps.Add(new StepPlan { Step = i + 1, Kind = step.Kind, Summary = $"marker \"{m.Name}\"" });
                        break;
                    case StepSpec.ReturnHome r:
                    {
                        if (home is null)
                            break;
                        var to = ctx.ResolveTarget(new TargetSpec.Home(), pos, out _, out var approach)!.Value;
                        var route = PathPlanner.Plan(pos, to, ctx.ObstaclesAround(pos, to), ctx.Clearance(s), approach);
                        double d = PathPlanner.Length(pos, route);
                        geo.Legs.Add(new PlanLeg(i + 1, PlanLegKind.Return, [pos, .. route]));
                        steps.Add(new StepPlan { Step = i + 1, Kind = step.Kind, Summary = $"fly {d:0} m home ({home.Description})", Distance = d, Seconds = LegTime(d, ctx.CruiseSpeed(r.Speed), accel), EndsAt = to });
                        pos = to;
                        break;
                    }
                    case StepSpec.Dock dk:
                    {
                        if (dk.Target is null && home is not null && home.Connector is null)
                        {
                            steps.Add(new StepPlan { Step = i + 1, Kind = step.Kind, Summary = "nothing to dock to (home is a position)" });
                            break;
                        }
                        ConnectorInfo? target = dk.Target is { } t ? world.FindConnector(t) : home?.Connector;
                        if (target is null)
                        {
                            if (dk.Target is not null)
                                errors.Add($"{where}: connector \"{dk.Target}\" not found");
                            break;
                        }
                        var mine = drone.Connectors();
                        if (mine.Count == 0)
                            errors.Add($"{where}: {s.Name} has no connector");
                        else if (dk.Connector is { } c && !mine.Any(x => x.Id == c || Names.Same(x.Name, c)))
                            errors.Add($"{where}: connector \"{c}\" not found on {s.Name}");
                        if (target.Status == ConnectorStatus.Connected && target.OtherGridId != drone.Id)
                            warnings.Add($"{where}: {target.GridName}/{target.Name} is occupied right now");
                        V3 approachPoint = Docking.ApproachPoint(target, s);
                        double d = V3.Distance(pos, approachPoint) + Docking.ApproachDistance(s);
                        geo.Legs.Add(new PlanLeg(i + 1, PlanLegKind.Dock, [pos, approachPoint, target.Position]));
                        geo.Points.Add(new PlanPoint(i + 1, PlanPointKind.Dock, target.Position, $"{target.GridName}/{target.Name}"));
                        steps.Add(new StepPlan { Step = i + 1, Kind = step.Kind, Summary = $"dock to {target.GridName}/{target.Name}", Distance = d, Seconds = LegTime(d, ctx.CruiseSpeed(null), accel) + 40, EndsAt = target.Position });
                        pos = target.Position;
                        docked = true;
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                errors.Add($"{where}: internal error {e.GetType().Name}: {e.Message}");
            }
        }

        double uncharted = 0;
        string? scan = null;
        if (knowledge is not null)
        {
            uncharted = KnowledgeCheck(knowledge, spec, s, drone.Id, geo, warnings);
            if (knowledge.NearestScanner(s.Position) is { } t)
                scan = $"{t.Name}, {Knowledge.Km(knowledge.ScanRange)}";
        }

        bool coasting = vel.LengthSquared > 0.01;
        if (coasting && !damp)
        {
            // The mission ends with dampeners off and the ship still moving: it coasts on.
            double look = System.Math.Min(System.Math.Max(5000, vel.Length * 120), 50000);
            geo.Legs.Add(new PlanLeg(lastMoving, PlanLegKind.Coast, [pos, pos + vel.Normalized() * System.Math.Min(look, System.Math.Max(500, vel.Length * 30))]));
            warnings.Add($"the mission ends coasting at {vel.Length:0} m/s with dampeners off: nothing steers or stops it after that (turn the dampeners on in the cockpit, or run another mission)");
            CoastHazards(world, drone, s, pos, vel, look, "after the last step", warnings);
        }
        else if (coasting)
            warnings.Add($"step {lastMoving} ends at speed but the mission ends with dampeners on: they brake the ship to a stop (\"dampeners\": false to coast on)");

        double total = steps.Sum(x => x.Seconds);
        if (total > spec.Limits.MaxDuration)
            warnings.Add($"estimated {total / 60:0} min is longer than max_duration {spec.Limits.MaxDuration / 60:0} min: the drone will turn back early");
        if (!docked && !coasting && home?.Connector is not null && spec.Steps.Count > 0 && spec.Steps[^1] is not StepSpec.Dock)
            warnings.Add("the mission does not end docked (add {\"do\": \"return_home\"} and {\"do\": \"dock\"})");

        return new MissionCheckReport
        {
            Ok = errors.Count == 0, Errors = errors, Warnings = warnings, Drone = s.Name, DroneId = drone.Id,
            Home = home?.Description, Scan = scan, Uncharted = uncharted, Steps = steps, Distance = steps.Sum(x => x.Distance), Seconds = total, Geometry = geo,
        };
    }

    private static string Motion(double endSpeed, bool dampeners) =>
        (endSpeed > 0 ? $", leaving it at {endSpeed:0} m/s" : "") + (dampeners ? "" : ", dampeners off");

    /// <summary>end_speed must fit the step's speed, and the ship should be able to reach it on the way.</summary>
    private static void EndSpeedCheck(double endSpeed, double cruise, double reachable, string where, List<string> errors, List<string> warnings)
    {
        if (endSpeed > cruise + 1e-6)
            errors.Add($"{where}: end_speed {endSpeed:0} m/s is above the step's speed {cruise:0} m/s (raise \"speed\" or limits.max_speed)");
        else if (reachable < endSpeed - 1)
            warnings.Add($"{where}: too short to reach end_speed {endSpeed:0} m/s with this ship's thrust, it gets to about {reachable:0} m/s");
    }

    /// <summary>What a coast from <paramref name="from"/> at <paramref name="vel"/> runs into within <paramref name="distance"/> m.</summary>
    private static void CoastHazards(IWorld world, IDrone drone, ShipState s, V3 from, V3 vel, double distance, string where, List<string> warnings)
    {
        double v = vel.Length;
        if (v < 0.1)
            return;
        V3 dir = vel / v;
        if (s.Gravity.LengthSquared > 0.01)
            warnings.Add($"{where}: coasting in {s.Gravity.Length:0.0} m/s² gravity with dampeners off: it falls (nothing holds it up)");
        V3 to = from + dir * distance;
        double clearance = s.Radius + 5;
        Obstacle? hit = null;
        double hitAt = double.PositiveInfinity;
        foreach (var o in world.Obstacles((from + to) / 2, distance / 2 + 5000, drone.Id))
        {
            double t = System.Math.Clamp(V3.Dot(o.Center - from, dir), 0, distance);
            if (V3.Distance(from + dir * t, o.Center) < o.Radius + clearance && t < hitAt)
            {
                hit = o;
                hitAt = t;
            }
        }
        if (hit is not null)
            warnings.Add($"{where}: coasting at {v:0} m/s it reaches {hit.Name ?? hit.Id} ({hit.Kind.ToString().ToLowerInvariant()}) after about {hitAt:0} m ({hitAt / v:0} s)");
    }

    /// <summary>
    /// Plans only avoid what is known: warn about every step that flies through uncharted space (outside the scan of
    /// every holo table, now and earlier this session). The coast after the last step is not counted (nothing flies it).
    /// Returns the uncharted meters.
    /// </summary>
    private static double KnowledgeCheck(Knowledge k, MissionSpec spec, ShipState s, string droneId, PlanGeometry geo, List<string> warnings)
    {
        string range = Knowledge.Km(k.ScanRange);
        // A ship carrying a table charts as it goes, but a plan is made now: it steers round only what is known now.
        string own = k.Scanners.Any(t => t.GridId == droneId)
            ? $" ({s.Name}'s own holo table scans as it flies, but the plan is made from what is known now)"
            : "";
        if (k.Scanners.Count == 0)
            warnings.Add("no holo table is scanning: no asteroids are known here (only planets, stations, grids broadcasting by antenna "
                         + $"and what was charted earlier), so the plan cannot steer round them. A Vesper Holo Table scans {range} around it");
        else if (!k.IsCharted(s.Position))
            warnings.Add($"{s.Name} is in uncharted space, {Knowledge.Km(V3.Distance(k.NearestScanner(s.Position)!.Center, s.Position))} from the nearest holo table "
                         + $"(it scans {range}): nothing around it is known");
        var per = new SortedDictionary<int, double>();
        foreach (var leg in geo.Legs)
        {
            double d = k.UnchartedLength(leg.Points);
            if (d > 1)
                per[leg.Step] = per.GetValueOrDefault(leg.Step) + d;
        }
        foreach (var (step, d) in per)
        {
            if (d < 50)
                continue;
            string where = step == 0 ? "home" : $"step {step} ({spec.Steps[step - 1].Kind})";
            warnings.Add($"{where}: {Knowledge.Km(d)} of it is through uncharted space (beyond the {range} scan of the holo tables): "
                         + "nothing there is known, so it avoids nothing and could hit an asteroid" + own);
        }
        return per.Values.Sum();
    }

    private static void RangeCheck(MissionContext ctx, V3 point, string where, List<string> errors)
    {
        if (ctx.Home is { } home && ctx.Limits.MaxRange is { } mr && V3.Distance(home.Position, point) > mr)
            errors.Add($"{where}: {V3.Distance(home.Position, point):0} m from home is beyond max_range {mr:0} m");
    }

    /// <summary>Time for a leg: accelerate, cruise, brake (triangular profile when the leg is short).</summary>
    internal static double LegTime(double d, double v, double a)
    {
        if (d <= 0)
            return 0;
        double tAccel = v / a;
        double dAccel = v * tAccel; // accelerate + brake
        return d >= dAccel ? d / v + tAccel : 2 * System.Math.Sqrt(d / a);
    }

    private static string ThrustGaps(Thrust6 t)
    {
        var gaps = new List<string>();
        string[] pos = ["right", "up", "backward"], neg = ["left", "down", "forward"];
        for (int i = 0; i < 3; i++)
        {
            if (t.Positive[i] <= 0)
                gaps.Add(pos[i]);
            if (t.Negative[i] <= 0)
                gaps.Add(neg[i]);
        }
        return "none " + string.Join(", ", gaps);
    }
}
