using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Live per-action executor for the current CN client. All native calls (recipe note opening,
/// synthesis button events, action sends) run on the framework thread. The executor keeps the
/// fail-closed contracts of the Core layer: an action is sent at most once, only after the
/// observed state matches the atomic request, and indeterminate outcomes are never retried.
///
/// The craft-session start flow verifies that the recipe note actually activated the requested
/// recipe before the synthesis confirmation is sent, applies the order's HQ/NQ material
/// preference, presses the synthesis button exactly once, and waits for the real crafting state
/// to begin. On failure the recipe note is closed so the game is never left on the
/// material-quality (HQ/NQ) selection UI.
/// </summary>
public sealed class DalamudCraftActionExecutor : ICraftActionExecutor
{
    private static readonly TimeSpan RecipeOpenTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan CraftStartTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CompletionConfirmTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GearsetEquipTimeout = TimeSpan.FromSeconds(8);

    // RecipeNote's selected recipe is an array of six 0x88-byte ingredient entries. The
    // assignment fields match the public Artisan/GatherBuddy interop layout for CN 7.51.
    private const int RecipeNoteIngredientCount = 6;

    [StructLayout(LayoutKind.Explicit, Size = 0x88)]
    private struct RecipeNoteIngredientEntry
    {
        [FieldOffset(0x04)] public ushort NumAvailableNq;
        [FieldOffset(0x06)] public ushort NumAvailableHq;
        [FieldOffset(0x08)] public byte NumAssignedNq;
        [FieldOffset(0x09)] public byte NumAssignedHq;
        [FieldOffset(0x78)] public uint ItemId;
        [FieldOffset(0x82)] public byte NumTotal;
    }

    private readonly ICondition _condition;
    private readonly ICraftStateObserver _stateObserver;
    private readonly ICraftActionResolver _actionResolver;
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;
    private readonly Ruri.Core.Models.PluginConfiguration _configuration;
    private volatile bool _liveExecutionEnabled;

    public DalamudCraftActionExecutor(
        ICondition condition,
        ICraftStateObserver stateObserver,
        ICraftActionResolver actionResolver,
        IFramework framework,
        IGameGui gameGui,
        IPluginLog log,
        bool liveExecutionEnabled,
        Ruri.Core.Models.PluginConfiguration? configuration = null)
    {
        _condition = condition;
        _stateObserver = stateObserver;
        _actionResolver = actionResolver;
        _framework = framework;
        _gameGui = gameGui;
        _log = log;
        _configuration = configuration ?? new();
        _liveExecutionEnabled = liveExecutionEnabled;
    }

    /// <summary>
    /// Live sending is available only when the user-enabled switch is on AND the current-client
    /// action mapping was built successfully. Every other live prerequisite (observation,
    /// atomic request validation) is enforced per call.
    /// </summary>
    public bool IsLiveExecutionAvailable => _liveExecutionEnabled && _actionResolver.IsAvailable;

    public string? LiveExecutionUnavailableReason => !_actionResolver.IsAvailable
        ? $"本地制作技能映射不可用：{_actionResolver.UnavailableReason ?? "技能数据尚未初始化"}"
        : !_liveExecutionEnabled
            ? "“启用本地制作”处于关闭状态，请在 设置 → 制作 中开启。"
            : null;

    /// <summary>
    /// Flips the user-controlled live switch at runtime (no plugin reload needed).
    /// </summary>
    public void SetLiveExecutionEnabled(bool enabled) => _liveExecutionEnabled = enabled;

    public bool IsActionMappingAvailable => _actionResolver.IsAvailable;
    public int SupportedLogicalActionCount => _actionResolver.SupportedLogicalActionCount;
    public string? ActionMappingFingerprint => _actionResolver.MappingFingerprint;

    public bool IsCraftSessionActive => CraftSessionStartPolicy.IsActiveCraftSession(
        _condition[ConditionFlag.Crafting],
        _condition[ConditionFlag.PreparingToCraft]);

    /// <summary>
    /// Opens the recipe note for the recipe, waits until the recipe note has actually activated
    /// the recipe, applies the requested material quality (NQ by default, HQ for quality orders),
    /// presses the normal-craft synthesis button (RecipeNote button event 14) exactly once, and
    /// waits for a real crafting session to begin. Returns true only when a crafting session is
    /// observed. On any failure the recipe note is closed so the game is not left blocking on the
    /// material-quality (HQ/NQ) selection UI.
    /// </summary>
    public async Task<bool> OpenCraftSessionAsync(
        uint recipeId,
        bool preferHqMaterials = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // The crafting log does not open on a mount: the synthesis would just time out.
        if (!await MountGuard.EnsureDismountedAsync(_framework, _condition, _log, $"Recipe {recipeId}", ct).ConfigureAwait(false))
        {
            _log.Warning($"[CraftActionExecutor] Recipe {recipeId}: could not get off the mount; craft not started.");
            return false;
        }

        var preparingToCraft = _condition[ConditionFlag.PreparingToCraft];

        // Reuse only a genuinely active synthesis. Crafting remains set in the restartable
        // PreparingToCraft state between two crafts, where a new session must be started.
        if (CraftSessionStartPolicy.IsActiveCraftSession(
                _condition[ConditionFlag.Crafting],
                preparingToCraft))
            return true;

        if (CraftSessionStartPolicy.ShouldOpenRecipeAgent(preparingToCraft))
        {
            var recipeOpened = await _framework.Run(() =>
            {
                unsafe
                {
                    var agent = AgentRecipeNote.Instance();
                    if (agent == null)
                        return false;
                    agent->OpenRecipeByRecipeId(recipeId);
                    return true;
                }
            }, ct).ConfigureAwait(false);

            if (!recipeOpened)
            {
                _log.Warning($"[CraftActionExecutor] Recipe {recipeId}: recipe note agent unavailable.");
                return false;
            }
        }
        if (preparingToCraft)
            _log.Information($"[CraftActionExecutor] Recipe {recipeId}: reselecting recipe for the next craft.");

        // Wait until the recipe note has actually activated this recipe (addon rendered, recipe
        // list ready, selected recipe id matches). Pressing synthesis before this leaves the game
        // on the recipe note's material-quality (HQ/NQ) UI and the craft never starts.
        if (!await WaitForRecipeActiveAsync(recipeId, ct).ConfigureAwait(false))
        {
            await TryCloseRecipeNoteAsync(ct).ConfigureAwait(false);
            return false;
        }

        // Apply the order's material-quality preference so the craft starts with the intended
        // materials instead of blocking on the HQ/NQ selection UI. Fail closed when an HQ order's
        // quality controls are unavailable.
        if (!await ApplyMaterialQualityAsync(preferHqMaterials, ct).ConfigureAwait(false))
        {
            await TryCloseRecipeNoteAsync(ct).ConfigureAwait(false);
            return false;
        }

        // Trigger synthesis confirmation exactly once, after the recipe note is observed ready,
        // then wait for the real crafting state to begin.
        var pressed = await _framework.Run(() => TryPressSynthesisButton(), ct).ConfigureAwait(false);
        if (!pressed)
        {
            _log.Warning($"[CraftActionExecutor] Recipe {recipeId}: synthesis button unavailable.");
            await TryCloseRecipeNoteAsync(ct).ConfigureAwait(false);
            return false;
        }

        _log.Information($"[CraftActionExecutor] Recipe {recipeId}: synthesis button pressed.");

        var deadline = MonotonicClock.UtcNow + CraftStartTimeout;
        while (MonotonicClock.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (CraftSessionStartPolicy.IsActiveCraftSession(
                    _condition[ConditionFlag.Crafting],
                    _condition[ConditionFlag.PreparingToCraft]))
                return true;
            await Task.Delay(120, ct).ConfigureAwait(false);
        }

        _log.Warning($"[CraftActionExecutor] Recipe {recipeId}: craft did not start within {CraftStartTimeout.TotalSeconds:0}s.");
        await TryCloseRecipeNoteAsync(ct).ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// Starts the next craft without reopening RecipeNote. The game returns to a
    /// PreparingToCraft state after a successful synthesis; in that state the selected recipe
    /// and its material assignment are already present, so sending the normal synthesis
    /// callback is both faster and less error-prone than routing through AgentRecipeNote again.
    /// </summary>
    public async Task<bool> ContinueCraftSessionAsync(
        uint recipeId,
        bool preferHqMaterials = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var deadline = MonotonicClock.UtcNow + RecipeOpenTimeout;
        while (MonotonicClock.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            var state = await _framework.Run(ReadRecipeActivationState, ct).ConfigureAwait(false);
            if (CraftSessionStartPolicy.IsActiveCraftSession(
                    _condition[ConditionFlag.Crafting],
                    _condition[ConditionFlag.PreparingToCraft]))
            {
                // The previous synthesis is still active. Do not send a second callback.
                await Task.Delay(100, ct).ConfigureAwait(false);
                continue;
            }

            if (state.Matches(recipeId))
            {
                // Keep the existing assignment when it already matches. Only touch the native
                // ingredient fields if the game reset them during result processing.
                if (!await ApplyMaterialQualityAsync(preferHqMaterials, ct).ConfigureAwait(false))
                {
                    _log.Warning(
                        $"[CraftActionExecutor] Recipe {recipeId}: continuation material assignment was not confirmed.");
                    return false;
                }

                var pressed = await _framework.Run(() => TryPressSynthesisButton(), ct).ConfigureAwait(false);
                if (!pressed)
                {
                    _log.Warning(
                        $"[CraftActionExecutor] Recipe {recipeId}: continuation synthesis button unavailable.");
                    return false;
                }

                var craftDeadline = MonotonicClock.UtcNow + CraftStartTimeout;
                while (MonotonicClock.UtcNow < craftDeadline)
                {
                    ct.ThrowIfCancellationRequested();
                    if (CraftSessionStartPolicy.IsActiveCraftSession(
                            _condition[ConditionFlag.Crafting],
                            _condition[ConditionFlag.PreparingToCraft]))
                    {
                        _log.Information($"[CraftActionExecutor] Recipe {recipeId}: continued synthesis started.");
                        return true;
                    }

                    await Task.Delay(120, ct).ConfigureAwait(false);
                }

                _log.Warning(
                    $"[CraftActionExecutor] Recipe {recipeId}: continued synthesis did not start within "
                    + $"{CraftStartTimeout.TotalSeconds:0}s.");
                return false;
            }

            // RecipeNote may be hidden for a few frames while the result window is dismissed.
            // Keep polling; do not close it or reopen the recipe agent from this fast path.
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        _log.Warning(
            $"[CraftActionExecutor] Recipe {recipeId}: current RecipeNote was not ready for continuation "
            + $"within {RecipeOpenTimeout.TotalSeconds:0}s.");
        return false;
    }

    /// <summary>
    /// Ensures the player is on the required crafting class job by equipping the first valid
    /// gearset for that job (same mechanism the Artisan reference uses to switch jobs before a
    /// craft). Returns true only when the observed class job matches the target after the
    /// attempt. Fails closed when a craft is active, no valid gearset exists, the equip is
    /// rejected, or the switch does not complete in time — never guesses or proceeds on an
    /// unverified switch.
    /// </summary>
    public async Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (await ReadCurrentClassJobAsync(ct).ConfigureAwait(false) == classJobId)
            return true;

        // The recipe notebook alone (crafting stance) is left open by quick synthesis and
        // earlier steps: close it and let the stance end instead of failing the switch
        // (2026-11-22: quick synth on GSM, then the final craft on CRP failed).
        if (_condition[ConditionFlag.PreparingToCraft] && !_condition[ConditionFlag.ExecutingCraftingAction])
        {
            await TryCloseRecipeNoteAsync(ct).ConfigureAwait(false);
            var until = MonotonicClock.UtcNow + TimeSpan.FromSeconds(6);
            while ((_condition[ConditionFlag.Crafting] || _condition[ConditionFlag.PreparingToCraft]) && MonotonicClock.UtcNow < until)
                await Task.Delay(200, ct).ConfigureAwait(false);
        }

        // Never switch jobs mid-craft or while the game is preparing a craft.
        if (_condition[ConditionFlag.Crafting]
            || _condition[ConditionFlag.ExecutingCraftingAction]
            || _condition[ConditionFlag.PreparingToCraft])
        {
            _log.Warning($"[CraftActionExecutor] Job switch to {classJobId} blocked by an active crafting state.");
            return false;
        }

        var candidates = await _framework.Run(() =>
        {
            unsafe
            {
                var gearsets = RaptureGearsetModule.Instance();
                if (gearsets == null)
                    return Array.Empty<CraftSessionStartPolicy.GearsetCandidate>();

                var list = new List<CraftSessionStartPolicy.GearsetCandidate>(8);
                for (var id = 1; id <= 100; id++)
                {
                    if (!gearsets->IsValidGearset(id))
                        continue;
                    var entry = gearsets->GetGearset(id);
                    if (entry == null)
                        continue;
                    list.Add(new CraftSessionStartPolicy.GearsetCandidate(
                        id,
                        entry->ClassJob,
                        entry->Flags.HasFlag(RaptureGearsetModule.GearsetFlag.MainHandMissing)));
                }

                return list.ToArray();
            }
        }, ct).ConfigureAwait(false);

        var gearsetId = CraftSessionStartPolicy.SelectGearsetForJob(classJobId, candidates);
        if (gearsetId == null)
        {
            _log.Warning($"[CraftActionExecutor] No valid gearset found for job {classJobId}.");
            return false;
        }

        var equipped = await _framework.Run(() =>
        {
            unsafe
            {
                var gearsets = RaptureGearsetModule.Instance();
                if (gearsets == null)
                    return false;
                Ruri.Core.Automation.GearsetReplacePrompt.MarkRequested();
                return gearsets->EquipGearset(gearsetId.Value, 0) >= 0;
            }
        }, ct).ConfigureAwait(false);

        if (!equipped)
        {
            _log.Warning($"[CraftActionExecutor] Gearset {gearsetId.Value} equip was rejected for job {classJobId}.");
            return false;
        }

        var deadline = MonotonicClock.UtcNow + GearsetEquipTimeout;
        while (MonotonicClock.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (await ReadCurrentClassJobAsync(ct).ConfigureAwait(false) == classJobId)
            {
                _log.Information($"[CraftActionExecutor] Switched to job {classJobId} via gearset {gearsetId.Value}.");
                return true;
            }

            await Task.Delay(120, ct).ConfigureAwait(false);
        }

        _log.Warning($"[CraftActionExecutor] Job switch to {classJobId} did not complete within {GearsetEquipTimeout.TotalSeconds:0}s.");
        return false;
    }

    private async Task<uint> ReadCurrentClassJobAsync(CancellationToken ct)
    {
        return await _framework.Run(() =>
        {
            unsafe
            {
                var player = PlayerState.Instance();
                return player == null ? 0u : (uint)player->CurrentClassJobId;
            }
        }, ct).ConfigureAwait(false);
    }

    private async Task<bool> WaitForRecipeActiveAsync(uint recipeId, CancellationToken ct)
    {
        var deadline = MonotonicClock.UtcNow + RecipeOpenTimeout;
        var lastState = default(CraftSessionStartPolicy.RecipeActivationState);
        while (MonotonicClock.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            lastState = await _framework.Run(ReadRecipeActivationState, ct).ConfigureAwait(false);

            if (lastState.Matches(recipeId))
                return true;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        var selectedRecipe = lastState.SelectedRecipeId?.ToString() ?? "<none>";
        _log.Warning(
            $"[CraftActionExecutor] Recipe {recipeId} did not become selected in the recipe note within {RecipeOpenTimeout.TotalSeconds:0}s. " +
            $"Last state: AddonVisible={lastState.AddonVisible}, AddonReady={lastState.AddonReady}, " +
            $"RecipeListReady={lastState.RecipeListReady}, SelectedRecipeId={selectedRecipe}, " +
            $"ActiveCraftRecipeId={lastState.ActiveCraftRecipeId}.");
        return false;
    }

    // Called only on the framework thread. Keep game pointers local to this read.
    public unsafe (uint RecipeId, uint ResultItemId) ReadNotebookSelection(bool contextMenu)
    {
        var note = ReadRecipeActivationState();
        var id = note.SelectedRecipeId.GetValueOrDefault();
        if (id == 0 || !note.Matches(id))
            return default;
        var agent = AgentRecipeNote.Instance();
        return (id, contextMenu && agent != null ? agent->ContextMenuResultItemId : 0);
    }

    public unsafe IReadOnlyDictionary<uint, int>? ReadAssignedHq(uint recipeId)
    {
        if (recipeId == 0 || !ReadRecipeActivationState().Matches(recipeId))
            return null;
        var note = RecipeNote.Instance();
        if (note == null || note->RecipeList == null || note->RecipeList->SelectedRecipe == null)
            return null;
        var entries = (RecipeNoteIngredientEntry*)note->RecipeList->SelectedRecipe;
        var assigned = new Dictionary<uint, int>();
        for (var i = 0; i < RecipeNoteIngredientCount; i++)
        {
            var entry = entries + i;
            if (entry->ItemId == 0)
                break;
            if (entry->NumAssignedHq > entry->NumTotal)
                return null;
            assigned[entry->ItemId] = assigned.GetValueOrDefault(entry->ItemId) + entry->NumAssignedHq;
        }
        return assigned;
    }

    public unsafe bool StartSelectedRecipe(uint recipeId)
    {
        if (!IsLiveExecutionAvailable || IsCraftSessionActive || recipeId == 0
            || !ReadRecipeActivationState().Matches(recipeId))
            return false;
        var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
        return addon != null && addon->SynthesizeButton != null && addon->SynthesizeButton->IsEnabled
            && TryPressSynthesisButton();
    }

    private unsafe CraftSessionStartPolicy.RecipeActivationState ReadRecipeActivationState()
    {
        var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
        var addonVisible = addon != null && addon->IsVisible;
        var addonReady = addon != null && addon->IsReady;

        var note = RecipeNote.Instance();
        if (note == null)
            return new(addonVisible, addonReady, false, null, 0);

        var recipeListReady = note->IsRecipeListReady && note->RecipeList != null;
        uint? selectedRecipeId = null;
        if (recipeListReady)
        {
            var selectedRecipe = note->RecipeList->SelectedRecipe;
            if (selectedRecipe != null)
                selectedRecipeId = selectedRecipe->RecipeId;
        }

        return new(
            addonVisible,
            addonReady,
            recipeListReady,
            selectedRecipeId,
            note->ActiveCraftRecipeId);
    }

    /// <summary>
    /// Applies the order's material-quality preference through RecipeNote's native selected-recipe
    /// assignment fields, matching Artisan's public SetSpecific path. This does not depend on
    /// window coordinates, DPI, focus, or the current game window handle. HQ/NQ is resolved per
    /// slot with a deterministic fallback so a missing quality tier cannot leave RecipeNote blocked.
    /// </summary>
    private async Task<bool> ApplyMaterialQualityAsync(bool preferHq, CancellationToken ct)
    {
        // Equipment rows first: they are picked from the icon menu and their counters must not
        // be written (writing them leaves "素材还没有选择完毕" although the row shows 已选).
        var gearRows = await SelectGearMaterialsAsync(ct).ConfigureAwait(false);
        if (gearRows is null)
            return false;
        var applied = await _framework.Run(() => TryApplyMaterialSelection(preferHq, gearRows), ct).ConfigureAwait(false);
        if (!applied)
            return false;

        // Let RecipeNote settle for a UI tick before reading the native assignment counters back.
        await Task.Delay(CraftSessionStartPolicy.FillSettleDelay, ct).ConfigureAwait(false);
        return await _framework.Run(() => VerifyMaterialAssignment(preferHq, gearRows), ct).ConfigureAwait(false);
    }

    // Equipment used as a material is not assigned by the NQ/HQ counters: the slot shows
    // "« 未选" and the player picks the exact item from an icon menu (ContextIconMenu). The
    // row's button is child node 5 of the ingredient row component (node type 1039), its label
    // child node 6. Verified in game 2026-11-22 (白羽枫木短弓 ← 枫木短弓).
    private const int IngredientRowNodeType = 1039;
    private const uint GearPickButtonNodeId = 5;
    private const uint GearPickLabelNodeId = 6;

    /// <summary>
    /// Picks the first candidate for every ingredient row that still needs an equipment item.
    /// Returns the ingredient indices that are equipment rows (excluded from the counter check),
    /// or null when a pick could not be confirmed.
    /// </summary>
    private async Task<HashSet<int>?> SelectGearMaterialsAsync(CancellationToken ct)
    {
        var gearRows = new HashSet<int>();
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var pending = await _framework.Run(() => FindGearRows(gearRows), ct).ConfigureAwait(false);
            if (pending < 0)
                return gearRows;
            _log.Information($"[CraftActionExecutor] Ingredient {pending} is an equipment material; picking the first candidate.");
            if (!await _framework.Run(() => PressGearRow(pending), ct).ConfigureAwait(false))
                return null;
            await Task.Delay(350, ct).ConfigureAwait(false);
            if (!await _framework.Run(PickFirstContextIcon, ct).ConfigureAwait(false))
            {
                _log.Warning("[CraftActionExecutor] The equipment picker did not open.");
                return null;
            }

            await Task.Delay(350, ct).ConfigureAwait(false);
        }

        _log.Warning("[CraftActionExecutor] Equipment material picks did not settle.");
        return null;
    }

    /// <summary>Visible ingredient rows ordered top to bottom (ingredient index order).</summary>
    private unsafe List<nint> IngredientRows()
    {
        var rows = new List<(float Y, nint Node)>();
        var addon = _gameGui.GetAddonByName<AtkUnitBase>("RecipeNote", 1);
        if (addon == null)
            return [];
        for (var i = 0; i < addon->UldManager.NodeListCount; i++)
        {
            var node = addon->UldManager.NodeList[i];
            if (node == null || (int)node->Type != IngredientRowNodeType || !node->IsVisible())
                continue;
            var component = node->GetAsAtkComponentNode();
            if (component == null || component->Component == null)
                continue;
            float x = 0, y = 0;
            node->GetPositionFloat(&x, &y);
            rows.Add((y, (nint)component));
        }

        return rows.OrderBy(static row => row.Y).Select(static row => row.Node).ToList();
    }

    /// <summary>Marks equipment rows into <paramref name="gearRows"/>; returns the first one still unpicked, or -1.</summary>
    private unsafe int FindGearRows(HashSet<int> gearRows)
    {
        var rows = IngredientRows();
        var pending = -1;
        for (var index = 0; index < rows.Count; index++)
        {
            var label = ((AtkComponentNode*)rows[index])->Component->UldManager.SearchNodeById(GearPickLabelNodeId);
            if (label == null || label->Type != NodeType.Text || !label->IsVisible())
                continue;
            gearRows.Add(index);
            var text = ((AtkTextNode*)label)->NodeText.ToString();
            if (pending < 0 && text.Contains("未选", StringComparison.Ordinal))
                pending = index;
        }

        return pending;
    }

    private unsafe bool PressGearRow(int index)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>("RecipeNote", 1);
        var rows = IngredientRows();
        if (addon == null || index >= rows.Count)
            return false;
        var button = ((AtkComponentNode*)rows[index])->Component->UldManager.SearchNodeById(GearPickButtonNodeId);
        var evt = button == null ? null : button->AtkEventManager.Event;
        if (evt == null)
            return false;
        var data = default(AtkEventData);
        addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, &data);
        return true;
    }

    /// <summary>
    /// Picks the first piece in the equipment picker (ContextIconMenu). A plain FireCallback only
    /// flips the row label to 已选 without recording which piece was chosen, so the game still says
    /// "素材还没有选择完毕"; replaying the list's ListItemClick makes the game store the piece's
    /// bag location and assign the count (seen in game 2026-11-22, recipe 1021).
    /// </summary>
    private unsafe bool PickFirstContextIcon()
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>("ContextIconMenu", 1);
        if (addon == null || !addon->IsVisible)
            return false;
        for (var i = 0; i < addon->UldManager.NodeListCount; i++)
        {
            var node = addon->UldManager.NodeList[i];
            if (node == null || (int)node->Type < 1000)
                continue;
            AtkEvent* click = null;
            for (var evt = node->AtkEventManager.Event; evt != null; evt = evt->NextEvent)
            {
                if (evt->State.EventType == AtkEventType.ListItemClick)
                {
                    click = evt;
                    break;
                }
            }

            var component = node->GetAsAtkComponentNode();
            if (click == null || component == null || component->Component == null)
                continue;
            var list = (AtkComponentList*)component->Component;
            if (list->ListLength <= 0 || list->ItemRendererList == null)
                return false;
            var data = default(AtkEventData);
            data.ListItemData.ListItemRenderer = list->ItemRendererList[0].AtkComponentListItemRenderer;
            data.ListItemData.SelectedIndex = 0;
            addon->ReceiveEvent(AtkEventType.ListItemClick, (int)click->Param, click, &data);
            return true;
        }

        return false;
    }

    private unsafe bool TryApplyMaterialSelection(bool preferHq, IReadOnlySet<int>? gearRows = null)
    {
        var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
        if (addon == null || !addon->IsVisible || !addon->IsReady)
        {
            _log.Warning("[CraftActionExecutor] RecipeNote is not ready while assigning materials.");
            return false;
        }

        var note = RecipeNote.Instance();
        if (note == null || note->RecipeList == null || note->RecipeList->SelectedRecipe == null)
        {
            _log.Warning("[CraftActionExecutor] RecipeNote selected recipe is unavailable while assigning materials.");
            return false;
        }

        var selectedRecipe = (RecipeNoteIngredientEntry*)note->RecipeList->SelectedRecipe;
        var sawIngredient = false;
        var complete = true;

        for (var i = 0; i < RecipeNoteIngredientCount; i++)
        {
            var entry = selectedRecipe + i;
            if (entry->ItemId == 0)
                break;
            if (entry->NumTotal == 0)
                continue;

            sawIngredient = true;
            if (gearRows?.Contains(i) == true)
                continue;
            var total = entry->NumTotal;
            var availableNq = entry->NumAvailableNq;
            var availableHq = entry->NumAvailableHq;
            if (!CraftSessionStartPolicy.TryResolveMaterialAssignment(
                    preferHq,
                    availableNq,
                    availableHq,
                    total,
                    entry->NumAssignedNq,
                    entry->NumAssignedHq,
                    out var assignment,
                    out var requiresReplacement))
            {
                _log.Warning($"[CraftActionExecutor] Material slot {i} item {entry->ItemId} is short: need {total}, NQ {availableNq}, HQ {availableHq}.");
                complete = false;
                continue;
            }

            var previousNq = entry->NumAssignedNq;
            var previousHq = entry->NumAssignedHq;
            if (requiresReplacement)
            {
                // RecipeNote treats these two counters as one assignment. Clear both before
                // applying the complete target mix, matching Artisan's public SetSpecific path.
                entry->NumAssignedNq = 0;
                entry->NumAssignedHq = 0;
                entry->NumAssignedNq = assignment.Nq;
                entry->NumAssignedHq = assignment.Hq;
            }

            _log.Information(
                $"[CraftActionExecutor] Material slot {i} item {entry->ItemId}: " +
                $"{(requiresReplacement ? "replaced" : "kept")} {previousNq} NQ + {previousHq} HQ with " +
                $"{assignment.Nq} NQ + {assignment.Hq} HQ / {total} " +
                $"(available {availableNq} NQ + {availableHq} HQ).");
        }

        if (!sawIngredient)
            return true;

        return complete;
    }

    private unsafe bool VerifyMaterialAssignment(bool preferHq, IReadOnlySet<int>? gearRows = null)
    {
        var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
        if (addon == null || !addon->IsVisible || !addon->IsReady)
        {
            _log.Warning("[CraftActionExecutor] RecipeNote disappeared while verifying material assignment.");
            return false;
        }

        var note = RecipeNote.Instance();
        if (note == null || note->RecipeList == null || note->RecipeList->SelectedRecipe == null)
        {
            _log.Warning("[CraftActionExecutor] Selected recipe disappeared while verifying material assignment.");
            return false;
        }

        var selectedRecipe = (RecipeNoteIngredientEntry*)note->RecipeList->SelectedRecipe;
        var sawIngredient = false;
        var complete = true;
        for (var i = 0; i < RecipeNoteIngredientCount; i++)
        {
            var entry = selectedRecipe + i;
            if (entry->ItemId == 0)
                break;
            if (entry->NumTotal == 0)
                continue;
            sawIngredient = true;
            // Equipment rows are assigned by the picker, not the counters (checked above).
            if (gearRows?.Contains(i) == true)
                continue;
            if (!CraftSessionStartPolicy.TryResolveMaterialAssignment(
                    preferHq,
                    entry->NumAvailableNq,
                    entry->NumAvailableHq,
                    entry->NumTotal,
                    out var expected))
            {
                complete = false;
                _log.Warning($"[CraftActionExecutor] Material slot {i} became short while verifying assignment.");
                continue;
            }

            if (entry->NumAssignedNq != expected.Nq || entry->NumAssignedHq != expected.Hq)
            {
                complete = false;
                _log.Warning(
                    $"[CraftActionExecutor] Material slot {i} assignment did not settle: " +
                    $"observed {entry->NumAssignedNq} NQ + {entry->NumAssignedHq} HQ, " +
                    $"expected {expected.Nq} NQ + {expected.Hq} HQ / {entry->NumTotal}.");
            }
        }

        if (!sawIngredient)
            return true;
        if (!complete)
            _log.Warning("[CraftActionExecutor] Material assignment does not match the requested quality mix; synthesis will not be pressed.");
        else
            _log.Information("[CraftActionExecutor] All material slots match the requested quality mix.");
        return complete;
    }

    /// <summary>
    /// Closes the recipe note via its documented close callback (FireCallback -1, the same route
    /// the Artisan reference uses to close RecipeNote) when a craft session failed to start or
    /// finished. The game keeps Crafting=true while it restores the between-craft recipe panel;
    /// that state is safe to close and must not be confused with an active synthesis
    /// (Crafting=true, PreparingToCraft=false).
    /// </summary>
    private async Task TryCloseRecipeNoteAsync(CancellationToken ct)
    {
        var crafting = _condition[ConditionFlag.Crafting];
        var preparingToCraft = _condition[ConditionFlag.PreparingToCraft];
        if (CraftSessionStartPolicy.IsActiveCraftSession(crafting, preparingToCraft))
        {
            _log.Warning(
                "[CraftActionExecutor] RecipeNote close skipped because synthesis is still active; "
                + $"Crafting={crafting}, Preparing={preparingToCraft}.");
            return;
        }

        // After Synthesis closes, the game can recreate RecipeNote a few frames later. Do not
        // sample it only once: doing so races the UI transition and leaves the freshly restored
        // recipe panel open (the exact symptom seen after remote production completes).
        var recipeDeadline = MonotonicClock.UtcNow + CompletionConfirmTimeout;
        var recipeVisible = false;
        while (MonotonicClock.UtcNow < recipeDeadline)
        {
            ct.ThrowIfCancellationRequested();
            recipeVisible = await _framework.Run(() =>
            {
                unsafe
                {
                    var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
                    return addon != null && addon->IsVisible;
                }
            }, ct).ConfigureAwait(false);
            if (recipeVisible)
                break;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        if (!recipeVisible)
            return;

        var callbackSent = await _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
                if (addon == null || !addon->IsVisible)
                    return false;

                var atkValue = new AtkValue { Type = AtkValueType.Int, Int = -1 };
                addon->FireCallback(1, &atkValue, true);
                return true;
            }
        }, ct).ConfigureAwait(false);

        if (!callbackSent)
            return;

        // Most clients hide RecipeNote on the next framework tick. Give that callback a short
        // grace period before using the direct addon close fallback below.
        var callbackDeadline = MonotonicClock.UtcNow + TimeSpan.FromMilliseconds(750);
        DateTime? hiddenSince = null;
        while (MonotonicClock.UtcNow < callbackDeadline)
        {
            ct.ThrowIfCancellationRequested();
            var visible = await _framework.Run(() =>
            {
                unsafe
                {
                    var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
                    return addon != null && addon->IsVisible;
                }
            }, ct).ConfigureAwait(false);
            if (!visible)
            {
                hiddenSince ??= MonotonicClock.UtcNow;
                // Require the hidden state to survive a couple of framework ticks. RecipeNote
                // may briefly hide while the game restores the between-craft panel.
                if (MonotonicClock.UtcNow - hiddenSince.Value >= TimeSpan.FromMilliseconds(250))
                    return;
            }
            else
            {
                hiddenSince = null;
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        // A few CN client builds accept FireCallback(-1) but fail to update the addon's
        // visibility. At this point synthesis is already idle, so the native close is safe and
        // mirrors the fallback used by Artisan for other addons.
        var fallbackClosed = await _framework.Run(() =>
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
                if (addon == null || !addon->IsVisible)
                    return false;

                addon->Close(true);
                return true;
            }
        }, ct).ConfigureAwait(false);

        if (fallbackClosed)
            _log.Information("[CraftActionExecutor] RecipeNote close callback did not hide the addon; used native Close(true) fallback.");

        var deadline = MonotonicClock.UtcNow + CompletionConfirmTimeout;
        hiddenSince = null;
        while (MonotonicClock.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var visible = await _framework.Run(() =>
            {
                unsafe
                {
                    var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
                    return addon != null && addon->IsVisible;
                }
            }, ct).ConfigureAwait(false);
            if (!visible)
            {
                hiddenSince ??= MonotonicClock.UtcNow;
                if (MonotonicClock.UtcNow - hiddenSince.Value >= TimeSpan.FromMilliseconds(250))
                    return;
            }
            else
            {
                hiddenSince = null;
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        _log.Warning("[CraftActionExecutor] RecipeNote close callback and native fallback were sent but the addon remained visible.");
    }

    /// <summary>
    /// Atomically revalidates the observed state against the request and sends the mapped
    /// action exactly once. Rejected actions were not sent; indeterminate outcomes must never
    /// be retried by the caller.
    /// </summary>
    public async Task<CraftActionAttempt> ExecuteActionAsync(
        CraftActionRequest request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var current = _stateObserver.GetCurrentState();
        var rejection = ValidateRequestAgainstObservation(request, current);
        if (rejection != null)
        {
            _log.Warning($"[CraftActionExecutor] {request.Action} rejected: {rejection}");
            return CraftActionAttempt.Rejected(rejection);
        }

        uint dutyId = request.Action switch
        {
            CraftAction.SteadyHand => 46843,
            CraftAction.MaterialMiracle => 41269,
            _ => 0,
        };
        ResolvedCraftAction resolved = default;
        if (dutyId == 0 && !_actionResolver.TryResolve(request.Action, request.ClassJobId, out resolved))
        {
            var reason = $"技能 {request.Action} 在职业 {request.ClassJobId} 下找不到对应的游戏技能";
            _log.Warning($"[CraftActionExecutor] {reason}");
            return CraftActionAttempt.Rejected(reason);
        }

        try
        {
            // Artisan-style pacing: first wait out the in-game animation lock, then apply
            // the configured inter-action delay (AutoDelay or macro-replica pacing). Both
            // are read live so the progress window's slider takes effect mid-craft.
            await CraftActionThrottle.WaitForAnimationLockAsync(ct).ConfigureAwait(false);
            var pacingMs = CraftActionPacing.GetDelayMs(
                request.Action,
                _configuration.CraftActionDelayMs,
                _configuration.ReplicateMacroDelay);
            if (pacingMs > 0)
                await Task.Delay(pacingMs, ct).ConfigureAwait(false);

            var dispatch = await _framework.Run(() =>
            {
                unsafe
                {
                    var actionType = resolved.Kind == GameCraftActionKind.CraftAction
                        ? ActionType.CraftAction
                        : ActionType.Action;
                    var actionManager = ActionManager.Instance();
                    if (actionManager == null)
                        return (ManagerAvailable: false, Status: uint.MaxValue, Sent: false);

                    if (dutyId != 0)
                    {
                        if (ValidateRequestAgainstObservation(request, _stateObserver.GetCurrentState()) != null)
                            return (ManagerAvailable: true, Status: uint.MaxValue, Sent: false);
                        var duty = DutyActionManager.GetInstanceIfReady();
                        if (duty != null)
                        {
                            for (var i = 0; i < duty->NumValidSlots && i < 2; i++)
                            {
                                if (duty->ActionId[i] != dutyId || duty->CurCharges[i] == 0) continue;
                                var slot = (uint)(26 + i);
                                var code = actionManager->GetActionStatus(ActionType.GeneralAction, slot);
                                return (ManagerAvailable: true, Status: code, Sent: code == 0 &&
                                    actionManager->UseAction(ActionType.GeneralAction, slot));
                            }
                        }
                        return (ManagerAvailable: true, Status: uint.MaxValue, Sent: false);
                    }

                    var status = actionManager->GetActionStatus(actionType, resolved.ActionId);
                    if (status != 0)
                        return (ManagerAvailable: true, Status: status, Sent: false);

                    var sent = actionManager->UseAction(
                        actionType,
                        resolved.ActionId,
                        0,
                        0,
                        ActionManager.UseActionMode.None,
                        0,
                        null);
                    return (ManagerAvailable: true, Status: 0u, Sent: sent);
                }
            }, ct).ConfigureAwait(false);

            if (!dispatch.ManagerAvailable)
            {
                const string reason = "游戏技能管理器不可用";
                _log.Warning($"[CraftActionExecutor] {request.Action} rejected: {reason}.");
                return CraftActionAttempt.Rejected(reason);
            }

            if (dispatch.Status != 0)
            {
                var reason = $"游戏提示该技能现在不能用（状态码 {dispatch.Status}）";
                _log.Warning($"[CraftActionExecutor] {request.Action} rejected before send: {reason}.");
                return CraftActionAttempt.Rejected(reason);
            }

            if (!dispatch.Sent)
            {
                _log.Warning($"[CraftActionExecutor] UseAction returned false for {request.Action} (id {(dutyId != 0 ? dutyId : resolved.ActionId)}).");
                return CraftActionAttempt.Rejected($"游戏拒绝了技能 {request.Action}（技能 ID {(dutyId != 0 ? dutyId : resolved.ActionId)}）");
            }

            _log.Information($"[CraftActionExecutor] Sent {request.Action} (id {(dutyId != 0 ? dutyId : resolved.ActionId)}, {resolved.Kind}) at step {request.ExpectedStepIndex}.");
            return CraftActionAttempt.Sent();
        }
        catch (Exception ex)
        {
            // A send whose outcome is unknown must never be retried.
            _log.Error(ex, $"[CraftActionExecutor] Indeterminate send for {request.Action}");
            return CraftActionAttempt.Indeterminate($"技能 {request.Action} 是否发出无法确认：{ex.Message}");
        }
    }

    /// <summary>
    /// Waits for the current crafting action animation to finish (ExecutingCraftingAction flag
    /// cleared). Used between actions to avoid animation-lock rejects.
    /// </summary>
    public async Task WaitForActionCompletionAsync(CancellationToken ct = default)
    {
        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(15);
        while (_condition[ConditionFlag.ExecutingCraftingAction])
        {
            ct.ThrowIfCancellationRequested();
            if (MonotonicClock.UtcNow > deadline)
                throw new TimeoutException("等待制作技能动画结束超时");
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Closes the finished craft session: waits until the finishing action ends and the game
    /// reaches either normal idle or the restartable PreparingToCraft state, then confirms that
    /// the synthesis UI disappeared. If the window stays open, it is left under player control.
    /// </summary>
    public async Task CloseCraftSessionAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(6);
        while (_condition[ConditionFlag.ExecutingCraftingAction]
               || CraftSessionStartPolicy.IsActiveCraftSession(
                   _condition[ConditionFlag.Crafting],
                   _condition[ConditionFlag.PreparingToCraft]))
        {
            ct.ThrowIfCancellationRequested();
            if (MonotonicClock.UtcNow > deadline)
            {
                _log.Warning(
                    "[CraftActionExecutor] Craft did not reach an idle-between state; "
                    + $"Crafting={_condition[ConditionFlag.Crafting]}, "
                    + $"Preparing={_condition[ConditionFlag.PreparingToCraft]}, "
                    + $"Executing={_condition[ConditionFlag.ExecutingCraftingAction]}. "
                    + "Leaving the session under player control.");
                return;
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        bool IsSynthesisVisible()
        {
            unsafe
            {
                var addon = _gameGui.GetAddonByName<AddonSynthesis>("Synthesis", 1);
                return addon != null && addon->IsVisible;
            }
        }

        var closeDeadline = MonotonicClock.UtcNow + CompletionConfirmTimeout;
        while (MonotonicClock.UtcNow < closeDeadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsSynthesisVisible())
                break;
            await Task.Delay(120, ct).ConfigureAwait(false);
        }

        if (IsSynthesisVisible())
            _log.Warning("[CraftActionExecutor] Synthesis window did not close by itself; leaving it under player control.");

        await TryCloseRecipeNoteAsync(ct).ConfigureAwait(false);
    }

    public CraftSnapshot GetCurrentState() => _stateObserver.GetCurrentState();

    public Task<CraftSnapshot> WaitForStateChangeAsync(
        long previousRevision,
        TimeSpan timeout,
        CancellationToken ct = default)
        => _stateObserver.WaitForStateChangeAsync(previousRevision, timeout, ct);

    private unsafe bool TryPressSynthesisButton()
    {
        var addon = _gameGui.GetAddonByName<AddonRecipeNote>("RecipeNote", 1);
        if (addon == null || !addon->IsVisible || !addon->IsReady)
            return false;

        // RecipeNote normal-craft button. The game's receive handler dereferences the event
        // data pointers, so a bare ReceiveEvent(ButtonClick, param, null, null) can crash;
        // the addon callback path (AtkValue array) is the safe, widely used route — Artisan
        // 4.0.5.18 fires FireCallback(8) for the normal craft button and (9) for quick synth
        // on the current client (clean-room cross-reference of its public source).
        var atkValue = new AtkValue { Type = AtkValueType.Int, Int = 8 };
        addon->FireCallback(1, &atkValue, true);
        return true;
    }

    private string? ValidateRequestAgainstObservation(
        CraftActionRequest request,
        CraftSnapshot current)
    {
        if (!current.IsAvailable)
            return current.ErrorMessage ?? "读不到制作状态";
        if (current.SessionId != request.ExpectedSessionId)
            return $"制作会话已变化（当前 {current.SessionId}，预期 {request.ExpectedSessionId}）";
        if (current.Revision != request.ExpectedRevision)
            return $"制作状态已刷新（当前 {current.Revision}，预期 {request.ExpectedRevision}）";
        if (current.Step is not { } step)
            return "当前没有进行中的制作步骤";
        if (step.Index != request.ExpectedStepIndex)
            return $"制作步数对不上（当前第 {step.Index} 步，预期第 {request.ExpectedStepIndex} 步）";
        if (step.Condition != request.ExpectedCondition)
            return $"制作状态（球色）对不上（当前 {step.Condition}，预期 {request.ExpectedCondition}）";
        if (step.RemainingCP != request.ExpectedRemainingCP)
            return $"制作力对不上（当前 {step.RemainingCP}，预期 {request.ExpectedRemainingCP}）";
        if (current.CanExecuteAction == false)
            return "当前制作状态不能执行技能";
        if (current.IsActionExecuting)
            return "上一个制作技能还在执行";
        if (request.ExpectedMappingFingerprint != _actionResolver.MappingFingerprint)
            return "技能对照表在发出前发生了变化";

        var observedFingerprint = CraftActionStateFingerprint.Compute(step);
        if (request.ExpectedActionStateFingerprint != observedFingerprint)
            return "制作状态在发出技能前发生了变化";
        return null;
    }

}
