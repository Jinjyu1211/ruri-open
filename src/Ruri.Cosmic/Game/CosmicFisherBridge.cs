using FFXIVClientStructs.FFXIV.Client.Game;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Runtime;
using Ruri.Fishing;

namespace Ruri.Cosmic.Game;

/// <summary>Delegates into ruri's built-in fisher (owned by the plugin's fishing service).</summary>
public sealed record InPlaceFisherPort(
    Func<string?> UnavailableReason,
    Func<bool> IsRunning,
    Func<string> Status,
    Func<string?> Fault,
    Func<FishingPlan, (bool Started, string Detail)> TryStart,
    Action RequestStop);

/// <summary>
/// Cosmic fishing on ruri's own fisher: every mission uses a hook-everything plan (scoring is done by
/// the game) with the mission's bait handled by the cosmic engine.
/// </summary>
public sealed unsafe class CosmicFisherBridge : ICosmicFisher
{
    private const int FishingCommand = 701;
    private const int FishingChangeBait = 4;
    private const uint StellarHookset = 41278;
    private const uint StellarHooksetCharged = 42068;
    private readonly InPlaceFisherPort _port;
    private readonly Func<FishingActionSettings> _settings;

    public CosmicFisherBridge(InPlaceFisherPort port, Func<FishingActionSettings> settings)
    {
        _port = port;
        _settings = settings;
    }

    public string? UnavailableReason => _port.UnavailableReason();
    public bool IsRunning => _port.IsRunning();
    public string Status => _port.Status();
    public string? Fault => _port.Fault();

    public bool TryStart(MissionInfo mission, uint baitId, bool collectable, out string detail)
    {
        if (UnavailableReason is { } why)
        {
            detail = why;
            return false;
        }

        if (IsRunning)
        {
            detail = "已经在钓鱼。";
            return true;
        }

        var target = mission.GatherMinimums.FirstOrDefault().ItemId;
        // 华丽提钩 (cosmic-only hookset: 41278 no cost / 60 s recast, 42068 one charge) replaces every hook
        // when the mission grants it; the fisher falls back to the normal hook while it is unavailable.
        var hook = mission.TemporaryActionId is StellarHookset or StellarHooksetCharged ? mission.TemporaryActionId : 0u;
        var settings = _settings() with { UsePatience = collectable || _settings().UsePatience, HookActionOverride = hook };
        var plan = FishingPlanner.BuildGeneric(target, mission.Name, baitId, settings);
        var (ok, d) = _port.TryStart(plan);
        detail = d;
        return ok;
    }

    public void Stop() => _port.RequestStop();

    public bool ChangeBait(uint baitId)
        => baitId != 0 && GameMain.ExecuteCommand(FishingCommand, FishingChangeBait, (int)baitId, 0, 0);
}
