using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Ruri.Adapters.Dalamud;
using Ruri.Adapters.Dalamud.Quests;
using Ruri.Adapters.Dalamud.Quests.Combat;
using Ruri.Core.Interfaces;
using Ruri.Quests;
using Ruri.Quests.Allied;
using Ruri.Quests.Combat;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Movement;
using Ruri.Quests.Steps.Interactions;
using Ruri.Quests.Steps.Shared;

namespace Ruri.QuestRuns;

/// <summary>Dalamud services the quest engine is built from.</summary>
internal sealed record QuestEngineServices(
    IDalamudPluginInterface PluginInterface, IFramework Framework, IClientState ClientState, ICondition Condition, IObjectTable Objects,
    IGameGui GameGui, IDataManager Data, IUnlockState Unlocks, IAddonLifecycle AddonLifecycle, ISeStringEvaluator Evaluator, ISigScanner Scanner,
    ICommandManager Commands, IPluginLog Log);

/// <summary>Builds the quest engine out of its parts; one per plugin instance, one quest run at a time.</summary>
internal sealed class QuestEngineHost : IDisposable
{
    private readonly QuestEngineServices _services;
    private readonly Lazy<DalamudQuestMoveGame> _moveGame;
    private readonly Lazy<QuestMover> _mover;
    private readonly Lazy<DalamudQuestGame> _game;
    private readonly Lazy<BossModDriver> _bossMod;
    private readonly Lazy<MasterPlayerDriver> _masterPlayer;
    private readonly Lazy<AutoDutyDriver> _duties;
    private readonly QuestStopRequests _stopRequests;
    private readonly QuestConflictModules _conflicts;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Parts? _parts;
    private volatile Action<string> _report = static _ => { };
    private volatile bool _disposed;

    public QuestEngineHost(QuestEngineServices services)
    {
        _services = services;
        _moveGame = new Lazy<DalamudQuestMoveGame>(() => new DalamudQuestMoveGame(
            services.PluginInterface, services.Framework, services.ClientState, services.Condition, services.Objects, services.GameGui,
            services.Data, services.Log));
        _mover = new Lazy<QuestMover>(() => new QuestMover(
            _moveGame.Value, null, null, message => services.Log.Information($"[QuestMove] {message}"), null, null));
        _game = new Lazy<DalamudQuestGame>(() => new DalamudQuestGame(
            services.PluginInterface, services.Framework, services.ClientState, services.Condition, services.Objects, services.GameGui,
            services.Data, services.Unlocks, services.Log, QuestNameTable.Load(), () => Paths.Current));
        _bossMod = new Lazy<BossModDriver>(() => new BossModDriver(services.PluginInterface, services.Framework, services.Log));
        _masterPlayer = new Lazy<MasterPlayerDriver>(() => new MasterPlayerDriver(services.PluginInterface, services.Framework, _bossMod.Value, services.Objects, services.Condition, services.Log));
        _duties = new Lazy<AutoDutyDriver>(() => new AutoDutyDriver(
            services.PluginInterface, services.Framework, services.Condition, services.Data, services.Log));
        _stopRequests = new QuestStopRequests(services.PluginInterface, services.Log);
        _conflicts = new QuestConflictModules(
            services.PluginInterface, services.Framework, services.Log,
            Path.Combine(services.PluginInterface.GetPluginConfigDirectory(), "quest-conflicts.json"), _stopRequests.Set);
        _ = Task.Run(_conflicts.RestoreLeftoversAsync);
    }

    public QuestPathLibraryLoader Paths { get; } = new(LoadPaths);

    /// <summary>The embedded data plus the relic tool quests, which it does not have.</summary>
    private static QuestPathLibrary LoadPaths()
    {
        var assembly = typeof(QuestPathLibrary).Assembly;
        using var quests = assembly.GetManifestResourceStream("Ruri.Quests.Data.quest-steps.json.gz");
        using var points = assembly.GetManifestResourceStream("Ruri.Quests.Data.gathering-points.json.gz");
        if (quests is null || points is null)
            return QuestPathLibrary.Load();
        using var merged = Ruri.Core.Relic.RelicQuestPaths.Merge(quests);
        using var gathering = new System.IO.Compression.GZipStream(points, System.IO.Compression.CompressionMode.Decompress);
        return QuestPathLibrary.Load(merged, gathering);
    }

    public IDataManager Data => _services.Data;

    public IFramework Framework => _services.Framework;

    public IPluginLog Log => _services.Log;

