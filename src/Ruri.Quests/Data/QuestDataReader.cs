using System.Collections.Generic;
using System.Text.Json;
using Ruri.Quests.Model;

namespace Ruri.Quests.Data;

/// <summary>Strict reader of the quest facts: unknown keys and values are errors.</summary>
internal static class QuestDataReader
{
    private const int VariableCount = QuestVariableCount.Value;

    public static QuestPath ReadQuest(string key, JsonElement element)
    {
        if (!QuestElementId.TryParse(key, out var id))
            throw new QuestDataException($"{key} 不是有效的任务编号");
        var reader = new JsonObjectReader(element, string.Empty);
        var path = new QuestPath
        {
            Id = id,
            NameEn = reader.RequireText("nameEn"),
            Group = reader.RequireText("group"),
            Disabled = reader.Bool("disabled") ?? false,
            Interruptible = reader.Bool("interruptible"),
            Sequences = reader.RequireList("questSequence", ReadSequence),
        };
        reader.Finish();
        var previous = -1;
        foreach (var sequence in path.Sequences)
        {
            if (sequence.Sequence <= previous)
                throw new QuestDataException("questSequence：序列没有按顺序排列或有重复");
            previous = sequence.Sequence;
        }
        return path;
    }

    public static QuestGatheringPoint ReadGatheringPoint(string key, JsonElement element)
    {
        if (!uint.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
            throw new QuestDataException($"{key} 不是有效的采集点编号");
        var reader = new JsonObjectReader(element, string.Empty);
        var point = new QuestGatheringPoint
        {
            Id = id,
            NameEn = reader.RequireText("nameEn"),
            Group = reader.RequireText("group"),
            Steps = reader.RequireList("steps", ReadStep),
            FlyBetweenNodes = reader.Bool("flyBetweenNodes"),
            ExtraQuestItems = reader.UInts("extraQuestItems"),
            Groups = reader.RequireList("groups", ReadGroup),
        };
        reader.Finish();
        return point;
    }

    private static QuestSequence ReadSequence(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var sequence = reader.RequireInt("sequence");
        if (sequence is < 0 or > 255)
            throw new QuestDataException($"{path}.sequence：{sequence} 超出范围");
        var hasSteps = reader.Take("steps", out var steps);
        IReadOnlyList<QuestStep> list = hasSteps ? JsonObjectReader.ReadList(steps, $"{path}.steps", ReadStep) : [];
        reader.Finish();
        return new QuestSequence(sequence, list, hasSteps);
    }

    private static QuestStep ReadStep(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var step = new QuestStep
        {
            Type = reader.RequireEnum<QuestStepType>("type"),
            Territory = reader.RequireUInt("territory"),
            Target = reader.UInt("target"),
            Position = reader.Vector("position"),
            TargetTerritory = reader.UInt("targetTerritory"),
            StopDistance = reader.Float("stopDistance"),
            NpcWaitDistance = reader.Float("npcWaitDistance"),
            DelaySecondsAtStart = reader.Float("delaySecondsAtStart"),
            Fly = reader.Bool("fly"),
            Land = reader.Bool("land") ?? false,
            Mount = reader.Bool("mount"),
            Sprint = reader.Bool("sprint"),
            DisableNavmesh = reader.Bool("disableNavmesh"),
            RestartNavigationIfCancelled = reader.Bool("restartNavigationIfCancelled"),
            IgnoreDistanceToObject = reader.Bool("ignoreDistanceToObject") ?? false,
            Disabled = reader.Bool("disabled") ?? false,
            AetheryteShortcut = reader.Text("aetheryteShortcut"),
            AethernetShortcut = reader.Nested("aethernetShortcut", ReadAethernet),
            Aetheryte = reader.Text("aetheryte"),
            AethernetShard = reader.Text("aethernetShard"),
            AetherCurrentId = reader.UInt("aetherCurrentId"),
            TaxiStandId = reader.UInt("taxiStandId"),
            ItemId = reader.UInt("itemId"),
            ItemCount = reader.Int("itemCount"),
            ItemQuality = reader.Enum<QuestItemQuality>("itemQuality"),
            AllowHighQuality = reader.Bool("allowHighQuality") ?? false,
            GroundTarget = reader.Bool("groundTarget") ?? false,
            Action = reader.Text("action"),
            Emote = reader.Text("emote"),
            Status = reader.Text("status"),
            ChatMessage = reader.Nested("chatMessage", ReadChatMessage),
            EnemySpawnType = reader.Enum<QuestEnemySpawnType>("enemySpawnType"),
            KillEnemyDataIds = reader.UInts("killEnemyDataIds"),
            ComplexCombatData = reader.List("complexCombatData", ReadCombatTarget),
            CombatItemUse = reader.Nested("combatItemUse", ReadCombatItemUse),
            CombatDelaySecondsAtStart = reader.Float("combatDelaySecondsAtStart"),
            JumpDestination = reader.Nested("jumpDestination", ReadJump),
            DutyOptions = reader.Nested("dutyOptions", ReadDuty),
            SinglePlayerDutyOptions = reader.Nested("singlePlayerDutyOptions", ReadSinglePlayerDuty),
            PurchaseMenu = reader.Nested("purchaseMenu", ReadPurchaseMenu),
            DialogueChoices = reader.List("dialogueChoices", ReadDialogueChoice),
            PointMenuChoices = reader.Ints("pointMenuChoices"),
            PickUpQuestId = reader.UInt("pickUpQuestId"),
            PickUpItemId = reader.UInt("pickUpItemId"),
            NextQuestId = reader.UInt("nextQuestId"),
            ItemsToGather = reader.List("itemsToGather", ReadGatherItem),
            GatheringPoint = reader.UInt("gatheringPoint"),
            TargetClass = reader.Text("targetClass"),
            RequiredQuestAcceptedJob = reader.Texts("requiredQuestAcceptedJob"),
            RequiredCurrentJob = reader.Texts("requiredCurrentJob"),
            CompletionFlags = reader.Nested("completionQuestVariablesFlags", ReadFlags),
            RequiredQuestVariables = reader.Nested("requiredQuestVariables", ReadVariables),
            SkipConditions = reader.Nested("skipConditions", ReadSkipConditions),
        };
        reader.Finish();
        return step;
    }

    private static QuestAethernetShortcut ReadAethernet(JsonElement element, string path)
    {
        var names = JsonObjectReader.ReadList(element, path, JsonObjectReader.AsText);
        return names.Length == 2
            ? new QuestAethernetShortcut(names[0], names[1])
            : throw new QuestDataException($"{path}：以太网应有起点和终点两项");
    }

    private static QuestChatMessage ReadChatMessage(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var message = new QuestChatMessage(reader.RequireText("key"));
        reader.Finish();
        return message;
    }

    private static QuestCombatTarget ReadCombatTarget(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var target = new QuestCombatTarget
        {
            Target = reader.RequireUInt("target"),
            NameId = reader.UInt("nameId"),
            MinimumKillCount = reader.Int("minimumKillCount"),
            RewardItemId = reader.UInt("rewardItemId"),
            RewardItemCount = reader.Int("rewardItemCount"),
            ItemId = reader.UInt("itemId"),
            ItemUseHealthMaxPercent = reader.Int("itemUseHealthMaxPercent"),
            IgnoreQuestMarker = reader.Bool("ignoreQuestMarker") ?? false,
            CompletionFlags = reader.Nested("completionQuestVariablesFlags", ReadFlags),
        };
        reader.Finish();
        return target;
    }

    private static QuestCombatItemUse ReadCombatItemUse(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var use = new QuestCombatItemUse(
            reader.RequireUInt("itemId"),
            reader.RequireEnum<QuestCombatItemCondition>("condition"),
            reader.Int("value"));
        reader.Finish();
        return use;
    }

    private static QuestJumpDestination ReadJump(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var jump = new QuestJumpDestination
        {
            Position = reader.RequireVector("position"),
            Type = reader.Enum<QuestJumpType>("type"),
            StopDistance = reader.Float("stopDistance"),
            DelaySeconds = reader.Float("delaySeconds"),
            Territory = reader.UInt("territory"),
            Target = reader.UInt("target"),
        };
        reader.Finish();
        return jump;
    }

    private static QuestDutyOptions ReadDuty(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var duty = new QuestDutyOptions
        {
            ContentFinderConditionId = reader.RequireUInt("contentFinderConditionId"),
            Enabled = reader.Bool("enabled"),
            LowPriority = reader.Bool("lowPriority") ?? false,
            Notes = reader.Texts("notes"),
            TestedAutoDutyVersion = reader.Text("testedAutoDutyVersion"),
            TestedBossModVersion = reader.Text("testedBossModVersion"),
        };
        reader.Finish();
        return duty;
    }

    private static QuestSinglePlayerDutyOptions ReadSinglePlayerDuty(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var duty = new QuestSinglePlayerDutyOptions
        {
            Enabled = reader.Bool("enabled"),
            Index = reader.Int("index"),
            Target = reader.UInt("target"),
            Notes = reader.Texts("notes"),
            TestedBossModVersion = reader.Text("testedBossModVersion"),
        };
        reader.Finish();
        return duty;
    }

    private static QuestPurchaseMenu ReadPurchaseMenu(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var menu = new QuestPurchaseMenu(reader.RequireText("excelSheet"), reader.RequireUInt("key"));
        reader.Finish();
        return menu;
    }

    private static QuestDialogueChoice ReadDialogueChoice(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var choice = new QuestDialogueChoice
        {
            Type = reader.RequireEnum<QuestDialogueChoiceType>("type"),
            ExcelSheet = reader.Text("excelSheet"),
            Prompt = ReadTextRef(reader, "prompt"),
            PromptIsRegularExpression = reader.Bool("promptIsRegularExpression") ?? false,
            Answer = ReadTextRef(reader, "answer"),
            AnswerIsRegularExpression = reader.Bool("answerIsRegularExpression") ?? false,
            Yes = reader.Bool("yes"),
            Target = reader.UInt("target"),
            SpecialCondition = reader.Enum<QuestDialogueSpecialCondition>("specialCondition"),
        };
        reader.Finish();
        return choice;
    }

    private static QuestTextRef ReadTextRef(JsonObjectReader reader, string name)
    {
        if (!reader.Take(name, out var element) || element.ValueKind == JsonValueKind.Null)
            return default;
        return element.ValueKind == JsonValueKind.Number
            ? new QuestTextRef(null, JsonObjectReader.AsUInt(element, reader.At(name)))
            : new QuestTextRef(JsonObjectReader.AsText(element, reader.At(name)), null);
    }

    private static QuestGatherItem ReadGatherItem(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var item = new QuestGatherItem
        {
            ItemId = reader.RequireUInt("itemId"),
            ItemCount = reader.RequireInt("itemCount"),
            Collectability = reader.Int("collectability"),
            FishingOptions = reader.Nested("fishingOptions", ReadFishing),
        };
        reader.Finish();
        return item;
    }

    private static QuestFishingOptions ReadFishing(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var options = new QuestFishingOptions(
            reader.RequireUInt("baitId"),
            reader.Nested("hookType", ReadHookTypes),
            reader.Text("preset"));
        reader.Finish();
        return options;
    }

    private static QuestHookTypes ReadHookTypes(JsonElement element, string path)
    {
        var outer = new JsonObjectReader(element, path);
        var reader = new JsonObjectReader(outer.Require("normal"), outer.At("normal"));
        outer.Finish();
        var hooks = new QuestHookTypes(
            reader.Bool("weak") ?? false,
            reader.Bool("strong") ?? false,
            reader.Bool("legendary") ?? false);
        reader.Finish();
        return hooks;
    }

    private static IReadOnlyList<QuestVariableFlag?> ReadFlags(JsonElement element, string path) =>
        RequireSix(JsonObjectReader.ReadList(element, path, ReadFlag), path);

    private static QuestVariableFlag? ReadFlag(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Null)
            return null;
        if (element.ValueKind == JsonValueKind.Number)
            return QuestVariableFlag.FromByte(AsByte(element, path, byte.MaxValue));
        var reader = new JsonObjectReader(element, path);
        var high = ReadNibble(reader, "high");
        var low = ReadNibble(reader, "low");
        var mode = reader.Enum<QuestFlagMode>("mode") ?? QuestFlagMode.Bits;
        reader.Finish();
        if (high is null && low is null)
            throw new QuestDataException($"{path}：没有高位也没有低位");
        return new QuestVariableFlag(high, low, mode);
    }

