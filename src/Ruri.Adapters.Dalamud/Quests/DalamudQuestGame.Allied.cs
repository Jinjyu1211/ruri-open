using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Ruri.Quests.Allied;
using Ruri.Quests.Model;
using Ruri.Quests.Offers;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>Today's dailies of the allied societies.</summary>
public sealed partial class DalamudQuestGame : IAlliedDailyGame
{
    private const int JournalSize = 30;

    // The top bit marks a rank that just went up.
    private const int RankMask = 0x7F;
    private const int RankedUp = 0x80;

    public Task<AlliedDailyState?> ReadAsync(uint tribe, CancellationToken ct)
    {
        var sheets = _sheets.Value;
        var dailies = sheets.Dailies(tribe).ToArray();
        return dailies.Length == 0 ? Task.FromResult<AlliedDailyState?>(null) : Run(() => ReadDailies(tribe, dailies, sheets), ct);
    }

    private unsafe AlliedDailyState? ReadDailies(uint tribe, IReadOnlyList<QuestOffer> dailies, ClientQuestSheets sheets)
    {
        RequireLogin();
        var manager = QuestManager.Instance();
        var player = PlayerState.Instance();
        if (manager == null || player == null || tribe == 0 || tribe > manager->BeastReputation.Length)
            return null;
        var standing = manager->BeastReputation[(int)tribe - 1].Rank;
        // Without the unlock quest the game may still hold an old standing.
        var rank = player->GetBeastTribeRank((byte)tribe) > 0 ? standing & RankMask : 0;
        var offered = AlliedDailyDraw.Offered(dailies, manager->DailyQuestSeed, rank, (standing & RankedUp) != 0).ToHashSet();
        var open = new List<AlliedDaily>();
        var accepted = new List<AlliedDaily>();
        foreach (var daily in dailies)
        {
            if (manager->IsQuestAccepted(daily.Id))
                accepted.Add(Describe(daily));
            else if (offered.Contains(daily.Id) && !manager->IsDailyQuestCompleted(daily.Id))
                open.Add(Describe(daily));
        }

        return new AlliedDailyState(
            tribe, sheets.NameOf(new QuestElementId(QuestElementKind.AlliedSociety, (ushort)tribe)), rank,
            (int)manager->GetBeastTribeAllowance(), Math.Max(0, JournalSize - manager->NumAcceptedQuests), open, accepted);

        AlliedDaily Describe(QuestOffer daily)
            => new(QuestElementId.Quest(daily.Id), sheets.NameOf(QuestElementId.Quest(daily.Id)), daily.Issuer, daily.TribeRank);
    }
}
