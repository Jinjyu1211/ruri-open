using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Game;

/// <summary>Reads the client's WKS sheets into <see cref="RawMission"/> rows and builds the catalog.</summary>
public static class LuminaMissionSource
{
    public static MissionCatalog Load(IDataManager data, Action<string>? warn = null)
    {
        var units = data.GetExcelSheet<WKSMissionUnit>();
        var rewards = data.GetExcelSheet<WKSMissionReward>();
        var raws = new List<RawMission>(units.Count);
        foreach (var u in units)
        {
            if (u.RowId == 0 || u.ClassJobCategory[0].RowId == 0)
                continue;
            try
            {
                raws.Add(ToRaw(u, rewards.GetRowOrDefault(u.RowId)));
            }
            catch (Exception ex)
            {
                warn?.Invoke($"任务 {u.RowId} 读取失败：{ex.Message}");
            }
        }

        var catalog = MissionCatalogBuilder.Build(raws, PlaceNameMap(data));
        var baits = new List<uint>();
        var fish = new List<uint>();
        foreach (var info in data.GetExcelSheet<WKSItemInfo>())
        {
            var item = info.Item.RowId;
            if (item == 0)
                continue;
            switch (info.WKSItemSubCategory.RowId)
            {
                case 5: baits.Add(item); break;
                case 2: fish.Add(item); break;
            }
        }

        foreach (var w in catalog.Warnings)
            warn?.Invoke(w);
        return new MissionCatalog(catalog.All, catalog.Warnings) { BaitItemIds = baits, FishItemIds = fish };
    }

    private static RawMission ToRaw(WKSMissionUnit u, WKSMissionReward? reward)
    {
        var special = u.WKSMissionLotterySpecialCond.ValueNullable;
        var weather = special?.WeatherRequired.ValueNullable;
        var todo0 = u.MissionToDo[0].ValueNullable;
        var todo1 = u.MissionToDo[1].RowId != 0 ? u.MissionToDo[1].ValueNullable : null;
        var recipes = new List<RawRecipe>();
        if (u.WKSMissionRecipe.ValueNullable is { } mr)
        {
            foreach (var rr in mr.Recipe)
            {
                if (rr.RowId == 0 || rr.ValueNullable is not { } r)
                {
                    recipes.Add(new RawRecipe(0, 0, [], false, 0, 0, 0, 0, 0));
                    continue;
                }

                var level = r.RecipeLevelTable.ValueNullable;
                var ingredients = new List<ItemAmount>();
                for (var i = 0; i < r.Ingredient.Count; i++)
                    if (r.Ingredient[i].RowId != 0)
                        ingredients.Add(new ItemAmount(r.Ingredient[i].RowId, r.AmountIngredient[i]));
                recipes.Add(new RawRecipe(
                    r.RowId,
                    r.ItemResult.RowId,
                    ingredients,
                    r.IsExpert,
                    r.CollectableMetadataKey,
                    level is { } l ? l.Difficulty * r.DifficultyFactor / 100 : 0,
                    level is { } l2 ? l2.Durability * r.DurabilityFactor / 100 : 0,
                    level is { } l3 ? (int)(l3.Quality * r.QualityFactor / 100) : 0,
                    level?.ClassJobLevel ?? 0)
                {
                    QualityTierPercents = QualityTiers(r),
                });
            }
        }

        var supplies = new List<ItemAmount>();
        if (u.WKSMissionSupplyItem.ValueNullable is { } sup)
            for (var i = 0; i < sup.Item.Count; i++)
                if (sup.Item[i].ValueNullable is { } info && info.Item.RowId != 0)
                    supplies.Add(new ItemAmount(info.Item.RowId, sup.ItemCount[i]));

        var research = new List<ResearchReward>();
        var exp = new List<int>();
        if (reward is { } rw)
        {
            for (var i = 0; i < rw.TypeIndex.Count && i < rw.ResearchReward.Count; i++)
                research.Add(new ResearchReward(rw.TypeIndex[i], rw.ResearchReward[i]));
            foreach (var e in rw.ExpModifier)
                exp.Add(e);
        }

        return new RawMission
        {
            RowId = u.RowId,
            Name = u.Name.ExtractText(),
            ClassJobCategory0 = u.ClassJobCategory[0].RowId,
            ClassJobCategory1 = u.ClassJobCategory[1].RowId,
            LevelGroup = u.LevelGroup,
            IsSpecialQuest = u.IsSpecialQuest,
            MissionTime = u.MissionTime,
            SilverStarRequirement = u.SilverStarRequirement,
            GoldStarRequirement = u.GoldStarRequirement,
            LockedBehind = u.LockedBehind.RowId,
            SpecialConditionRow = u.WKSMissionLotterySpecialCond.RowId,
            WeatherId = weather?.RowId ?? 0,
            WeatherIconId = weather is { } w ? (uint)w.Icon : 0,
            StartHour = special?.StartTimeHour ?? 0,
            EndHour = special?.EndTimeHour ?? 0,
            PlaceNameId = u.PlaceName.RowId,
            ToDo = todo0 is { } t ? ToDo(t) : null,
            CriticalMarker = todo1 is { } t1 && t1.MapMarker.ValueNullable is { } m1 ? Marker(m1) : null,
            CriticalToDoRow = u.MissionToDo[1].RowId,
            Recipes = recipes,
            Supplies = supplies,
            CosmoCredits = reward?.CosmoCredits ?? 0,
            PlanetCredits = reward?.PlanetCredits ?? 0,
            Dronebits = reward?.BaseDronebits ?? 0,
            ExpModifiers = exp,
            Research = research,
            RewardItemId = reward?.Item.RowId ?? 0,
            RewardItemCount = reward?.ItemCount ?? 0,
            SortKey = u.SortKey,
        };
    }

