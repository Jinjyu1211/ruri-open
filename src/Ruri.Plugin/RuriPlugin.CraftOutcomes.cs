using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Ruri.Core.Models;

namespace Ruri;

public sealed partial class RuriPlugin
{
    private const int CraftOutcomeLimit = 200;
    private CraftOutcomeStore? _craftOutcomeStore;
    private readonly object _craftOutcomeGate = new();

    private CraftOutcomeStore CraftOutcomes
        => _craftOutcomeStore ??= new CraftOutcomeStore(
            Path.Combine(_pluginInterface.GetPluginConfigDirectory(), "craft-outcomes.json"),
            CraftOutcomeLimit);

    /// <summary>Called from live executions (background threads) and from setup checks.</summary>
    internal void RecordCraftOutcome(CraftOutcomeRecord record)
    {
        if (_disposing)
            return;
        try
        {
            // Kept lock-free on game data: the item name is resolved on the UI thread instead.
            lock (_craftOutcomeGate)
                CraftOutcomes.Append(record);
        }
        catch (Exception ex)
        {
            _log.Warning($"[CraftOutcomes] 制作记录写入失败：{ex.Message}");
        }
    }

    /// <summary>Records a craft that was rejected before the synthesis started (e.g. missing stats).</summary>
    internal void RecordCraftFailure(uint recipeId, uint itemId, string reason, string source = "订单自动制作")
        => RecordCraftOutcome(new CraftOutcomeRecord
        {
            Success = false,
            Source = source,
            RecipeId = recipeId,
            ItemId = itemId,
            FailureReason = reason,
        });

    internal IReadOnlyList<CraftOutcomeRecord> LoadCraftOutcomes()
    {
        lock (_craftOutcomeGate)
            return CraftOutcomes.Load();
    }

    internal void SaveCraftOutcomes(IReadOnlyList<CraftOutcomeRecord> records)
    {
        lock (_craftOutcomeGate)
            CraftOutcomes.Save(records);
    }
}
