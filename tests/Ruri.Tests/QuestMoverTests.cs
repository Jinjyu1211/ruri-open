using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Model;
using Ruri.Quests.Movement;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestMoverTests
{
    private const uint Zone = 956;

    private static MoveRequest To(float x, float y = 0, float z = 0) => new() { Territory = Zone, Position = new Vector3(x, y, z) };

    // --- Ordinary trips ----------------------------------------------------------------------

    [Fact]
    public async Task Walk_arrives_and_stops_the_path()
    {
        var game = new FakeGame();
        var result = await game.Mover().MoveAsync(To(20), CancellationToken.None);

        Assert.Equal(new MoveResult(MoveOutcome.Arrived), result);
        Assert.True(Vector3.Distance(game.Position, new Vector3(20, 0, 0)) < 2.8f);
        Assert.False(game.Running);
        Assert.DoesNotContain("mount", game.Commands);
        Assert.DoesNotContain("sprint", game.Commands);
    }

    [Fact]
    public async Task No_trip_inside_the_step_distance()
    {
        var game = new FakeGame();
        var result = await game.Mover().MoveAsync(To(2.9f), CancellationToken.None);

        Assert.True(result.Arrived);
        Assert.Empty(game.Paths);
    }

    [Fact]
    public async Task Long_walk_mounts_first()
    {
        var game = new FakeGame();
        Assert.True((await game.Mover().MoveAsync(To(120), CancellationToken.None)).Arrived);
        Assert.Contains("mount", game.Commands);
        Assert.DoesNotContain("sprint", game.Commands);
    }

    [Fact]
    public async Task Refused_mount_walks_and_sprints()
    {
        var game = new FakeGame { CanMount = false, CanSprint = true };
        Assert.True((await game.Mover().MoveAsync(To(150), CancellationToken.None)).Arrived);
        Assert.DoesNotContain("mount", game.Commands);
        Assert.Contains("sprint", game.Commands);
    }

    [Fact]
    public async Task Step_without_sprint_does_not_sprint()
    {
        var game = new FakeGame { CanMount = false, CanSprint = true };
        Assert.True((await game.Mover().MoveAsync(To(150) with { Sprint = false }, CancellationToken.None)).Arrived);
        Assert.DoesNotContain("sprint", game.Commands);
    }

    [Fact]
    public async Task Mount_false_dismounts_first()
    {
        var game = new FakeGame { Mounted = true };
        Assert.True((await game.Mover().MoveAsync(To(30) with { Mount = false }, CancellationToken.None)).Arrived);
        Assert.False(game.Mounted);
        Assert.Equal("dismount", game.Commands.First());
    }

    [Fact]
    public async Task Fly_and_land()
    {
        var game = new FakeGame { CanFly = true, RefusedLandings = 2 };
        var result = await game.Mover().MoveAsync(To(200) with { Fly = true, Land = true }, CancellationToken.None);

        Assert.True(result.Arrived);
        Assert.False(game.InFlight);
        Assert.True(game.Mounted);
        Assert.Contains("jump", game.Commands);
        var search = Assert.Single(game.Searches);
        Assert.True(search.Fly);
        Assert.Equal(0.2f, search.From.Y, 3);
        Assert.Equal(MoveRules.LandingLift, search.To.Y, 3);
        // One press is not enough.
        Assert.Equal(3, game.Commands.Count(static c => c == "dismount"));
    }

    [Fact]
    public async Task Locked_flight_walks()
    {
        var game = new FakeGame { CanFly = false };
        Assert.True((await game.Mover().MoveAsync(To(80) with { Fly = true, Land = true }, CancellationToken.None)).Arrived);
        Assert.All(game.Searches, static s => Assert.False(s.Fly));
        Assert.All(game.Searches, static s => Assert.Equal(0f, s.To.Y));
    }

    [Fact]
    public async Task Flight_start_near_dragonhead_is_lifted_more()
    {
        var game = new FakeGame { CanFly = true, Territory = MoveRules.DragonheadTerritory };
        game.Objects[MoveRules.DragonheadAetheryte] = new MoveTarget(new Vector3(5, 0, 0), MoveTargetKind.LargeAetheryte);
        var request = To(200) with { Fly = true, Territory = MoveRules.DragonheadTerritory };
        Assert.True((await game.Mover().MoveAsync(request, CancellationToken.None)).Arrived);
        Assert.Equal(1f, game.Searches[0].From.Y, 3);
    }

    [Fact]
    public async Task Diving_searches_by_air()
    {
        var game = new FakeGame { Diving = true };
        Assert.True((await game.Mover().MoveAsync(To(30), CancellationToken.None)).Arrived);
        Assert.True(game.Searches[0].Fly);
        Assert.DoesNotContain("mount", game.Commands);
    }

    [Fact]
    public async Task Auto_run_is_switched_off()
    {
        var game = new FakeGame { AutoRunning = true };
        Assert.True((await game.Mover().MoveAsync(To(20), CancellationToken.None)).Arrived);
        Assert.Equal("autorun-off", game.Commands[0]);
    }

    [Fact]
    public async Task Direct_mode_follows_the_waypoints_without_a_search()
    {
        var game = new FakeGame();
        var points = new[] { new Vector3(5, 0, 0), new Vector3(5, 0, 10) };
        var request = new MoveRequest
        {
            Territory = Zone, Position = points[1], Waypoints = points, DisableNavmesh = true, StopDistance = 0.5f,
        };
        Assert.True((await game.Mover().MoveAsync(request, CancellationToken.None)).Arrived);
        Assert.Empty(game.Searches);
        Assert.Equal(points, Assert.Single(game.Paths));
    }

    [Fact]
    public async Task Off_mesh_target_is_snapped()
    {
        var game = new FakeGame { NearestPoint = (p, xz, _) => xz > 10 ? p with { X = 25 } : null };
        Assert.True((await game.Mover().MoveAsync(To(30), CancellationToken.None)).Arrived);
        Assert.Equal(25f, Assert.Single(game.Searches).To.X);
    }

    // --- Degenerate paths --------------------------------------------------------------------

    [Fact]
    public async Task Empty_path_close_by_goes_straight()
    {
        var game = new FakeGame { Pathfinder = static (_, _, _) => [] };
        Assert.True((await game.Mover().MoveAsync(To(8), CancellationToken.None)).Arrived);
        Assert.Equal([new Vector3(8, 0, 0)], Assert.Single(game.Paths));
    }

    [Fact]
    public async Task Empty_path_far_away_fails_with_a_reason()
    {
        var game = new FakeGame { Pathfinder = static (_, _, _) => [] };
        var result = await game.Mover().MoveAsync(To(40), CancellationToken.None);

        Assert.Equal(MoveOutcome.NotOnMesh, result.Outcome);
        Assert.Contains("找不到去目标的路", result.Detail);
        Assert.Empty(game.Paths);
        Assert.Equal(1, game.Commands.Count(static c => c == "rebuild"));
    }

    [Fact]
    public async Task Mesh_is_rebuilt_once_per_territory_and_tried_again()
    {
        var game = new FakeGame();
        game.Pathfinder = (from, to, _) => game.Commands.Contains("rebuild") ? [to] : [];
        var mover = game.Mover();
        Assert.True((await mover.MoveAsync(To(40), CancellationToken.None)).Arrived);

        game.Pathfinder = static (_, _, _) => [];
        Assert.Equal(MoveOutcome.NotOnMesh, (await mover.MoveAsync(To(0), CancellationToken.None)).Outcome);
        Assert.Equal(1, game.Commands.Count(static c => c == "rebuild"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Degenerate_flight_to_a_landing_spot_ends(int points)
    {
        // 4601: a 0.25 y stop distance flight of a few yalms; the search returns only its start point (dropped) or the goal.
        var game = new FakeGame
        {
            CanFly = true, Mounted = true, InFlight = true, Position = new Vector3(0, 3, 0),
            Pathfinder = (_, to, _) => points == 0 ? [] : [to],
        };
        var request = To(2, 0, 1) with { Fly = true, Land = true, StopDistance = 0.25f };
        var result = await game.Mover().MoveAsync(request, CancellationToken.None);

        Assert.True(result.Arrived, result.Detail);
        Assert.False(game.InFlight);
        Assert.All(game.Paths, static path => Assert.NotEmpty(path));
    }

    [Fact]
    public async Task Empty_flight_path_within_reach_is_an_arrival()
    {
        var game = new FakeGame
        {
            CanFly = true, Mounted = true, InFlight = true, Position = new Vector3(0, 2.6f, 0.6f),
            Pathfinder = static (_, _, _) => [],
        };
        var result = await game.Mover().MoveAsync(To(0) with { Fly = true, Land = true, StopDistance = 0.25f }, CancellationToken.None);
        Assert.True(result.Arrived);
        Assert.Empty(game.Paths);
        Assert.False(game.InFlight);
    }

    [Fact]
    public void Only_the_start_point_is_dropped_from_a_search_result()
    {
        var start = new Vector3(1, 0.2f, 1);
        var goal = new Vector3(20, 0, 0);
        Assert.Equal([goal], MoveRules.WithoutStart(start, [new Vector3(1, 0, 1), goal]));
        Assert.Equal([goal], MoveRules.WithoutStart(start, [goal]));
        Assert.Empty(MoveRules.WithoutStart(start, [start]));
        Assert.Empty(MoveRules.WithoutStart(start, []));
    }

    [Fact]
    public async Task Ground_search_from_the_air_lands_and_tries_again()
    {
        var game = new FakeGame { Mounted = true, InFlight = true, RefusedLandings = 1, Position = new Vector3(0, 15, 0) };
        game.Pathfinder = (_, to, _) => game.InFlight ? [] : [to];
        Assert.True((await game.Mover().MoveAsync(To(30), CancellationToken.None)).Arrived);
        Assert.Equal(2, game.Searches.Count);
        Assert.False(game.InFlight);
    }

    [Fact]
    public async Task Failed_landing_ends_the_trip()
    {
        var game = new FakeGame
        {
            Mounted = true, InFlight = true, RefusedLandings = int.MaxValue, Pathfinder = static (_, _, _) => [],
        };
        var result = await game.Mover().MoveAsync(To(30), CancellationToken.None);
        Assert.Equal(MoveOutcome.Stuck, result.Outcome);
        Assert.Contains("降落", result.Detail);
    }

    // --- Trouble on the way ------------------------------------------------------------------

    [Fact]
    public async Task Flight_search_fails_over_to_the_ground()
    {
        var game = new FakeGame { CanFly = true, Pathfinder = static (_, to, fly) => fly ? [] : [to] };
        Assert.True((await game.Mover().MoveAsync(To(60) with { Fly = true, Land = true }, CancellationToken.None)).Arrived);
        Assert.Equal([true, false], game.Searches.Select(static s => s.Fly));
        Assert.Equal(0f, game.Searches[1].To.Y);
    }

    [Fact]
    public async Task Flight_search_without_an_answer_fails_over_to_the_ground()
    {
        var game = new FakeGame { CanFly = true, HangSearches = static fly => fly };
        Assert.True((await game.Mover().MoveAsync(To(60) with { Fly = true }, CancellationToken.None)).Arrived);
        Assert.True(game.SearchWasCancelled);
        Assert.False(game.Searches[^1].Fly);
    }

    [Fact]
    public async Task Ground_search_without_an_answer_times_out()
    {
        var game = new FakeGame { HangSearches = static _ => true };
        Assert.Equal(MoveOutcome.TimedOut, (await game.Mover().MoveAsync(To(40), CancellationToken.None)).Outcome);
        Assert.True(game.Elapsed < TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task Failing_search_is_not_an_exception()
    {
        var game = new FakeGame { Pathfinder = static (_, _, _) => throw new InvalidOperationException("no polygon") };
        Assert.Equal(MoveOutcome.NotOnMesh, (await game.Mover().MoveAsync(To(40), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Stuck_walk_jumps_then_searches_again_then_fails()
    {
        var game = new FakeGame { Blocked = static _ => true };
        var result = await game.Mover().MoveAsync(To(40), CancellationToken.None);

        Assert.Equal(MoveOutcome.Stuck, result.Outcome);
        Assert.Contains("卡住", result.Detail);
        var jump = game.Commands.IndexOf("jump");
        Assert.True(jump >= 0 && jump < game.Commands.FindIndex(2, static c => c == "search"));
        Assert.True(game.Searches.Count > 2);
        Assert.False(game.Running);
        Assert.True(game.Elapsed < TimeSpan.FromMinutes(3));
    }

    [Fact]
    public async Task Jump_frees_a_stuck_walk()
    {
        var game = new FakeGame();
        game.Blocked = p => p.X > 10 && !game.Commands.Contains("jump");
        Assert.True((await game.Mover().MoveAsync(To(40), CancellationToken.None)).Arrived);
        Assert.Single(game.Searches);
    }

    [Fact]
    public async Task Search_after_getting_stuck_keeps_flying()
    {
        var game = new FakeGame { CanFly = true };
        game.Blocked = p => p.X > 50 && game.Searches.Count < 2;
        Assert.True((await game.Mover().MoveAsync(To(200) with { Fly = true, Land = true }, CancellationToken.None)).Arrived);
        Assert.Equal([true, true], game.Searches.Select(static s => s.Fly));
        Assert.Equal(MoveRules.LandingLift, game.Searches[1].To.Y, 3);
        Assert.False(game.InFlight);
    }

    [Fact]
    public async Task Flight_without_progress_goes_on_the_ground()
    {
        var game = new FakeGame { CanFly = true };
        game.Blocked = _ => game.InFlight;
        Assert.True((await game.Mover().MoveAsync(To(100) with { Fly = true, Land = true }, CancellationToken.None)).Arrived);
        Assert.False(game.Searches[^1].Fly);
        Assert.False(game.InFlight);
    }

    // --- Flights that hang near the goal ------------------------------------------------------

    /// <summary>A roof hangs every flight that comes straight at the goal; from the sides the way is free.</summary>
    private static FakeGame Roofed(Func<Vector3, bool>? hangs = null)
    {
        // No mesh to land on beside the goal: only another side is left.
        var game = new FakeGame { CanFly = true, NearestPoint = static (_, _, _) => null };
        // A way around has more than one point.
        game.Blocked = hangs ?? (p => game.InFlight && game.Paths[^1].Count == 1 && p.X is > 180 and < 199 && MathF.Abs(p.Z) < 3);
        return game;
    }

    private static MoveRequest FlyTo200 => To(200) with { Fly = true, Land = true };

    [Fact]
    public async Task Hanging_flight_goes_in_from_another_side()
    {
        var game = Roofed();
        var result = await game.Mover().MoveAsync(FlyTo200, CancellationToken.None);
        Assert.True(result.Arrived, result.Detail);
        Assert.False(game.Running);
        Assert.DoesNotContain(game.Searches, static s => !s.Fly);
        // The way in avoids the place where it hung.
        var around = game.Paths.First(static path => path.Count > 1);
        Assert.True(MathF.Abs(around[0].Z) > 10 || around[0].X > 200, around[0].ToString());
        Assert.True(game.Elapsed < TimeSpan.FromMinutes(3));
    }

    [Fact]
    public async Task Hanging_on_every_side_goes_on_foot()
    {
        var game = Roofed(static p => Vector3.Distance(p, new Vector3(200, 0, 0)) < 20 && p.Y > 0.5f);
        game.Pathfinder = static (_, to, fly) => fly ? [to with { Y = 10 }, to] : [to];
        var request = FlyTo200;
        var result = await game.Mover().MoveAsync(request, CancellationToken.None);
        Assert.False(game.Running);
        Assert.Contains(game.Searches, static s => !s.Fly);
        Assert.True(result.Arrived, result.Detail);
        Assert.True(game.Elapsed < TimeSpan.FromMinutes(6));
    }

    [Fact]
    public async Task Searches_for_a_way_around_are_limited()
    {
        var game = Roofed();
        var hanging = false;
        game.HangSearches = fly => fly && (hanging |= game.Position.X > 180);
        await game.Mover().MoveAsync(FlyTo200, CancellationToken.None);
        Assert.False(game.Running);
        Assert.True(game.Elapsed < TimeSpan.FromMinutes(12), game.Elapsed.ToString());
        Assert.True(game.SearchWasCancelled);
    }

    [Fact]
    public async Task Failing_searches_for_a_way_around_go_on_foot()
    {
        var game = Roofed(p => p.X > 180 && p.Y >= 0 && Math.Abs(p.Z) < 3 && p.X < 199);
        var start = true;
        game.Pathfinder = (_, to, fly) =>
        {
            if (fly && !start)
                throw new InvalidOperationException("no mesh");
            start = false;
            return [to];
        };
        var result = await game.Mover().MoveAsync(FlyTo200, CancellationToken.None);
        Assert.NotEqual(MoveOutcome.Unavailable, result.Outcome);
        Assert.False(game.Running);
    }

    [Fact]
    public async Task Flying_to_and_fro_on_the_way_around_ends()
    {
        var game = Roofed();
        game.OnTick = () =>
        {
            // Never gets there, but is never in one place either.
            if (game.Paths.Count > 1 && game.Paths[^1].Count > 1 && game.InFlight)
                game.Position = new Vector3(180, 30, game.Elapsed.TotalMilliseconds % 200 < 100 ? 40 : 50);
        };
        await game.Mover().MoveAsync(FlyTo200, CancellationToken.None);
        Assert.False(game.Running);
        Assert.True(game.Elapsed < TimeSpan.FromMinutes(15), game.Elapsed.ToString());
    }

    [Fact]
    public async Task Way_around_ends_with_the_mount()
    {
        var game = Roofed();
        game.OnTick = () =>
        {
            if (game.Mounted && game.Paths is [.., { Count: > 1 }])
            {
                game.Mounted = game.InFlight = false;
                game.CanMount = false;
                game.Position = game.Position with { Y = 0, Z = 30 };
            }
        };
        Assert.True((await game.Mover().MoveAsync(FlyTo200, CancellationToken.None)).Arrived);
        Assert.False(game.Searches[^1].Fly);
    }

    [Fact]
    public async Task Cancellation_on_the_way_around_stops_the_path()
    {
        using var source = new CancellationTokenSource();
        var game = Roofed();
        game.OnTick = () =>
        {
            if (game.Paths is [.., { Count: > 1 }])
                source.Cancel();
        };
        Assert.Equal(MoveOutcome.Cancelled, (await game.Mover().MoveAsync(FlyTo200, source.Token)).Outcome);
        Assert.False(game.Running);
        Assert.Equal("stop", game.Commands[^1]);
    }

    [Fact]
    public async Task Hanging_direct_flight_makes_no_searches()
    {
        var game = Roofed(static p => p.X > 180);
        game.Mounted = true;
        var request = new MoveRequest
        {
            Territory = Zone, Position = new Vector3(200, 0, 0), Waypoints = [new Vector3(200, 0, 0)], DisableNavmesh = true, StopDistance = 0.5f, Fly = true,
        };
        Assert.False((await game.Mover().MoveAsync(request, CancellationToken.None)).Arrived);
        Assert.Empty(game.Searches);
    }

    // --- Goals no flight gets to --------------------------------------------------------------

    private static readonly Vector3 Npc = new(200, 0, 0);

    /// <summary>Quest 1487: the npc stands under eaves. The flight hangs there; the floor goes on outside.</summary>
    private static FakeGame UnderEaves()
    {
        var game = new FakeGame { CanFly = true };
        game.Floor = static p => p with { Y = p.Y > 8 && MoveRules.FlatDistance(p, Npc) < 11 ? 8 : 0 };
        game.Blocked = _ => game.InFlight && game.Paths[^1].Count == 1 && MoveRules.FlatDistance(game.Position, Npc) < 11;
        return game;
    }

    private static MoveRequest FlyToNpc => new() { Territory = Zone, Position = Npc, Fly = true, StopDistance = 1f };

    [Fact]
    public async Task Goal_under_eaves_is_walked_to_from_where_the_sky_is_free()
    {
        var game = UnderEaves();
        var result = await game.Mover().MoveAsync(FlyToNpc, CancellationToken.None);
        Assert.True(result.Arrived, result.Detail);
        Assert.False(game.Searches[^1].Fly);
        Assert.True(MoveRules.FlatDistance(game.Searches[^1].From, Npc) > 5);
        Assert.Contains(game.Commands, static c => c == "dismount");
        Assert.True(game.Elapsed < TimeSpan.FromSeconds(60), game.Elapsed.ToString());
    }

    [Fact]
    public async Task Partial_flight_paths_near_the_goal_are_not_flown()
    {
        var game = UnderEaves();
        var dead = new Vector3(170, 5, 0);
        game.Pathfinder = (_, to, fly) => fly && MoveRules.FlatDistance(to, Npc) < 5 ? [dead] : [to];
        var result = await game.Mover().MoveAsync(FlyToNpc, CancellationToken.None);
        Assert.True(result.Arrived, result.Detail);
        Assert.DoesNotContain(game.Paths, path => path.Contains(dead));
        Assert.True(game.Elapsed < TimeSpan.FromSeconds(60), game.Elapsed.ToString());
    }

    [Fact]
    public async Task Partial_flight_path_far_from_the_goal_is_a_leg()
    {
        var game = new FakeGame { CanFly = true };
        game.Pathfinder = (from, to, _) => Vector3.Distance(from, to) > 300 ? [from + Vector3.Normalize(to - from) * 250] : [to];
        Assert.True((await game.Mover().MoveAsync(To(600) with { Fly = true, Land = true }, CancellationToken.None)).Arrived);
        Assert.All(game.Searches, static search => Assert.True(search.Fly));
    }

    [Fact]
    public async Task Goal_no_flight_and_no_landing_gets_to_is_approached_then_walked()
    {
        var game = new FakeGame { CanFly = true, NearestPoint = static (_, _, _) => null };
        var near = new Vector3(170, 5, 0);
        game.Pathfinder = (_, to, fly) => fly ? [near] : [to];
        var result = await game.Mover().MoveAsync(FlyToNpc, CancellationToken.None);
        Assert.True(result.Arrived, result.Detail);
        // As near as it gets by air, the rest on foot.
        Assert.Contains(game.Paths, path => path.SequenceEqual([near]));
        Assert.False(game.Searches[^1].Fly);
    }

    [Fact]
    public async Task Way_to_another_side_that_ends_on_the_way_is_not_flown()
    {
        var game = Roofed();
        var short_ = new Vector3(150, 5, 0);
        // Into the goal from any side, but to no side from where it hangs.
        game.Pathfinder = (from, to, fly) => fly && from.X is > 150 and < 199 && MathF.Abs(from.Z) < 3 && Vector3.Distance(to, Npc) > 10 ? [short_] : [to];
        var result = await game.Mover().MoveAsync(FlyTo200, CancellationToken.None);
        Assert.DoesNotContain(game.Paths, path => path.Contains(short_));
        Assert.False(game.Running);
        Assert.False(game.Searches[^1].Fly, result.Detail);
    }

    [Fact]
    public async Task Ground_path_that_gets_no_nearer_is_not_walked_again()
    {
        var game = new FakeGame { CanMount = false };
        game.Pathfinder = static (_, to, _) => [to with { X = to.X - 30 }];
        game.Floor = static p => p with { Y = 0 };
        var result = await game.Mover().MoveAsync(To(60), CancellationToken.None);
        Assert.Equal(MoveOutcome.NotOnMesh, result.Outcome);
        Assert.Contains("路走到头了", result.Detail);
        Assert.Single(game.Paths);
        Assert.DoesNotContain("rebuild", game.Commands);
        Assert.True(game.Elapsed < TimeSpan.FromSeconds(30), game.Elapsed.ToString());
    }

    [Fact]
    public async Task Last_steps_off_the_mesh_go_straight()
    {
        var game = new FakeGame { CanMount = false };
        game.Pathfinder = static (_, to, _) => [to with { X = 51 }];
        Assert.True((await game.Mover().MoveAsync(To(60) with { StopDistance = 0.5f }, CancellationToken.None)).Arrived);
        Assert.Equal([new Vector3(60, 0, 0)], game.Paths[^1]);
    }

    /// <summary>Quest 4519: on a platform of 3 y without a way down, carrying something.</summary>
    private static FakeGame OnPlatform()
    {
        var game = new FakeGame { CanMount = false, Position = new Vector3(0, 10, 0) };
        game.Floor = static p => p.Y < 10 ? p with { Y = 0 } : p with { Y = MoveRules.FlatDistance(p, Vector3.Zero) < 3 ? 10 : 0 };
        game.Pathfinder = static (from, to, _) => from.Y > 5 ? [] : [to];
        game.NearestPoint = static (p, _, _) => p;
        return game;
    }

    [Fact]
    public async Task Platform_without_a_way_down_is_stepped_off_towards_the_goal()
    {
        var game = OnPlatform();
        var result = await game.Mover().MoveAsync(To(33), CancellationToken.None);
        Assert.True(result.Arrived, result.Detail);
        var step = game.Paths[0].Single();
        Assert.InRange(step.X, 3, 6);
        Assert.Equal(0, step.Y);
        Assert.DoesNotContain("rebuild", game.Commands);
        Assert.True(game.Elapsed < TimeSpan.FromSeconds(30), game.Elapsed.ToString());
    }

    [Fact]
    public async Task Railing_of_a_platform_is_jumped()
    {
        var game = OnPlatform();
        game.Blocked = _ => !game.Commands.Contains("jump");
        Assert.True((await game.Mover().MoveAsync(To(33), CancellationToken.None)).Arrived);
        Assert.Contains("jump", game.Commands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Platform_is_only_left_for_a_floor_with_a_way_on(bool deep)
    {
        var game = OnPlatform();
        if (deep)
            game.Floor = static p => p with { Y = MoveRules.FlatDistance(p, Vector3.Zero) < 3 ? 10 : -40 };
        else
            game.Pathfinder = static (_, _, _) => [];
        var result = await game.Mover().MoveAsync(To(33), CancellationToken.None);
        Assert.Equal(MoveOutcome.NotOnMesh, result.Outcome);
        Assert.Empty(game.Paths);
        Assert.True(game.Elapsed < TimeSpan.FromSeconds(60), game.Elapsed.ToString());
    }

    [Fact]
    public async Task Paths_cut_off_on_the_way_are_no_dead_ends()
    {
        // vnavmesh drops a path whenever one of several game conditions ends.
        var game = new FakeGame { CanFly = true };
        var cuts = 0;
        game.OnTick = () =>
        {
            if (game.Position.X > (cuts + 1) * 30 && cuts < 5)
            {
                cuts++;
                game.CutPath();
            }
        };
        Assert.True((await game.Mover().MoveAsync(FlyTo200, CancellationToken.None)).Arrived);
        Assert.Equal(5, cuts);
        Assert.All(game.Searches, static search => Assert.True(search.Fly));
    }

    // --- Landing elsewhere --------------------------------------------------------------------

    [Fact]
    public async Task Landing_is_not_tried_again_at_the_same_place()
    {
        var game = OverBadGround(static game => game.Position.Z > 15);
        game.NearestPoint = static (p, _, _) => p with { Y = 0 };
        var result = await game.Mover().MoveAsync(To(120) with { Fly = true, Land = true }, CancellationToken.None);
        Assert.True(result.Arrived, result.Detail);
        Assert.All(game.Paths.Take(2), static path => Assert.True(MoveRules.FlatDistance(path[^1], Vector3.Zero) > 10));
    }

    [Fact]
    public async Task Flight_wedged_into_the_terrain_is_given_up_soon()
    {
        var game = OverBadGround(static _ => false);
        game.Blocked = static _ => true;
        game.NearestPoint = static (p, _, _) => p with { X = p.X + 10, Y = 0 };
        var result = await game.Mover().MoveAsync(To(120) with { Fly = true, Land = true }, CancellationToken.None);
        Assert.Equal(MoveOutcome.Stuck, result.Outcome);
        Assert.Single(game.Paths);
        Assert.True(game.Elapsed < TimeSpan.FromSeconds(40), game.Elapsed.ToString());
    }

    [Fact]
    public async Task Dismounting_lands_elsewhere_when_it_has_to()
    {
        var game = OverBadGround(static game => game.Position.X > 20);
        Assert.True(await game.Mover().LandAsync(CancellationToken.None));
        Assert.False(game.InFlight);
        Assert.False(game.Running);
    }

    /// <summary>No flight path, in the air, and no landing at the place.</summary>
    private static FakeGame OverBadGround(Func<FakeGame, bool> canLand)
    {
        var game = new FakeGame { CanFly = true, Mounted = true, InFlight = true, Position = new Vector3(0, 30, 0) };
        game.Pathfinder = static (_, to, fly) => fly ? [] : [to];
        game.NearestPoint = static (p, _, _) => new Vector3(30, 0, 0);
        game.OnDismount = () => canLand(game);
        return game;
    }

    [Fact]
    public async Task Lands_where_the_mesh_is_nearest()
    {
        var game = OverBadGround(static game => game.Position.X > 20);
        var result = await game.Mover().MoveAsync(To(120) with { Fly = true, Land = true }, CancellationToken.None);
        Assert.True(result.Arrived, result.Detail);
        Assert.Equal(new Vector3(30, 1.5f, 0), game.Paths[0].Single());
        Assert.False(game.Running);
        Assert.False(game.InFlight);
    }

    [Fact]
    public async Task Landing_flight_belongs_to_the_trip()
    {
        // The path to the landing place is the first one of the trip; it is stopped all the same.
        using var source = new CancellationTokenSource();
        var game = OverBadGround(static _ => false);
        game.OnTick = () =>
        {
            if (game.Paths.Count == 1)
                source.Cancel();
        };
        Assert.Equal(MoveOutcome.Cancelled, (await game.Mover().MoveAsync(To(120) with { Fly = true, Land = true }, source.Token)).Outcome);
        Assert.Single(game.Paths);
        Assert.False(game.Running);
    }

    [Fact]
    public async Task No_place_to_land_ends_the_trip()
    {
        var game = OverBadGround(static _ => false);
        var result = await game.Mover().MoveAsync(To(120) with { Fly = true, Land = true }, CancellationToken.None);
        Assert.Equal(MoveOutcome.Stuck, result.Outcome);
        Assert.Contains("降落不下来", result.Detail);
        Assert.False(game.Running);
        Assert.True(game.Elapsed < TimeSpan.FromMinutes(3), game.Elapsed.ToString());
    }

    [Fact]
    public async Task Loading_screen_while_landing_is_waited_out()
    {
        var game = OverBadGround(static _ => false);
        var until = TimeSpan.Zero;
        game.OnTick = () =>
        {
            if (until == TimeSpan.Zero && game.Elapsed > TimeSpan.FromSeconds(5))
            {
                until = game.Elapsed + TimeSpan.FromSeconds(5);
                game.Loading = true;
            }
            else if (game.Loading && game.Elapsed > until)
            {
                game.Loading = game.InFlight = false;
                game.Position = new Vector3(10, 0, 0);
            }
        };
        var result = await game.Mover().MoveAsync(To(120) with { Fly = true, Land = true }, CancellationToken.None);
        Assert.True(result.Arrived, result.Detail);
    }

    [Fact]
    public async Task Swimming_or_lost_mount_goes_on_the_ground()
    {
        var game = new FakeGame { CanFly = true };
        game.OnTick = () =>
        {
            if (game.Position.X > 40 && game.Mounted)
            {
                game.Mounted = game.InFlight = false;
                game.CanMount = false;
            }
        };
        Assert.True((await game.Mover().MoveAsync(To(100) with { Fly = true, Land = true }, CancellationToken.None)).Arrived);
        Assert.Equal([true, false], game.Searches.Select(static s => s.Fly));
    }

    [Fact]
    public async Task Cut_off_path_is_started_again_unless_forbidden()
    {
        var game = new FakeGame();
        var cut = false;
        game.OnTick = () =>
        {
            if (game.Position.X > 10 && !cut)
            {
                cut = true;
                game.CutPath();
            }
        };
        Assert.True((await game.Mover().MoveAsync(To(40), CancellationToken.None)).Arrived);
        Assert.Equal(2, game.Searches.Count);

        game = new FakeGame();
        game.OnTick = () =>
        {
            if (game.Position.X > 10)
                game.CutPath();
        };
        var result = await game.Mover().MoveAsync(To(40) with { RestartIfCancelled = false }, CancellationToken.None);
        Assert.True(result.Arrived);
        Assert.Contains("移动中断", result.Detail);
        Assert.Single(game.Searches);
    }

    [Fact]
    public async Task Path_that_always_ends_short_fails()
    {
        var game = new FakeGame { Pathfinder = static (_, to, _) => [to with { X = 20 }] };
        var result = await game.Mover().MoveAsync(To(45), CancellationToken.None);
        Assert.Equal(MoveOutcome.NotOnMesh, result.Outcome);
        Assert.Contains("路走到头了", result.Detail);
    }

    [Fact]
    public async Task Cutscene_does_not_count_as_stuck()
    {
        var game = new FakeGame();
        game.OnTick = () =>
        {
            game.Cutscene = game.Elapsed > TimeSpan.FromSeconds(2) && game.Elapsed < TimeSpan.FromMinutes(4);
        };
        game.Blocked = _ => game.Cutscene;
        Assert.True((await game.Mover().MoveAsync(To(40), CancellationToken.None)).Arrived);
        Assert.Single(game.Searches);
        Assert.DoesNotContain("jump", game.Commands);
    }

    [Fact]
    public async Task Endless_talk_ends_the_trip()
    {
        var game = new FakeGame { InEvent = true, Blocked = static _ => true };
        Assert.Equal(MoveOutcome.Stuck, (await game.Mover().MoveAsync(To(40), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Going_in_circles_times_out()
    {
        var game = new FakeGame();
        // The character is put back all the time, so there is always some progress.
        game.OnTick = () =>
        {
            if (game.Position.X > 20)
                game.Position = Vector3.Zero;
        };
        var result = await game.Mover().MoveAsync(To(40), CancellationToken.None);
        Assert.Contains(result.Outcome, new[] { MoveOutcome.TimedOut, MoveOutcome.Stuck });
        Assert.True(game.Elapsed < TimeSpan.FromMinutes(5));
    }

    public static TheoryData<int> Troubles => [.. Enumerable.Range(0, 60)];

    [Theory]
    [MemberData(nameof(Troubles))]
    public async Task Always_returns(int seed)
    {
        var random = new Random(seed);
        var game = new FakeGame
        {
            CanFly = random.Next(2) == 0,
            Mounted = random.Next(2) == 0,
            CanMount = random.Next(3) > 0,
            RefusedLandings = random.Next(3) == 0 ? int.MaxValue : random.Next(4),
        };
        game.InFlight = game.Mounted && random.Next(2) == 0;
        game.Pathfinder = (from, to, _) => random.Next(6) switch
        {
            0 => [],
            1 => [from],
            2 => throw new InvalidOperationException(),
            3 => [to, from],
            4 => [new Vector3(float.NaN), to],
            _ => [(from + to) / 2, to],
        };
        game.HangSearches = _ => random.Next(10) == 0;
        game.Blocked = _ => random.Next(3) > 0;
        game.OnTick = () =>
        {
            if (random.Next(80) == 0)
                game.CutPath();
            if (random.Next(300) == 0)
                game.Mounted = game.InFlight = false;
            if (random.Next(300) == 0)
                game.Swimming = !game.Swimming;
            game.Loading = random.Next(200) == 0;
            game.InEvent = random.Next(100) == 0;
        };
        var request = To(random.Next(1, 150), random.Next(-5, 5), random.Next(-50, 50)) with
        {
            Fly = random.Next(2) == 0,
            Land = random.Next(2) == 0,
            Mount = random.Next(3) switch { 0 => true, 1 => false, _ => null },
            StopDistance = random.Next(2) == 0 ? 0.25f : null,
            DisableNavmesh = random.Next(5) == 0,
        };

        var result = await game.Mover().MoveAsync(request, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(game.Elapsed < TimeSpan.FromMinutes(40), $"{result} after {game.Elapsed}");
        Assert.True(result.Arrived || result.Detail.Length > 0);
        Assert.DoesNotContain("出错", result.Detail);
        Assert.False(game.Running);
    }

    // --- Territory, loading, cancellation ------------------------------------------------------

    [Fact]
    public async Task Territory_change_ends_the_trip()
    {
        var game = new FakeGame();
        game.OnTick = () =>
        {
            if (game.Position.X > 10)
                game.Territory = 1;
        };
        var result = await game.Mover().MoveAsync(To(40), CancellationToken.None);
        Assert.Equal(MoveOutcome.TerritoryChanged, result.Outcome);
        Assert.False(game.Running);
    }

    [Fact]
    public async Task Wrong_territory_does_not_set_off()
    {
        var game = new FakeGame { Territory = 1 };
        Assert.Equal(MoveOutcome.TerritoryChanged, (await game.Mover().MoveAsync(To(40), CancellationToken.None)).Outcome);
        Assert.Empty(game.Searches);
    }

    [Fact]
    public async Task Loading_screen_in_the_same_territory_is_waited_out()
    {
        var game = new FakeGame();
        game.OnTick = () => game.Loading = game.Elapsed > TimeSpan.FromSeconds(2) && game.Elapsed < TimeSpan.FromSeconds(10);
        Assert.True((await game.Mover().MoveAsync(To(40), CancellationToken.None)).Arrived);
        Assert.Equal(2, game.Searches.Count);
    }

    [Fact]
    public async Task Waits_for_the_mesh_after_a_zone_change()
    {
        var game = new FakeGame { MeshReady = false };
        game.OnTick = () =>
        {
            game.MeshProgress = (float)(game.Elapsed.TotalSeconds / 200);
            game.MeshReady = game.Elapsed > TimeSpan.FromSeconds(200);
        };
        Assert.True((await game.Mover().MoveAsync(To(40), CancellationToken.None)).Arrived);
        Assert.DoesNotContain("rebuild", game.Commands);
    }

    [Fact]
    public async Task Mesh_that_never_loads_is_rebuilt_once_then_given_up()
    {
        var game = new FakeGame { MeshReady = false };
        Assert.Equal(MoveOutcome.NotOnMesh, (await game.Mover().MoveAsync(To(40), CancellationToken.None)).Outcome);
        Assert.Equal(1, game.Commands.Count(static c => c == "rebuild"));
    }

    [Fact]
    public async Task Missing_vnavmesh_is_reported()
    {
        var game = new FakeGame { NavAvailable = false };
        var result = await game.Mover().MoveAsync(To(40), CancellationToken.None);
        Assert.Equal(MoveOutcome.Unavailable, result.Outcome);
        Assert.Contains("vnavmesh", result.Detail);
    }

    [Fact]
    public async Task Cancellation_stops_the_path()
    {
        using var source = new CancellationTokenSource();
        var game = new FakeGame();
        game.OnTick = () =>
        {
            if (game.Position.X > 10)
                source.Cancel();
        };
        Assert.Equal(MoveOutcome.Cancelled, (await game.Mover().MoveAsync(To(40), source.Token)).Outcome);
        Assert.False(game.Running);
        Assert.Equal("stop", game.Commands[^1]);
    }

    [Fact]
    public async Task Stop_ends_a_running_trip()
    {
        var game = new FakeGame();
        var mover = game.Mover();
        Task? stop = null;
        game.OnTick = () =>
        {
            if (game.Position.X > 10)
                stop ??= mover.StopAsync();
        };
        Assert.Equal(MoveOutcome.Cancelled, (await mover.MoveAsync(To(40), CancellationToken.None)).Outcome);
        Assert.False(game.Running);
        // The mover is usable again.
        game.OnTick = null;
        Assert.True((await mover.MoveAsync(To(40), CancellationToken.None)).Arrived);
    }

    // --- Arrival rules ------------------------------------------------------------------------

    [Theory]
    [InlineData(2.5f, null, true)] // nothing known about the target
    [InlineData(2.5f, MoveTargetKind.Character, false)]
    [InlineData(2.5f, MoveTargetKind.EventObject, false)]
    [InlineData(2.5f, MoveTargetKind.AethernetShard, false)]
    [InlineData(2.5f, MoveTargetKind.LargeAetheryte, true)]
    [InlineData(2.5f, MoveTargetKind.Other, true)]
    [InlineData(1.9f, MoveTargetKind.Character, true)]
    [InlineData(-2.5f, MoveTargetKind.Character, true)] // the limit is signed
    [InlineData(3.1f, null, false)] // outside the radius
    public void Vertical_arrival_rules(float height, MoveTargetKind? kind, bool arrived)
        => Assert.Equal(arrived, MoveRules.IsArrived(
            new Vector3(0, height, 0), Vector3.Zero, 3f, MoveRequest.DefaultVerticalStopDistance,
            kind is { } known ? new MoveTarget(Vector3.Zero, known) : null));

    [Fact]
    public void Infinite_vertical_distance_ignores_the_height()
        => Assert.True(MoveRules.IsArrived(
            new Vector3(0, 2.9f, 0), Vector3.Zero, 3f, float.PositiveInfinity,
            new MoveTarget(Vector3.Zero, MoveTargetKind.Character)));

    [Fact]
    public async Task Npc_one_floor_below_is_walked_to()
    {
        var game = new FakeGame { Position = new Vector3(0, 2.5f, 0) };
        game.Objects[42] = new MoveTarget(Vector3.Zero, MoveTargetKind.Character);
        var request = To(0) with { TargetBaseId = 42, StopDistance = 2.8f };
        Assert.True((await game.Mover().MoveAsync(request, CancellationToken.None)).Arrived);
        Assert.Single(game.Paths);
        Assert.True(game.Position.Y <= MoveRequest.DefaultVerticalStopDistance);

        game = new FakeGame { Position = new Vector3(0, 2.5f, 0) };
        game.Objects[42] = new MoveTarget(Vector3.Zero, MoveTargetKind.Character);
        Assert.True((await game.Mover().MoveAsync(request with { IgnoreDistanceToObject = true }, CancellationToken.None)).Arrived);
        Assert.Empty(game.Paths);
    }

    [Theory]
    [InlineData(false, 0u, 30f)]
    [InlineData(true, 0u, 100f)]
    [InlineData(false, 1u, 100f)]
    [InlineData(false, 29u, 30f)]
    public void Sprint_thresholds(bool jog, uint intendedUse, float expected)
        => Assert.Equal(expected, MoveRules.SprintThreshold(jog, intendedUse));

    // --- Path corrections ---------------------------------------------------------------------

    [Fact]
    public void Correction_table_is_complete()
    {
        var rules = PathCorrections.Default.Rules;
        Assert.Equal(31, rules.Count);
        Assert.Equal(2, rules.Count(static r => r.Replacement is null));
        Assert.Equal([399u, 399u], rules.Where(static r => r.Recalculate).Select(static r => r.Territory));
    }

    [Fact]
    public void Point_correction_replaces_only_close_points_of_its_territory()
    {
        Vector3[] path = [new(0, 40, 30), new(2.01f, 40.25f, 36.5f), new(5, 40, 40)];
        var corrected = PathCorrections.Default.Apply(128, path);
        Assert.Equal([path[0], new Vector3(0.25f, 40.25f, 36.5f), path[2]], corrected.Points);
        Assert.False(corrected.Recalculate);
        Assert.Same(path, PathCorrections.Default.Apply(129, path).Points);
    }

    [Fact]
    public void Area_correction_pushes_to_the_outer_radius()
    {
        var center = new Vector3(156.11499f, 15.518433f, 673.21277f);
        Vector3[] path = [center + new Vector3(2, 0, 0), center + new Vector3(0.2f, 0, 0), center + new Vector3(6, 0, 0)];
        var points = PathCorrections.Default.Apply(135, path).Points;
        Assert.Equal(5f, Vector3.Distance(points[0], center), 2);
        Assert.Equal(path[1], points[1]);
        Assert.Equal(path[2], points[2]);
    }

    [Fact]
    public async Task Recalculating_correction_cuts_the_path_and_searches_on_from_there()
    {
        var bad = new Vector3(-514.4851f, 149.63762f, -480.58087f);
        var good = new Vector3(-528.78656f, 151.17374f, -473.07077f);
        var game = new FakeGame { Territory = 399, Position = bad + new Vector3(10, 0, 0), CanMount = false };
        var goal = new Vector3(-560, 151, -470);
        game.Pathfinder = (from, to, _) => game.Searches.Count == 1 ? [bad, new Vector3(-520, 150, -480), to] : [to];
        var result = await game.Mover().MoveAsync(
            new MoveRequest { Territory = 399, Position = goal }, CancellationToken.None);

        Assert.True(result.Arrived);
        Assert.Equal(2, game.Searches.Count);
        Assert.Equal(good, game.Searches[1].From);
        Assert.Equal([good, goal], Assert.Single(game.Paths));
    }

    // --- Step travel --------------------------------------------------------------------------

    [Fact]
    public async Task Travel_through_a_zone_line_is_an_arrival()
    {
        var game = new FakeGame();
        game.OnTick = () =>
        {
            if (game.Position.X > 10)
                game.Territory = 957;
        };
        var travel = new QuestTravel(game.Mover());
        var step = new QuestStep { Type = QuestStepType.WalkTo, Territory = Zone, TargetTerritory = 957 };
        Assert.Null(await travel.MoveToAsync(step, new Vector3(40, 0, 0), null, 0.25f, false, CancellationToken.None));

        game.Territory = Zone;
        game.Position = Vector3.Zero;
        step = step with { TargetTerritory = null };
        Assert.NotNull(await travel.MoveToAsync(step, new Vector3(40, 0, 0), null, 0.25f, false, CancellationToken.None));
    }

    [Fact]
    public async Task Travel_direct_land_and_cancel()
    {
        var game = new FakeGame { Mounted = true, InFlight = true, CanFly = true, Position = new Vector3(0, 5, 0) };
        var travel = new QuestTravel(game.Mover());
        Assert.Null(await travel.DirectAsync([new Vector3(10, 5, 0)], true, 0.5f, CancellationToken.None));
        Assert.True(game.InFlight);
        Assert.True(await travel.LandAsync(CancellationToken.None));
        Assert.False(game.InFlight);
        Assert.Null(await travel.DirectAsync([], false, 0.5f, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => travel.DirectAsync([new Vector3(50, 0, 0)], false, 0.5f, new CancellationToken(canceled: true)));
    }

    /// <summary>A character that walks its path while the mover waits; time passes only there.</summary>
    private sealed class FakeGame : IQuestMoveGame
    {
        private DateTime _now = new(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc);
        private readonly DateTime _start = new(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc);
        private List<Vector3> _path = [];
        private bool _pathFlies;
        private TimeSpan _mountingUntil;
        private bool _mounting;

        public Vector3 Position { get; set; }
        public uint Territory { get; set; } = Zone;
        public bool Mounted { get; set; }
        public bool InFlight { get; set; }
        public bool Diving { get; set; }
        public bool Swimming { get; set; }
        public bool Loading { get; set; }
        public bool Cutscene { get; set; }
        public bool InEvent { get; set; }
        public bool CanFly { get; set; }
        public bool CanMount { get; set; } = true;
        public bool CanSprint { get; set; }
        public bool AutoRunning { get; set; }
        public bool NavAvailable { get; set; } = true;
        public bool MeshReady { get; set; } = true;
        public float MeshProgress { get; set; } = -1;
        public int RefusedLandings { get; set; }
        public bool SearchWasCancelled { get; private set; }
        public Func<Vector3, Vector3, bool, IReadOnlyList<Vector3>> Pathfinder { get; set; } = static (_, to, _) => [to];
        public Func<bool, bool> HangSearches { get; set; } = static _ => false;
        public Func<Vector3, bool> Blocked { get; set; } = static _ => false;
        public Func<Vector3, float, float, Vector3?> NearestPoint { get; set; } = static (p, _, _) => p;
        public Func<Vector3, Vector3?> Floor { get; set; } = static p => p with { Y = 0 };
        public Action? OnTick { get; set; }

        /// <summary>Whether the game lets the mount land here.</summary>
        public Func<bool> OnDismount { get; set; } = static () => true;
        public Dictionary<uint, MoveTarget> Objects { get; } = [];
        public List<string> Commands { get; } = [];
        public List<(Vector3 From, Vector3 To, bool Fly)> Searches { get; } = [];
        public List<IReadOnlyList<Vector3>> Paths { get; } = [];
        public bool Running => _path.Count > 0;
        public TimeSpan Elapsed => _now - _start;

        public QuestMover Mover() => new(this, now: () => _now, delay: DelayAsync);

        public void CutPath() => _path = [];

        private Task DelayAsync(TimeSpan time, CancellationToken cancellationToken)
        {
            _now += time;
            if (_mounting && Elapsed >= _mountingUntil)
            {
                _mounting = false;
                Mounted = true;
            }

            if (Running && !Blocked(Position))
                Walk((float)time.TotalSeconds * (_pathFlies ? 20f : Mounted ? 10f : 6f));
            OnTick?.Invoke();
            return cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;
        }

        private void Walk(float yalms)
        {
            if (_pathFlies && Mounted)
                InFlight = true;
            while (_path.Count > 0 && yalms > 0)
            {
                var left = Vector3.Distance(Position, _path[0]);
                if (left <= Math.Max(yalms, 0.25f))
                {
                    Position = _path[0];
                    yalms -= left;
                    _path.RemoveAt(0);
                    continue;
                }

                Position += Vector3.Normalize(_path[0] - Position) * yalms;
                yalms = 0;
            }
        }

        public Task<MoveState> ReadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new MoveState
            {
                Available = true,
                Loading = Loading,
                Territory = Territory,
                TerritoryIntendedUse = 1,
                Position = Position,
                Mounted = Mounted,
                Mounting = _mounting,
                InFlight = InFlight,
                Diving = Diving,
                Swimming = Swimming,
                InCutscene = Cutscene,
                InEvent = InEvent,
                Occupied = InEvent || Cutscene || Loading || _mounting,
                CanFly = CanFly,
                CanMount = CanMount && !Mounted && !_mounting,
                CanSprint = CanSprint,
                AutoRunning = AutoRunning,
                NavAvailable = NavAvailable,
                MeshReady = MeshReady,
                MeshProgress = MeshProgress,
                PathRunning = Running,
            });
        }

        public Task<bool> MountAsync(CancellationToken cancellationToken)
        {
            Commands.Add("mount");
            _mounting = true;
            _mountingUntil = Elapsed + TimeSpan.FromSeconds(1.5);
            return Task.FromResult(true);
        }

        public Task<bool> DismountAsync(CancellationToken cancellationToken)
        {
            Commands.Add("dismount");
            if (InFlight && !OnDismount())
                return Task.FromResult(false);
            if (InFlight && RefusedLandings > 0)
            {
                RefusedLandings--;
                return Task.FromResult(false);
            }

            if (InFlight)
            {
                InFlight = false;
                Position = Position with { Y = 0 };
            }
            else
            {
                Mounted = false;
            }

            return Task.FromResult(true);
        }

        public Task<bool> JumpAsync(CancellationToken cancellationToken) => Do("jump");

        public Task<bool> SprintAsync(CancellationToken cancellationToken) => Do("sprint");

        public Task StopAutoRunAsync(CancellationToken cancellationToken)
        {
            AutoRunning = false;
            return Do("autorun-off");
        }

        public Task<IReadOnlyList<Vector3>> PathfindAsync(Vector3 from, Vector3 to, bool fly, CancellationToken cancellationToken)
        {
            Commands.Add("search");
            Searches.Add((from, to, fly));
            if (HangSearches(fly))
            {
                var pending = new TaskCompletionSource<IReadOnlyList<Vector3>>();
                cancellationToken.Register(() => SearchWasCancelled = pending.TrySetCanceled());
                return pending.Task;
            }

            try
            {
                return Task.FromResult(Pathfinder(from, to, fly));
            }
            catch (Exception ex)
            {
                return Task.FromException<IReadOnlyList<Vector3>>(ex);
            }
        }

        public Task<bool> FollowAsync(IReadOnlyList<Vector3> waypoints, bool fly, CancellationToken cancellationToken)
        {
            Assert.NotEmpty(waypoints);
            Commands.Add("follow");
            Paths.Add(waypoints);
            _path = [.. waypoints];
            _pathFlies = fly;
            return Task.FromResult(true);
        }

        public Task StopAsync()
        {
            _path = [];
            return Do("stop");
        }

        public Task<IReadOnlyList<Vector3>> RemainingWaypointsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Vector3>>(_path.ToArray());

        public Task<Vector3?> PointOnFloorAsync(Vector3 position, CancellationToken cancellationToken)
            => Task.FromResult(Floor(position));

        public Task<Vector3?> NearestPointAsync(Vector3 position, float halfExtentXz, float halfExtentY, CancellationToken cancellationToken)
            => Task.FromResult(NearestPoint(position, halfExtentXz, halfExtentY));

        public Task<MoveTarget?> FindObjectAsync(uint baseId, CancellationToken cancellationToken)
            => Task.FromResult<MoveTarget?>(Objects.TryGetValue(baseId, out var target) ? target : null);

        public Task<bool> RebuildMeshAsync(CancellationToken cancellationToken) => Do("rebuild");

        private Task<bool> Do(string command)
        {
            Commands.Add(command);
            return Task.FromResult(true);
        }
    }
}
