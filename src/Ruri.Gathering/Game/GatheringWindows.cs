using System.Buffers.Binary;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Gathering.Runtime;

namespace Ruri.Gathering.Game;

/// <summary>
/// Reads the native gathering windows into plain snapshots. Layout (AtkValues indices of the
/// current client): "Gathering" holds 8 item slots of 11 values starting at index 5, hidden
/// slot flags at 98 and integrity at 109/110; "GatheringMasterpiece" holds the collectable
/// state (collectability 13/14, action gains 48-51, integrity 62/63, reward thresholds 65-67).
/// </summary>
internal static unsafe class GatheringWindows
{
    public const string GatheringAddon   = "Gathering";
    public const string MasterpieceAddon = "GatheringMasterpiece";

    private const int SlotStart  = 5;
    private const int SlotStride = 11;
    private const int SlotCount  = 8;

    public static GatheringSnapshot? ReadGathering(AtkUnitBase* addon)
    {
        if (addon == null || addon->AtkValuesCount <= 110 || !addon->IsReady)
            return null;

        var chances = Swap(GameClient.ReadUInt(addon, 1), GameClient.ReadUInt(addon, 2));
        var hidden  = GameClient.ReadUInt(addon, 98) ?? 0;
        var slots   = new GatheringSlot[SlotCount];
        for (var i = 0; i < SlotCount; i++)
        {
            var b      = SlotStart + i * SlotStride;
            var itemId = GameClient.ReadUInt(addon, b + 1) ?? 0;
            var flags  = GameClient.ReadUInt(addon, b + 5) ?? 0;
            var buffs  = GameClient.ReadUInt(addon, b + 7) ?? 0;
            slots[i] = new GatheringSlot(
                i,
                itemId,
                Chance: (sbyte)((chances >> (i * 8)) & 0xFF),
                YieldBonus: (sbyte)(buffs & 0xFF),
                BoonChance: (sbyte)((buffs >> 8) & 0xFF),
                HasBonus: (flags & 4) != 0,
                NeedsPerception: (flags & 1) != 0,
                Hidden: (hidden & (1u << i)) != 0,
                Collectable: GameClient.ReadUInt(addon, b + 10) == 2);
        }

        return new GatheringSnapshot(
            slots,
            IntegrityRemaining: (int)(GameClient.ReadUInt(addon, 109) ?? 0),
            IntegrityMax: (int)(GameClient.ReadUInt(addon, 110) ?? 0));
    }

    public static CollectableSnapshot? ReadMasterpiece(AtkUnitBase* addon)
    {
        if (addon == null || addon->AtkValuesCount <= 67 || !addon->IsReady)
            return null;

        int Read(int index) => (int)(GameClient.ReadUInt(addon, index) ?? 0);
        return new CollectableSnapshot(
            ItemId: (uint)Read(2),
            Collectability: Read(13),
            MaxCollectability: Read(14),
            Integrity: Read(62),
            MaxIntegrity: Read(63),
            ScourGain: Read(48),
            BrazenMin: Read(49),
            BrazenMax: Read(50),
            MeticulousGain: Read(51),
            LowThreshold: Read(65),
            MidThreshold: Read(66),
            HighThreshold: Read(67));
    }

    /// <summary>Gathers the item in <paramref name="slotIndex"/>.</summary>
    public static void GatherSlot(AtkUnitBase* addon, int slotIndex)
        => GameClient.FireCallback(addon, true, slotIndex, 0);

    /// <summary>Closes a gathering window (the same as pressing the close button).</summary>
    public static void Close(AtkUnitBase* addon)
        => GameClient.FireCallback(addon, true, -1);

    // The chance bytes are stored big-endian in one of two values depending on the client build.
    private static uint Swap(uint? first, uint? second)
    {
        var raw = first is { } a && a != 0 && a != uint.MaxValue ? a : second ?? 0;
        return BinaryPrimitives.ReverseEndianness(raw);
    }
}
