using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;
using Ruri.Quests.Dialogue;
using Ruri.Quests.Model;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>
/// Texts of the running client. Dialogue sheets (quest/, custom/, opening/, transport/ …) have the
/// key in column 0 and the text in column 1. The CN client has every text the quest data names
/// except one empty question of quest 264 (checked offline 2026-11-23).
/// </summary>
public sealed class LuminaQuestTextSource : IQuestTextSource
{
    private readonly IDataManager _data;
    private readonly ISeStringEvaluator? _evaluator;
    private readonly IPluginLog _log;
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, uint>> _keys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<uint, IReadOnlyList<QuestWarpText>> _warps = [];
    private readonly ConcurrentDictionary<(string Sheet, uint Row), QuestGameText> _rows = new();
    private readonly ConcurrentDictionary<string, byte> _reported = new(StringComparer.Ordinal);

    public LuminaQuestTextSource(IDataManager data, ISeStringEvaluator? evaluator, IPluginLog log)
    {
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _evaluator = evaluator;
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public string? QuestSheet(QuestElementId quest)
        => QuestRow(quest)?.Id.ExtractText() is { Length: > 0 } id ? $"quest/{quest.Value / 100:000}/{id}" : null;

    public string? QuestName(QuestElementId quest)
        => QuestRow(quest)?.Name is { } name && GameTextReader.SheetText(name) is { Length: > 0 } text ? text : null;

    public QuestGameText? Key(string sheet, string key)
    {
        if (Keys(sheet).TryGetValue(key, out var row))
            return DialogueRow(sheet, row);
        Report($"{sheet}/{key}");
        return null;
    }

    public QuestGameText? Row(string sheet, uint rowId)
    {
        // Asked for dozens of rows while a question is open; only what does not depend on the game is kept.
        if (_rows.TryGetValue((sheet, rowId), out var known))
            return known;
        var text = sheet.Contains('/', StringComparison.Ordinal)
            ? DialogueRow(sheet, rowId)
            : Text(sheet switch
            {
                "Addon" => Find<Addon>(rowId)?.Text,
                // The question; the buttons of the row only say yes and no.
                "GimmickYesNo" => Find<GimmickYesNo>(rowId)?.Message,
                "Warp" => Find<Warp>(rowId)?.Name,
                "EventPathMove" => Find<EventPathMove>(rowId)?.Unknown0,
                "GilShop" => Find<GilShop>(rowId)?.Name,
                "SpecialShop" => Find<SpecialShop>(rowId)?.Name,
                "ContentTalk" => Find<ContentTalk>(rowId)?.Text,
                _ => null,
            });
        if (text is null)
            Report($"{sheet}#{rowId}");
        else if (text.Texts.Count == 1)
            _rows[(sheet, rowId)] = text;
        return text;
    }

    public IReadOnlyList<QuestGameText> KeysContaining(string sheet, string keyPart)
        => Keys(sheet)
            .Where(entry => entry.Key.Contains(keyPart, StringComparison.Ordinal))
            .Select(entry => DialogueRow(sheet, entry.Value))
            .OfType<QuestGameText>()
            .ToArray();

    public IReadOnlyList<QuestWarpText> WarpsTo(uint territory)
        => territory == 0
            ? []
            : _warps.GetOrAdd(territory, id => _data.GetExcelSheet<Warp>()
                .Where(warp => warp.TerritoryType.RowId == id)
                .Select(static warp => new QuestWarpText(GameTextReader.SheetText(warp.Question), GameTextReader.SheetText(warp.Name)))
                .Where(static warp => warp.Question.Length > 0 || warp.Name.Length > 0)
                .Distinct()
                .ToArray());

    public string? TerritoryName(uint territory)
        => Find<TerritoryType>(territory)?.PlaceName.ValueNullable?.Name is { } name ? GameTextReader.SheetText(name) : null;

    private Quest? QuestRow(QuestElementId quest) => quest.QuestRowId is { } row ? Find<Quest>(row) : null;

    private T? Find<T>(uint rowId)
        where T : struct, IExcelRow<T>
        => _data.GetExcelSheet<T>().GetRowOrDefault(rowId);

    private IReadOnlyDictionary<string, uint> Keys(string sheet) => _keys.GetOrAdd(sheet, name =>
    {
        var result = new Dictionary<string, uint>(StringComparer.Ordinal);
        if (Sheet(name) is { } rows)
        {
            foreach (var row in rows)
                result.TryAdd(row.ReadStringColumn(0).ExtractText(), row.RowId);
        }

        return result;
    });

    private QuestGameText? DialogueRow(string sheet, uint rowId)
        => Sheet(sheet)?.GetRowOrDefault(rowId) is { } row ? Text(row.ReadStringColumn(1)) : null;

    private ExcelSheet<RawRow>? Sheet(string name)
    {
        try
        {
            return _data.Excel.GetSheet<RawRow>(name: name);
        }
        catch (Exception ex)
        {
            if (_reported.TryAdd(name, 0))
                _log.Warning(ex, $"[QuestWindows] No sheet {name}.");
            return null;
        }
    }

    private QuestGameText? Text(ReadOnlySeString? text)
    {
        if (text is not { } value)
            return null;
        string? evaluated = null;
        if (_evaluator is not null && GameTextReader.HasDynamicMacros(value))
        {
            var macros = value.ToMacroString();
            // Texts with parameters of their window (lnum1, lstr1) can only be matched by the pattern.
            if (!macros.Contains("lnum", StringComparison.Ordinal) && !macros.Contains("lstr", StringComparison.Ordinal))
            {
                try
                {
                    evaluated = GameTextReader.SheetText(_evaluator.Evaluate(value));
                }
                catch (Exception ex)
                {
                    _log.Verbose(ex, $"[QuestWindows] Could not evaluate {macros}");
                }
            }
        }

        return GameTextReader.GameText(value, evaluated);
    }

    private void Report(string what)
    {
        if (_reported.TryAdd(what, 0))
            _log.Warning($"[QuestWindows] No text {what} in this client.");
    }
}
