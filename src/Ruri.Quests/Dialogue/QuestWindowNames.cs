namespace Ruri.Quests.Dialogue;

/// <summary>What the player calls a game window.</summary>
public static class QuestWindowNames
{
    public static string Of(string addon) => addon switch
    {
        "Talk" => "对话窗口",
        "SelectYesno" => "确认框",
        "SelectString" or "SelectIconString" or "CutSceneSelectString" => "选项窗口",
        "JournalAccept" => "接受任务的窗口",
        "JournalResult" => "完成任务的窗口",
        "JournalRewardItem" => "选择奖励的窗口",
        "Request" => "上交物品的窗口",
        "Shop" => "商店",
        "GrandCompanyExchange" => "军票商店",
        "ShopExchangeItem" or "ShopExchangeCurrency" or "ShopExchangeItemDialog" or "ShopExchangeCurrencyDialog" => "兑换商店",
        "BankaCraftworksSupply" or "SharlayanCraftworksSupply" => "交纳窗口",
        "PointMenu" => "选择位置的窗口",
        "HousingSelectBlock" => "住宅区列表",
        "DifficultySelectYesNo" => "选择难度的窗口",
        "InputString" => "输入文字的窗口",
        _ => "游戏窗口",
    };
}
