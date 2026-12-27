using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Ruri.Quests;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Offers;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>Whether a quest can be accepted now.</summary>
public sealed partial class DalamudQuestGame
{
    // The two unlock quests: fantasia event, phases 2 and 3 of festival 160.
    private const uint FantasiaFestival = 160;

    private static readonly IReadOnlyDictionary<ushort, byte> UnlockFestivalPhases = new Dictionary<ushort, byte> { [506] = 2, [568] = 3 };

    public Task<IReadOnlyList<QuestGatherSource>> GatherSourcesAsync(uint itemId, CancellationToken ct)
        => Task.Run(() => _sheets.Value.GatherSources(itemId), ct);

    public Task<string?> WhyNotAcceptableAsync(QuestElementId quest, CancellationToken ct)
    {
        var sheets = _sheets.Value;
        if (quest.Kind != QuestElementKind.Quest)
            return Run(() => WhyNotSpecial(quest, sheets), ct);
        if (sheets.Offer(quest.Value) is not { } sheet)
            return Task.FromResult<string?>("当前客户端没有这个任务");
        var offer = _offers.Value.Complete(sheet);
        var crystals = LockedCrystalCandidates(quest);
        return Run(() =>
        {
            RequireLogin();
            return QuestOfferRules.WhyNot(offer, new OfferState(sheets), _offers.Value) ?? WhyNotCrystals(quest, crystals);
        }, ct);
    }

    private unsafe string? WhyNotSpecial(QuestElementId quest, ClientQuestSheets sheets)
    {
        RequireLogin();
        switch (quest.Kind)
        {
            case QuestElementKind.UnlockLink:
                return UnlockFestivalPhases.TryGetValue(quest.Value, out var phase) && IsFestivalActive(FantasiaFestival, phase)
                    ? null
                    : "现在不是领取的时间";
            case QuestElementKind.CustomDelivery:
                var unlock = sheets.DeliveryUnlock(quest.Value);
                if (unlock == 0)
                    return "当前客户端没有这个老主顾";
                return QuestManager.IsQuestComplete(unlock)
                    ? null
                    : $"要先完成前置任务「{NameOfRow(sheets, unlock)}」";
            case QuestElementKind.AlliedSociety:
                var player = PlayerState.Instance();
                return player != null && quest.Value <= byte.MaxValue && player->GetBeastTribeRank((byte)quest.Value) > 0
                    ? null
                    : "这个友好部族还没解锁";
            default:
                return "不认识这种任务";
        }
    }

    private static string NameOfRow(ClientQuestSheets sheets, uint row)
        => QuestElementId.FromQuestRow(row) is { } id ? sheets.NameOf(id) : row.ToString();

    private static unsafe bool IsFestivalActive(uint festival, byte phase)
    {
        var game = GameMain.Instance();
        if (game == null)
            return false;
        foreach (var active in game->ActiveFestivals)
        {
            if (active.Id == festival)
                return phase == 0 || active.Phase == phase;
        }

        return false;
    }

    /// <summary>Crystals the path uses and does not attune itself before, with their data names.</summary>
    private IReadOnlyList<uint> LockedCrystalCandidates(QuestElementId quest)
        => _library()?.Get(quest) is { } path
            ? QuestCrystalNeeds.Of(path.Sequences.SelectMany(static sequence => sequence.Steps), _names)
            : [];

    private string? WhyNotCrystals(QuestElementId quest, IReadOnlyList<uint> crystals)
    {
        foreach (var id in crystals)
        {
            if (IsAttuned(id))
                continue;
            if (_names.IsFirmament(id))
                return "天穹街还没开放";
            if (_sheets.Value.MainOfAethernet(id) is { } city && city != id)
            {
                // Inside a city the quests that open its aethernet decide; the single crystal can be reached on foot.
                if (!_offers.Value.AethernetUnlock.TryGetValue(city, out var openers)
                    || openers.Any(opener => opener == quest.Value || QuestManager.IsQuestComplete((ushort)opener) || IsAccepted((ushort)opener)))
                    continue;
                return $"还没开通「{_sheets.Value.AetheryteName(city)}」的城内以太网";
            }

            return $"还没和以太之光「{_sheets.Value.AetheryteName(id)}」交感";
        }

        return null;
    }

    private static unsafe bool IsAccepted(ushort quest)
    {
        var manager = QuestManager.Instance();
        return manager != null && manager->IsQuestAccepted(quest);
    }

    /// <summary>Game reads for the offer rules; framework thread only.</summary>
    private sealed unsafe class OfferState : IQuestOfferState
    {
        private readonly ClientQuestSheets _sheets;
        private readonly QuestManager* _quests;
        private readonly PlayerState* _player;
        private readonly UIState* _ui;

