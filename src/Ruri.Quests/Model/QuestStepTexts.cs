namespace Ruri.Quests.Model;

/// <summary>What a step does, for the player.</summary>
public static class QuestStepTexts
{
    public static string Of(QuestStepType? type) => type switch
    {
        QuestStepType.Interact => "对话或调查",
        QuestStepType.AcceptQuest => "接任务",
        QuestStepType.CompleteQuest => "交任务",
        QuestStepType.WalkTo => "赶路",
        QuestStepType.Combat => "战斗",
        QuestStepType.UseItem => "使用物品",
        QuestStepType.Craft => "制作",
        QuestStepType.Action => "使用技能",
        QuestStepType.SinglePlayerDuty => "单人任务战斗",
        QuestStepType.Gather => "采集",
        QuestStepType.Duty => "副本",
        QuestStepType.Emote => "做情感动作",
        QuestStepType.Jump => "跳跃",
        QuestStepType.AttuneAethernetShard => "交感城内以太之晶",
        QuestStepType.AttuneAetheryte => "交感以太之光",
        QuestStepType.AttuneAetherCurrent => "交感风脉泉",
        QuestStepType.EquipItem => "换装备",
        QuestStepType.WaitForNpcAtPosition => "等 NPC 过来",
        QuestStepType.PurchaseItem => "买东西",
        QuestStepType.SwitchClass => "换职业",
        QuestStepType.UnlockTaxiStand => "登记陆行鸟房",
        QuestStepType.Say => "说话",
        QuestStepType.EquipRecommended => "换上最强装备",
        QuestStepType.UpdateGearset => "更新套装",
        QuestStepType.Instruction => "要你来的步骤",
        QuestStepType.CreateGearset => "保存套装",
        QuestStepType.Snipe => "狙击",
        QuestStepType.Fish => "钓鱼",
        QuestStepType.WaitForManualProgress => "等你推进",
        QuestStepType.Dive => "潜水",
        QuestStepType.RegisterFreeOrFavoredAetheryte => "登记以太之光",
        QuestStepType.StatusOff => "去掉状态",
        QuestStepType.UnequipItem => "脱下装备",
        QuestStepType.CleanUpOtherQuests => "整理别的任务",
        _ => "准备",
    };
}
