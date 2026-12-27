namespace Ruri.Core.Market;

/// <summary>World range allowed when obtaining market-board materials.</summary>
public enum MarketPurchaseScope
{
    /// <summary>Only use listings on the world where the player currently is.</summary>
    CurrentWorld,

    /// <summary>Choose the lowest-cost listing world in the current data center.</summary>
    SameDataCenter,
}