    private static IReadOnlyList<IReadOnlyList<QuestVariableValue>?> ReadVariables(JsonElement element, string path) =>
        RequireSix(JsonObjectReader.ReadList(element, path, ReadAlternatives), path);

    private static IReadOnlyList<QuestVariableValue>? ReadAlternatives(JsonElement element, string path) =>
        element.ValueKind == JsonValueKind.Null ? null : JsonObjectReader.ReadList(element, path, ReadVariableValue);

    private static QuestVariableValue ReadVariableValue(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Number)
            return QuestVariableValue.FromByte(AsByte(element, path, byte.MaxValue));
        var reader = new JsonObjectReader(element, path);
        var high = ReadNibble(reader, "high");
        var low = ReadNibble(reader, "low");
        reader.Finish();
        if (high is null && low is null)
            throw new QuestDataException($"{path}：没有高位也没有低位");
        return new QuestVariableValue(high, low);
    }

    private static QuestSkipConditions ReadSkipConditions(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var conditions = new QuestSkipConditions
        {
            StepIf = reader.Nested("stepIf", ReadSkipCondition),
            AetheryteShortcutIf = reader.Nested("aetheryteShortcutIf", ReadSkipCondition),
            AethernetShortcutIf = reader.Nested("aethernetShortcutIf", ReadSkipCondition),
        };
        reader.Finish();
        return conditions;
    }

    private static QuestSkipCondition ReadSkipCondition(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var condition = new QuestSkipCondition
        {
            Never = reader.Bool("never") ?? false,
            InTerritory = reader.UInts("inTerritory"),
            NotInTerritory = reader.UInts("notInTerritory"),
            InSameTerritory = reader.Bool("inSameTerritory"),
            NearPosition = reader.Nested("nearPosition", ReadNearPosition),
            NotNearPosition = reader.Nested("notNearPosition", ReadNearPosition),
            ItemNotInInventory = ReadItemCondition(reader),
            Flying = reader.Enum<QuestLockState>("flying"),
            Chocobo = reader.Enum<QuestLockState>("chocobo"),
            Diving = reader.Bool("diving"),
            NotTargetable = reader.Bool("notTargetable") ?? false,
            NotNamePlateIconId = reader.UInts("notNamePlateIconId"),
            AetheryteUnlocked = reader.Text("aetheryteUnlocked"),
            AetheryteLocked = reader.Text("aetheryteLocked"),
            QuestsAccepted = reader.UInts("questsAccepted"),
            QuestsCompleted = reader.UInts("questsCompleted"),
            DutiesUnlocked = reader.UInts("dutiesUnlocked"),
            DutiesCompleted = reader.UInts("dutiesCompleted"),
            CompletionFlags = reader.Nested("completionQuestVariablesFlags", ReadFlags),
            RequiredQuestVariablesNotMet = reader.Bool("requiredQuestVariablesNotMet") ?? false,
            ExtraCondition = reader.Enum<QuestExtraCondition>("extraCondition"),
        };
        reader.Finish();
        return condition;
    }

    private static bool? ReadItemCondition(JsonObjectReader parent)
    {
        if (!parent.Take("item", out var element))
            return null;
        var reader = new JsonObjectReader(element, parent.At("item"));
        var value = reader.Bool("notInInventory") ?? throw new QuestDataException($"{reader.Path}：缺少字段 notInInventory");
        reader.Finish();
        return value;
    }

    private static QuestNearPosition ReadNearPosition(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var near = new QuestNearPosition(
            reader.RequireVector("position"),
            reader.RequireUInt("territory"),
            reader.RequireFloat("maximumDistance"));
        reader.Finish();
        return near;
    }

    private static QuestGatheringGroup ReadGroup(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var group = new QuestGatheringGroup(reader.RequireList("nodes", ReadNode));
        reader.Finish();
        return group;
    }

    private static QuestGatheringNode ReadNode(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var node = new QuestGatheringNode(
            reader.RequireUInt("target"),
            reader.Bool("fly"),
            reader.RequireList("locations", ReadLocation));
        reader.Finish();
        return node;
    }

    private static QuestGatheringLocation ReadLocation(JsonElement element, string path)
    {
        var reader = new JsonObjectReader(element, path);
        var location = new QuestGatheringLocation(
            reader.RequireVector("position"),
            reader.Int("minimumAngle"),
            reader.Int("maximumAngle"),
            reader.Float("minimumDistance"),
            reader.Float("maximumDistance"));
        reader.Finish();
        return location;
    }

    private static byte? ReadNibble(JsonObjectReader reader, string name) =>
        reader.Take(name, out var element) ? AsByte(element, reader.At(name), 15) : null;

    private static byte AsByte(JsonElement element, string path, byte maximum)
    {
        var value = JsonObjectReader.AsUInt(element, path);
        return value <= maximum ? (byte)value : throw new QuestDataException($"{path}：{value} 超出范围");
    }

    private static T[] RequireSix<T>(T[] list, string path) => list.Length == VariableCount
        ? list
        : throw new QuestDataException($"{path}：任务变量应有 {VariableCount} 项");
}
