namespace Ruri.Core.Crafting;

public enum CraftResult
{
    InProgress,
    SucceededMaxQuality,
    SucceededSomeQuality,
    SucceededNoQualityReq,
    SucceededMetQualityReq,
    FailedDurability,
    FailedMinQuality,
    Cancelled,
    Unsolvable,
}