    public QuestMover Mover => _mover.Value;

    /// <summary>City trips for the task modules, with the engine's own parts.</summary>
    public ICityTravel City => _city ??= new CityTravel(
        async _ => await GameAsync().ConfigureAwait(false),
        () => new QuestTravel(Mover),
        QuestNameTable.Load(),
        message =>
        {
            _services.Log.Information($"[City] {message}");
            Core.Execution.OperationProgress.Report($"导航：{message}");
        });

    private ICityTravel? _city;

    /// <summary>Set by the plugin before the first run.</summary>
    public Func<QuestWorkEngines>? Work { get; set; }

    public ProgressionGame? Game { get; set; }

    public ICombatAutomationService? Prome { get; set; }

    /// <summary>The player's settings, read at the start of every quest.</summary>
    public Func<CancellationToken, Task<QuestEngineOptions>> Options { get; set; } = static _ => Task.FromResult(new QuestEngineOptions());

    /// <summary>The player's choice of rotation plugin, read at the start of every fight.</summary>
    public Func<QuestCombatModuleKind> CombatModule { get; set; } = static () => QuestCombatModuleKind.Automatic;

    /// <summary>Puts the job's own gear back on after a quest that made the player wear something else.</summary>
    public Func<CancellationToken, Task>? RestoreGear { get; set; }

    public Func<uint, string> ItemName { get; set; } = static id => id.ToString();

    public QuestRunStatus? Status => _parts?.Runner.Status;

    /// <summary>The quest data of this client, for pages. Not for the game thread.</summary>
    public ClientQuestSheets Sheets => _game.Value.Sheets;

    /// <summary>Whether ruri has a path for the quest.</summary>
    /// <param name="questRow">Quest sheet row, or the short id.</param>
    public async Task<bool> HasPathAsync(uint questRow)
        => QuestElementId.FromQuestRow(questRow) is { } quest
           && (await Paths.GetAsync().ConfigureAwait(false)).Get(quest) is { Disabled: false };

    /// <summary>Game reads for pages and planners (also while no quest runs), with the paths and sheets loaded.</summary>
    public async Task<IQuestGame> ReadsAsync()
    {
        await Paths.GetAsync().ConfigureAwait(false);
        return await GameAsync().ConfigureAwait(false);
    }

    /// <summary>Today's dailies of a society, for planners (also while no quest runs); null when unknown.</summary>
    public async Task<AlliedDailyState?> ReadAlliedDailiesAsync(uint tribe, CancellationToken cancellationToken)
        => await ((IAlliedDailyGame)await GameAsync().ConfigureAwait(false)).ReadAsync(tribe, cancellationToken).ConfigureAwait(false);

    /// <summary>The sheets take a noticeable time to read, so never on the caller's thread, which may be the game's.</summary>
    private Task<DalamudQuestGame> GameAsync() => Task.Run(() =>
    {
        _game.Value.Warm();
        return _game.Value;
    });

