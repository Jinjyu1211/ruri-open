using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Quests;
using Ruri.ProgressionRuns;

namespace Ruri;

// /ruri p verbs for repeatable quests: allied society dailies (友好部族) and relic tools (古武).
public sealed partial class RuriPlugin
{
    private QuestRuns.QuestBoard? _questBoard;

    /// <summary>The 任务 page and the quest run list; null when the hub failed to start.</summary>
    internal Ui.Host.IQuestBoard? Quests => _questBoard;

    private Core.Interfaces.IQuestAutomationService? _levelingQuests;

    /// <summary>The quests of the leveling mode: ruri's engine first, Questionable for what it cannot do.</summary>
    private Core.Interfaces.IQuestAutomationService CreateLevelingQuests(Core.Leveling.ILevelingGameService game)
        => new Modes.EngineFirstQuestService(
            _questionableService,
            quest => _progression is null ? Task.FromResult(false) : _questEngine.HasPathAsync(quest),
            async (quest, report, ct) =>
            {
                if (_progression is not { } hub)
                    return null;
                await hub.PrepareForQuestAsync(ct).ConfigureAwait(false);
                // Quests for any fighter are done with the job that is leveled.
                var job = _configuration.LevelingJobId != 0 ? _configuration.LevelingJobId : (await game.ReadAsync(ct).ConfigureAwait(false)).JobId;
                var fights = Core.Leveling.LevelingJobs.All.Any(entry => entry.Id == job);
                return await _questEngine.RunAsync(quest, Ruri.Quests.Engine.QuestRunGoal.Complete, report, ct,
                    options => fights ? options with { CombatJob = job } : options).ConfigureAwait(false);
            });

    internal ProgressionHub.AlliedSocietyRequest AlliedSocietyRequest(bool dryRun = false)
        => new(_configuration.AlliedSocietyCrafter, _configuration.AlliedSocietyPriority.ToArray(), _configuration.AlliedSocietyExcluded.ToArray(), dryRun);

