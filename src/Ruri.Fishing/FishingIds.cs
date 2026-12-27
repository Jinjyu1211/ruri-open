namespace Ruri.Fishing;

/// <summary>Fisher action ids (Action sheet rows).</summary>
public static class FishingActions
{
    public const uint Cast = 289;
    public const uint Quit = 299;
    public const uint Hook = 296;
    public const uint Mooch = 297;
    public const uint MoochII = 268;
    public const uint Patience = 4102;
    public const uint PatienceII = 4106;
    public const uint PrecisionHookset = 4179;
    public const uint PowerfulHookset = 4103;
    public const uint DoubleHook = 269;
    public const uint TripleHook = 27523;
    public const uint Chum = 4104;
    public const uint Collect = 4101;
    public const uint ThaliaksFavor = 26804;
    public const uint PrizeCatch = 26806;
    public const uint IdenticalCast = 4596;
    public const uint Rest = 37047;
    public const uint AmbitiousLure = 37594;
    public const uint ModestLure = 37595;
    public const uint SurfaceSlap = 4595;
    public const uint Gig = 7632;
    public const uint NaturesBounty = 7909;

    /// <summary>聚精鱼眼: wider hit zone for the rest of the window (2 Angler's Art).</summary>
    public const uint VitalSight = 26870;

    /// <summary>闭气: lowers the fish's wariness (300 GP).</summary>
    public const uint BaitedBreath = 26871;

    /// <summary>电水流: catches every fish on screen once per window, after a chain of 10.</summary>
    public const uint ElectricCurrent = 26872;
    public const uint Snagging = 4100;
    public const uint FishEyes = 4105;

    /// <summary>
    /// 华丽提钩 (Cosmic Exploration). The CN client has two rows with this name; 41278 is the one
    /// AutoHook uses, 42068 is a second variant. A hook override tries the passed one, then the other.
    /// </summary>
    public const uint StellarHook = 41278;
    public const uint StellarHookAlt = 42068;
}

public static class FishingQuests
{
    /// <summary>刺鱼的方法 (FSH 61): the UnlockLink of every spearfishing action, rewards the 渔叉.</summary>
    public const uint Spearfishing = 68458;
}

/// <summary>Fisher status ids (Status sheet rows).</summary>
public static class FishingStatuses
{
    public const uint FishersIntuition = 568;
    public const uint AnglersFortune = 850;
    public const uint AnglersArt = 2778;
    public const uint Chum = 763;
    public const uint CollectorsGlove = 805;
    public const uint IdenticalCast = 1804;
    public const uint SurfaceSlap = 1803;
    public const uint PrizeCatch = 2780;
    public const uint MakeshiftBait = 2779;
    public const uint AmbitiousLure = 3972;
    public const uint ModestLure = 3973;
    public const uint NaturesBounty = 1171;
    public const uint VitalSight = 2783;
    public const uint Snagging = 761;
    public const uint FishEyes = 762;
}

public static class FishingItems
{
    /// <summary>渔叉, the Fisher's only off-hand tool (Item sheet, CN client 2026.11.03); without one LogMessage 3574 refuses.</summary>
    public const uint SpearGig = 17726;

    /// <summary>Versatile Lure: catches anything a regular bait can, used when the listed bait is missing.</summary>
    public const uint VersatileLure = 29717;

    /// <summary>Cordials in preferred use order with the GP they restore (HQ ids are +1,000,000).</summary>
    public static readonly (uint ItemId, int Gp)[] Cordials =
    [
        (12669, 400),    // Hi-Cordial
        (1006141, 350),  // Cordial (HQ)
        (6141, 300),     // Cordial
        (1016911, 200),  // Watered Cordial (HQ)
        (16911, 150),    // Watered Cordial
    ];
}
