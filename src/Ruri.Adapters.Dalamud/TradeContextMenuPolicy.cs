using System;
using System.Collections.Generic;

namespace Ruri.Adapters.Dalamud;

/// <summary>Pure decisions used by the game-thread trade context-menu path.</summary>
internal static class TradeContextMenuPolicy
{
    /// <summary>Localized label used by the CN client for the inventory trade action.</summary>
    public const string TradeLabel = "交易";

    public static int FindTradeEntryIndex(IEnumerable<string> labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        var index = 0;
        foreach (var label in labels)
        {
            if (string.Equals(label?.Trim(), TradeLabel, StringComparison.Ordinal))
                return index;
            index++;
        }

        return -1;
    }

    /// <summary>
    /// A stack can open the quantity dialog even when the requested amount is one.
    /// A partial stack is the one case where the dialog is mandatory; full-stack
    /// trades are handled opportunistically because the client may place them
    /// directly depending on the item/context-menu path.
    /// </summary>
    public static bool NeedsQuantityInput(int requested, int available)
        => requested > 0 && available > requested;
}
