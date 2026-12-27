using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Offers;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>Sheet facts the quest adapter needs, read once. No Dalamud dependency.</summary>
public sealed class ClientQuestSheets
{
    private const uint CofferUiCategory = 61;
    private const byte InstanceContentLink = 1;
    private const int StartTowns = 3;

    // ClassJobCategory has one column per ClassJob row, in the rows' order; the newest have no name yet.
    private static readonly PropertyInfo[] CategoryColumns = typeof(ClassJobCategory).GetProperties()
        .Where(static property => property.PropertyType == typeof(bool))
        .ToArray();

    private readonly ExcelModule _excel;
    private readonly Dictionary<uint, IReadOnlyList<uint>> _categories = [];
    private readonly Dictionary<ushort, byte> _startTowns;
    private readonly HashSet<ushort> _alliedDailies;
    private readonly Dictionary<byte, uint> _aethernetMains;
    private readonly Lazy<ILookup<uint, QuestOffer>> _dailies;
    private readonly Lazy<ILookup<uint, QuestGatherSource>> _gatherSources;

    public ClientQuestSheets(ExcelModule excel)
    {
        _excel = excel ?? throw new ArgumentNullException(nameof(excel));
        Aetherytes = excel.GetSheet<Aetheryte>()
            .Where(static row => row.Territory.RowId > 1)
            .ToDictionary(static row => row.RowId, static row => new QuestAetheryte(row.RowId, row.Territory.RowId, !row.IsAetheryte));
        _aethernetMains = excel.GetSheet<Aetheryte>()
            .Where(static row => row is { IsAetheryte: true, AethernetGroup: not 0 })
            .GroupBy(static row => row.AethernetGroup)
            .ToDictionary(static group => group.Key, static group => group.Min(static row => row.RowId));
        ClassJobs = excel.GetSheet<ClassJob>().Where(static job => job.RowId != 0 && !job.Name.IsEmpty).Select(static job => job.RowId).ToArray();
        FlightSets = excel.GetSheet<TerritoryType>()
            .Where(static row => row.AetherCurrentCompFlgSet.RowId != 0)
            .Select(static row => (row.RowId, row.AetherCurrentCompFlgSet.RowId))
            .ToArray();
        AetherCurrents = excel.GetSheet<AetherCurrent>().Where(static row => row.RowId != 0).Select(static row => row.RowId).ToArray();
        TaxiStands = excel.GetSheet<ChocoboTaxiStand>().Where(static row => row.RowId != 0).Select(static row => row.RowId).ToArray();
        Duties = excel.GetSheet<ContentFinderCondition>()
            .Where(static row => row.ContentLinkType == InstanceContentLink && row.Content.RowId != 0)
            .Select(static row => (row.RowId, row.Content.RowId))
            .ToArray();
        var quests = excel.GetSheet<Quest>().Where(static row => row.RowId > QuestElementId.QuestRowOffset && !row.Name.IsEmpty).ToArray();
        QuestIds = quests.Select(static row => (ushort)(row.RowId - QuestElementId.QuestRowOffset)).ToArray();
        _alliedDailies = quests.Where(static row => row.IsRepeatable && row.BeastTribe.RowId != 0).Select(static row => Short(row.RowId)).ToHashSet();
        _startTowns = ReadStartTowns(excel);
        _dailies = new(() => quests.Where(static row => row.IsRepeatable && row.BeastTribe.RowId != 0).Select(ToOffer).ToLookup(static offer => offer.Tribe));
        _gatherSources = new(ReadGatherSources);
    }

    /// <summary>Reads what is otherwise read on first use (which may be on the game thread).</summary>
    public void Warm() => _ = _dailies.Value;

    public IReadOnlyDictionary<uint, QuestAetheryte> Aetherytes { get; }

    public IReadOnlyList<(uint Territory, uint Set)> FlightSets { get; }

    public IReadOnlyList<uint> AetherCurrents { get; }

    public IReadOnlyList<uint> TaxiStands { get; }

    /// <summary>ContentFinderCondition and InstanceContent rows.</summary>
    public IReadOnlyList<(uint Condition, uint Content)> Duties { get; }

    /// <summary>Short ids of all quests of this client.</summary>
    public IReadOnlyList<ushort> QuestIds { get; }

    /// <summary>All classes of this client.</summary>
    public IReadOnlyList<uint> ClassJobs { get; }

