using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using Ruri.Cosmic.Game;
using Ruri.Cosmic.Runtime;

namespace Ruri.Cosmic.UI;

/// <summary>
/// In-world debug drawing on the background draw list: navigation arrow, random stance / waypoint
/// targets, and the castable-direction rays around the player (green = water ahead).
/// </summary>
public sealed class CosmicDebugDraw
{
    private const int RaySteps = 64;
    private readonly CosmicEngine _engine;
    private readonly CosmicGame _game;
    private readonly IGameGui _gui;
    private bool[] _rays = [];
    private DateTime _raysAt = DateTime.MinValue;

    public CosmicDebugDraw(CosmicEngine engine, CosmicGame game, IGameGui gui)
    {
        _engine = engine;
        _game = game;
        _gui = gui;
    }

    public void Draw()
    {
        var mv = _engine.Config.Movement;
        if (!(mv.ShowDebugTargets || mv.ShowNavigationArrow || mv.ShowFishingRays) || !_game.PlayerAvailable)
            return;
        var draw = ImGui.GetBackgroundDrawList();
        var player = _game.Position;

        if (mv.ShowDebugTargets)
        {
            if (_engine.DebugStance is { } stance)
                Marker(draw, stance, 0xFF00D0FF, "站位");
            if (_engine.DebugNavTarget is { } target)
                Marker(draw, target, 0xFF40FF40, "寻路目标");
        }

        if (mv.ShowNavigationArrow && _engine.DebugNavTarget is { } nav && _gui.WorldToScreen(player, out var from))
        {
            // Arrow pointing along the ground towards the navigation target.
            var dir = nav - player;
            dir.Y = 0;
            if (dir.LengthSquared() > 0.01f)
            {
                var tip3 = player + Vector3.Normalize(dir) * 3f;
                if (_gui.WorldToScreen(tip3, out var tip))
                {
                    draw.AddLine(from, tip, 0xFF30A0FF, 4);
                    var d = Vector2.Normalize(tip - from);
                    var n = new Vector2(-d.Y, d.X);
                    draw.AddTriangleFilled(tip + d * 10, tip - d * 6 + n * 8, tip - d * 6 - n * 8, 0xFF30A0FF);
                }
            }
        }

        if (mv.ShowFishingRays)
        {
            if (DateTime.UtcNow - _raysAt > TimeSpan.FromMilliseconds(500))
            {
                _rays = _game.CastableHeadings(RaySteps);
                _raysAt = DateTime.UtcNow;
            }

            if (!_gui.WorldToScreen(player, out var origin))
                return;
            for (var i = 0; i < _rays.Length; i++)
            {
                var a = i * MathF.Tau / _rays.Length;
                var end = player + new Vector3(MathF.Sin(a), 0, MathF.Cos(a)) * 4f;
                if (_gui.WorldToScreen(end, out var screen))
                    draw.AddLine(origin, screen, _rays[i] ? 0xC040FF40u : 0x804040FFu, 2);
            }
        }
    }

    private void Marker(ImDrawListPtr draw, Vector3 world, uint color, string label)
    {
        if (!_gui.WorldToScreen(world, out var screen))
            return;
        draw.AddCircleFilled(screen, 6, color);
        draw.AddText(screen + new Vector2(8, -8), color, label);
    }
}