    private bool TryRunQuestCommand(
        string verb,
        string[] parts,
        ProgressionHub hub,
        Action<string, Func<CancellationToken, Task<string>>> run,
        Action<string, Func<CancellationToken, Task<string>>> runFree)
    {
        uint Arg(int index, uint fallback) => parts.Length > index && uint.TryParse(parts[index], out var value) ? value : fallback;
        switch (verb)
        {
            case "as":
                // /ruri p as        status;  /ruri p as dry  plan;  /ruri p as run  run today's dailies
                // ("nounlock": no story quests; "talk": also the dailies that are only talks)
                if (parts.Contains("run") || parts.Contains("dry"))
                {
                    run(parts.Contains("dry") ? "友好部族日常预览" : "友好部族日常", ct => hub.RunAlliedSocietiesAsync(
                        AlliedSocietyRequest(parts.Contains("dry")) with { Unlock = !parts.Contains("nounlock"), Talks = parts.Contains("talk") }, ct));
                }
                else
                {
                    runFree("友好部族状态", async ct =>
                    {
                        var overview = await hub.ReadAlliedSocietiesAsync(ct).ConfigureAwait(false);
                        return $"今天剩 {overview.Allowance}；" + string.Join("；", overview.Societies.Select(p =>
                            $"{p.Society.Name} {(p.State.Unlocked ? AlliedSocietyRules.RankName(p.State.Rank) : "未解锁")} {p.State.Reputation}/{p.State.ReputationToNextRank} 今天 {p.State.AcceptedToday}"));
                    });
                }

                return true;
            case "asmenu":
                run("部族菜单", ct => hub.TestAlliedMenuAsync(Arg(1, 8), ct));
                return true;
            case "qbtn":
                // /ruri p qbtn JournalAccept  — button labels of a window
                runFree("按钮", ct => hub.Game.Journal.DescribeButtonsAsync(parts.Length > 1 ? parts[1] : QuestJournalDriver.JournalAcceptAddon, ct));
                return true;
            case "qmenu":
                runFree("菜单", async ct =>
                {
                    var menu = await hub.Game.Journal.ReadMenuAsync(ct).ConfigureAwait(false);
                    return $"{menu.Addon}: {string.Join(" | ", menu.Entries)}";
                });
                return true;
            case "qstate":
                runFree("任务状态", async ct =>
                {
                    var id = Arg(1, 0);
                    var journal = hub.Game.Journal;
                    return $"任务 {id}: 已接 {await journal.IsQuestAcceptedAsync(id, ct).ConfigureAwait(false)} 完成 {await journal.IsQuestCompleteAsync(id, ct).ConfigureAwait(false)} 序列 {await journal.QuestSequenceAsync(id, ct).ConfigureAwait(false)}";
                });
                return true;
            case "qrun":
                // /ruri p qrun <questId> <job>  — run an accepted quest's remaining steps with ruri's own runner
                run("任务步骤", async ct =>
                {
                    var quest = (await hub.QuestCatalogAsync().ConfigureAwait(false)).Quest(Arg(1, 0)) ?? throw new ProgressionException("没有这个任务。");
                    return await hub.RunQuestToEndAsync(quest, Arg(2, 16), ct).ConfigureAwait(false) ? "已完成" : "没有完成";
                });
                return true;
            case "qmove":
                // /ruri p qmove <x> <y> <z> [fly]  — one trip with the quest engine's mover
                run("任务移动", async ct =>
                {
                    float Coordinate(int i) => float.Parse(parts[i], System.Globalization.CultureInfo.InvariantCulture);
                    var fly = parts.Contains("fly");
                    var territory = await _framework.Run(() => (uint)_clientState.TerritoryType, ct).ConfigureAwait(false);
                    var result = await _questEngine.Mover.MoveAsync(
                        new Ruri.Quests.Movement.MoveRequest
                        {
                            Territory = territory,
                            Position = new System.Numerics.Vector3(Coordinate(1), Coordinate(2), Coordinate(3)),
                            Fly = fly,
                            Land = fly,
                        }, ct).ConfigureAwait(false);
                    return $"{result.Outcome} {result.Detail}";
                });
                return true;
            case "ray":
                // /ruri p ray <x> <y> <z>  — what the line tests say between here and there
                run("射线", async ct => await _framework.Run(() =>
                {
                    float Coordinate(int i) => float.Parse(parts[i], System.Globalization.CultureInfo.InvariantCulture);
                    var from = _objectTable.LocalPlayer!.Position;
                    return Ruri.Adapters.Dalamud.FlightRay.Describe(from, new System.Numerics.Vector3(Coordinate(1), Coordinate(2), Coordinate(3)));
                }, ct).ConfigureAwait(false));
                return true;
            case "qgo":
                // /ruri p qgo <questId> [accept]  — run a quest with the quest engine
                run("任务引擎", async ct => (await _questEngine.RunAsync(Arg(1, 0), hub.Report, ct, parts.Contains("accept")).ConfigureAwait(false)) is { } done
                    ? $"{done.Outcome} {done.Detail}"
                    : "没有这个任务的路径");
                return true;
            case "qfind":
                // /ruri p qfind <StepType> [max]  — quests with such a step that can be accepted now
                run("找任务", async ct =>
                {
                    var library = await _questEngine.Paths.GetAsync().ConfigureAwait(false);
                    var game = await _questEngine.ReadsAsync().ConfigureAwait(false);
                    var wanted = parts.Length > 1 ? parts[1] : "Combat";
                    var found = new System.Collections.Generic.List<string>();
                    foreach (var path in library.Quests.Where(q => !q.Disabled && q.Sequences.Any(s => s.Steps.Any(t => t.Type.ToString().Equals(wanted, StringComparison.OrdinalIgnoreCase))))
                                 .OrderBy(static q => q.Sequences.Sum(static s => s.Steps.Count)))
                    {
                        ct.ThrowIfCancellationRequested();
                        var progress = await game.ProgressAsync(path.Id, ct).ConfigureAwait(false);
                        if (!progress.Accepted && (progress.Completed || await game.WhyNotAcceptableAsync(path.Id, ct).ConfigureAwait(false) is not null))
                            continue;
                        found.Add($"{path.Id} {await game.QuestNameAsync(path.Id, ct).ConfigureAwait(false)} {path.Sequences.Sum(static s => s.Steps.Count)}项{(progress.Accepted ? "（已接）" : "")} [{string.Join(",", path.Sequences.SelectMany(static s => s.Steps).Select(static t => t.Type).Distinct())}]");
                        if (found.Count >= (int)Arg(2, 8))
                            break;
                    }

                    return string.Join("；", found);
                });
                return true;
            case "qinfo":
                runFree("任务数据", async ct =>
                {
                    var quest = (await hub.QuestCatalogAsync().ConfigureAwait(false)).Quest(Arg(1, 0));
                    return quest is null ? "没有这个任务" : $"{quest.Name} {quest.Kind} 接:{quest.Issuer?.Name}@{quest.Issuer?.TerritoryId} 交:{quest.Target?.Name} "
                        + $"职业[{string.Join(",", quest.AllowedJobs)}] 物品[{string.Join(",", quest.ScriptItemIds)}] 制作[{string.Join(",", quest.Crafts.Select(c => $"{c.ItemName}/{c.JobId}"))}]";
                });
                return true;
            case "unlock":
                // /ruri p unlock <questId> [plan]  — run (or list) a quest's unlock chain
                if (parts.Contains("plan"))
                {
                    runFree("前置任务链", async ct =>
                    {
                        var plan = await hub.PlanQuestChainAsync(Arg(1, 0), includeTarget: true, ct).ConfigureAwait(false);
                        return $"{plan.Quests.Count} 个：{string.Join(" → ", plan.Quests.Select(q => $"{q.Name}({q.QuestId})"))}{(plan.Blocker is { } b ? $"；{b}" : "")}";
                    });
                }
                else
                {
                    run("前置任务链", async ct => await hub.RunQuestChainAsync(Arg(1, 0), "前置任务", includeTarget: true, ct).ConfigureAwait(false) ?? "全部完成");
                }

                return true;
            default:
                return TryRunRelicCommand(verb, parts, hub, run, runFree) || TryRunFirmamentCommand(verb, parts, hub, run, runFree);
        }
    }

    private partial bool TryRunRelicCommand(
        string verb,
        string[] parts,
        ProgressionHub hub,
        Action<string, Func<CancellationToken, Task<string>>> run,
        Action<string, Func<CancellationToken, Task<string>>> runFree);
}