    /// <summary>Accepts today's dailies of a society and does them, together with the ones already in the journal.</summary>
    public async Task<AlliedDailyResult> RunAlliedDailiesAsync(AlliedDailyRequest request, Action<string> report, CancellationToken cancellationToken)
    {
        var library = await Paths.GetAsync().ConfigureAwait(false);
        var game = await GameAsync().ConfigureAwait(false);
        var runner = new AlliedDailyRunner(
            game, game, library.Get,
            async (quest, goal, ct) => await RunAsync(quest.QuestRowId ?? 0, goal, report, ct).ConfigureAwait(false)
                ?? new QuestRunResult(quest, QuestRunOutcome.Blocked, $"没有任务 {quest} 的路径数据"))
        {
            Names = new LuminaQuestNameResolver(_services.Data.Excel, QuestNameTable.Load()),
            GatherPlaces = (step, job, ct) => GatherPlacesAsync(library, game, step, job, ct),
        };
        return await runner.RunAsync(request, report, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The way to the first known point of the step's items.</summary>
    private static async Task<IReadOnlyList<TourPlace>> GatherPlacesAsync(
        QuestPathLibrary library, IQuestGame game, QuestStep step, uint job, CancellationToken ct)
    {
        foreach (var item in step.ItemsToGather)
        {
            var points = (await game.GatherSourcesAsync(item.ItemId, ct).ConfigureAwait(false))
                .Where(source => job == 0 || source.ClassJob == job).Select(static source => source.Point)
                .Concat(library.GatheringPointsWithQuestItem(item.ItemId));
            foreach (var id in points)
            {
                if (library.TryGetGatheringPoint(id, out var point)
                    && point.TravelSteps.Where(static travel => travel.Position is not null)
                        .Select(static travel => new TourPlace(travel.Territory, travel.Position!.Value)).ToArray() is { Length: > 0 } places)
                    return places;
            }
        }

        return [];
    }

    /// <summary>Runs one quest; null when there is no path for it.</summary>
    /// <param name="questRow">Quest sheet row, or the short id.</param>
    public Task<QuestRunResult?> RunAsync(uint questRow, Action<string> report, CancellationToken cancellationToken, bool acceptOnly = false)
        => RunAsync(questRow, acceptOnly ? QuestRunGoal.Accept : QuestRunGoal.Complete, report, cancellationToken);

    /// <param name="adjust">Changes the player's settings for this run.</param>
    public async Task<QuestRunResult?> RunAsync(
        uint questRow, QuestRunGoal goal, Action<string> report, CancellationToken cancellationToken,
        Func<QuestEngineOptions, QuestEngineOptions>? adjust = null)
    {
        if (QuestElementId.FromQuestRow(questRow) is not { } quest)
            return null;
        var library = await Paths.GetAsync().ConfigureAwait(false);
        if (library.Get(quest) is null or { Disabled: true })
            return null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
                throw new OperationCanceledException("The plugin is unloading.");
            await GameAsync().ConfigureAwait(false);
            // Building reads sheets and waits for services, so not on the caller's thread.
            var parts = _parts ??= await Task.Run(() => Build(library), cancellationToken).ConfigureAwait(false);
            _report = report;
            var options = await Options(cancellationToken).ConfigureAwait(false);
            await using var conflicts = new Suspended(_conflicts);
            var result = await parts.Runner.RunAsync(quest, goal, adjust?.Invoke(options) ?? options, report, cancellationToken).ConfigureAwait(false);
            // Between the parts of a quest the gear stays as the quest wants it.
            if (RestoreGear is { } restore && (goal is QuestRunGoal.Complete or QuestRunGoal.Accept || !result.Success) && library.Get(quest)!.Sequences.Any(static q => q.Steps.Any(static step => step.Type == QuestStepType.EquipItem)))
                await restore(cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _report = static _ => { };
            _gate.Release();
        }
    }

    /// <summary>For the debug command: what MasterPlayer tells about a duty. Changes nothing.</summary>
    /// <param name="duty">ContentFinderCondition row; 0 = the one the player is in.</param>
    /// <param name="quest">Quest (sheet row or short id) whose first solo duty is meant instead; 0 = none.</param>
    public async Task<string> DescribeSoloDutyAsync(uint duty, uint quest, CancellationToken cancellationToken)
    {
        var text = string.Empty;
        if (quest != 0)
        {
            var found = QuestElementId.FromQuestRow(quest) is { } id
                ? await _duties.Value.FindSoloAsync(id, 0, cancellationToken).ConfigureAwait(false)
                : null;
            text = found is null ? $"任务 {quest} 没有单人副本；" : $"任务 {quest} 的单人副本是 {found.Id}「{found.Name}」（地图 {found.Territory}）；";
            duty = found?.Id ?? 0;
        }
        else if (duty == 0)
        {
            duty = await _duties.Value.CurrentAsync(cancellationToken).ConfigureAwait(false);
        }

        text += await _masterPlayer.Value.DescribeAsync(duty, cancellationToken).ConfigureAwait(false);
        return $"{text}；BossMod {(await _bossMod.Value.IsAvailableAsync(cancellationToken).ConfigureAwait(false) ? "已加载" : "没有加载")}";
    }

    private Parts Build(QuestPathLibrary library)
    {
        var s = _services;
        var game = Game ?? throw new InvalidOperationException("Quest engine used before the game adapter was set.");
        var names = QuestNameTable.Load();
        var resolver = new LuminaQuestNameResolver(s.Data.Excel, names);
        var questGame = _game.Value;
        var travel = new QuestTravel(Mover);
        var texts = new LuminaQuestTextSource(s.Data, s.Evaluator, s.Log);
        var responder = new QuestWindowResponder(
            s.Framework, s.AddonLifecycle, s.Log, new QuestWindowDriver(s.GameGui, s.Condition, s.Data), game.Trade, game.Journal, texts);

        var modules = new List<IQuestCombatModule>();
        if (Prome is { } prome)
            modules.Add(new PromeRotationModule(prome));
        modules.Add(new RotationSolverModule(s.PluginInterface, s.Framework, s.Log));
        var bossMod = _bossMod.Value;
        modules.Add(bossMod);
        modules.Add(new WrathComboModule(s.PluginInterface, s.Framework, s.Log));
        modules.Add(CommandModule.AEAssist(s.PluginInterface, s.Framework, s.Commands, s.Log));
        var combatGame = new DalamudQuestCombatGame(s.PluginInterface, s.Framework, s.ClientState, s.Condition, s.Objects, s.Log);
        var soloDuty = new QuestSoloDuty(
            new DalamudQuestSoloDutyGame(s.Framework, s.Condition, s.GameGui), _masterPlayer.Value, bossMod,
            message => s.Log.Information($"[SoloDuty] {message}"));
        var combat = new QuestCombat(combatGame, new QuestCombatModuleSelector(modules, () => CombatModule()), null, () => soloDuty.IsPlaying);

        var engines = (Work?.Invoke() ?? new QuestWorkEngines()) with { Fight = combat.FightForWorkAsync };
        var work = new RuriQuestWork(questGame, travel, new FieldNodeWindow(game.Field), engines, message => _report(message), id => ItemName(id),
            () => responder.LastRefusal);
        var suggestions = new QuestNextSuggestions();
        var alert = new GameQuestAlert(s.PluginInterface, s.Framework, s.Log);
        var handlers = new List<IQuestStepHandler>();
        handlers.AddRange(QuestSharedSteps.Create(library, () => handlers, combat.FightOffAsync));
        var statuses = RequiredStatuses();
        handlers.Add(new QuestCraftFacilityHandler(library, () => handlers.OrderBy(static h => h.Order).ToArray(), statuses.GetValueOrDefault));
        var duties = _duties.Value;
        handlers.AddRange(QuestInteractionHandlers.Create(new QuestInteractionServices
        {
            Game = new DalamudQuestInteractionGame(s.Framework, s.Scanner, s.Data, s.Log),
            CombatGame = combatGame,
            Fight = combat,
            Duties = duties,
            SoloDuty = soloDuty,
            Texts = texts,
            Next = suggestions,
            Notifier = new QuestNotifier(message => _report(message), alert.Show),
            Snipe = new SnipeHook(s.PluginInterface, s.Framework, s.Scanner, s.Log),
        }));
        return new Parts(
            new QuestRunner(library, questGame, travel, responder, work, resolver, handlers, suggestions: suggestions),
            responder, new QuestCombatReleases(modules, combatGame, duties, _masterPlayer.Value, bossMod));
    }

    /// <summary>Status a recipe asks for, by product (the first recipe's). Read once: the step asks it every time it runs.</summary>
    private Dictionary<uint, uint> RequiredStatuses()
    {
        var result = new Dictionary<uint, uint>();
        foreach (var recipe in _services.Data.GetExcelSheet<Lumina.Excel.Sheets.Recipe>())
        {
            if (recipe.ItemResult.RowId != 0)
                result.TryAdd(recipe.ItemResult.RowId, recipe.StatusRequired.RowId);
        }

        return result;
    }

    /// <summary>
    /// Gives everything back at once, on the framework thread: a run that was cut off cannot do it any more, because
    /// that thread does not come back to it before the plugin is gone.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        var running = _gate.CurrentCount == 0;
        Release("modules", _conflicts.ResumeNow);
        Release("stop requests", _stopRequests.Dispose);
        if (_parts is { } parts)
        {
            Release("windows", parts.Windows.Dispose);
            Release("fights", parts.Releases.Dispose);
        }

        if (running && _moveGame.IsValueCreated)
            Release("movement", () => _ = _moveGame.Value.StopAsync());
    }

    private void Release(string what, Action release)
    {
        try
        {
            release();
        }
        catch (Exception ex)
        {
            _services.Log.Warning(ex, $"[Quest] The {what} could not be released.");
        }
    }

    private sealed record Parts(QuestRunner Runner, QuestWindowResponder Windows, QuestCombatReleases Releases);

    private sealed class Suspended : IAsyncDisposable
    {
        private readonly QuestConflictModules _modules;

        public Suspended(QuestConflictModules modules)
        {
            _modules = modules;
            modules.Suspend();
        }

        public async ValueTask DisposeAsync() => await _modules.ResumeAsync().ConfigureAwait(false);
    }
}