    /// <summary>The main aetheryte of the aethernet a crystal belongs to; null = no aethernet.</summary>
    public uint? MainOfAethernet(uint aetheryte)
        => _excel.GetSheet<Aetheryte>().GetRowOrDefault(aetheryte) is { AethernetGroup: not 0 } row
            && _aethernetMains.TryGetValue(row.AethernetGroup, out var main)
            ? main
            : null;

    public string AetheryteName(uint aetheryte)
    {
        var row = _excel.GetSheet<Aetheryte>().GetRowOrDefault(aetheryte);
        var name = row?.PlaceName.ValueNullable?.Name.ExtractText();
        if (string.IsNullOrEmpty(name))
            name = row?.AethernetName.ValueNullable?.Name.ExtractText();
        return string.IsNullOrEmpty(name) ? aetheryte.ToString() : name;
    }

    public bool IsAlliedDaily(ushort quest) => _alliedDailies.Contains(quest);

    /// <summary>All repeatable quests of a society.</summary>
    public IEnumerable<QuestOffer> Dailies(uint tribe) => _dailies.Value[tribe];

    public string NameOf(QuestElementId quest)
    {
        var name = quest.Kind switch
        {
            QuestElementKind.Quest => _excel.GetSheet<Quest>().GetRowOrDefault(quest.QuestRowId ?? 0)?.Name.ExtractText(),
            QuestElementKind.CustomDelivery => _excel.GetSheet<SatisfactionNpc>().GetRowOrDefault(quest.Value)?.Npc.ValueNullable?.Singular.ExtractText(),
            QuestElementKind.AlliedSociety => _excel.GetSheet<BeastTribe>().GetRowOrDefault(quest.Value)?.Name.ExtractText(),
            _ => null,
        };
        return Plain(name) is { Length: > 0 } plain ? plain : $"任务 {quest}";
    }

    /// <summary>Quest names start with icons of the private use area.</summary>
    private static string Plain(string? name)
    {
        var start = 0;
        while (name is not null && start < name.Length && (char.IsWhiteSpace(name[start]) || name[start] is >= '\uE000' and <= '\uF8FF'))
            start++;
        return name is null ? string.Empty : name[start..].TrimEnd();
    }

    /// <summary>Null when this client does not have the quest.</summary>
    public QuestOffer? Offer(ushort quest)
        => _excel.GetSheet<Quest>().GetRowOrDefault(QuestElementId.QuestRowOffset + quest) is { } row && !row.Name.IsEmpty ? ToOffer(row) : null;

    /// <summary>Quest that has to be done before the client takes deliveries; 0 = none or unknown client.</summary>
    public uint DeliveryUnlock(ushort npc) => _excel.GetSheet<SatisfactionNpc>().GetRowOrDefault(npc)?.QuestRequired.RowId ?? 0;

    /// <summary>Guaranteed and optional item rewards of a quest row.</summary>
    public IReadOnlyList<uint> RewardItems(uint questRow)
        => _excel.GetSheet<Quest>().GetRowOrDefault(questRow) is { } quest
            ? quest.Reward.Where(static reward => reward.Is<Item>()).Select(static reward => reward.RowId)
                .Concat(quest.OptionalItemReward.Select(static reward => reward.RowId))
                .Where(static id => id != 0)
                .Distinct()
                .ToArray()
            : [];

    /// <summary>Item coffers (their actions hold a list of items).</summary>
    public static bool IsCoffer(Item item) => item.ItemUICategory.RowId == CofferUiCategory && item.ItemAction.RowId is 367 or 388 or 1085;

    /// <summary>Gathering points with the item, for miners and botanists.</summary>
    public IReadOnlyList<QuestGatherSource> GatherSources(uint itemId) => _gatherSources.Value[itemId].ToArray();

    public string ClassName(uint classJob) => _excel.GetSheet<ClassJob>().GetRowOrDefault(classJob)?.Name.ExtractText() ?? classJob.ToString();

    /// <summary>ClassJob rows a category allows; empty = all of them.</summary>
    public IReadOnlyList<uint> ClassesOf(uint category)
    {
        lock (_categories)
        {
            if (_categories.TryGetValue(category, out var known))
                return known;
            return _categories[category] = ReadClasses(category);
        }
    }

    /// <summary>Whether a category allows a class.</summary>
    public static bool Allows(ClassJobCategory category, uint classJob)
        => classJob < CategoryColumns.Length && CategoryColumns[classJob].GetValue(category) is true;

