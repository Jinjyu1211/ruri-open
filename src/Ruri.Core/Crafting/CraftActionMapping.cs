using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Ruri.Core.Crafting;

public enum GameCraftActionKind
{
    Action,
    CraftAction,
}

/// <summary>
/// Normalized resource types used by the supported crafting rows. CraftAction.Cost is
/// implicitly CP; Action.PrimaryCostType uses the client EXD value for CP (8).
/// </summary>
public enum GameCraftActionResourceType : byte
{
    None = 0,
    CraftingPoints = 8,
}

/// <summary>A normalized Action or CraftAction sheet row used to build a job-specific map.</summary>
public sealed record GameCraftActionRow(
    uint RowId,
    string Name,
    uint ClassJobId,
    GameCraftActionKind Kind,
    byte ClassJobLevel,
    GameCraftActionResourceType ResourceCostType,
    ushort ResourceCostValue);

public readonly record struct ResolvedCraftAction(
    uint ActionId,
    GameCraftActionKind Kind,
    byte ClassJobLevel,
    GameCraftActionResourceType ResourceCostType,
    ushort ResourceCostValue);

public readonly record struct ResolvedCraftActionSnapshot(
    string MappingFingerprint,
    ResolvedCraftAction Action);

public readonly record struct CraftActionCatalogEntry(
    CraftAction Action,
    uint SeedActionId,
    GameCraftActionKind Kind,
    bool IsCanonical = true);

/// <summary>
/// Current-client seed rows for the Core logical-action catalog subset. The resolver uses the seed's
/// localized name only to find the equivalent row for each crafting job in the same local sheet.
/// Mapping availability is separate from solver/action usability, and these IDs are never sent directly.
/// </summary>
public static class CraftActionCatalog
{
    private static readonly CraftActionCatalogEntry[] CatalogEntries =
    [
        new(CraftAction.BasicSynthesis, 100001, GameCraftActionKind.CraftAction),
        new(CraftAction.CarefulSynthesis, 100203, GameCraftActionKind.CraftAction),
        new(CraftAction.CarefulSynthesis2, 100203, GameCraftActionKind.CraftAction, false),
        new(CraftAction.CarefulSynthesis3, 100203, GameCraftActionKind.CraftAction, false),
        new(CraftAction.RapidSynthesis, 100363, GameCraftActionKind.CraftAction),
        new(CraftAction.MuscleMemory, 100379, GameCraftActionKind.CraftAction),
        new(CraftAction.Groundwork, 100403, GameCraftActionKind.CraftAction),
        new(CraftAction.Groundwork2, 100403, GameCraftActionKind.CraftAction, false),
        new(CraftAction.IntensiveSynthesis, 100315, GameCraftActionKind.CraftAction),
        new(CraftAction.PrudentSynthesis, 100427, GameCraftActionKind.CraftAction),
        new(CraftAction.DelicateSynthesis, 100323, GameCraftActionKind.CraftAction),
        new(CraftAction.BasicTouch, 100002, GameCraftActionKind.CraftAction),
        new(CraftAction.StandardTouch, 100004, GameCraftActionKind.CraftAction),
        new(CraftAction.AdvancedTouch, 100411, GameCraftActionKind.CraftAction),
        new(CraftAction.HastyTouch, 100355, GameCraftActionKind.CraftAction),
        new(CraftAction.ByregotsBlessing, 100339, GameCraftActionKind.CraftAction),
        new(CraftAction.PreciseTouch, 100128, GameCraftActionKind.CraftAction),
        new(CraftAction.PrudentTouch, 100227, GameCraftActionKind.CraftAction),
        new(CraftAction.TrainedFinesse, 100435, GameCraftActionKind.CraftAction),
        new(CraftAction.Reflect, 100387, GameCraftActionKind.CraftAction),
        new(CraftAction.PreparatoryTouch, 100299, GameCraftActionKind.CraftAction),
        new(CraftAction.TrainedEye, 100283, GameCraftActionKind.CraftAction),
        new(CraftAction.RefinedTouch, 100443, GameCraftActionKind.CraftAction),
        new(CraftAction.DaringTouch, 100451, GameCraftActionKind.CraftAction),
        new(CraftAction.TricksOfTheTrade, 100371, GameCraftActionKind.CraftAction),
        new(CraftAction.MastersMend, 100003, GameCraftActionKind.CraftAction),
        new(CraftAction.WasteNot, 4631, GameCraftActionKind.Action),
        new(CraftAction.WasteNot2, 4639, GameCraftActionKind.Action),
        new(CraftAction.Manipulation, 4574, GameCraftActionKind.Action),
        new(CraftAction.ImmaculateMend, 100467, GameCraftActionKind.CraftAction),
        new(CraftAction.Veneration, 19297, GameCraftActionKind.Action),
        new(CraftAction.Innovation, 19004, GameCraftActionKind.Action),
        new(CraftAction.GreatStrides, 260, GameCraftActionKind.Action),
        new(CraftAction.QuickInnovation, 100459, GameCraftActionKind.CraftAction),
        new(CraftAction.Observe, 100010, GameCraftActionKind.CraftAction),
        new(CraftAction.CarefulObservation, 100395, GameCraftActionKind.CraftAction),
        new(CraftAction.FinalAppraisal, 19012, GameCraftActionKind.Action),
        new(CraftAction.HeartAndSoul, 100419, GameCraftActionKind.CraftAction),
        new(CraftAction.TrainedPerfection, 100475, GameCraftActionKind.CraftAction),
    ];

