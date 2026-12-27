namespace Ruri.Quests.Steps.Shared;

/// <summary>Order of the shared parts of a step.</summary>
public static class QuestStepOrder
{
    public const int AlliedMount = 10;
    public const int GatheringWindow = 20;
    public const int CleanUpOtherQuests = 30;
    public const int SkipCheck = 40;
    public const int RedeemRewards = 50;
    public const int SwitchClass = 60;

    /// <summary>Upstream does this inside the interaction; here it comes before the travel.</summary>
    public const int AcceptJob = 65;
    public const int Gearset = 70;
    public const int AetheryteShortcut = 110;
    public const int Gather = 120;
    public const int AethernetShortcut = 130;
    public const int StartDelay = 140;
    public const int Move = 150;
    public const int Craft = 350;
    public const int Fish = 360;
    public const int WaitAtEnd = 390;
}