    private IReadOnlyList<uint> ReadClasses(uint category)
    {
        if (category == 0 || _excel.GetSheet<ClassJobCategory>().GetRowOrDefault(category) is not { } row)
            return [];
        var allowed = ClassJobs.Where(job => Allows(row, job)).ToArray();
        return allowed.Length == ClassJobs.Count ? [] : allowed;
    }

    private QuestOffer ToOffer(Quest quest) => new()
    {
        Id = Short(quest.RowId),
        Name = quest.Name.ExtractText().Trim(),
        Level = quest.ClassJobLevel.Count > 0 ? quest.ClassJobLevel[0] : 0,
        Classes = ClassesOf(quest.ClassJobCategory0.RowId),
        Expansion = (byte)quest.Expansion.RowId,
        Repeatable = quest.IsRepeatable,
        RepeatFlag = (byte)quest.QuestRepeatFlag.RowId,
        Tribe = quest.BeastTribe.RowId,
        TribeRank = (byte)quest.BeastReputationRank.RowId,
        DailyPool = quest.DailyQuestPool,
        Issuer = quest.IssuerStart.RowId,
        GrandCompany = (byte)quest.GrandCompany.RowId,
        GrandCompanyRank = (byte)quest.GrandCompanyRank.RowId,
        Previous = quest.PreviousQuest
            // Unknown7 is the sequence the first one has to be at.
            .Select((previous, index) => (previous.RowId, Sequence: index == 0 ? quest.Unknown7 : (byte)0))
            .Where(static previous => previous.RowId > QuestElementId.QuestRowOffset)
            .Select(static previous => new QuestPrerequisite(Current(Short(previous.RowId)), previous.Sequence))
            .ToArray(),
        PreviousJoin = (QuestJoin)quest.PreviousQuestJoin,
        Locks = quest.QuestLock.Where(static row => row.RowId > QuestElementId.QuestRowOffset).Select(static row => Short(row.RowId)).ToArray(),
        LocksJoin = (QuestJoin)quest.QuestLockJoin,
        Duties = quest.InstanceContent.Select(static row => row.RowId).Where(static id => id != 0).ToArray(),
        DutiesJoin = (QuestJoin)quest.InstanceContentJoin,
        DeliveryLevel = (byte)quest.DeliveryQuest.RowId,
        Mount = quest.MountRequired.RowId,
        Festival = quest.Festival.RowId,
        BellStart = quest.BellStart,
        BellEnd = quest.BellEnd,
        SatisfactionNpc = quest.SatisfactionNpc.RowId,
        SatisfactionLevel = quest.SatisfactionLevel,
        StartTown = _startTowns.GetValueOrDefault(Short(quest.RowId)),
    };

    private static ushort Short(uint row) => (ushort)(row - QuestElementId.QuestRowOffset);

    /// <summary>Quest 524 was replaced by 4522.</summary>
    private static ushort Current(ushort quest) => quest == 524 ? (ushort)4522 : quest;

    /// <summary>The first three chapters of the past adventures are the starts in the three cities.</summary>
    private static Dictionary<ushort, byte> ReadStartTowns(ExcelModule excel)
    {
        var result = new Dictionary<ushort, byte>();
        for (byte town = 1; town <= StartTowns; town++)
        {
            if (excel.GetSheet<QuestRedo>().GetRowOrDefault(town) is not { } chapter)
                continue;
            foreach (var entry in chapter.QuestRedoParam)
            {
                if (entry.Quest.RowId > QuestElementId.QuestRowOffset)
                    result[Short(entry.Quest.RowId)] = town;
            }
        }

        return result;
    }

    private ILookup<uint, QuestGatherSource> ReadGatherSources()
    {
        var items = _excel.GetSheet<GatheringItem>().ToDictionary(static row => row.RowId, static row => row.Item.RowId);
        return _excel.GetSheet<GatheringPointBase>()
            .Select(static point => (Point: point, Job: point.GatheringType.RowId switch { 0 or 1 => 16u, 2 or 3 => 17u, _ => 0u }))
            .Where(static entry => entry.Point.RowId != 0 && entry.Job != 0)
            .SelectMany(entry => entry.Point.Item
                .Select(row => items.GetValueOrDefault(row.RowId))
                .Where(static item => item != 0)
                .Distinct()
                .Select(item => (Item: item, Source: new QuestGatherSource(entry.Point.RowId, entry.Job))))
            .ToLookup(static entry => entry.Item, static entry => entry.Source);
    }
}
