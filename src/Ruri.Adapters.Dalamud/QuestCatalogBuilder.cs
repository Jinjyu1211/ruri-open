using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Ruri.Core.Quests;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Builds repeatable quest descriptions from the client sheets (no Dalamud dependency): the quest's
/// script items (QuestParams RITEM*), the quest recipes making them (Recipe.ItemResult), the issuer
/// and hand-in NPC positions (Level rows of type 8), the allowed jobs (ClassJobCategory0) and, for
/// allied societies, the BeastTribe rows.
/// </summary>
public sealed class QuestCatalogBuilder
{
    private readonly ExcelModule _excel;
    private readonly Dictionary<uint, (uint Territory, Vector3 Position)> _npcPositions;
    private readonly ILookup<uint, Recipe> _recipesByResult;
    private readonly HashSet<uint> _gatherable;
    private readonly HashSet<uint> _fish;
    private readonly ILookup<uint, uint> _gatheringItemRows;
    private readonly Dictionary<uint, List<uint>> _pointsByGatheringItem;

    public QuestCatalogBuilder(ExcelModule excel, CancellationToken cancellationToken = default)
    {
        _excel = excel ?? throw new ArgumentNullException(nameof(excel));
        _npcPositions = new Dictionary<uint, (uint, Vector3)>();
        foreach (var level in excel.GetSheet<Level>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (level.Type != 8 || level.Object.RowId == 0 || level.Territory.RowId == 0 || _npcPositions.ContainsKey(level.Object.RowId))
                continue;
            _npcPositions[level.Object.RowId] = (level.Territory.RowId, new Vector3(level.X, level.Y, level.Z));
        }

        _recipesByResult = excel.GetSheet<Recipe>()
            .Where(static r => r.ItemResult.RowId != 0 && r.CraftType.RowId <= 7)
            .ToLookup(static r => r.ItemResult.RowId);
        _gatherable = excel.GetSheet<GatheringItem>().Select(static g => g.Item.RowId).Where(static id => id != 0).ToHashSet();
        _gatheringItemRows = excel.GetSheet<GatheringItem>().Where(static g => g.Item.RowId != 0).ToLookup(static g => g.Item.RowId, static g => g.RowId);
        var pointsByBase = excel.GetSheet<GatheringPoint>().ToLookup(static p => p.GatheringPointBase.RowId, static p => p.RowId);
        _pointsByGatheringItem = new Dictionary<uint, List<uint>>();
        foreach (var pointBase in excel.GetSheet<GatheringPointBase>())
        {
            foreach (var gi in pointBase.Item)
            {
                if (gi.RowId == 0)
                    continue;
                if (!_pointsByGatheringItem.TryGetValue(gi.RowId, out var list))
                    _pointsByGatheringItem[gi.RowId] = list = [];
                list.AddRange(pointsByBase[pointBase.RowId]);
            }
        }
        _fish = excel.GetSheet<FishParameter>().Select(static f => f.Item.RowId).Where(static id => id != 0).ToHashSet();
    }

    private string ItemName(uint id) => _excel.GetSheet<Item>().GetRowOrDefault(id)?.Name.ExtractText().Trim() ?? id.ToString();

    public QuestNpcLocation? Npc(uint npcId, Level? fallback = null)
    {
        if (npcId == 0)
            return null;
        var name = _excel.GetSheet<ENpcResident>().GetRowOrDefault(npcId)?.Singular.ExtractText().Trim() ?? string.Empty;
        if (_npcPositions.TryGetValue(npcId, out var where))
            return new QuestNpcLocation(npcId, name, where.Territory, where.Position);
        if (fallback is { } level && level.Territory.RowId != 0)
            return new QuestNpcLocation(npcId, name, level.Territory.RowId, new Vector3(level.X, level.Y, level.Z));
        return new QuestNpcLocation(npcId, name, 0, Vector3.Zero);
    }

    /// <summary>Jobs (8–18) a ClassJobCategory row allows; empty = every job.</summary>
    public static IReadOnlyList<uint> JobsOf(ClassJobCategory? category)
    {
        if (category is not { } c || c.RowId == 0)
            return [];
        var flags = new (uint Job, bool On)[]
        {
            (8, c.CRP), (9, c.BSM), (10, c.ARM), (11, c.GSM), (12, c.LTW), (13, c.WVR), (14, c.ALC), (15, c.CUL),
            (16, c.MIN), (17, c.BTN), (18, c.FSH),
        };
        var jobs = flags.Where(static f => f.On).Select(static f => f.Job).ToList();
        // A category that also allows battle jobs (e.g. "所有职业") is no restriction.
        return c.GLA || c.ADV ? [] : jobs;
    }

