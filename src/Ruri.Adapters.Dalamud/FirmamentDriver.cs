using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// 天穹街 windows. Facts (pot0to SND scripts, no licence — facts only, no code): HWDSupply hand-in is
/// callback (1, row), close (-1); the kupo voucher counter is text node 16 ("10/10" = full);
/// HWDLottery draws with (0, 1) then (2). The row of an item is looked up in the window's AtkValues
/// (item ids appear in list order) instead of assuming row 0. The inspection window
/// (addon HWDGathereInspect, uld HWDGathererInspection) was read from the CN client 2026.11 offline
/// (the addon's setup, refresh and event code and the uld's button texts): button node 8 自动选择 =
/// callback 12, node 10 开始检验 = 11, node 11 可检验道具一览 = 13, job tab n = (14, n); after a
/// refresh value 1 is the tab and value 73 the number of items selected.
/// Framework thread only, fails closed. Pending Manual Validation.
/// </summary>
public sealed class FirmamentDriver
{
    public const string SupplyAddon = "HWDSupply";
    public const string LotteryAddon = "HWDLottery";
    public static readonly string[] InspectionAddons = ["HWDGathereInspect", "HWDGathererInspection"];

    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;

    public FirmamentDriver(IFramework framework, IGameGui gameGui, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>The list row of <paramref name="itemId"/> in the open HWDSupply window, or -1.</summary>
    /// <param name="candidates">Every turn-in item of the job, so non-item values are not mistaken for rows.</param>
    public Task<int> SupplyRowAsync(uint itemId, IReadOnlyCollection<uint> candidates, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = Ready(SupplyAddon);
                if (addon == null)
                    return -1;
                var order = new List<uint>();
                for (var i = 0; i < addon->AtkValuesCount; i++)
                {
                    var v = addon->AtkValues[i];
                    if (v.Type is not (AtkValueType.UInt or AtkValueType.Int))
                        continue;
                    // Collectables are listed as item id + 500000 (2026-11-23: 531945 for 睡床 31945).
                    var id = v.UInt > 500_000 && v.UInt < 1_000_000 ? v.UInt - 500_000 : v.UInt;
                    if (candidates.Contains(id) && !order.Contains(id))
                        order.Add(id);
                }

                return order.IndexOf(itemId);
            }
        }, cancellationToken);

    public Task<bool> SupplyHandInAsync(int row, CancellationToken cancellationToken)
        => CallbackAsync(SupplyAddon, false, 1, row);

    public Task<bool> CloseSupplyAsync(CancellationToken cancellationToken)
        => CallbackAsync(SupplyAddon, true, -1);

    /// <summary>Kupo vouchers (current, max) from text node 16 ("3/10"); null when unreadable.</summary>
    public Task<(int Current, int Max)?> ReadVouchersAsync(CancellationToken cancellationToken)
        => _framework.Run<(int, int)?>(() =>
        {
            unsafe
            {
                var addon = Ready(SupplyAddon);
                if (addon == null)
                    return null;
                var node = addon->GetTextNodeById(16);
                if (node == null)
                    return null;
                var text = node->NodeText.ToString();
                var parts = text.Split('/');
                return parts.Length == 2 && int.TryParse(parts[0].Trim(), out var a) && int.TryParse(parts[1].Trim(), out var b) ? (a, b) : null;
            }
        }, cancellationToken);

    /// <summary>One draw in the open lottery window: pick (0, 1), then confirm (2).</summary>
    public async Task<bool> DrawLotteryAsync(CancellationToken cancellationToken)
    {
        if (!await CallbackAsync(LotteryAddon, false, 0, 1).ConfigureAwait(false))
            return false;
        await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
        return await CallbackAsync(LotteryAddon, true, 2).ConfigureAwait(false);
    }

    private const uint InspectionAutoNode = 8;
    private const uint InspectionStartNode = 10;
    private const int InspectionTabValue = 1;
    private const int InspectionSelectedValue = 73;

    /// <summary>The open inspection window, or null when it is not open or not filled yet.</summary>
    public Task<Ruri.Core.Firmament.FirmamentInspectionWindow?> ReadInspectionAsync(CancellationToken cancellationToken)
        => _framework.Run<Ruri.Core.Firmament.FirmamentInspectionWindow?>(() =>
        {
            unsafe
            {
                var addon = Inspection();
                if (addon == null || addon->AtkValuesCount <= InspectionSelectedValue)
                    return null;
                var auto = addon->GetComponentButtonById(InspectionAutoNode);
                var start = addon->GetComponentButtonById(InspectionStartNode);
                if (auto == null || start == null || Number(addon, InspectionTabValue) is not { } tab || Number(addon, InspectionSelectedValue) is not { } selected)
                    return null;
                return new Ruri.Core.Firmament.FirmamentInspectionWindow(tab, selected, auto->IsEnabled, start->IsEnabled);
            }
        }, cancellationToken);

    /// <summary>自动选择: fills up to five slots of the open tab.</summary>
    public Task<bool> InspectionAutoSelectAsync(CancellationToken cancellationToken) => InspectionCallbackAsync(cancellationToken, 12);

    /// <summary>开始检验.</summary>
    public Task<bool> InspectionStartAsync(CancellationToken cancellationToken) => InspectionCallbackAsync(cancellationToken, 11);

    public Task<bool> InspectionTabAsync(int tab, CancellationToken cancellationToken) => InspectionCallbackAsync(cancellationToken, 14, tab);

    private async Task<bool> InspectionCallbackAsync(CancellationToken cancellationToken, params int[] values)
        => await InspectionAddonAsync(cancellationToken).ConfigureAwait(false) is { } name
           && await CallbackAsync(name, false, values).ConfigureAwait(false);

    private unsafe AtkUnitBase* Inspection()
    {
        foreach (var name in InspectionAddons)
        {
            var addon = Ready(name);
            if (addon != null)
                return addon;
        }

        return null;
    }

    private static unsafe int? Number(AtkUnitBase* addon, int index)
        => addon->AtkValues[index].Type switch
        {
            AtkValueType.Int => addon->AtkValues[index].Int,
            AtkValueType.UInt => (int)addon->AtkValues[index].UInt,
            AtkValueType.Bool => addon->AtkValues[index].Byte,
            _ => null,
        };

    /// <summary>The open inspection window name, or null.</summary>
    public Task<string?> InspectionAddonAsync(CancellationToken cancellationToken)
        => _framework.Run<string?>(() =>
        {
            unsafe
            {
                foreach (var name in InspectionAddons)
                {
                    if (Ready(name) != null)
                        return name;
                }

                return null;
            }
        }, cancellationToken);

    /// <summary>Debug: AtkValues of a window (index:type:value), for finding callbacks in game.</summary>
    public Task<string> DumpAsync(string addonName, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(addonName, 1).Address;
                if (addon == null)
                    return $"{addonName} 未打开";
                var sb = new StringBuilder();
                for (var i = 0; i < addon->AtkValuesCount && i < 200; i++)
                {
                    var v = addon->AtkValues[i];
                    var text = v.Type switch
                    {
                        AtkValueType.Int => v.Int.ToString(),
                        AtkValueType.UInt => v.UInt.ToString(),
                        AtkValueType.Bool => v.Byte.ToString(),
                        AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString => v.String.ToString() ?? string.Empty,
                        _ => v.Type.ToString(),
                    };
                    sb.Append(i).Append(':').Append(text).Append(' ');
                }

                return sb.ToString();
            }
        }, cancellationToken);

    public Task<bool> CallbackAsync(string addonName, bool close, params int[] values)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = Ready(addonName);
                if (addon == null)
                    return false;
                var atk = stackalloc AtkValue[Math.Max(1, values.Length)];
                for (var i = 0; i < values.Length; i++)
                    atk[i] = new AtkValue { Type = AtkValueType.Int, Int = values[i] };
                addon->FireCallback((uint)values.Length, atk, close);
                return true;
            }
        });

    private unsafe AtkUnitBase* Ready(string name)
    {
        var addon = (AtkUnitBase*)_gameGui.GetAddonByName(name, 1).Address;
        return addon != null && addon->IsVisible && addon->IsReady ? addon : null;
    }
}
