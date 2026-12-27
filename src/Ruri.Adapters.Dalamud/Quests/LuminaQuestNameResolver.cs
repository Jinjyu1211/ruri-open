using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Ruri.Quests;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>
/// Names of the quest data as rows of the running client. The ids come from <see cref="QuestNameTable"/>; a row that
/// this client does not have, or that stands in another territory, is unknown.
/// </summary>
public sealed class LuminaQuestNameResolver(ExcelModule excel, QuestNameTable table) : IQuestNameResolver
{
    private readonly ExcelModule _excel = excel ?? throw new ArgumentNullException(nameof(excel));
    private readonly QuestNameTable _table = table ?? throw new ArgumentNullException(nameof(table));

    public uint? Aetheryte(string name) => Check(_table.FindAetheryte(name))?.Id;

    public uint? AethernetShard(string name) => Check(_table.FindShard(name))?.Id;

    public uint? AethernetTerritory(string name) => Check(_table.FindShard(name))?.Territory;

    public IReadOnlyList<uint> ClassJobs(string name)
        => _table.ClassJobs(name).Where(id => _excel.GetSheet<ClassJob>().GetRowOrDefault(id) is { } row && !row.Name.IsEmpty).ToArray();

    public uint? Emote(string name)
        => _table.Emote(name) is { } id && _excel.GetSheet<Emote>().GetRowOrDefault(id) is { } row && !row.Name.IsEmpty ? id : null;

    public uint? Action(string name)
    {
        if (_table.Action(name) is not { } id)
            return null;
        var (row, general) = QuestActionId.Decode(id);
        var known = general
            ? _excel.GetSheet<GeneralAction>().GetRowOrDefault(row) is { } generalAction && !generalAction.Name.IsEmpty
            : _excel.GetSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(row) is { } action && !action.Name.IsEmpty;
        return known ? id : null;
    }

    public uint? Status(string name)
        => _table.Status(name) is { } id && _excel.GetSheet<Status>().GetRowOrDefault(id) is { } row && !row.Name.IsEmpty ? id : null;

    private QuestNamedAetheryte? Check(QuestNamedAetheryte? named)
    {
        if (named is not { } entry)
            return null;
        // The Firmament's crystals are not in the sheet.
        if (_table.IsFirmament(entry.Id))
            return entry;
        return _excel.GetSheet<Aetheryte>().GetRowOrDefault(entry.Id) is { } row && row.Territory.RowId == entry.Territory ? entry : null;
    }
}