    /// <summary>
    /// Script item ids of a quest: RITEM* (items given / handed in), QST_PRODUCT_ITEM (the item to
    /// craft) and QST_GATHERING_ITEM_* (the item to gather, per gatherer job).
    /// </summary>
    public static IReadOnlyList<uint> ScriptItems(Quest quest)
        => quest.QuestParams
            .Select(static p => (Name: p.ScriptInstruction.ExtractText(), p.ScriptArg))
            .Where(static p => p.ScriptArg != 0 && (p.Name.StartsWith("RITEM", StringComparison.Ordinal)
                                                    || p.Name == "QST_PRODUCT_ITEM"
                                                    || p.Name.StartsWith("QST_GATHERING_ITEM_", StringComparison.Ordinal)))
            .Select(static p => p.ScriptArg)
            .Distinct()
            .ToList();

    /// <summary>QST_GATHERING_ITEM_MIN / _HRV / _FSH → job 16 / 17 / 18.</summary>
    public static IReadOnlyDictionary<uint, uint> GatherItemsByJob(Quest quest)
    {
        var result = new Dictionary<uint, uint>();
        foreach (var p in quest.QuestParams)
        {
            var job = p.ScriptInstruction.ExtractText() switch
            {
                "QST_GATHERING_ITEM_MIN" => 16u,
                "QST_GATHERING_ITEM_HRV" => 17u,
                "QST_GATHERING_ITEM_FSH" => 18u,
                _ => 0u,
            };
            if (job != 0 && p.ScriptArg != 0)
                result[job] = p.ScriptArg;
        }

        return result;
    }