    /// <summary>
    /// Recipe.CollectableMetadata key 7 points to WKSMissionToDoEvalutionRefin: the low, mid and high
    /// collectable tiers of a cosmic collectable in percent of its maximum quality.
    /// </summary>
    private const byte CosmicCollectableKey = 7;

    private static int[] QualityTiers(Recipe r)
        => r.CollectableMetadataKey == CosmicCollectableKey
           && r.CollectableMetadata.GetValueOrDefault<WKSMissionToDoEvalutionRefin>() is { } tiers
            ? [tiers.Unknown0, tiers.Unknown1, tiers.Unknown2]
            : [];

    private static RawToDo ToDo(WKSMissionToDo t)
    {
        var required = new List<ItemAmount>();
        for (var i = 0; i < t.RequiredItem.Count; i++)
        {
            var item = t.RequiredItem[i].ValueNullable?.Item.RowId ?? 0;
            required.Add(new ItemAmount(item, i < t.RequiredItemQuantity.Count ? t.RequiredItemQuantity[i] : 0));
        }

        return new RawToDo(
            t.RowId,
            t.Unknown2,
            t.MapMarker.ValueNullable is { } m ? Marker(m) : null,
            t.WKSMissionText.RowId,
            t.TemporaryAction.RowId,
            t.Unknown14,
            required,
            t.Unknown9,
            t.Unknown17);
    }

    private static RawMarker Marker(WKSMissionMapMarker m) => new(m.RowId, m.Icon, m.X, m.Y, m.Radius);

    /// <summary>PlaceName → territory for the known planets; names that map to two planets are dropped.</summary>
    private static Dictionary<uint, ushort> PlaceNameMap(IDataManager data)
    {
        var territories = data.GetExcelSheet<TerritoryType>();
        var ids = MoonRegistry.All.Select(m => (uint)m.TerritoryId).ToHashSet();
        foreach (var info in data.GetExcelSheet<WKSTerritoryInfo>())
            if (info.TerritoryType.RowId != 0)
                ids.Add(info.TerritoryType.RowId);

        var map = new Dictionary<uint, ushort>();
        var ambiguous = new HashSet<uint>();
        foreach (var id in ids)
        {
            if (territories.GetRowOrDefault(id) is not { } t)
                continue;
            foreach (var place in new[] { t.PlaceName.RowId, t.Map.ValueNullable?.PlaceName.RowId ?? 0 })
            {
                if (place == 0)
                    continue;
                if (map.TryGetValue(place, out var existing) && existing != id)
                    ambiguous.Add(place);
                else
                    map[place] = (ushort)id;
            }
        }

        foreach (var a in ambiguous)
            map.Remove(a);
        return map;
    }
}