    private static readonly HashSet<CraftAction> ExplicitlyNonSendableActions =
    [
        CraftAction.None,
        CraftAction.FocusedSynthesis,
        CraftAction.PatientTouch,
        CraftAction.FocusedTouch,
        CraftAction.InnerQuiet,
        CraftAction.FocusedObserve,
        CraftAction.RemoveFinalAppraisal,
    ];

    // Solver inner loops call IsSupported per action per node; keep it a hash lookup.
    // Declared after CatalogEntries so static initialization order is safe.
    private static readonly HashSet<CraftAction> SupportedActions =
        CatalogEntries.Select(entry => entry.Action).ToHashSet();

    private static readonly HashSet<(CraftAction Action, GameCraftActionKind Kind)> SupportedActionKinds =
        CatalogEntries.Select(entry => (entry.Action, entry.Kind)).ToHashSet();

    public static IReadOnlyList<CraftActionCatalogEntry> Entries => CatalogEntries;

    public static bool IsSupported(CraftAction action)
        => action is CraftAction.SteadyHand or CraftAction.MaterialMiracle || SupportedActions.Contains(action);

    public static bool IsExpectedKind(CraftAction action, GameCraftActionKind kind)
        => SupportedActionKinds.Contains((action, kind));

    /// <summary>
    /// Actions retained for offline or legacy model compatibility that must not reach a live
    /// adapter until current-client data and behavior are added explicitly.
    /// </summary>
    public static bool IsExplicitlyNonSendable(CraftAction action)
        => ExplicitlyNonSendableActions.Contains(action);
}

/// <summary>Immutable, validated mapping between logical actions and current-client row IDs.</summary>
public sealed class CraftActionMap
{
    public const uint FirstCraftingJobId = 8;
    public const uint LastCraftingJobId = 15;

    private readonly Dictionary<(CraftAction Action, uint ClassJobId), ResolvedCraftAction> _forward;
    private readonly Dictionary<(uint ActionId, GameCraftActionKind Kind), CraftAction> _reverse;

    private CraftActionMap(
        Dictionary<(CraftAction Action, uint ClassJobId), ResolvedCraftAction> forward,
        Dictionary<(uint ActionId, GameCraftActionKind Kind), CraftAction> reverse,
        string fingerprint)
    {
        _forward = forward;
        _reverse = reverse;
        Fingerprint = fingerprint;
    }

    public int SupportedLogicalActionCount => CraftActionCatalog.Entries.Count;
    public string Fingerprint { get; }

