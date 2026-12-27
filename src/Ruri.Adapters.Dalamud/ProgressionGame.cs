using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Catalog;
using Ruri.Core.Progression;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Game reads and UI actions for the progression features (currencies, class quests, gathering
/// log, bag discard, NPC gear equip, collectable turn-in). Every game access runs on the
/// framework thread through <see cref="IFramework.Run"/>; callers are background tasks.
/// </summary>
public sealed class ProgressionGame
{
    public const string CollectablesShopAddon = "CollectablesShop";

    // CollectablesShop callbacks (first value): 14 = select job tab, 12 = select list row,
    // 15 = hand in the selected item. Protocol observed by the GatherBuddyReborn collectable
    // module (Apache-2.0); facts only, the code is ruri's own.
    private const int CallbackSelectTab = 14;
    private const int CallbackSelectItem = 12;
    private const int CallbackSubmit = 15;
    private const uint TreeListNodeId = 28;
    private const int TreeListNodeType = 1028;

    private static readonly InventoryType[] Bags =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IObjectTable _objectTable;
    private readonly ICondition _condition;
    private readonly IPluginLog _log;

    public ProgressionGame(IFramework framework, IGameGui gameGui, IObjectTable objectTable, ICondition condition, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _objectTable = objectTable ?? throw new ArgumentNullException(nameof(objectTable));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        Trade = new NpcTradeDriver(framework, gameGui, log);
        BagCare = new BagCareDriver(framework, gameGui, condition);
        Fete = new FeteDriver(framework, gameGui, objectTable, condition);
        Journal = new QuestJournalDriver(framework, gameGui, log);
        Field = new QuestFieldDriver(framework, gameGui, objectTable, condition, log);
        Firmament = new FirmamentDriver(framework, gameGui, log);
        Crystarium = new CrystariumDriver(framework, gameGui, log);
        Dailies = new DailiesDriver(framework, gameGui, objectTable, condition, log);
    }

    /// <summary>Grand company supply and guildleve windows.</summary>
    public DailiesDriver Dailies { get; }

    /// <summary>Hand-in windows (上交, custom deliveries).</summary>
    public NpcTradeDriver Trade { get; }

    /// <summary>The exchange windows of NPC shops.</summary>
    public SpecialShopDriver Shop(IDataManager data) => new(_framework, _gameGui, _condition, data);

    /// <summary>精选 / 分解 on single slots.</summary>
    public BagCareDriver BagCare { get; }

    /// <summary>天穹同庆 mini games.</summary>
    public FeteDriver Fete { get; }

    /// <summary>Runs a read on the framework thread (for services whose reads must stay there).</summary>
    public Task<T> RunOnFramework<T>(Func<T> read, CancellationToken cancellationToken) => _framework.Run(read, cancellationToken);

    /// <summary>Quest accept / hand-in windows and quest state reads (repeatable quests).</summary>
    public QuestJournalDriver Journal { get; }

    /// <summary>Quest map markers, event objects and quest gathering points.</summary>
    public QuestFieldDriver Field { get; }

    /// <summary>天穹街 windows (HWDSupply, HWDLottery, inspection).</summary>
    public FirmamentDriver Firmament { get; }

    /// <summary>中庸工艺馆 delivery window.</summary>
    public CrystariumDriver Crystarium { get; }

    // ---------------- reads ----------------

    public Task<IReadOnlyList<CurrencyBalance>> ReadCurrenciesAsync(
        IReadOnlyList<(uint ItemId, string Name, CurrencyKind Kind, int Cap, bool WeeklyLimited)> currencies,
        CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<CurrencyBalance>>(() =>
        {
            unsafe
            {
                var inventory = InventoryManager.Instance();
                if (inventory == null)
                    return [];
                var weekly = inventory->GetWeeklyAcquiredTomestoneCount();
                var weeklyCap = InventoryManager.GetLimitedTomestoneWeeklyLimit();
                return currencies.Select(currency => new CurrencyBalance(
                    currency.ItemId,
                    currency.Name,
                    currency.Kind,
                    CurrencyCount(inventory, currency.ItemId, currency.Kind),
                    currency.Cap,
                    currency.WeeklyLimited ? weekly : null,
                    currency.WeeklyLimited ? weeklyCap : null)).ToArray();
            }
        }, cancellationToken);

    /// <summary>Scrips and tomestones live in the currency container, not the bags.</summary>
    private static unsafe int CurrencyCount(InventoryManager* inventory, uint itemId, CurrencyKind kind)
    {
        var count = inventory->GetItemCountInContainer(itemId, InventoryType.Currency, false, 0);
        if (kind == CurrencyKind.Tomestone)
            count = Math.Max(count, (int)inventory->GetTomestoneCount(itemId));
        return Math.Max(count, inventory->GetInventoryItemCount(itemId));
    }

    public Task<int> ReadItemCountAsync(uint itemId, bool hq, CancellationToken cancellationToken, short minCollectability = 0)
        => _framework.Run(() =>
        {
            unsafe
            {
                var inventory = InventoryManager.Instance();
                return inventory == null ? 0 : inventory->GetInventoryItemCount(itemId, hq, false, false, minCollectability);
            }
        }, cancellationToken);

    public Task<Dictionary<uint, int>> ReadJobLevelsAsync(IEnumerable<uint> jobs, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var player = PlayerState.Instance();
                var result = new Dictionary<uint, int>();
                if (player == null)
                    return result;
                foreach (var job in jobs)
                    result[job] = player->GetClassJobLevel((int)job, false);
                return result;
            }
        }, cancellationToken);

    /// <summary>Distance to a point in a territory, or null when the player is in another zone.</summary>
    public Task<float?> DistanceToAsync(uint territoryId, Vector3 position, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            var player = _objectTable.LocalPlayer;
            unsafe
            {
                var territory = FFXIVClientStructs.FFXIV.Client.Game.GameMain.Instance()->CurrentTerritoryTypeId;
                return player is null || territory != territoryId ? (float?)null : Vector3.Distance(player.Position, position);
            }
        }, cancellationToken);

    public Task<uint> ReadCurrentJobAsync(CancellationToken cancellationToken)
        => _framework.Run(() => _objectTable.LocalPlayer?.ClassJob.RowId ?? 0u, cancellationToken);

    public Task<HashSet<uint>> ReadCompletedQuestsAsync(IEnumerable<uint> questIds, CancellationToken cancellationToken)
        => _framework.Run(() => questIds.Where(static id => QuestManager.IsQuestComplete(id)).ToHashSet(), cancellationToken);

    public Task<HashSet<uint>> ReadGatheredLogItemsAsync(IEnumerable<uint> gatheringItemIds, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var quests = QuestManager.Instance();
                var result = new HashSet<uint>();
                if (quests == null)
                    return result;
                foreach (var id in gatheringItemIds)
                {
                    if (id <= ushort.MaxValue && QuestManager.IsGatheringItemGathered((ushort)id))
                        result.Add(id);
                }

                return result;
            }
        }, cancellationToken);

    public Task<HashSet<uint>> ReadCompletedRecipesAsync(IEnumerable<uint> recipeIds, CancellationToken cancellationToken)
        => _framework.Run(() => recipeIds.Where(static id => QuestManager.IsRecipeComplete(id)).ToHashSet(), cancellationToken);

    public Task<HashSet<uint>> ReadUnlockedSecretBooksAsync(IEnumerable<uint> bookIds, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var player = PlayerState.Instance();
                return player == null ? [] : bookIds.Where(id => player->IsSecretRecipeBookUnlocked(id)).ToHashSet();
            }
        }, cancellationToken);

    /// <summary>Armoury chest containers (soul crystals excluded): where crafted gear lands.</summary>
    private static readonly InventoryType[] Armoury =
    [
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead,
        InventoryType.ArmoryBody, InventoryType.ArmoryHands, InventoryType.ArmoryWaist,
        InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck, InventoryType.ArmoryWrist, InventoryType.ArmoryRings,
    ];

    public Task<IReadOnlyList<BagStack>> ReadBagAsync(CancellationToken cancellationToken)
        => ReadContainersAsync(Bags, cancellationToken);

    /// <summary>
    /// Main bag, armoury chest (crafted gear goes there) and equipped gear (so a job switch
    /// moving gear between them does not look like new items). Equipped stacks are never
    /// discardable: see <see cref="IsDiscardable"/>. Throws when one of them is not loaded, so a
    /// half-read bag never looks like "not owned".
    /// </summary>
    public Task<IReadOnlyList<BagStack>> ReadBagAndArmouryAsync(CancellationToken cancellationToken)
        => ReadContainersAsync([.. Bags, .. Armoury, InventoryType.EquippedItems], cancellationToken, MustBeLoaded);

    /// <summary>The containers discard decisions rest on (belts, soul crystals and saddlebags may be unloaded).</summary>
    private static readonly IReadOnlySet<InventoryType> MustBeLoaded =
        new HashSet<InventoryType>([.. Bags, .. Armoury.Where(static type => type != InventoryType.ArmoryWaist), InventoryType.EquippedItems]);

    /// <summary>Everything owned that can be read right now: bags, armoury (soul crystals too), worn gear and opened saddlebags.</summary>
    public Task<IReadOnlyList<BagStack>> ReadOwnedAsync(CancellationToken cancellationToken)
        => ReadContainersAsync(
        [
            .. Bags, .. Armoury, InventoryType.ArmorySoulCrystal, InventoryType.EquippedItems,
            InventoryType.SaddleBag1, InventoryType.SaddleBag2, InventoryType.PremiumSaddleBag1, InventoryType.PremiumSaddleBag2,
        ], cancellationToken, MustBeLoaded);

    public static bool IsDiscardable(BagStack stack) => stack.Container != (int)InventoryType.EquippedItems;

    /// <summary>Item ids used by any saved gear set (HQ folded into the base id). Throws when they cannot be read.</summary>
    public Task<IReadOnlySet<uint>> ReadGearsetItemIdsAsync(CancellationToken cancellationToken)
        => _framework.Run<IReadOnlySet<uint>>(() =>
        {
            unsafe
            {
                var result = new HashSet<uint>();
                var module = RaptureGearsetModule.Instance();
                if (module == null)
                    throw new InvalidOperationException("套装还没读到，先不处理物品。");
                for (var id = 0; id < 100; id++)
                {
                    if (!module->IsValidGearset(id))
                        continue;
                    var entry = module->GetGearset(id);
                    if (entry == null)
                        continue;
                    foreach (var item in entry->Items)
                    {
                        if (item.ItemId != 0)
                            result.Add(item.ItemId % 1_000_000);
                    }
                }

                return result;
            }
        }, cancellationToken);

    /// <summary>Unloaded containers are skipped, except those in <paramref name="required"/>: then the read fails.</summary>
    private Task<IReadOnlyList<BagStack>> ReadContainersAsync(InventoryType[] containers, CancellationToken cancellationToken,
        IReadOnlySet<InventoryType>? required = null)
        => _framework.Run<IReadOnlyList<BagStack>>(() =>
        {
            unsafe
            {
                var inventory = InventoryManager.Instance();
                var result = new List<BagStack>();
                if (inventory == null)
                    return required is null ? result : throw new InvalidOperationException("背包还没读到，先不处理物品。");
                foreach (var bag in containers)
                {
                    var container = inventory->GetInventoryContainer(bag);
                    if (container == null || !container->IsLoaded)
                    {
                        if (required?.Contains(bag) == true)
                            throw new InvalidOperationException($"物品栏 {bag} 还没读到，先不处理物品。");
                        continue;
                    }

                    for (var slot = 0; slot < container->Size; slot++)
                    {
                        var item = container->GetInventorySlot(slot);
                        if (item == null || item->ItemId == 0 || item->Quantity == 0)
                            continue;
                        result.Add(new BagStack(item->ItemId, (int)bag, slot, (int)item->Quantity,
                            item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality),
                            item->Flags.HasFlag(InventoryItem.ItemFlags.Collectable)));
                    }
                }

                return result;
            }
        }, cancellationToken);

    public Task<int> ReadFreeBagSlotsAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var inventory = InventoryManager.Instance();
                return inventory == null ? 0 : (int)inventory->GetEmptySlotsInBag();
            }
        }, cancellationToken);

    // ---------------- discard ----------------

    /// <summary>
    /// Discards the given stacks one by one, re-checking that each slot still holds the same item,
    /// count, quality and collectable flag right before sending, and that it emptied afterwards.
    /// Returns how many went.
    /// </summary>
    public async Task<int> DiscardAsync(IReadOnlyList<BagStack> stacks, CancellationToken cancellationToken)
    {
        var discarded = 0;
        foreach (var stack in stacks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))
                break;
            var sent = await _framework.Run(() =>
            {
                unsafe
                {
                    var inventory = InventoryManager.Instance();
                    var container = inventory == null ? null : inventory->GetInventoryContainer((InventoryType)stack.Container);
                    var item = container == null ? null : container->GetInventorySlot(stack.Slot);
                    if (item == null || !container->IsLoaded || !IsDiscardable(stack)
                        || item->ItemId != stack.ItemId || item->Quantity != stack.Quantity
                        || item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) != stack.Hq
                        || item->Flags.HasFlag(InventoryItem.ItemFlags.Collectable) != stack.Collectable)
                        return false;
                    // The return code is not documented; the slot check below decides.
                    inventory->DiscardItem((InventoryType)stack.Container, (ushort)stack.Slot);
                    return true;
                }
            }, cancellationToken).ConfigureAwait(false);
            if (!sent)
                continue;
            var gone = await PollAsync(() =>
            {
                unsafe
                {
                    var inventory = InventoryManager.Instance();
                    var container = inventory == null ? null : inventory->GetInventoryContainer((InventoryType)stack.Container);
                    var item = container == null ? null : container->GetInventorySlot(stack.Slot);
                    return item == null || item->ItemId != stack.ItemId;
                }
            }, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            if (!gone)
            {
                _log.Warning($"[Progression] Discard of item {stack.ItemId} in {stack.Container}/{stack.Slot} was not confirmed; stopping discards.");
                break;
            }

            discarded++;
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        return discarded;
    }

    /// <summary>
    /// Moves up to <paramref name="count"/> copies of an equipment item from the armoury chest
    /// into free main-bag slots. Gear used as a crafting material has to be in the main bag; the
    /// game files crafted gear into the armoury. Returns how many moved (verified).
    /// </summary>
    public async Task<int> MoveGearToBagAsync(uint itemId, int count, CancellationToken cancellationToken)
    {
        var moved = 0;
        for (var n = 0; n < count; n++)
        {
            var sent = await _framework.Run(() =>
            {
                unsafe
                {
                    var inventory = InventoryManager.Instance();
                    if (inventory == null)
                        return false;
                    (InventoryType Type, int Slot)? source = null;
                    foreach (var armoury in ArmouryContainers)
                    {
                        var container = inventory->GetInventoryContainer(armoury);
                        if (container == null || !container->IsLoaded)
                            continue;
                        for (var i = 0; i < container->Size && source is null; i++)
                        {
                            var item = container->GetInventorySlot(i);
                            if (item != null && item->ItemId == itemId)
                                source = (armoury, i);
                        }

                        if (source is not null)
                            break;
                    }

                    if (source is not { } from)
                        return false;
                    foreach (var bag in Bags)
                    {
                        var container = inventory->GetInventoryContainer(bag);
                        if (container == null || !container->IsLoaded)
                            continue;
                        for (var i = 0; i < container->Size; i++)
                        {
                            var item = container->GetInventorySlot(i);
                            if (item != null && item->ItemId == 0)
                            {
                                inventory->MoveItemSlot(from.Type, (ushort)from.Slot, bag, (ushort)i, true);
                                return true;
                            }
                        }
                    }

                    return false;
                }
            }, cancellationToken).ConfigureAwait(false);
            if (!sent)
                break;
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            moved++;
        }

        return moved;
    }

    /// <summary>Presses the recipe notebook's "普通" (fill NQ) or "优质" (fill HQ) button the way a click does.</summary>
    public Task<bool> PressRecipeFillAsync(bool hq, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
                if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady)
                    return false;
                var button = hq ? addon->HqFillButton : addon->NqFillButton;
                if (button == null || !button->IsEnabled)
                    return false;
                var owner = button->AtkComponentBase.OwnerNode;
                var evt = owner == null ? null : owner->AtkResNode.AtkEventManager.Event;
                if (evt == null)
                    return false;
                var data = default(AtkEventData);
                addon->AtkUnitBase.ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, &data);
                return true;
            }
        }, cancellationToken);

    /// <summary>Debug: component nodes of an addon (id, type, position, visible) for UI mapping.</summary>
    public Task<string> DumpComponentNodesAsync(string addonName, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
                if (addon == null)
                    return "not open";
                var parts = new List<string>();
                for (var i = 0; i < addon->UldManager.NodeListCount; i++)
                {
                    var node = addon->UldManager.NodeList[i];
                    if (node == null || (int)node->Type < 1000 || !node->IsVisible())
                        continue;
                    var comp = node->GetAsAtkComponentNode();
                    var kind = comp != null && comp->Component != null ? comp->Component->UldManager.ComponentData == null ? "?" : ((int)node->Type).ToString() : "-";
                    float x = 0, y = 0;
                    node->GetPositionFloat(&x, &y);
                    parts.Add($"{node->NodeId}:{kind}@{x:0},{y:0}");
                }

                return string.Join(" ", parts);
            }
        }, cancellationToken);

    /// <summary>The visible texts of an open window, its own and those one component down.</summary>
    public Task<IReadOnlyList<string>> ReadVisibleTextsAsync(string addonName, CancellationToken cancellationToken)
        => _framework.Run(IReadOnlyList<string> () =>
        {
            unsafe
            {
                var texts = new List<string>();
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
                if (addon == null || !addon->IsVisible)
                    return texts;
                void Add(AtkUldManager* manager, bool deeper)
                {
                    for (var i = 0; i < manager->NodeListCount; i++)
                    {
                        var node = manager->NodeList[i];
                        if (node == null || !node->IsVisible())
                            continue;
                        if (node->Type == NodeType.Text)
                            texts.Add(((AtkTextNode*)node)->NodeText.ToString());
                        else if (deeper && (int)node->Type >= 1000 && node->GetAsAtkComponentNode() is var comp && comp != null && comp->Component != null)
                            Add(&comp->Component->UldManager, false);
                    }
                }

                Add(&addon->UldManager, true);
                return texts;
            }
        }, cancellationToken);

    /// <summary>Debug: opens the crafting log on one recipe.</summary>
    public Task<bool> OpenRecipeAsync(uint recipeId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentRecipeNote.Instance();
                if (agent == null)
                    return false;
                agent->OpenRecipeByRecipeId(recipeId);
                return true;
            }
        }, cancellationToken);

    /// <summary>Debug: hex of the selected recipe's first ingredient entries (0x88 each).</summary>
    public Task<string> DumpIngredientEntriesAsync(int count, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var note = RecipeNote.Instance();
                if (note == null || note->RecipeList == null || note->RecipeList->SelectedRecipe == null)
                    return "no recipe";
                var p = (byte*)note->RecipeList->SelectedRecipe;
                var parts = new List<string> { $"@{(nint)p:X}" };
                for (var e = 0; e < count; e++)
                    parts.Add($"[{e}] " + Convert.ToHexString(new ReadOnlySpan<byte>(p + e * 0x88, 0x88)));
                parts.Add("[tail] " + Convert.ToHexString(new ReadOnlySpan<byte>(p + 6 * 0x88, 0x100)));
                return string.Join(" ", parts);
            }
        }, cancellationToken);

    /// <summary>Debug: presses RecipeNote's normal synthesis button (callback 8).</summary>
    public Task<bool> PressSynthesisAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>("RecipeNote", 1);
                if (addon == null || !addon->IsVisible)
                    return false;
                var value = new AtkValue { Type = AtkValueType.Int, Int = 8 };
                addon->FireCallback(1, &value, true);
                return true;
            }
        }, cancellationToken);

    /// <summary>
    /// Debug: lists events registered on an addon's node, and with <paramref name="index"/> &gt;= 0
    /// replays a ListItemClick on list item <paramref name="index"/> of that list node.
    /// </summary>
    public Task<string> ListClickAsync(string addonName, uint nodeId, int index, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
                var node = addon == null ? null : addon->GetNodeById(nodeId);
                if (node == null)
                    return "no node";
                var parts = new List<string>();
                AtkEvent* click = null;
                for (var evt = node->AtkEventManager.Event; evt != null; evt = evt->NextEvent)
                {
                    parts.Add($"{evt->State.EventType}/{evt->Param}");
                    if (evt->State.EventType == AtkEventType.ListItemClick)
                        click = evt;
                }

                if (index < 0)
                    return string.Join(" ", parts);
                var comp = node->GetAsAtkComponentNode();
                var list = comp == null ? null : (AtkComponentList*)comp->Component;
                if (click == null || list == null || index >= list->ListLength)
                    return "no click event / list: " + string.Join(" ", parts);
                var data = default(AtkEventData);
                data.ListItemData.ListItemRenderer = list->ItemRendererList[index].AtkComponentListItemRenderer;
                data.ListItemData.SelectedIndex = index;
                addon->ReceiveEvent(AtkEventType.ListItemClick, (int)click->Param, click, &data);
                return "clicked " + string.Join(" ", parts);
            }
        }, cancellationToken);

    /// <summary>Debug: an addon's AtkValues (index:type=value).</summary>
    public Task<string> DumpAtkValuesAsync(string addonName, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
                if (addon == null)
                    return "not open";
                var parts = new List<string>();
                for (var i = 0; i < addon->AtkValuesCount && i < 120; i++)
                {
                    var v = addon->AtkValues[i];
                    var text = v.Type switch
                    {
                        AtkValueType.Int => v.Int.ToString(),
                        AtkValueType.UInt => v.UInt + "u",
                        AtkValueType.Bool => v.Byte != 0 ? "T" : "F",
                        AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString => "'" + (v.String.Value == null ? "" : System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)v.String.Value)) + "'",
                        _ => ((int)v.Type).ToString("x"),
                    };
                    parts.Add($"{i}:{text}");
                }

                return string.Join(" ", parts);
            }
        }, cancellationToken);

    /// <summary>Debug: child nodes of a component node (id, type, visible, has event, text).</summary>
    public Task<string> DumpChildrenAsync(string addonName, uint nodeId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
                var node = addon == null ? null : addon->GetNodeById(nodeId);
                var comp = node == null ? null : node->GetAsAtkComponentNode();
                if (comp == null || comp->Component == null)
                    return "no component";
                var parts = new List<string>();
                var uld = comp->Component->UldManager;
                for (var i = 0; i < uld.NodeListCount; i++)
                {
                    var child = uld.NodeList[i];
                    if (child == null)
                        continue;
                    var text = child->Type == NodeType.Text ? ((AtkTextNode*)child)->NodeText.ToString() : string.Empty;
                    var evt = child->AtkEventManager.Event;
                    parts.Add($"{child->NodeId}:{(int)child->Type}{(child->IsVisible() ? "" : "h")}{(evt != null ? $"E{(int)evt->State.EventType}/{evt->Param}" : "")}{(text.Length > 0 ? "'" + text + "'" : "")}");
                }

                return string.Join(" ", parts);
            }
        }, cancellationToken);

    /// <summary>Debug: fires an event (type, param) on an addon as if a child node of a component were clicked.</summary>
    public Task<bool> FireChildEventAsync(string addonName, uint componentNodeId, uint childNodeId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
                var node = addon == null ? null : addon->GetNodeById(componentNodeId);
                var comp = node == null ? null : node->GetAsAtkComponentNode();
                if (comp == null || comp->Component == null)
                    return false;
                var child = comp->Component->UldManager.SearchNodeById(childNodeId);
                if (child == null)
                    return false;
                var evt = child->AtkEventManager.Event;
                if (evt == null)
                    return false;
                var data = default(AtkEventData);
                addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, &data);
                return true;
            }
        }, cancellationToken);

    /// <summary>
    /// Picks entry <paramref name="index"/> of the open ContextIconMenu (the icon picker the
    /// recipe notebook opens for an equipment material). Callback shape as for ContextMenu.
    /// </summary>
    public Task<bool> PickContextIconAsync(int index, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>("ContextIconMenu", 1);
                if (addon == null || !addon->IsVisible)
                    return false;
                var values = stackalloc AtkValue[5];
                values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                values[1] = new AtkValue { Type = AtkValueType.Int, Int = index };
                var slot = 12 + 8 * index;
                var packed = slot < addon->AtkValuesCount ? addon->AtkValues[slot].UInt : 0u;
                values[2] = new AtkValue { Type = AtkValueType.UInt, UInt = packed };
                values[3] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                values[4] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                addon->FireCallback(5, values, true);
                return true;
            }
        }, cancellationToken);

    /// <summary>Debug: fires the click event of a component button by node id.</summary>
    public Task<bool> ClickComponentAsync(string addonName, uint nodeId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
                if (addon == null)
                    return false;
                var node = addon->GetNodeById(nodeId);
                if (node == null)
                    return false;
                var evt = node->AtkEventManager.Event;
                if (evt == null && node->GetAsAtkComponentNode() is var comp && comp != null && comp->Component != null)
                    evt = comp->Component->OwnerNode->AtkResNode.AtkEventManager.Event;
                if (evt == null)
                    return false;
                var data = default(AtkEventData);
                addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, &data);
                return true;
            }
        }, cancellationToken);

    private static readonly InventoryType[] ArmouryContainers =
    [
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody,
        InventoryType.ArmoryHands, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck, InventoryType.ArmoryWrist, InventoryType.ArmoryRings,
    ];

    // ---------------- gear ----------------

    private static int EquipIndex(GearSlot slot, int ringIndex) => slot switch
    {
        GearSlot.MainHand => 0,
        GearSlot.OffHand => 1,
        GearSlot.Head => 2,
        GearSlot.Body => 3,
        GearSlot.Hands => 4,
        GearSlot.Legs => 6,
        GearSlot.Feet => 7,
        GearSlot.Ears => 8,
        GearSlot.Neck => 9,
        GearSlot.Wrists => 10,
        GearSlot.Ring => ringIndex == 0 ? 11 : 12,
        _ => -1,
    };

    public Task<IReadOnlyList<EquippedPiece>> ReadEquippedAsync(ICrafterGearCatalog catalog, CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<EquippedPiece>>(() =>
        {
            unsafe
            {
                var inventory = InventoryManager.Instance();
                var container = inventory == null ? null : inventory->GetInventoryContainer(InventoryType.EquippedItems);
                var result = new List<EquippedPiece>();
                if (container == null)
                    return result;
                foreach (var (slot, index) in new[]
                         {
                             (GearSlot.MainHand, 0), (GearSlot.OffHand, 1), (GearSlot.Head, 2), (GearSlot.Body, 3),
                             (GearSlot.Hands, 4), (GearSlot.Legs, 6), (GearSlot.Feet, 7), (GearSlot.Ears, 8),
                             (GearSlot.Neck, 9), (GearSlot.Wrists, 10), (GearSlot.Ring, 11), (GearSlot.Ring, 12),
                         })
                {
                    var item = container->GetInventorySlot(index);
                    result.Add(item == null || item->ItemId == 0
                        ? new EquippedPiece(slot, 0, false)
                        : new EquippedPiece(slot, item->ItemId, item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality)));
                }

                return result;
            }
        }, cancellationToken);

    /// <summary>
    /// Moves a bag / armoury copy of <paramref name="itemId"/> into the equipment slot and waits
    /// until the slot shows it. <paramref name="ringIndex"/> picks the ring slot (0 right, 1 left).
    /// With several copies the HQ one is worn, then the one with most materia.
    /// </summary>
    public async Task<bool> EquipAsync(uint itemId, GearSlot slot, int ringIndex, CancellationToken cancellationToken)
    {
        var target = EquipIndex(slot, ringIndex);
        if (target < 0 || !await WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))
            return false;
        var moved = await _framework.Run<GearCopy?>(() =>
        {
            unsafe
            {
                var inventory = InventoryManager.Instance();
                if (inventory == null)
                    return null;
                var copies = new List<GearCopy>();
                foreach (var type in Bags.Concat(ArmouryFor(slot)))
                {
                    var container = inventory->GetInventoryContainer(type);
                    if (container == null || !container->IsLoaded)
                        continue;
                    for (var index = 0; index < container->Size; index++)
                    {
                        var item = container->GetInventorySlot(index);
                        if (item == null || item->ItemId != itemId)
                            continue;
                        copies.Add(new GearCopy((int)type, index, item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), item->GetMateriaCount()));
                    }
                }

                if (GearsetSavePolicy.BestCopy(copies) is not { } best)
                    return null;
                inventory->MoveItemSlot((InventoryType)best.Container, (ushort)best.Slot, InventoryType.EquippedItems, (ushort)target, true);
                return best;
            }
        }, cancellationToken).ConfigureAwait(false);
        if (moved is not { } copy)
            return false;
        return await PollAsync(() =>
        {
            unsafe
            {
                var inventory = InventoryManager.Instance();
                var container = inventory == null ? null : inventory->GetInventoryContainer(InventoryType.EquippedItems);
                var item = container == null ? null : container->GetInventorySlot(target);
                return item != null && item->ItemId == itemId && item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) == copy.Hq;
            }
        }, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
    }

    private static IEnumerable<InventoryType> ArmouryFor(GearSlot slot) => slot switch
    {
        GearSlot.MainHand => [InventoryType.ArmoryMainHand],
        GearSlot.OffHand => [InventoryType.ArmoryOffHand],
        GearSlot.Head => [InventoryType.ArmoryHead],
        GearSlot.Body => [InventoryType.ArmoryBody],
        GearSlot.Hands => [InventoryType.ArmoryHands],
        GearSlot.Legs => [InventoryType.ArmoryLegs],
        GearSlot.Feet => [InventoryType.ArmoryFeets],
        GearSlot.Ears => [InventoryType.ArmoryEar],
        GearSlot.Neck => [InventoryType.ArmoryNeck],
        GearSlot.Wrists => [InventoryType.ArmoryWrist],
        GearSlot.Ring => [InventoryType.ArmoryRings],
        _ => [],
    };

    /// <summary>The worn main hand and every main-hand item in the bag and the armoury chest.</summary>
    /// <summary>The item is worn in any slot.</summary>
    public Task<bool> IsWornAsync(uint itemId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var inventory = InventoryManager.Instance();
                var container = inventory == null ? null : inventory->GetInventoryContainer(InventoryType.EquippedItems);
                for (var i = 0; container != null && i < container->Size; i++)
                {
                    var item = container->GetInventorySlot(i);
                    if (item != null && item->ItemId == itemId)
                        return true;
                }

                return false;
            }
        }, cancellationToken);

    public Task<(uint Equipped, IReadOnlyList<uint> Candidates)> ReadMainHandsAsync(CancellationToken cancellationToken)
        => _framework.Run<(uint, IReadOnlyList<uint>)>(() =>
        {
            unsafe
            {
                var inventory = InventoryManager.Instance();
                if (inventory == null)
                    return (0u, []);
                var worn = inventory->GetInventoryContainer(InventoryType.EquippedItems);
                var equipped = worn == null ? null : worn->GetInventorySlot(0);
                var candidates = new List<uint>();
                foreach (var type in Bags.Concat([InventoryType.ArmoryMainHand]))
                {
                    var container = inventory->GetInventoryContainer(type);
                    if (container == null || !container->IsLoaded)
                        continue;
                    for (var index = 0; index < container->Size; index++)
                    {
                        var item = container->GetInventorySlot(index);
                        if (item != null && item->ItemId != 0)
                            candidates.Add(item->ItemId);
                    }
                }

                return (equipped == null ? 0u : equipped->ItemId, candidates);
            }
        }, cancellationToken);

    /// <summary>Bag stacks of a collectable below <paramref name="minCollectability"/> (they can never be handed in). Throws when the bag is not loaded.</summary>
    public Task<IReadOnlyList<BagStack>> ReadLowCollectablesAsync(uint itemId, int minCollectability, CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<BagStack>>(() =>
        {
            unsafe
            {
                var result = new List<BagStack>();
                var inventory = InventoryManager.Instance();
                if (inventory == null)
                    throw new InvalidOperationException("背包还没读到，先不处理物品。");
                foreach (var bag in Bags)
                {
                    var container = inventory->GetInventoryContainer(bag);
                    if (container == null || !container->IsLoaded)
                        throw new InvalidOperationException($"物品栏 {bag} 还没读到，先不处理物品。");
                    for (var slot = 0; slot < container->Size; slot++)
                    {
                        var item = container->GetInventorySlot(slot);
                        if (item == null || item->ItemId != itemId || !item->Flags.HasFlag(InventoryItem.ItemFlags.Collectable))
                            continue;
                        if (item->SpiritbondOrCollectability < minCollectability)
                            result.Add(new BagStack(item->ItemId, (int)bag, slot, (int)item->Quantity,
                                item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), true));
                    }
                }

                return result;
            }
        }, cancellationToken);

    /// <summary>The job's best saved gear set: id (-1 none) and whether its main hand item is gone.</summary>
    public Task<(int Id, bool MainHandMissing)> FindGearsetAsync(uint jobId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            var best = GearsetSelector.FindBest(jobId);
            return (best.Id, best.Missing);
        }, cancellationToken);

    /// <summary>Equips a gear set by id (0-based); true when the game took the request.</summary>
    public Task<bool> EquipGearsetAsync(int id, CancellationToken cancellationToken)
        => _framework.Run(() => GearsetSelector.Equip(id), cancellationToken);

    /// <summary>
    /// Saves what is worn into gear set <paramref name="id"/> (0-based). Refused unless the set
    /// belongs to the current job and every other piece worn is the one saved. Without
    /// <paramref name="replaced"/> only the main hand may differ, with it only those pieces.
    /// </summary>
    public Task<bool> SaveGearsetAsync(int id, CancellationToken cancellationToken, IReadOnlyCollection<GearReplacement>? replaced = null)
        => _framework.Run(() =>
        {
            unsafe
            {
                var module = RaptureGearsetModule.Instance();
                if (module == null || id < 0 || !module->IsValidGearset(id))
                    return false;
                var currentJob = _objectTable.LocalPlayer?.ClassJob.RowId ?? 0u;
                var entry = module->GetGearset(id);
                if (entry == null || currentJob == 0 || entry->ClassJob != currentJob)
                {
                    _log.Warning($"[Gearset] Set {id + 1} not saved: it does not belong to the current job ({currentJob}).");
                    return false;
                }

                if (OtherPieceMissing(module, id, replaced) is { } index)
                {
                    _log.Warning($"[Gearset] Set {id + 1} not saved: the piece in slot {index} is not the one worn.");
                    return false;
                }

                module->UpdateGearset(id);
                return true;
            }
        }, cancellationToken);

    /// <summary>
    /// First slot where saving would replace a piece of the player's set (item or quality) with
    /// whatever happens to be on, or null (<see cref="GearsetSavePolicy.Conflict"/>).
    /// </summary>
    private static unsafe int? OtherPieceMissing(RaptureGearsetModule* module, int id, IReadOnlyCollection<GearReplacement>? replaced)
    {
        var inventory = InventoryManager.Instance();
        var container = inventory == null ? null : inventory->GetInventoryContainer(InventoryType.EquippedItems);
        var entry = module->GetGearset(id);
        if (container == null || !container->IsLoaded || entry == null)
            return -1;
        var saved = new GearPiece[GearsetSavePolicy.SlotCount];
        var worn = new GearPiece[GearsetSavePolicy.SlotCount];
        for (var slot = 0; slot < GearsetSavePolicy.SlotCount; slot++)
        {
            saved[slot] = GearPiece.FromGearset(entry->Items[slot].ItemId);
            var item = container->GetInventorySlot(slot);
            if (item != null && item->ItemId != 0)
                worn[slot] = new GearPiece(item->ItemId, item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality));
        }

        return GearsetSavePolicy.Conflict(saved, worn, replaced);
    }

    // ---------------- NPC / collectable window ----------------

    /// <summary>The first of <paramref name="npcIds"/> standing within <paramref name="range"/> y (object table), or 0.</summary>
    public Task<uint> FindNearbyNpcAsync(IReadOnlyCollection<uint> npcIds, float range, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            var player = _objectTable.LocalPlayer;
            if (player is null)
                return 0u;
            return _objectTable
                .Where(obj => npcIds.Contains(obj.BaseId) && Vector3.Distance(obj.Position, player.Position) <= range)
                .OrderBy(obj => Vector3.Distance(obj.Position, player.Position))
                .Select(static obj => obj.BaseId)
                .FirstOrDefault();
        }, cancellationToken);

    /// <summary>Where the player stands, and whether something is going on (cast, gathering, crafting, fight, talk, loading).</summary>
    public Task<(Vector3? Position, bool Busy)> ReadStandingAsync(CancellationToken cancellationToken)
        => _framework.Run(() => (_objectTable.LocalPlayer?.Position,
            _condition[ConditionFlag.InCombat] || _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.Casting]
            || _condition[ConditionFlag.Occupied] || _condition[ConditionFlag.OccupiedInEvent] || _condition[ConditionFlag.OccupiedInQuestEvent]
            || _condition[ConditionFlag.OccupiedInCutSceneEvent] || _condition[ConditionFlag.WatchingCutscene]
            || _condition[ConditionFlag.Gathering] || _condition[ConditionFlag.Crafting] || _condition[ConditionFlag.Fishing]
            || _condition[ConditionFlag.BoundByDuty]), cancellationToken);

    /// <summary>Dismounts if needed (in the air: lands first).</summary>
    public Task<bool> EnsureOnFootAsync(string context, CancellationToken cancellationToken)
        => MountGuard.EnsureDismountedAsync(_framework, _condition, _log, context, cancellationToken, TimeSpan.FromSeconds(15));

    /// <summary>Walks up to and interacts with the nearest object with BaseId <paramref name="npcId"/>.</summary>
    public async Task<bool> InteractByNpcIdAsync(uint npcId, CancellationToken cancellationToken)
    {
        if (!await MountGuard.EnsureDismountedAsync(_framework, _condition, _log, "Exchange NPC", cancellationToken).ConfigureAwait(false))
            return false;
        await MountGuard.WaitLandedAsync(_framework, _condition, cancellationToken).ConfigureAwait(false);
        return await _framework.Run(() =>
        {
            var player = _objectTable.LocalPlayer;
            var target = player is null ? null : _objectTable
                .Where(obj => obj.BaseId == npcId && Vector3.Distance(obj.Position, player.Position) <= 8f)
                .OrderBy(obj => Vector3.Distance(obj.Position, player.Position))
                .FirstOrDefault();
            if (target is null)
                return false;
            unsafe
            {
                MountGuard.Interact(target);
            }

            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>True when the folklore tome (the number in the book's ItemAction) has been read.</summary>
    public Task<bool> IsFolkloreUnlockedAsync(uint tomeId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var state = PlayerState.Instance();
                return state != null && state->IsFolkloreBookUnlocked(tomeId);
            }
        }, cancellationToken);

    /// <summary>Uses (reads, eats…) one of an item from the bag; true when the game took the request.</summary>
    public async Task<bool> UseItemAsync(uint itemId, CancellationToken cancellationToken)
    {
        if (!await WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))
            return false;
        return await _framework.Run(() =>
        {
            unsafe
            {
                // As from the bag's context menu: boxes are refused by the plain item action.
                var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInventoryContext.Instance();
                var result = agent == null ? -1 : (int)agent->UseItem(itemId);
                if (result == 0)
                    return true;
                var actions = ActionManager.Instance();
                var status = actions == null ? 0 : actions->GetActionStatus(ActionType.Item, itemId);
                _log.Information($"[Progression] Use item {itemId}: agent {result}, status {status}.");
                return actions != null && actions->UseAction(ActionType.Item, itemId, 0xE0000000, 65535);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Debug/remote: fires an addon callback with integer values.</summary>
    public Task<bool> FireCallbackAsync(string addonName, IReadOnlyList<int> values, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
                if (addon == null || !addon->IsVisible)
                    return false;
                var atk = stackalloc AtkValue[Math.Max(1, values.Count)];
                for (var i = 0; i < values.Count; i++)
                    atk[i] = new AtkValue { Type = AtkValueType.Int, Int = values[i] };
                addon->FireCallback((uint)values.Count, atk, true);
                return true;
            }
        }, cancellationToken);

    /// <summary>Debug: names of the visible addons.</summary>
    public Task<string> DescribeAddonsAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var manager = RaptureAtkUnitManager.Instance();
                if (manager == null)
                    return "no manager";
                var names = new List<string>();
                var list = manager->AtkUnitManager.AllLoadedUnitsList;
                for (var i = 0; i < list.Count; i++)
                {
                    var unit = list.Entries[i].Value;
                    if (unit != null && unit->IsVisible)
                        names.Add(unit->NameString);
                }

                return string.Join(" ", names);
            }
        }, cancellationToken);

    /// <summary>Debug: objects around the player (name=baseId@distance), nearest first.</summary>
    public Task<string> DescribeNearbyAsync(float range, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            var player = _objectTable.LocalPlayer;
            if (player is null)
                return "no player";
            return string.Join("、", _objectTable
                .Where(obj => obj.Name.TextValue.Length > 0 && Vector3.Distance(obj.Position, player.Position) <= range)
                .OrderBy(obj => Vector3.Distance(obj.Position, player.Position))
                .Take(60)
                .Select(obj => $"{obj.Name.TextValue}={obj.BaseId}({obj.ObjectKind})@{Vector3.Distance(obj.Position, player.Position):0}"));
        }, cancellationToken);

    public Task<Vector3?> NpcPositionAsync(uint npcId, CancellationToken cancellationToken)
        => _framework.Run(() => _objectTable.FirstOrDefault(obj => obj.BaseId == npcId)?.Position, cancellationToken);

    /// <summary>Where the nearest NPC of that name stands; the same person often stands there under several ids.</summary>
    public Task<Vector3?> NpcPositionAsync(string name, CancellationToken cancellationToken)
        => _framework.Run(() => _objectTable.LocalPlayer is not { } player
            ? null
            : _objectTable.Where(obj => obj.IsTargetable && obj.Name.TextValue == name)
                .OrderBy(obj => Vector3.Distance(obj.Position, player.Position))
                .FirstOrDefault()?.Position, cancellationToken);

    /// <summary>Interacts with the nearest object named <paramref name="name"/> within 8 y.</summary>
    public async Task<bool> InteractByNameAsync(string name, CancellationToken cancellationToken)
    {
        if (!await MountGuard.EnsureDismountedAsync(_framework, _condition, _log, "Collectable appraiser", cancellationToken).ConfigureAwait(false))
            return false;
        return await _framework.Run(() =>
        {
            var player = _objectTable.LocalPlayer;
            if (player is null)
                return false;
            var target = _objectTable
                .Where(obj => obj.Name.TextValue == name && Vector3.Distance(obj.Position, player.Position) <= 8f)
                .OrderByDescending(static obj => obj.IsTargetable)
                .ThenBy(obj => Vector3.Distance(obj.Position, player.Position))
                .FirstOrDefault();
            if (target is null)
                return false;
            unsafe
            {
                TargetSystem.Instance()->InteractWithObject((GameObjectStruct*)target.Address, false);
            }

            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> IsAddonReadyAsync(string name, CancellationToken cancellationToken)
        => _framework.Run(() => IsReady(name), cancellationToken);

    public Task<bool> WaitAddonAsync(string name, TimeSpan timeout, CancellationToken cancellationToken)
        => PollAsync(() => IsReady(name), timeout, cancellationToken);

    private unsafe bool IsReady(string name)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
        return addon != null && addon->IsVisible && addon->IsReady;
    }

    public Task<bool> CollectablesSelectTabAsync(int tabIndex, CancellationToken cancellationToken)
        => FireAsync(CollectablesShopAddon, CallbackSelectTab, (uint)tabIndex, cancellationToken);

    public Task<bool> CollectablesSelectItemAsync(int listIndex, CancellationToken cancellationToken)
        => FireAsync(CollectablesShopAddon, CallbackSelectItem, (uint)listIndex, cancellationToken);

    public Task<bool> CollectablesSubmitAsync(CancellationToken cancellationToken)
        => FireAsync(CollectablesShopAddon, CallbackSubmit, 0, cancellationToken);

    /// <summary>Item rows of the open turn-in list (group headers left out), in list order.</summary>
    public Task<IReadOnlyList<string>> CollectablesListAsync(CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<string>>(() =>
        {
            unsafe
            {
                var result = new List<string>();
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(CollectablesShopAddon, 1);
                if (addon == null || !addon->IsReady)
                    return result;
                AtkComponentTreeList* list = null;
                for (var i = 0; i < addon->UldManager.NodeListCount; i++)
                {
                    var node = addon->UldManager.NodeList[i];
                    if (node == null || (int)node->Type != TreeListNodeType || node->NodeId != TreeListNodeId)
                        continue;
                    var component = node->GetAsAtkComponentNode();
                    if (component != null && component->Component != null)
                        list = (AtkComponentTreeList*)component->Component;
                    break;
                }

                if (list == null)
                    return result;
                for (var i = 0; i < (int)list->Items.Count; i++)
                {
                    var item = list->Items[i].Value;
                    if (item == null)
                        continue;
                    if (item->Type is TreeListItemType.Group or TreeListItemType.SectionHeader)
                        continue;
                    var label = item->StringValues.Count > 0
                        ? MemoryHelper.ReadSeStringNullTerminated((nint)item->StringValues[0].Value).TextValue
                        : string.Empty;
                    result.Add(label);
                }

                return result;
            }
        }, cancellationToken);

    public Task CloseAddonAsync(string name, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
                if (addon != null)
                    addon->Close(true);
            }
        }, cancellationToken);

    /// <summary>Clicks "yes" on an open SelectYesno whose text contains one of the keywords.</summary>
    public Task<bool> ConfirmYesnoAsync(IReadOnlyList<string> keywords, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AddonSelectYesno>("SelectYesno", 1);
                if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady)
                    return false;
                var text = addon->PromptText == null ? string.Empty : addon->PromptText->NodeText.ToString();
                if (keywords.Count > 0 && !keywords.Any(keyword => text.Contains(keyword, StringComparison.Ordinal)))
                    return false;
                var value = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                addon->AtkUnitBase.FireCallback(1, &value, true);
                return true;
            }
        }, cancellationToken);

    /// <summary>
    /// Clicks "yes" on the question of a quest talk: only while the player is in a talk (<paramref name="talking"/>),
    /// and never on questions that are not the quest's (<see cref="QuestYesNo"/>).
    /// </summary>
    public Task<bool> ConfirmQuestYesnoAsync(CancellationToken cancellationToken, bool talking = true)
        => _framework.Run(() =>
        {
            unsafe
            {
                if (talking && !_condition[ConditionFlag.OccupiedInQuestEvent] && !_condition[ConditionFlag.OccupiedInEvent])
                    return false;
                var addon = _gameGui.GetAddonByName<AddonSelectYesno>("SelectYesno", 1);
                if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady || addon->PromptText == null)
                    return false;
                var text = addon->PromptText->NodeText.ToString();
                if (!Ruri.Core.Quests.QuestYesNo.MayConfirm(text))
                {
                    if (_refusedQuestion != text)
                        _log.Warning($"[Progression] Not confirmed: {text}");
                    _refusedQuestion = text;
                    return false;
                }

                var value = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                addon->AtkUnitBase.FireCallback(1, &value, true);
                return true;
            }
        }, cancellationToken);

    private string? _refusedQuestion;

    public Task<string?> ReadYesnoTextAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AddonSelectYesno>("SelectYesno", 1);
                if (addon == null || !addon->AtkUnitBase.IsVisible)
                    return (string?)null;
                return addon->PromptText == null ? string.Empty : addon->PromptText->NodeText.ToString();
            }
        }, cancellationToken);

    private Task<bool> FireAsync(string addonName, int command, uint argument, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
                if (addon == null || !addon->IsVisible || !addon->IsReady)
                    return false;
                var values = stackalloc AtkValue[2];
                values[0] = new AtkValue { Type = AtkValueType.Int, Int = command };
                values[1] = new AtkValue { Type = AtkValueType.UInt, UInt = argument };
                addon->FireCallback(2, values, true);
                return true;
            }
        }, cancellationToken);

    // ---------------- scrip exchange window (InclusionShop) ----------------
    // Callbacks: 12 = category (with the dropdown moved to match), 13 = sub-category,
    // 14 = item row + amount (opens ShopExchangeItemDialog, confirmed with 0). Protocol observed
    // by the GatherBuddyReborn scrip-shop module (Apache-2.0); facts only.

    public const string InclusionShopAddon = "InclusionShop";
    public const string ExchangeDialogAddon = "ShopExchangeItemDialog";

    public Task<bool> InclusionSelectPageAsync(int page, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(InclusionShopAddon, 1);
                if (addon == null || !addon->IsVisible || !addon->IsReady)
                    return false;
                for (var i = 0; i < addon->UldManager.NodeListCount; i++)
                {
                    var node = addon->UldManager.NodeList[i];
                    if (node == null || (int)node->Type != 1015 || node->NodeId != 7)
                        continue;
                    var component = node->GetAsAtkComponentNode();
                    if (component != null && component->Component != null)
                        ((AtkComponentDropDownList*)component->Component)->SelectItem(page);
                    break;
                }

                var values = stackalloc AtkValue[2];
                values[0] = new AtkValue { Type = AtkValueType.Int, Int = 12 };
                values[1] = new AtkValue { Type = AtkValueType.UInt, UInt = (uint)page };
                addon->FireCallback(2, values);
                return true;
            }
        }, cancellationToken);

    public Task<bool> InclusionSelectSubPageAsync(int subPage, CancellationToken cancellationToken)
        => FireAsync(InclusionShopAddon, 13, (uint)subPage, cancellationToken);

    public Task<bool> InclusionSelectItemAsync(int index, int amount, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(InclusionShopAddon, 1);
                if (addon == null || !addon->IsVisible || !addon->IsReady)
                    return false;
                var values = stackalloc AtkValue[3];
                values[0] = new AtkValue { Type = AtkValueType.Int, Int = 14 };
                values[1] = new AtkValue { Type = AtkValueType.UInt, UInt = (uint)index };
                values[2] = new AtkValue { Type = AtkValueType.UInt, UInt = (uint)amount };
                addon->FireCallback(3, values);
                return true;
            }
        }, cancellationToken);

    /// <summary>
    /// Row of <paramref name="itemId"/> on the shown exchange page, read from the window's own
    /// typed values (the window sorts rows itself, so sheet order does not match). Returns the
    /// row position and the row's Index value, or null when the item is not on the page.
    /// </summary>
    public Task<(int Row, int IndexValue)?> InclusionFindRowAsync(uint itemId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AddonInclusionShop>(InclusionShopAddon, 1);
                if (addon == null || !addon->AtkUnitBase.IsVisible || addon->AtkUnitBase.AtkValuesCount < 300)
                    return ((int, int)?)null;
                var values = addon->TypedAtkValues;
                var count = Math.Min(values->ItemCount.Int, values->Items.Length);
                for (var row = 0; row < count; row++)
                {
                    ref var item = ref values->Items[row];
                    if (item.ItemId.UInt == itemId)
                        return (row, item.Index.Int);
                }

                return null;
            }
        }, cancellationToken);

    public Task<bool> ConfirmExchangeDialogAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>(ExchangeDialogAddon, 1);
                if (addon == null || !addon->IsVisible || !addon->IsReady)
                    return false;
                var value = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                addon->FireCallback(1, &value);
                addon->Close(true);
                return true;
            }
        }, cancellationToken);

    /// <summary>Picks entry 0 of an open SelectIconString / SelectString menu (the shop's first option).</summary>
    /// <summary>Advances an open Talk window (one click on the dialogue).</summary>
    public Task<bool> AdvanceTalkAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AtkUnitBase>("Talk", 1);
                if (addon == null || !addon->IsVisible || !addon->IsReady)
                    return false;
                // Same event shape as a real click on the dialogue (as the retainer service does).
                var evt = new AtkEvent
                {
                    Listener = (AtkEventListener*)addon,
                    Target = &AtkStage.Instance()->AtkEventTarget,
                    State = new AtkEventState { StateFlags = (AtkEventStateFlags)132 },
                };
                var data = default(AtkEventData);
                addon->ReceiveEvent(AtkEventType.MouseDown, 0, &evt, &data);
                addon->ReceiveEvent(AtkEventType.MouseClick, 0, &evt, &data);
                addon->ReceiveEvent(AtkEventType.MouseUp, 0, &evt, &data);
                return true;
            }
        }, cancellationToken);

    public Task<bool> PickFirstMenuEntryAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                foreach (var name in new[] { "SelectIconString", "SelectString" })
                {
                    var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
                    if (addon == null || !addon->IsVisible || !addon->IsReady)
                        continue;
                    var value = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                    addon->FireCallback(1, &value, true);
                    return true;
                }

                return false;
            }
        }, cancellationToken);

    // ---------------- helpers ----------------

    public Task<bool> IsCraftingStanceAsync(CancellationToken cancellationToken)
        => _framework.Run(() => _condition[ConditionFlag.Crafting] || _condition[ConditionFlag.PreparingToCraft], cancellationToken);

    /// <summary>Not in combat, not between areas, not occupied by another window.</summary>
    public Task<bool> WaitIdleAsync(TimeSpan timeout, CancellationToken cancellationToken)
        => PollAsync(() => !_condition[ConditionFlag.InCombat]
                           && !_condition[ConditionFlag.BetweenAreas]
                           && !_condition[ConditionFlag.BetweenAreas51]
                           && !_condition[ConditionFlag.Casting]
                           && _objectTable.LocalPlayer is not null,
            timeout, cancellationToken);

    /// <summary>Idle and not held by an NPC menu, talk or event (the occupied flags).</summary>
    public Task<bool> WaitFreeAsync(TimeSpan timeout, CancellationToken cancellationToken)
        => PollAsync(() => !_condition[ConditionFlag.InCombat]
                           && !_condition[ConditionFlag.BetweenAreas]
                           && !_condition[ConditionFlag.Casting]
                           && !_condition[ConditionFlag.Occupied]
                           && !_condition[ConditionFlag.OccupiedInEvent]
                           && !_condition[ConditionFlag.OccupiedInQuestEvent]
                           && !_condition[ConditionFlag.OccupiedSummoningBell]
                           && _objectTable.LocalPlayer is not null,
            timeout, cancellationToken);

    private async Task<bool> PollAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (await _framework.Run(condition, cancellationToken).ConfigureAwait(false))
                return true;
            if (DateTime.UtcNow >= deadline)
                return false;
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }
}
