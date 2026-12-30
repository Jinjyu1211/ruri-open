using System.Collections.Generic;
using System.Globalization;
using FFXIVClientStructs.FFXIV.Client.UI.Info;

namespace Ruri.Adapters.Dalamud;

/// <summary>Omni's answer does not mark mannequin offers; the game's own copy of the same search does.</summary>
public static class MarketBoardMannequins
{
    /// <summary>Listing ids of mannequin offers; empty when the game holds another item's search. Framework thread.</summary>
    public static unsafe IReadOnlySet<string> Read(uint itemId)
    {
        var result = new HashSet<string>();
        var proxy = InfoProxyItemSearch.Instance();
        if (proxy == null || proxy->SearchItemId != itemId)
            return result;
        var listings = proxy->Listings;
        var count = System.Math.Min((int)proxy->ListingCount, listings.Length);
        for (var i = 0; i < count; i++)
        {
            ref var listing = ref listings[i];
            if (listing.ItemId == itemId && listing.IsMannequin)
                result.Add(listing.ListingId.ToString(CultureInfo.InvariantCulture));
        }

        return result;
    }
}