        public OfferState(ClientQuestSheets sheets)
        {
            _sheets = sheets;
            _quests = QuestManager.Instance();
            _player = PlayerState.Instance();
            _ui = UIState.Instance();
            if (_quests == null || _player == null || _ui == null)
                throw new InvalidOperationException("任务数据还没读到");
        }

        public bool IsAccepted(ushort quest) => _quests->IsQuestAccepted(quest);

        public bool IsCompleted(ushort quest) => QuestManager.IsQuestComplete(quest);

        public byte Sequence(ushort quest) => QuestManager.GetQuestSequence(quest);

        public bool IsDailyCompleted(ushort quest) => _quests->IsDailyQuestCompleted(quest);

        public bool IsDailyOffered(QuestOffer quest)
        {
            var index = (int)quest.Tribe - 1;
            if (index < 0 || index >= _quests->BeastReputation.Length)
                return false;
            // The top bit marks a rank that just went up.
            var rank = _quests->BeastReputation[index].Rank;
            return AlliedDailyDraw.Offered(_sheets.Dailies(quest.Tribe), _quests->DailyQuestSeed, rank & 0x7F, (rank & 0x80) != 0).Contains(quest.Id);
        }

        public bool IsRepeatFlagSet(byte flag) => _quests->IsQuestRepeatFlagSet(flag);

        public byte MaxExpansion => _player->MaxExpansion;

        public int MaxLevel => _player->MaxLevel;

        public int BestLevel(IReadOnlyList<uint> classes)
        {
            var best = 0;
            foreach (var job in classes.Count == 0 ? _sheets.ClassJobs : classes)
                best = Math.Max(best, _player->GetClassJobLevel((int)job, false));
            return best;
        }

        public uint FirstClass => _player->FirstClass;

        public byte StartTown => _player->StartTown;

        public byte GrandCompany => _player->GrandCompany;

        public byte GrandCompanyRank => _player->GetGrandCompanyRank();

        public TribeStanding Tribe(uint tribe)
            => new(_player->GetBeastTribeRank((byte)tribe), _player->GetBeastTribeCurrentReputation((byte)tribe), _player->GetBeastTribeNeededReputation((byte)tribe));

        public byte DeliveryLevel => _player->DeliveryLevel;

        public IReadOnlySet<ushort>? OpenCrystariumQuests => CrystariumDriver.OpenStories();

        public bool HasRetainers
        {
            get
            {
                var retainers = RetainerManager.Instance();
                return retainers != null && retainers->MaxRetainerEntitlement > 0;
            }
        }

        public bool? IsAchievementComplete(int achievement)
        {
            var achievements = Achievement.Instance();
            return achievements != null && achievements->IsLoaded() ? achievements->IsComplete(achievement) : null;
        }

        public bool IsMountUnlocked(uint mount) => _player->IsMountUnlocked(mount);

        public bool IsUnlockLinkUnlocked(uint link) => _ui->IsUnlockLinkUnlocked(link);

        public bool IsDutyCompleted(uint instanceContent) => UIState.IsInstanceContentCompleted(instanceContent);

        public int SatisfactionRank(uint npc)
        {
            var deliveries = SatisfactionSupplyManager.Instance();
            return deliveries != null && npc >= 1 && npc <= deliveries->SatisfactionRanks.Length ? deliveries->SatisfactionRanks[(int)npc - 1] : 0;
        }

        public bool IsFestivalActive(uint festival) => DalamudQuestGame.IsFestivalActive(festival, 0);

        public int ChocoboRank
        {
            get
            {
                var racing = RaceChocoboManager.Instance();
                return racing == null ? 0 : racing->Rank;
            }
        }

        public int? DomanEnclaveMilestone
        {
            get
            {
                var enclave = DomanEnclaveManager.Instance();
                return enclave != null && enclave->IsLoaded ? enclave->State.CurrentMilestone : null;
            }
        }

        public int EorzeaTime
        {
            get
            {
                // An Eorzea day is 70 minutes.
                var seconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() * 144 / 7 % 86400;
                return (int)(seconds / 3600 * 100 + seconds % 3600 / 60);
            }
        }

        public string QuestName(ushort quest) => _sheets.NameOf(QuestElementId.Quest(quest));

        public string ClassNames(IReadOnlyList<uint> classes)
            => classes.Count <= 3 ? string.Join("、", classes.Select(_sheets.ClassName)) : $"{_sheets.ClassName(classes[0])}等 {classes.Count} 个职业之一";
    }
}
