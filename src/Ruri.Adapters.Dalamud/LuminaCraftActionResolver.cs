using System;
using System.Collections.Generic;
using System.Threading;
using Dalamud.Plugin.Services;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using LuminaAction = Lumina.Excel.Sheets.Action;
using LuminaCraftAction = Lumina.Excel.Sheets.CraftAction;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Builds a current-client action map from Lumina. This adapter only resolves IDs; it never
/// invokes native action services or sends an action.
/// </summary>
public sealed class LuminaCraftActionResolver : ICraftActionResolver
{
    private readonly IDataManager _dataManager;
    private readonly object _sync = new();
    private CraftActionMap? _map;
    private string? _unavailableReason = "制作技能对照表还没初始化";

    public LuminaCraftActionResolver(IDataManager dataManager)
    {
        _dataManager = dataManager;
    }

    public bool IsAvailable
    {
        get
        {
            lock (_sync)
                return _map != null;
        }
    }

    public string? UnavailableReason
    {
        get
        {
            lock (_sync)
                return _unavailableReason;
        }
    }

    public int SupportedLogicalActionCount
    {
        get
        {
            lock (_sync)
                return _map?.SupportedLogicalActionCount ?? 0;
        }
    }

    public string? MappingFingerprint
    {
        get
        {
            lock (_sync)
                return _map?.Fingerprint;
        }
    }

    public void InitializeFromLumina(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsAvailable)
            return;

        try
        {
            var rows = new List<GameCraftActionRow>();
            var craftActions = _dataManager.GetExcelSheet<LuminaCraftAction>()
                ?? throw new InvalidOperationException("读不到游戏制作技能数据表（CraftAction）");
            foreach (var row in craftActions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var classJobId = CraftActionJobResolver.Resolve(row.RowId, row.ClassJob.RowId,
                    [row.CRP.RowId, row.BSM.RowId, row.ARM.RowId, row.GSM.RowId,
                     row.LTW.RowId, row.WVR.RowId, row.ALC.RowId, row.CUL.RowId]);
                if (classJobId is < CraftActionMap.FirstCraftingJobId or > CraftActionMap.LastCraftingJobId)
                    continue;

                rows.Add(new GameCraftActionRow(
                    row.RowId,
                    row.Name.ToString().Trim(),
                    classJobId,
                    GameCraftActionKind.CraftAction,
                    row.ClassJobLevel,
                    GameCraftActionResourceType.CraftingPoints,
                    row.Cost));
            }

            var actions = _dataManager.GetExcelSheet<LuminaAction>()
                ?? throw new InvalidOperationException("读不到游戏技能数据表（Action）");
            foreach (var row in actions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var classJobId = row.ClassJob.RowId;
                if (classJobId is < CraftActionMap.FirstCraftingJobId or > CraftActionMap.LastCraftingJobId)
                    continue;

                rows.Add(new GameCraftActionRow(
                    row.RowId,
                    row.Name.ToString().Trim(),
                    classJobId,
                    GameCraftActionKind.Action,
                    row.ClassJobLevel,
                    (GameCraftActionResourceType)row.PrimaryCostType,
                    row.PrimaryCostValue));
            }

            var map = CraftActionMap.Build(rows);
            lock (_sync)
            {
                _map = map;
                _unavailableReason = null;
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
                _unavailableReason = ex.Message;
            throw;
        }
    }

    public bool TryResolve(
        CraftAction action,
        uint classJobId,
        out ResolvedCraftAction resolved)
    {
        lock (_sync)
        {
            if (_map != null)
                return _map.TryResolve(action, classJobId, out resolved);
            resolved = default;
            return false;
        }
    }

    public bool TryResolveWithFingerprint(
        CraftAction action,
        uint classJobId,
        out ResolvedCraftActionSnapshot snapshot)
    {
        lock (_sync)
        {
            if (_map != null && _map.TryResolve(action, classJobId, out var resolved))
            {
                snapshot = new ResolvedCraftActionSnapshot(_map.Fingerprint, resolved);
                return true;
            }

            snapshot = default;
            return false;
        }
    }

    public bool TryResolveLogical(uint actionId, out CraftAction action)
    {
        lock (_sync)
        {
            if (_map != null)
                return _map.TryResolveLogical(actionId, out action);
            action = CraftAction.None;
            return false;
        }
    }
}
