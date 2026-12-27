using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Progression;
using Ruri.ProgressionRuns;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 传承录与秘籍 card on the 练级 page.
public sealed partial class MainWindow
{
    private IReadOnlyList<BookEntry>? _books;
    private Task<IReadOnlyList<BookEntry>>? _booksRead;
    private bool _booksOnlyMissing = true;

    private void DrawBooksCard(bool running, ProgressionHub? hub)
    {
        using var card = LuminLayout.Card("lv-books");
        LuminLayout.CardTitle("传承录与秘籍", FontAwesomeIcon.Book, "读出缺哪些，勾选后自动换、自动读；票不够先刷收藏品");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (_booksRead is { IsCompleted: true } done)
        {
            _books = done.IsCompletedSuccessfully ? done.Result : _books;
            _booksRead = null;
        }

        if (hub is not null && _books is null && _booksRead is null)
            _booksRead = hub.ReadBooksAsync(default);
        if (LuminButtons.Button("books-read", "重新读取", FontAwesomeIcon.Sync, LuminButtonKind.Secondary, enabled: hub is not null && _booksRead is null))
            _booksRead = hub!.ReadBooksAsync(default);
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.Checkbox("只看没读的##books-missing", ref _booksOnlyMissing);
        if (_books is not { } books)
        {
            LuminWidgets.Caption(hub is null ? "功能没有加载。" : "正在读取…");
            return;
        }

        var selection = _configuration.BookSelection.ToHashSet();
        var shown = books.Where(b => !_booksOnlyMissing || !b.Read).ToList();
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("books-all", "全选能换的", FontAwesomeIcon.CheckDouble, LuminButtonKind.Secondary))
        {
            _configuration.BookSelection = books.Where(static b => !b.Read && (b.InBag || b.Buyable)).Select(static b => b.Key).ToList();
            _host.SaveConfiguration();
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("books-none", "全不选", FontAwesomeIcon.Times, LuminButtonKind.Secondary))
        {
            _configuration.BookSelection = [];
            _host.SaveConfiguration();
        }

        LuminWidgets.Caption($"共 {books.Count} 本，没读 {books.Count(static b => !b.Read)} 本。");
        if (ImGui.BeginTable("books-table", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerH,
                new System.Numerics.Vector2(0, LuminTheme.S(260))))
        {
            ImGui.TableSetupColumn("书", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("职业", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(80));
            ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(70));
            ImGui.TableSetupColumn("价格", ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(130));
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableHeadersRow();
            foreach (var book in shown.OrderBy(static b => b.Kind).ThenBy(static b => b.JobId).ThenBy(static b => b.ItemId))
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                using (LuminScope.Disabled(book.Read || (!book.InBag && !book.Buyable)))
                {
                    var on = selection.Contains(book.Key);
                    if (ImGui.Checkbox($"{book.Name}##book-{book.Key}", ref on))
                    {
                        if (on)
                            _configuration.BookSelection.Add(book.Key);
                        else
                            _configuration.BookSelection.Remove(book.Key);
                        _host.SaveConfiguration();
                    }
                }

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(book.JobId == 0 ? "—" : JobNames.Name(book.JobId));
                ImGui.TableNextColumn();
                ImGui.TextColored(book.Read ? LuminTheme.TextMuted : LuminPalette.ToneText(LuminTone.Warn), book.Read ? "已读" : book.InBag ? "包里有" : "没读");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(book.Read || book.InBag ? string.Empty : book.Buyable ? $"{book.Cost} {book.CostName}" : "不能用票换");
            }

            ImGui.EndTable();
        }

        var chosen = books.Where(b => selection.Contains(b.Key)).ToList();
        var plan = BookShelf.Plan(chosen, id => hub?.Balance(id) ?? 0);
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.TextWrapped(LuminTheme.TextSecondary, plan.Books.Count == 0
            ? "没有选要换的书。"
            : $"选了 {plan.Books.Count} 本，要 " + string.Join("、", plan.Costs.Select(static c => $"{c.Needed} {c.CostName}（有 {c.Have}{(c.Have < c.Needed ? $"，差 {c.Needed - c.Have}" : string.Empty)}）")));

        using (LuminScope.Disabled(running))
        {
            SwitchSetting("票不够时先刷收藏品", "差的票用下面的职业做收藏品换（巧手票用生产职业，大地票用采集职业）。",
                () => _configuration.BookEarnScrips, v => _configuration.BookEarnScrips = v);
            var width = LuminLayout.FormRow("巧手票用", SettingsLabelWidth);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(200)));
            if (JobCombo("##books-crafter", _configuration.BookEarnCrafterJob, LevelingJobChoices.Where(static c => JobNames.IsCrafter(c.Id)).ToArray(), out var crafter))
            {
                _configuration.BookEarnCrafterJob = crafter;
                _host.SaveConfiguration();
            }

            width = LuminLayout.FormRow("大地票用", SettingsLabelWidth);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(200)));
            if (JobCombo("##books-gatherer", _configuration.BookEarnGathererJob, LevelingJobChoices.Where(static c => JobNames.IsGatherer(c.Id)).ToArray(), out var gatherer))
            {
                _configuration.BookEarnGathererJob = gatherer;
                _host.SaveConfiguration();
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (LuminButtons.Button("books-run", "换并读勾选的", FontAwesomeIcon.Play, LuminButtonKind.Primary,
                enabled: !running && hub is not null && plan.Books.Count > 0))
        {
            var request = new ProgressionHub.BookRunRequest(plan.Books.Select(static b => b.Key).ToArray(), _configuration.BookEarnScrips,
                _configuration.BookEarnCrafterJob, _configuration.BookEarnGathererJob, _configuration.CollectableAppraiserTerritory);
            TryStartProgression("传承录与秘籍", async (h, ct) =>
            {
                try
                {
                    return await h.RunBooksAsync(request, ct).ConfigureAwait(false);
                }
                finally
                {
                    _books = null;
                }
            });
        }
    }
}
