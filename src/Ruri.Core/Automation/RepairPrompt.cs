using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Automation;

public enum RepairPromptKind
{
    /// <summary>Not a repair-all confirmation: never answered.</summary>
    Other,

    /// <summary>Repair everything with dark matter: the one self-repair confirms.</summary>
    SelfRepair,

    /// <summary>Repair everything for gil (an NPC's window): self-repair declines it.</summary>
    NpcRepair,
}

/// <summary>
/// Tells the repair window's own confirmations from any other yes/no window. The texts are the
/// client's Addon rows (2026-11 CN client: 863 要修理当前所有装备吗？消耗：…, 861 the same with 费用：…,
/// 17221 / 17229 the all-tabs versions); their first line identifies them.
/// </summary>
public static class RepairPrompt
{
    /// <summary>Addon rows of the repair-all confirmations.</summary>
    public static readonly IReadOnlyList<uint> AddonRows = [861, 863, 17221, 17229];

    /// <summary>First lines used when the sheet cannot be read.</summary>
    public static readonly IReadOnlyList<string> DefaultFirstLines =
        ["要修理当前所有装备吗？", "确定要接连将装备中、兵装库、物品分页内"];

    private const string GilCost = "费用";

    public static RepairPromptKind Classify(string? prompt, IEnumerable<string>? sheetTexts = null)
    {
        var text = Squeeze(prompt);
        if (text.Length == 0)
            return RepairPromptKind.Other;
        var known = (sheetTexts ?? []).Select(FirstLine).Where(static line => line.Length >= 6).ToArray();
        if (known.Length == 0)
            known = DefaultFirstLines.Select(FirstLine).ToArray();
        if (!known.Any(line => text.StartsWith(line, StringComparison.Ordinal)))
            return RepairPromptKind.Other;
        return text.Contains(GilCost, StringComparison.Ordinal) ? RepairPromptKind.NpcRepair : RepairPromptKind.SelfRepair;
    }

    private static string FirstLine(string? text)
        => Squeeze((text ?? string.Empty).Split('\n', '\r').FirstOrDefault(static line => !string.IsNullOrWhiteSpace(line)));

    private static string Squeeze(string? text)
        => new((text ?? string.Empty).Where(static c => !char.IsWhiteSpace(c)).ToArray());
}