    private static bool HasParam(Quest quest, string prefix)
        => quest.QuestParams.Any(p => p.ScriptArg != 0 && p.ScriptInstruction.ExtractText().StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>What a quest needs before it can be accepted (PreviousQuest / PreviousQuestJoin), or null.</summary>
    public QuestRequirement? Requirement(uint questId)
    {
        if (_excel.GetSheet<Quest>().GetRowOrDefault(questId) is not { } quest)
            return null;
        return new QuestRequirement(
            questId,
            quest.Name.ExtractText().Trim(),
            quest.PreviousQuest.Select(static p => p.RowId).Where(static id => id != 0).ToList(),
            quest.PreviousQuestJoin == 2,
            quest.ClassJobLevel.Count > 0 ? quest.ClassJobLevel[0] : 0,
            quest.IsRepeatable)
        {
            Jobs = JobsOf(quest.ClassJobCategory0.ValueNullable),
            BattleOnly = quest.ClassJobCategory0.ValueNullable is { RowId: not 0 } c
                         && !(c.CRP || c.BSM || c.ARM || c.GSM || c.LTW || c.WVR || c.ALC || c.CUL || c.MIN || c.BTN || c.FSH),
        };
    }

    /// <summary>Allied society rank a quest requires (BeastReputationRank; 0 = none).</summary>
    public int RankOf(uint questId)
        => (int)(_excel.GetSheet<Quest>().GetRowOrDefault(questId)?.BeastReputationRank.RowId ?? 0);

    /// <summary>Items a quest rewards (tool boxes of the relic lines).</summary>
    public IReadOnlyList<uint> RewardItems(uint questId)
        => _excel.GetSheet<Quest>().GetRowOrDefault(questId) is { } quest
            ? quest.Reward.Select(static r => r.RowId).Where(static id => id != 0).ToList()
            : [];

    public RepeatableQuest? Quest(uint questId)
        => _excel.GetSheet<Quest>().GetRowOrDefault(questId) is { } quest ? Describe(quest) : null;

    public RepeatableQuest Describe(Quest quest)
    {
        var scriptItems = ScriptItems(quest);
        var jobs = JobsOf(quest.ClassJobCategory0.ValueNullable);
        var crafts = new List<QuestCraft>();
        var crafted = new HashSet<uint>();
        foreach (var item in scriptItems)
        {
            foreach (var recipe in _recipesByResult[item])
            {
                var materials = new Dictionary<uint, int>();
                for (var i = 0; i < recipe.Ingredient.Count; i++)
                {
                    var ingredient = recipe.Ingredient[i].RowId;
                    if (ingredient != 0 && scriptItems.Contains(ingredient) && recipe.AmountIngredient[i] > 0)
                        materials[ingredient] = materials.GetValueOrDefault(ingredient) + recipe.AmountIngredient[i];
                }

                crafts.Add(new QuestCraft(item, ItemName(item), recipe.RowId, recipe.CraftType.RowId + 8, materials, recipe.CanHq));
                crafted.Add(item);
            }
        }

        var materialIds = crafts.SelectMany(static c => c.MaterialsPerCraft.Keys).ToHashSet();
        var byJob = GatherItemsByJob(quest);
        var gather = scriptItems.Where(id => !crafted.Contains(id) && !materialIds.Contains(id)
                                             && (byJob.Values.Contains(id) || _gatherable.Contains(id) || _fish.Contains(id))).ToList();
        var fishOnly = gather.Count > 0 && gather.All(id => _fish.Contains(id) || byJob.GetValueOrDefault(18u) == id);
        var combat = HasParam(quest, "ENEMY");
        var kind = combat ? QuestWorkKind.Unsupported : (crafts.Count > 0, gather.Count > 0) switch
        {
            (true, false) => QuestWorkKind.Craft,
            (false, true) => fishOnly ? QuestWorkKind.Fish : QuestWorkKind.Gather,
            (true, true) => QuestWorkKind.Mixed,
            _ => QuestWorkKind.Unsupported,
        };

        var steps = new Dictionary<int, IReadOnlyList<QuestNpcLocation>>();
        foreach (var todo in quest.TodoParams)
        {
            if (todo.ToDoCompleteSeq == 0)
                continue;
            var targets = new List<QuestNpcLocation>();
            foreach (var location in todo.ToDoLocation)
            {
                if (location.RowId == 0 || location.ValueNullable is not { } level || level.Territory.RowId == 0)
                    continue;
                var objectId = level.Object.RowId;
                var name = objectId is >= 1000000 and < 2000000
                    ? _excel.GetSheet<ENpcResident>().GetRowOrDefault(objectId)?.Singular.ExtractText().Trim() ?? string.Empty
                    : _excel.GetSheet<EObjName>().GetRowOrDefault(objectId)?.Singular.ExtractText().Trim() ?? string.Empty;
                targets.Add(new QuestNpcLocation(objectId, name, level.Territory.RowId, new Vector3(level.X, level.Y, level.Z)));
            }

            if (targets.Count > 0)
                steps[todo.ToDoCompleteSeq] = steps.TryGetValue(todo.ToDoCompleteSeq, out var existing) ? existing.Concat(targets).ToList() : targets;
        }

        var points = byJob.ToDictionary(static p => p.Key,
            p => (IReadOnlyList<uint>)_gatheringItemRows[p.Value].SelectMany(gi => _pointsByGatheringItem.GetValueOrDefault(gi) ?? []).Distinct().ToList());
        var objects = quest.QuestParams.Where(static p => p.ScriptArg != 0 && p.ScriptInstruction.ExtractText().StartsWith("EOBJECT", StringComparison.Ordinal))
            .Select(static p => p.ScriptArg).Distinct().ToList();
        var issuer = Npc(quest.IssuerStart.RowId, quest.IssuerLocation.ValueNullable);
        var target = Npc(quest.TargetEnd.RowId) ?? issuer;
        return new RepeatableQuest(
            quest.RowId,
            quest.Name.ExtractText().Trim(),
            kind,
            issuer,
            target,
            jobs,
            crafts,
            gather,
            scriptItems,
            (int)quest.BeastReputationRank.RowId,
            quest.BeastTribe.RowId)
        {
            GatherItemByJob = byJob,
            HasCombat = combat,
            HasObjects = objects.Count > 0,
            ObjectIds = objects,
            StepTargets = steps,
            GatherPointsByJob = points,
        };
    }

    /// <summary>The crafting / gathering allied societies with their daily quests.</summary>
    public IReadOnlyList<AlliedSociety> AlliedSocieties(CancellationToken cancellationToken = default)
    {
        var tribes = _excel.GetSheet<BeastTribe>();
        var quests = _excel.GetSheet<Quest>()
            .Where(static q => q.BeastTribe.RowId != 0 && AlliedSocietyRules.SupportedTribes.Contains(q.BeastTribe.RowId))
            .ToList();
        var result = new List<AlliedSociety>();
        foreach (var tribeId in AlliedSocietyRules.SupportedTribes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tribes.GetRowOrDefault(tribeId) is not { } tribe)
                continue;
            var own = quests.Where(q => q.BeastTribe.RowId == tribeId).ToList();
            var dailies = own.Where(static q => q.IsRepeatable).Select(Describe).ToList();
            var story = own.Where(static q => !q.IsRepeatable).OrderBy(static q => q.BeastReputationRank.RowId).ThenBy(static q => q.RowId).ToList();
            var types = dailies.Where(static d => d.Kind != QuestWorkKind.Unsupported).Select(static d => d.Kind).ToHashSet();
            var type = types.Contains(QuestWorkKind.Mixed) || (types.Contains(QuestWorkKind.Craft) && (types.Contains(QuestWorkKind.Gather) || types.Contains(QuestWorkKind.Fish)))
                ? AlliedSocietyType.Mixed
                : types.Contains(QuestWorkKind.Craft) ? AlliedSocietyType.Crafting : AlliedSocietyType.Gathering;
            var currency = tribe.CurrencyItem.RowId;
            result.Add(new AlliedSociety(
                tribeId,
                tribe.Name.ExtractText().Trim(),
                type,
                currency,
                currency == 0 ? string.Empty : ItemName(currency),
                tribe.MaxRank,
                story.Count > 0 ? story[0].RowId : 0,
                dailies,
                story.Skip(1).Select(static q => q.RowId).ToList(),
                tribe.DisplayOrder));
        }

        return result;
    }

    /// <summary>Reputation needed to fill a rank (BeastReputationRank.RequiredReputation).</summary>
    public int ReputationCap(uint tribeId, int rank)
        => rank <= 0 ? 0 : _excel.GetSheet<BeastReputationRank>().GetRowOrDefault((uint)rank)?.RequiredReputation ?? 0;
}
