using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Quests.Steps.Interactions;

namespace Ruri.Adapters.Dalamud.Quests.Combat;

/// <summary>Game states and actions around solo duties.</summary>
public sealed class DalamudQuestSoloDutyGame(IFramework framework, ICondition condition, IGameGui gameGui) : IQuestSoloDutyGame
{
    private const int CommenceCallback = 8;

    private DateTime _nextCommence = DateTime.MinValue;

    public Task<bool> HasConditionAsync(QuestSoloDutyCondition wanted, CancellationToken ct) => framework.Run(() => wanted switch
    {
        QuestSoloDutyCondition.Unconscious => condition[ConditionFlag.Unconscious],
        QuestSoloDutyCondition.Scene => condition[ConditionFlag.SufferingStatusAffliction63],
        QuestSoloDutyCondition.InCombat => condition[ConditionFlag.InCombat],
        _ => HasDutyActions(),
    }, ct);

    private static unsafe bool HasDutyActions()
    {
        var module = RaptureHotbarModule.Instance();
        return module != null && module->DutyActionsPresent;
    }

    public Task<bool> LeavePartyAsync(CancellationToken ct) => framework.Run(() =>
    {
        unsafe
        {
            if (!InfoProxyCrossRealm.IsLocalPlayerInParty())
                return true;
            var party = InfoProxyPartyMember.Instance();
            if (party == null)
                return false;
            if (InfoProxyCrossRealm.IsLocalPlayerPartyLeader())
                party->DisbandParty();
            else
                party->LeaveParty();
            return !InfoProxyCrossRealm.IsLocalPlayerInParty();
        }
    }, ct);

    public Task<bool> CommenceAsync(CancellationToken ct) => framework.Run(() =>
    {
        unsafe
        {
            var addon = (AtkUnitBase*)gameGui.GetAddonByName("ContentsFinderConfirm", 1).Address;
            if (addon == null || !addon->IsVisible || !addon->IsReady || DateTime.UtcNow < _nextCommence)
                return false;
            _nextCommence = DateTime.UtcNow.AddSeconds(2);
            var value = new AtkValue { Type = AtkValueType.Int, Int = CommenceCallback };
            addon->FireCallback(1, &value, true);
            return true;
        }
    }, ct);
}
