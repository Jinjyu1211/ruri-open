using System;
using System.Collections.Generic;

namespace Ruri.Quests.Dialogue;

/// <summary>One of the items a quest lets the player choose from.</summary>
/// <param name="VendorPrice">What a vendor pays for one, normal quality.</param>
/// <param name="Upgrade">
/// Item levels gained over the worn piece when the current job can wear it now; 0 or less = no gain;
/// null = not gear of the job, or not known.
/// </param>
public sealed record QuestRewardOption(uint ItemId, int Count, bool HighQuality, uint VendorPrice, int? Upgrade);

/// <summary>Choice of an optional reward: best gear upgrade, else what sells for most, else the first.</summary>
public static class QuestRewardChoice
{
    private const uint HighQualityOffset = 1_000_000;

    /// <summary>Index of the option to take, or -1 when there is nothing to choose.</summary>
    public static int Choose(IReadOnlyList<QuestRewardOption> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var best = -1;
        for (var i = 0; i < options.Count; i++)
        {
            if (options[i].Upgrade is > 0 && (best < 0 || options[i].Upgrade > options[best].Upgrade))
                best = i;
        }

        if (best >= 0)
            return best;
        for (var i = 0; i < options.Count; i++)
        {
            if (best < 0 || Worth(options[i]) > Worth(options[best]))
                best = i;
        }

        return best;
    }

    /// <summary>
    /// Index in the "choose one reward" window of the option to take, or -1 when the window shows nothing the quest
    /// lists (a window read wrongly is not answered). High quality items are shown with a million on top.
    /// </summary>
    public static int ChooseOffered(IReadOnlyList<uint> offered, IReadOnlyList<QuestRewardOption> options)
    {
        ArgumentNullException.ThrowIfNull(offered);
        ArgumentNullException.ThrowIfNull(options);
        var indices = new List<int>();
        var known = new List<QuestRewardOption>();
        for (var i = 0; i < offered.Count; i++)
        {
            if (Find(offered[i], options) is not { } option)
                continue;
            indices.Add(i);
            known.Add(option);
        }

        var choice = Choose(known);
        return choice < 0 ? -1 : indices[choice];
    }

    private static QuestRewardOption? Find(uint shown, IReadOnlyList<QuestRewardOption> options)
    {
        var highQuality = shown > HighQualityOffset;
        var item = highQuality ? shown - HighQualityOffset : shown;
        if (item == 0)
            return null;
        QuestRewardOption? found = null;
        foreach (var option in options)
        {
            if (option.ItemId != item)
                continue;
            // The quality only tells two options of the same item apart.
            if (option.HighQuality == highQuality)
                return option;
            found ??= option;
        }

        return found;
    }

    /// <summary>Vendors pay a tenth more for high quality.</summary>
    private static long Worth(QuestRewardOption option)
    {
        var price = (long)option.VendorPrice;
        if (option.HighQuality)
            price += price / 10;
        return price * Math.Max(1, option.Count);
    }
}
