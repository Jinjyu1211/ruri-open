using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Ruri.Quests.Offers;

/// <summary>Accept conditions that are not in the client sheets (Data/quest-offers.json).</summary>
public sealed class QuestOfferBook
{
    private const string Resource = "Ruri.Quests.Data.quest-offers.json";

    private QuestOfferBook(JsonElement root)
    {
        Previous = Lists(root, "previous");
        StartTown = Lists(root, "startTown")
            .SelectMany(static town => town.Value.Select(quest => (Quest: (ushort)quest, Town: (byte)town.Key)))
            .ToDictionary(static entry => entry.Quest, static entry => entry.Town);
        StartClassLocks = root.GetProperty("startClass").EnumerateObject().ToDictionary(
            static entry => Key(entry.Name),
            static entry => (AsStart: Set(entry.Value.GetProperty("lockedAsStart")), Otherwise: Set(entry.Value.GetProperty("lockedOtherwise"))));
        CloseToHome = Map(root, "closeToHome");
        Removed = Set(root.GetProperty("removed"));
        Exclusive = root.GetProperty("exclusive").EnumerateArray().Select(Set).ToArray();
        Delivery = Set(root.GetProperty("delivery"));
        Retainer = Set(root.GetProperty("retainer"));
        Mounts = Lists(root, "mounts");
        Achievements = Lists(root, "achievements");
        UnlockLinks = Map(root, "unlockLinks");
        Levels = Map(root, "levels");
        AethernetUnlock = Lists(root, "aethernetUnlock");
    }

    /// <summary>Prerequisites the game asks for in addition to the sheet.</summary>
    public IReadOnlyDictionary<uint, IReadOnlyList<uint>> Previous { get; }

    public IReadOnlyDictionary<ushort, byte> StartTown { get; }

    /// <summary>By starting class: quests a character with / without that start cannot get.</summary>
    public IReadOnlyDictionary<uint, (IReadOnlySet<uint> AsStart, IReadOnlySet<uint> Otherwise)> StartClassLocks { get; }

    /// <summary>First quest of a starting class.</summary>
    public IReadOnlyDictionary<uint, uint> CloseToHome { get; }

    public IReadOnlySet<uint> Removed { get; }

    public IReadOnlyList<IReadOnlySet<uint>> Exclusive { get; }

    /// <summary>Quests that ask for a postmoogle level.</summary>
    public IReadOnlySet<uint> Delivery { get; }

    public IReadOnlySet<uint> Retainer { get; }

    public IReadOnlyDictionary<uint, IReadOnlyList<uint>> Mounts { get; }

    public IReadOnlyDictionary<uint, IReadOnlyList<uint>> Achievements { get; }

    public IReadOnlyDictionary<uint, uint> UnlockLinks { get; }

    /// <summary>Levels that differ from the sheet.</summary>
    public IReadOnlyDictionary<uint, uint> Levels { get; }

    /// <summary>By main aetheryte: any of these quests opens the city's aethernet.</summary>
    public IReadOnlyDictionary<uint, IReadOnlyList<uint>> AethernetUnlock { get; }

    public static QuestOfferBook Load()
    {
        using var stream = typeof(QuestOfferBook).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidDataException($"找不到内置数据 {Resource}");
        using var document = JsonDocument.Parse(stream);
        return new QuestOfferBook(document.RootElement);
    }

    /// <summary>The offer with the conditions of this book added.</summary>
    public QuestOffer Complete(QuestOffer offer)
    {
        var extra = Previous.TryGetValue(offer.Id, out var added)
            ? added.Where(id => offer.Previous.All(known => known.Quest != id)).Select(static id => new QuestPrerequisite((ushort)id)).ToArray()
            : [];
        return offer with
        {
            Level = Levels.TryGetValue(offer.Id, out var level) ? (int)level : offer.Level,
            StartTown = StartTown.TryGetValue(offer.Id, out var town) ? town : offer.StartTown,
            Previous = extra.Length == 0 ? offer.Previous : [.. offer.Previous, .. extra],
        };
    }

    private static uint Key(string name) => uint.Parse(name, NumberStyles.None, CultureInfo.InvariantCulture);

    private static IReadOnlyList<uint> List(JsonElement value) => value.EnumerateArray().Select(static id => id.GetUInt32()).ToArray();

    private static IReadOnlySet<uint> Set(JsonElement value) => List(value).ToHashSet();

    private static IReadOnlyDictionary<uint, IReadOnlyList<uint>> Lists(JsonElement root, string name) =>
        root.GetProperty(name).EnumerateObject().ToDictionary(static entry => Key(entry.Name), static entry => List(entry.Value));

    private static IReadOnlyDictionary<uint, uint> Map(JsonElement root, string name) =>
        root.GetProperty(name).EnumerateObject().ToDictionary(static entry => Key(entry.Name), static entry => entry.Value.GetUInt32());
}
