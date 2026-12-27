using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Catalog;
using Ruri.Core.Progression;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 肝武: cosmic tools for the ticked jobs, one job at a time to each planet's cap, through the
/// cosmic engine's research mode (which turns research in by itself). ruri equips each new tool and
/// saves it into the job's gear set.
/// </summary>
internal sealed partial class ProgressionHub
{
    public sealed record RelicRequest(IReadOnlyList<uint> Order, IReadOnlyCollection<uint> Selected);

    private volatile CosmicRelicSnapshot? _relicSnapshot;
    private volatile string _relicDoing = string.Empty;
    private DateTimeOffset? _relicStartedAt;
    private int _relicReadInFlight;
    private long _relicReadAt;

    public CosmicRelicSnapshot? RelicSnapshot => _relicSnapshot;

    /// <summary>What the run is doing now, e.g. "采矿工 · 憧憬湾 · 任务名"; empty when idle.</summary>
    public string RelicDoing => _relicDoing;

    public DateTimeOffset? RelicStartedAt => _relicStartedAt;

    /// <summary>Background read for the page (every few seconds while it is open).</summary>
    public void RefreshRelic()
    {
        if (Environment.TickCount64 - Interlocked.Read(ref _relicReadAt) < 3000
            || Interlocked.CompareExchange(ref _relicReadInFlight, 1, 0) != 0)
            return;
        Interlocked.Exchange(ref _relicReadAt, Environment.TickCount64);
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                _relicSnapshot = Merge(_relicSnapshot, await _cosmic.ReadRelicAsync(0, timeout.Token).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                _log.Debug($"[CosmicRelic] Read failed: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _relicReadInFlight, 0);
            }
        });
    }

    public async Task<CosmicRelicSnapshot?> ReadRelicForCommandAsync(CancellationToken cancellationToken)
        => _relicSnapshot = await _cosmic.ReadRelicAsync(0, cancellationToken).ConfigureAwait(false);

    public async Task<string> RunCosmicRelicAsync(RelicRequest request, CancellationToken cancellationToken)
    {
        if (!await _cosmic.InCosmicTerritoryAsync(cancellationToken).ConfigureAwait(false))
        {
            // Not on a planet (after a GC run, a relog…): go there first instead of refusing.
            Report("肝武：先进入宇宙探索");
            await EnterCosmicAsync(cancellationToken).ConfigureAwait(false);
            if (!await _cosmic.InCosmicTerritoryAsync(cancellationToken).ConfigureAwait(false))
                throw new ProgressionException("没能进入宇宙探索的星球，请手动进入后再开始肝武。");
        }
        _relicStartedAt = DateTimeOffset.UtcNow;
        var engineFailures = 0;
        var unknownReads = 0;
        var travel = new RelicTravelGuard();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var snapshot = await ReadRelicNowAsync(cancellationToken).ConfigureAwait(false);
                var ordered = Ordered(snapshot, request);
                var decision = RelicPlanner.Decide(ordered, snapshot.TerritoryId);
                switch (decision.Kind)
                {
                    case RelicDecisionKind.AllDone:
                        await StopCosmicAsync("肝武完成", cancellationToken).ConfigureAwait(false);
                        Report($"肝武完成：{decision.Reason}");
                        return $"肝武完成：{decision.Reason}";

                    case RelicDecisionKind.Unknown:
                        if (++unknownReads > 12)
                            throw new ProgressionException($"肝武停止：{decision.Reason}");
                        Report($"肝武：{decision.Reason} 稍后再读");
                        await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
                        continue;

                    case RelicDecisionKind.NextPlanet:
                        unknownReads = 0;
                        await StopCosmicAsync("需要换星球", cancellationToken).ConfigureAwait(false);
                        if (travel.TryBegin(snapshot.TerritoryId, decision.Planet) is { } refusal)
                            throw new ProgressionException($"肝武停止：{refusal}（{decision.Reason}）");
                        Report($"肝武：{decision.Reason}");
                        // One attempt: it ends on the wanted planet or throws with the reason.
                        await EnterCosmicAsync(cancellationToken, decision.Planet).ConfigureAwait(false);
                        continue;

                    case RelicDecisionKind.Level:
                        unknownReads = 0;
                        await LevelForToolAsync(decision, cancellationToken).ConfigureAwait(false);
                        continue;

                    case RelicDecisionKind.Work:
                        unknownReads = 0;
                        if (!await WorkJobAsync(decision.Job, snapshot, request, cancellationToken).ConfigureAwait(false)
                            && ++engineFailures > 3)
                            throw new ProgressionException("宇宙探索连续停下来了，肝武停止（看日志里的停止原因）。");
                        continue;
                }
            }
        }
        catch
        {
            await StopCosmicAsync("肝武停止", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _relicDoing = string.Empty;
            _relicStartedAt = null;
        }
    }

    /// <summary>Mare Lamentorum (月面) and the 驾行威 (Drivingway) NPCs who take players to 憧憬湾.</summary>
    private const uint MareLamentorumTerritory = 959;
    private const uint BestwaysBurrowAetheryte = 175;
    private static readonly uint[] DrivingwayNpcs = [1052545, 1052581, 1052582, 1052592];

    /// <summary>驾行威 in Mare Lamentorum (Level rows 11513889 / 11513798, map 21.9, 13.2).</summary>
    private static readonly System.Numerics.Vector3 DrivingwayPosition = new(25.69f, -137.44f, -411.30f);

    private async Task<uint?> FindDrivingwayAsync(CancellationToken cancellationToken)
    {
        foreach (var id in DrivingwayNpcs)
        {
            if (await _game.NpcPositionAsync(id, cancellationToken).ConfigureAwait(false) is not null)
                return id;
        }

        return null;
    }

    private const string PlanetSelectAddon = "WKSPlanetSelect";
    private const uint PlanetMoveButton = 13;
    private const uint PlanetNextButton = 8;
    private const uint PlanetPreviousButton = 9;

    /// <summary>Set by the plugin: back to the home world (the planets refuse visitors); returns why not, or null.</summary>
    public Func<CancellationToken, Task<string?>>? EnsureHomeWorld { get; set; }

    /// <summary>
    /// Goes to a cosmic planet: teleport to Mare Lamentorum, walk to 驾行威 and take the shuttle to
    /// <paramref name="targetPlanet"/> (null: the preselected one, the last planet visited; a player
    /// already on any planet then stays). Only works on the home world (the game's rule).
    /// </summary>
    public async Task<string> EnterCosmicAsync(CancellationToken cancellationToken, MoonInfo? targetPlanet = null)
    {
        var onPlanet = await _cosmic.InCosmicTerritoryAsync(cancellationToken).ConfigureAwait(false);
        if (onPlanet && targetPlanet is null)
            return "已经在宇宙探索星球上。";
        if (onPlanet)
        {
            if (await _game.DistanceToAsync(targetPlanet!.TerritoryId, targetPlanet.HubCenter, cancellationToken).ConfigureAwait(false) is not null)
                return $"已经在{targetPlanet.ChineseName}。";
            if (await _cosmic.IsRunningAsync(cancellationToken).ConfigureAwait(false))
                throw new ProgressionException("宇宙探索还在运行，不能换星球。");
            if (await _cosmic.HasMissionAsync(cancellationToken).ConfigureAwait(false))
                throw new ProgressionException("还有接了没交的探索任务，现在离开会放弃它并断掉金星连锁。先交掉或放弃再换星球。");
            await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
            if (!await _game.WaitFreeAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false))
                throw new ProgressionException("角色一直在忙，不能离开星球。");
        }

        // An open recipe note (a run that stopped mid-order) keeps the crafting stance, and the teleport
        // then never starts (2026-11-23: five minutes at the estate).
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        if (EnsureHomeWorld is { } ensureHome && await ensureHome(cancellationToken).ConfigureAwait(false) is { } awayFromHome)
            throw new ProgressionException(awayFromHome);
        var navigator = _navigator() ?? throw new ProgressionException("寻路插件不可用，请安装并启用 Navex 或 vnavmesh。");
        // 175 = Bestways Burrow (最佳威兔洞), next to 驾行威; 174 (Sinus Lacrimarum) is across the map.
        var aetherytes = _data.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>();
        var aetheryte = aetherytes.GetRowOrDefault(BestwaysBurrowAetheryte) is { IsAetheryte: true } burrow && burrow.Territory.RowId == MareLamentorumTerritory
            ? burrow
            : aetherytes.LastOrDefault(row => row.IsAetheryte && row.Territory.RowId == MareLamentorumTerritory);
        if (aetheryte.RowId == 0)
            throw new ProgressionException("找不到月面（嘆息海）的以太之光。");
        Report("前往月面 驾行威");
        // Already on the moon near the shuttle: a teleport to the same aetheryte never "arrives".
        var nearShuttle = await _game.DistanceToAsync(MareLamentorumTerritory, DrivingwayPosition, cancellationToken).ConfigureAwait(false) is <= 150f;
        if (!nearShuttle && await navigator.TeleportToAetheryte(aetheryte.RowId, aetheryte.PlaceName.ValueNullable?.Name.ExtractText() ?? "月面", MareLamentorumTerritory, cancellationToken)
                .ConfigureAwait(false) == false)
            throw new ProgressionException("传送到月面失败（以太之光没有开或不能传送）。");
        if (onPlanet && await _cosmic.InCosmicTerritoryAsync(cancellationToken).ConfigureAwait(false))
            throw new ProgressionException("没能离开现在的星球，换星球停止。");

        // Not visible from the aetheryte: walk to its Level-sheet spot first.
        if (await FindDrivingwayAsync(cancellationToken).ConfigureAwait(false) is null
            && !await navigator.TravelTo(DrivingwayPosition, cancellationToken: cancellationToken).ConfigureAwait(false))
            throw new ProgressionException("没能走到月面的 驾行威 那里。");

        uint npc = 0;
        System.Numerics.Vector3? at = null;
        for (var i = 0; i < 20 && at is null; i++)
        {
            foreach (var id in DrivingwayNpcs)
            {
                if (await _game.NpcPositionAsync(id, cancellationToken).ConfigureAwait(false) is { } position)
                {
                    npc = id;
                    at = position;
                    break;
                }
            }

            if (at is null)
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        if (at is not { } target)
            throw new ProgressionException("在月面没有找到 驾行威。");
        if (await _game.FindNearbyNpcAsync([npc], 6f, cancellationToken).ConfigureAwait(false) == 0
            && !await navigator.TravelTo(target, cancellationToken: cancellationToken).ConfigureAwait(false))
            throw new ProgressionException("没能走到 驾行威 身边。");

        var destination = targetPlanet?.ChineseName ?? "宇宙探索星球";
        Report($"和 驾行威 交谈，前往{destination}");
        // Landing from the flight takes a moment; a talk then is refused ("跳跃中无法进行该操作", 2026-11-23).
        await _game.WaitFreeAsync(TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
        if (!await _game.InteractByNpcIdAsync(npc, cancellationToken).ConfigureAwait(false))
            throw new ProgressionException("没能和 驾行威 交谈。");
        var planetSelected = false;
        var talkedAt = DateTime.UtcNow;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(700, cancellationToken).ConfigureAwait(false);
            if (await _cosmic.InCosmicTerritoryAsync(cancellationToken).ConfigureAwait(false))
            {
                await _game.WaitIdleAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
                var landed = await ReadRelicNowAsync(cancellationToken).ConfigureAwait(false);
                var arrived = landed.PlanetName ?? "宇宙探索星球";
                if (targetPlanet is not null && landed.TerritoryId != targetPlanet.TerritoryId)
                    throw new ProgressionException($"本来要去{targetPlanet.ChineseName}，结果到了{arrived}，换星球停止。");
                Report($"已到{arrived}");
                return $"已到{arrived}。";
            }

            if (await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false) is { } question)
            {
                _log.Information($"[CosmicRelic] Drivingway asks: {question}");
                await _game.ConfirmYesnoAsync([string.Empty], cancellationToken).ConfigureAwait(false);
                continue;
            }

            // 选择目的地 (WKSPlanetSelect): the last planet visited is preselected; node 13 is 移动.
            if (await _game.IsAddonReadyAsync(PlanetSelectAddon, cancellationToken).ConfigureAwait(false))
            {
                if (targetPlanet is not null && !planetSelected)
                {
                    await SelectPlanetAsync(targetPlanet, cancellationToken).ConfigureAwait(false);
                    planetSelected = true;
                }

                await _game.ClickComponentAsync(PlanetSelectAddon, PlanetMoveButton, cancellationToken).ConfigureAwait(false);
                talkedAt = DateTime.UtcNow;
                continue;
            }

            if (await _game.PickFirstMenuEntryAsync(cancellationToken).ConfigureAwait(false)
                || await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false))
            {
                talkedAt = DateTime.UtcNow;
                continue;
            }

            // Nothing opened (the first talk was refused): once more while standing free.
            if (DateTime.UtcNow - talkedAt > TimeSpan.FromSeconds(6)
                && await _game.WaitFreeAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false))
            {
                talkedAt = DateTime.UtcNow;
                await _game.InteractByNpcIdAsync(npc, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new ProgressionException($"和 驾行威 交谈后没有进入{destination}（是不是不在原始服务器？）。");
    }

    /// <summary>
    /// Selects a planet in the open WKSPlanetSelect window, or throws without pressing 移动; failures
    /// log the window's values and nodes and close it.
    /// </summary>
    private async Task SelectPlanetAsync(MoonInfo planet, CancellationToken cancellationToken)
    {
        PlanetSelectState? state = null;
        for (var i = 0; i < 10 && state is null; i++)
        {
            if (i > 0)
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            state = await ReadPlanetSelectAsync(cancellationToken).ConfigureAwait(false);
        }

        if (RelicPlanner.RefusePlanet(state, planet, out var index) is { } refusal)
            throw await PlanetSelectFailedAsync(refusal, cancellationToken).ConfigureAwait(false);
        var current = await ShownPlanetAsync(state!, cancellationToken).ConfigureAwait(false) ?? state!.SelectedIndex;
        if (current == index)
            return;

        Report($"选择星球：{planet.ChineseName}");
        // A carousel: « is node 9, » is node 8, one planet per press (each only there when there is one
        // on that side). The selected index in the window's values stays at the first one; the name
        // under the picture is what changes (2026-11-23).
        for (var press = 0; press < state!.Names.Count && current != index; press++)
        {
            var arrow = index < current ? PlanetPreviousButton : PlanetNextButton;
            var pressed = await _game.ClickComponentAsync(PlanetSelectAddon, arrow, cancellationToken).ConfigureAwait(false);
            var shown = current;
            for (var i = 0; pressed && i < 10 && shown == current; i++)
            {
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
                shown = await ShownPlanetAsync(state, cancellationToken).ConfigureAwait(false) ?? current;
            }

            _log.Information($"[CosmicRelic] Planet arrow {arrow}: {state.Names[current]} → {state.Names[shown]}");
            if (shown == current)
                break;
            current = shown;
        }

        if (current != index || await ShownPlanetAsync(state, cancellationToken).ConfigureAwait(false) != index)
            throw await PlanetSelectFailedAsync($"在选星球窗口里没能选中{planet.ChineseName}，请手动过去后再点开始。", cancellationToken).ConfigureAwait(false);
        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The planet whose name the window shows, or null.</summary>
    private async Task<int?> ShownPlanetAsync(PlanetSelectState state, CancellationToken cancellationToken)
    {
        var texts = (await _game.ReadVisibleTextsAsync(PlanetSelectAddon, cancellationToken).ConfigureAwait(false)).Select(static t => t.Trim()).ToHashSet();
        var shown = Enumerable.Range(0, state.Names.Count).Where(i => texts.Contains(state.Names[i].Trim())).ToArray();
        return shown.Length == 1 ? shown[0] : null;
    }

    private async Task<PlanetSelectState?> ReadPlanetSelectAsync(CancellationToken cancellationToken)
        => RelicPlanner.ParsePlanetSelect(await _game.DumpAtkValuesAsync(PlanetSelectAddon, cancellationToken).ConfigureAwait(false));

    /// <summary>Ids of the window's visible component nodes ("id:type@x,y" in the dump).</summary>
    private async Task<List<uint>> PlanetSelectNodesAsync(CancellationToken cancellationToken)
    {
        var nodes = await _game.DumpComponentNodesAsync(PlanetSelectAddon, cancellationToken).ConfigureAwait(false);
        var ids = new List<uint>();
        foreach (var node in nodes.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (uint.TryParse(node.Split(':')[0], out var id) && !ids.Contains(id))
                ids.Add(id);
        }

        return ids;
    }

    private async Task<ProgressionException> PlanetSelectFailedAsync(string reason, CancellationToken cancellationToken)
    {
        _log.Warning($"[CosmicRelic] Planet select failed: {reason}");
        _log.Warning($"[CosmicRelic] {PlanetSelectAddon} values: {await _game.DumpAtkValuesAsync(PlanetSelectAddon, cancellationToken).ConfigureAwait(false)}");
        _log.Warning($"[CosmicRelic] {PlanetSelectAddon} nodes: {await _game.DumpComponentNodesAsync(PlanetSelectAddon, cancellationToken).ConfigureAwait(false)}");
        foreach (var node in await PlanetSelectNodesAsync(cancellationToken).ConfigureAwait(false))
        {
            var events = await _game.ListClickAsync(PlanetSelectAddon, node, -1, cancellationToken).ConfigureAwait(false);
            var children = await _game.DumpChildrenAsync(PlanetSelectAddon, node, cancellationToken).ConfigureAwait(false);
            _log.Warning($"[CosmicRelic] {PlanetSelectAddon} node {node} events [{events}] children {children}");
        }

        await _game.CloseAddonAsync(PlanetSelectAddon, cancellationToken).ConfigureAwait(false);
        return new ProgressionException(reason);
    }

    /// <summary>Reads (one job, or all when 0) and keeps the last known value of jobs that were not read.</summary>
    private async Task<CosmicRelicSnapshot> ReadRelicNowAsync(CancellationToken cancellationToken, byte onlyJob = 0)
    {
        var snapshot = await _cosmic.ReadRelicAsync(onlyJob, cancellationToken).ConfigureAwait(false)
                       ?? throw new ProgressionException("宇宙探索模块没有加载。");
        snapshot = Merge(_relicSnapshot, snapshot)!;
        _relicSnapshot = snapshot;
        return snapshot;
    }

    private static CosmicRelicSnapshot? Merge(CosmicRelicSnapshot? previous, CosmicRelicSnapshot? next)
    {
        if (previous is null || next is null || previous.TerritoryId != next.TerritoryId)
            return next;
        var old = previous.Jobs.ToDictionary(static j => j.Job);
        return next with
        {
            Jobs = next.Jobs.Select(j => j.Research.IsKnown || !old.TryGetValue(j.Job, out var known) ? j : j with { Research = known.Research }).ToList(),
        };
    }

    private static List<RelicJob> Ordered(CosmicRelicSnapshot snapshot, RelicRequest request)
    {
        var byJob = snapshot.Jobs.ToDictionary(static job => (uint)job.Job);
        var order = request.Order.Where(byJob.ContainsKey).Concat(byJob.Keys.Where(job => !request.Order.Contains(job))).ToList();
        return order.Select(job => byJob[job] with { Selected = request.Selected.Contains(job) }).ToList();
    }

    /// <summary>
    /// Works one job until it reaches the planet cap, the engine stops, or a turn-in raised its stage
    /// (then the new tool is equipped and the loop starts it again). False when the engine stopped
    /// on its own.
    /// </summary>
    private async Task<bool> WorkJobAsync(byte job, CosmicRelicSnapshot snapshot, RelicRequest request, CancellationToken cancellationToken)
    {
        var name = CosmicJobs.Name(job);
        var startStage = snapshot.Jobs.First(j => j.Job == job).Research.Stage;
        if (!snapshot.Running || snapshot.CurrentJob != job)
        {
            await StopCosmicAsync("换职业", cancellationToken).ConfigureAwait(false);
            await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
            await WearJobToolAsync(job, cancellationToken).ConfigureAwait(false);
            if (await _cosmic.CanStartAsync(cancellationToken).ConfigureAwait(false) is { } reason && reason.Length > 0)
            {
                _log.Warning($"[CosmicRelic] {name}: cosmic cannot start: {reason}");
            }

            Report($"肝武：{name} 开始（阶段 {startStage}/{RelicPlanner.FinalStage}）");
            if (!await _cosmic.StartResearchAsync(cancellationToken).ConfigureAwait(false))
            {
                var after = await ReadRelicNowAsync(cancellationToken).ConfigureAwait(false);
                Report($"肝武：{name} 的宇宙探索没能开始：{after.LastStopReason ?? "原因不明"}");
                await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
                return false;
            }
        }

        string? lastMission = null;
        while (true)
        {
            await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
            var now = await ReadRelicNowAsync(cancellationToken, job).ConfigureAwait(false);
            var state = now.Jobs.First(j => j.Job == job);
            _relicDoing = $"{name} · {now.PlanetName ?? "?"} · {now.Mission ?? now.Status}";
            // Each new mission is progress (keeps the watchdog from calling a long run stuck).
            if (now.Mission is { Length: > 0 } mission && mission != lastMission)
            {
                lastMission = mission;
                Report($"肝武：{name}（阶段 {state.Research.Stage}/{RelicPlanner.FinalStage}）· {mission}");
            }
            if (!now.Running)
            {
                _log.Warning($"[CosmicRelic] {name}: cosmic stopped: {now.LastStopReason}");
                Report($"肝武：宇宙探索停了（{now.LastStopReason ?? "原因不明"}），重新开始");
                return false;
            }

            if (state.Research.IsKnown && state.Research.Stage > startStage)
            {
                // A turn-in happened: the new tool is in the bag/armoury. Equip it between missions.
                Report($"肝武：{name} 升到第 {state.Research.Stage} 阶，换上新工具");
                await StopCosmicAsync("换新工具", cancellationToken).ConfigureAwait(false);
                await WearJobToolAsync(job, cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (state.Research.IsKnown && !RelicPlanner.OpenHere(state, now.PlanetCap))
            {
                Report($"肝武：{name} 在本星球已到上限 {now.PlanetCap} 阶");
                await StopCosmicAsync("本星球已到上限", cancellationToken).ConfigureAwait(false);
                return true;
            }
        }
    }

    /// <summary>Cosmic leveling for a job whose next tool needs a higher class level.</summary>
    private async Task LevelForToolAsync(RelicDecision decision, CancellationToken cancellationToken)
    {
        var job = decision.Job;
        var stage = (byte)(_relicSnapshot!.Jobs.First(j => j.Job == job).Research.Stage + 1);
        var target = RelicPlanner.LevelForStage(stage);
        Report($"肝武：{decision.Reason} 先练级");
        await StopCosmicAsync("练级", cancellationToken).ConfigureAwait(false);
        await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
        if (!await _cosmic.StartLevelingAsync(cancellationToken).ConfigureAwait(false))
            throw new ProgressionException($"{CosmicJobs.Name(job)} 需要 {target} 级，宇宙练级没能开始。");
        while (true)
        {
            await Task.Delay(10_000, cancellationToken).ConfigureAwait(false);
            var now = await ReadRelicNowAsync(cancellationToken).ConfigureAwait(false);
            _relicDoing = $"{CosmicJobs.Name(job)} · 练级到 {target} · {now.Mission ?? now.Status}";
            if (now.Jobs.First(j => j.Job == job).Level >= target)
                break;
            if (!now.Running)
                throw new ProgressionException($"宇宙练级停了：{now.LastStopReason ?? "原因不明"}");
        }

        await StopCosmicAsync("练级完成", cancellationToken).ConfigureAwait(false);
    }

    private async Task StopCosmicAsync(string reason, CancellationToken cancellationToken)
    {
        if (await _cosmic.IsRunningAsync(CancellationToken.None).ConfigureAwait(false))
            await _cosmic.StopAsync(reason, graceful: !cancellationToken.IsCancellationRequested, TimeSpan.FromMinutes(15), cancellationToken)
                .ConfigureAwait(false);
    }

    /// <summary>
    /// Equips the best main hand this job can use (the newest cosmic tool after a turn-in) and saves
    /// it into the current gear set, so later job switches keep it. Replaces the Stylist call.
    /// </summary>
    internal async Task<bool> EquipBestToolAsync(byte job, CancellationToken cancellationToken)
    {
        var level = (await _game.ReadJobLevelsAsync([job], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(job);
        var (equipped, candidates) = await _game.ReadMainHandsAsync(cancellationToken).ConfigureAwait(false);
        var items = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        int ItemLevel(uint id) => items.GetRowOrDefault(id) is { } row ? (int)row.LevelItem.RowId : 0;
        bool Usable(uint id)
            => items.GetRowOrDefault(id) is { } row
               && row.EquipSlotCategory.ValueNullable?.MainHand == 1
               && row.LevelEquip <= level
               && row.ClassJobCategory.ValueNullable is { } category && Allows(category, job);
        var best = candidates.Where(Usable).OrderByDescending(ItemLevel).FirstOrDefault();
        // The worn main hand only counts when this job can use it (switching from another job).
        if (equipped != 0 && !Usable(equipped))
            equipped = 0;
        if (best == 0 || (equipped != 0 && ItemLevel(best) <= ItemLevel(equipped)))
        {
            _log.Information($"[CosmicRelic] {CosmicJobs.Name(job)} keeps {ItemName(equipped)} (item level {ItemLevel(equipped)}); best spare {(best == 0 ? "none" : $"{ItemName(best)} ({ItemLevel(best)})")}.");
            return false;
        }
        if (!await _game.EquipAsync(best, GearSlot.MainHand, 0, cancellationToken).ConfigureAwait(false))
        {
            _log.Warning($"[CosmicRelic] Could not equip {ItemName(best)} for {CosmicJobs.Name(job)}.");
            return false;
        }

        // Save into the job's own set only (never into whatever set happens to be "current"); the
        // job changes a moment after its tool is on.
        var saved = false;
        for (var i = 0; i < 20 && await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false) != job; i++)
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        if (await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false) == job
            && (await _game.FindGearsetAsync(job, cancellationToken).ConfigureAwait(false)).Id is var setId and >= 0)
            saved = await _game.SaveGearsetAsync(setId, cancellationToken).ConfigureAwait(false);
        Report($"肝武：{CosmicJobs.Name(job)} 装上 {ItemName(best)}（品级 {ItemLevel(best)}）{(saved ? "，已存进套装" : "，套装没存上")}");
        return true;
    }

    private static bool Allows(Lumina.Excel.Sheets.ClassJobCategory category, byte job) => job switch
    {
        8 => category.CRP,
        9 => category.BSM,
        10 => category.ARM,
        11 => category.GSM,
        12 => category.LTW,
        13 => category.WVR,
        14 => category.ALC,
        15 => category.CUL,
        16 => category.MIN,
        17 => category.BTN,
        18 => category.FSH,
        _ => false,
    };
}