    public static CraftActionMap Build(IEnumerable<GameCraftActionRow> sourceRows)
    {
        ArgumentNullException.ThrowIfNull(sourceRows);
        var rows = sourceRows.ToArray();
        var forward = new Dictionary<(CraftAction Action, uint ClassJobId), ResolvedCraftAction>();
        var reverse = new Dictionary<(uint ActionId, GameCraftActionKind Kind), CraftAction>();

        foreach (var seedGroup in CraftActionCatalog.Entries.GroupBy(
                     entry => (entry.SeedActionId, entry.Kind)))
        {
            var seedRows = rows.Where(row =>
                row.RowId == seedGroup.Key.SeedActionId && row.Kind == seedGroup.Key.Kind).ToArray();
            if (seedRows.Length != 1 || string.IsNullOrWhiteSpace(seedRows[0].Name))
            {
                throw new InvalidOperationException(
                    $"技能 {seedGroup.Key.Kind}:{seedGroup.Key.SeedActionId} 在游戏数据里找不到或不唯一");
            }

            var actionName = seedRows[0].Name.Trim();
            for (var classJobId = FirstCraftingJobId; classJobId <= LastCraftingJobId; classJobId++)
            {
                var matches = rows.Where(row =>
                    row.Kind == seedGroup.Key.Kind
                    && row.ClassJobId == classJobId
                    && string.Equals(row.Name?.Trim(), actionName, StringComparison.Ordinal)).ToArray();
                if (matches.Length != 1)
                {
                    throw new InvalidOperationException(
                        $"技能 {actionName} 在职业 {classJobId} 下对应了 {matches.Length} 个游戏技能");
                }

                var match = matches[0];
                ValidateMetadata(match, actionName);
                var resolved = new ResolvedCraftAction(
                    match.RowId,
                    seedGroup.Key.Kind,
                    match.ClassJobLevel,
                    match.ResourceCostType,
                    match.ResourceCostValue);
                foreach (var entry in seedGroup)
                    forward.Add((entry.Action, classJobId), resolved);

                var canonical = seedGroup.Single(entry => entry.IsCanonical).Action;
                if (!reverse.TryAdd((resolved.ActionId, resolved.Kind), canonical))
                {
                    throw new InvalidOperationException(
                        $"游戏技能 {resolved.Kind}:{resolved.ActionId} 对应了多个技能");
                }
            }
        }

        var fingerprintText = new StringBuilder();
        foreach (var mapping in forward.OrderBy(pair => pair.Key.Action).ThenBy(pair => pair.Key.ClassJobId))
        {
            fingerprintText
                .Append(((int)mapping.Key.Action).ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(mapping.Key.ClassJobId.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(((int)mapping.Value.Kind).ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(mapping.Value.ActionId.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(mapping.Value.ClassJobLevel.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(((byte)mapping.Value.ResourceCostType).ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(mapping.Value.ResourceCostValue.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        var fingerprint = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintText.ToString())));

        return new CraftActionMap(forward, reverse, fingerprint);
    }

    public bool TryResolve(
        CraftAction action,
        uint classJobId,
        out ResolvedCraftAction resolved)
        => _forward.TryGetValue((action, classJobId), out resolved);

    public bool TryResolveLogical(ResolvedCraftAction resolved, out CraftAction action)
        => _reverse.TryGetValue((resolved.ActionId, resolved.Kind), out action);

    public bool TryResolveLogical(uint actionId, out CraftAction action)
        => _reverse.TryGetValue(
            (actionId, actionId >= 100000
                ? GameCraftActionKind.CraftAction
                : GameCraftActionKind.Action),
            out action);

    private static void ValidateMetadata(GameCraftActionRow row, string actionName)
    {
        if (row.ClassJobLevel == 0)
        {
            throw new InvalidOperationException(
                $"技能 {actionName} 在职业 {row.ClassJobId} 下没有习得等级");
        }

        if (row.ResourceCostType is not (
                GameCraftActionResourceType.None or GameCraftActionResourceType.CraftingPoints))
        {
            throw new InvalidOperationException(
                $"技能 {actionName} 在职业 {row.ClassJobId} 下的消耗类型 {(byte)row.ResourceCostType} 不支持");
        }

        if (row.Kind == GameCraftActionKind.CraftAction
            && row.ResourceCostType != GameCraftActionResourceType.CraftingPoints)
        {
            throw new InvalidOperationException(
                $"技能 {actionName} 缺少制作力消耗");
        }

        if (row.ResourceCostType == GameCraftActionResourceType.None
            && row.ResourceCostValue != 0)
        {
            throw new InvalidOperationException(
                $"技能 {actionName} 有消耗但没写消耗类型");
        }
    }
}
