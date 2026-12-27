using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Fete;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 天穹同庆 (Firmament fêtes): waits in 天穹街 for the special FATEs 1712–1716 and plays 组装玩偶,
/// 剃牦牛毛, 收集玩偶 and 分发礼物; 一起享受庆典吧 (emotes) only records the mascots' emotes for
/// now. Stays on the chosen DoH/DoL job until the end (rewards need it). Experimental, pending
/// manual validation.
/// </summary>
internal sealed partial class ProgressionHub
{
    private static readonly Random FeteJitter = new();


    /// <summary>A fête comes every 2 h: longer than that without any fête FATE means the period is over.</summary>
    private static readonly TimeSpan FeteQuietLimit = TimeSpan.FromMinutes(130);

    public sealed record FeteRequest(uint JobId, int MaxMinutes, int ExtraPoints);

    /// <summary>Last state line for the page.</summary>
    public string FeteStatus { get; private set; } = string.Empty;

    public async Task<string> RunFeteAsync(FeteRequest request, CancellationToken cancellationToken)
    {
        if (!JobNames.IsCrafter(request.JobId) && !JobNames.IsGatherer(request.JobId))
            throw new ProgressionException("庆典只能用能工巧匠或大地使者参加。");
        var navigator = _navigator() ?? throw new ProgressionException("寻路插件不可用，请安装并启用 Navex 或 vnavmesh。");
        // Same way in as 天穹街重建 (Lifestream 「firmament」), so only one path needs validating.
        await GoToFirmamentAsync(cancellationToken).ConfigureAwait(false);

        await SwitchJobAsync(request.JobId, cancellationToken).ConfigureAwait(false);
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(Math.Clamp(request.MaxMinutes, 5, 240));
        var played = new List<string>();
        var quietSince = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fates = await _game.Fete.ReadFetesAsync(cancellationToken).ConfigureAwait(false);
            var running = fates.FirstOrDefault(static f => f.State.Contains("Running", StringComparison.OrdinalIgnoreCase));
            if (fates.Count > 0)
                quietSince = DateTime.UtcNow;
            else if (DateTime.UtcNow - quietSince > FeteQuietLimit)
            {
                // A fête period is 12 fêtes over 24 h, then 1–2 days of rest (2026-11-29: none at 07:00 after the
                // 11-28 evening ones): waiting on does nothing.
                played.Add($"{(int)FeteQuietLimit.TotalMinutes} 分钟里一场庆典都没有，庆典期可能已经结束（一期 24 小时，之后休息 1～2 天，看任务列表里的倒计时）");
                break;
            }

            if (running is null)
            {
                FeteStatus = fates.Count == 0 ? "等庆典开始（现在没有庆典 FATE）" : "等下一场：" + string.Join("、", fates.Select(f => $"{FetePlanner.Name(FetePlanner.GameForFate(f.FateId))}={f.State}"));
                Report($"庆典：{FeteStatus}");
                if (fates.FirstOrDefault(static f => f.State.Contains("Prepar", StringComparison.OrdinalIgnoreCase)) is { } next)
                    await GoToFeteAsync(next, FetePlanner.GameForFate(next.FateId), navigator, cancellationToken).ConfigureAwait(false);
                await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var game = FetePlanner.GameForFate(running.FateId);
            var result = await PlayFeteAsync(running, game, request, navigator, cancellationToken).ConfigureAwait(false);
            played.Add($"{FetePlanner.Name(game)}：{result}");
        }

        var summary = played.Count == 0 ? "庆典：这段时间里没有开场。" : "庆典：" + string.Join("；", played);
        Report(summary);
        return summary;
    }

    /// <summary>The FATEs cover the whole district and their centres are not on the ground: 诗伯门 (seen live 2026-11-24).</summary>
    private static readonly Vector3 GateSpot = new(50f, 0f, -150f);

    /// <summary>Places by the aethernet to look around from, in the order they are tried.</summary>
    private static readonly Vector3[] FeteSpots =
    [
        new(76f, -18.5f, 7f), new(50f, 0f, -150f), new(-91.7f, 0f, -113f), new(-78.8f, 0f, 78f), new(207.8f, -40f, -23f),
        new(-132.5f, 10f, -12f), new(149.5f, -50f, 100f),
    ];

    private readonly Dictionary<FeteGame, Vector3> _feteSpots = new() { [FeteGame.Emote] = GateSpot, [FeteGame.Yak] = GateSpot, [FeteGame.Doll] = FeteSpots[0],
        [FeteGame.LuckyDoll] = new(-81.7f, 0f, -14f), [FeteGame.Gifts] = FeteSpots[0] };

    private async Task GoToFeteAsync(FeteFate fate, FeteGame game, Ruri.Core.Interfaces.INavigator navigator, CancellationToken cancellationToken)
    {
        var (eobjs, bnpcs) = FetePlanner.Watched(game);
        async Task<Vector3?> SeenAsync()
        {
            var (objects, _) = await _game.Fete.ReadObjectsAsync(eobjs, bnpcs, cancellationToken).ConfigureAwait(false);
            return objects.Count > 0 ? objects[0].Position : null;
        }

        if (await SeenAsync().ConfigureAwait(false) is { } near)
        {
            _feteSpots[game] = near;
            return;
        }

        var spots = FeteSpots.AsEnumerable();
        if (fate.Radius < 150f)
            spots = spots.Prepend(fate.Location);
        if (_feteSpots.TryGetValue(game, out var known))
            spots = spots.Prepend(known);
        foreach (var spot in spots)
        {
            try
            {
                await navigator.TravelTo(spot, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warning(ex, $"[Fete] No way to {spot}.");
                continue;
            }

            await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
            if (await SeenAsync().ConfigureAwait(false) is { } seen)
            {
                _feteSpots[game] = seen;
                _log.Information($"[Fete] {FetePlanner.Name(game)} is at {seen} (seen from {spot}).");
                return;
            }

            if ((await _game.Fete.ReadFetesAsync(cancellationToken).ConfigureAwait(false)).All(f => f.FateId != fate.FateId))
                return;
        }
    }

    private Dictionary<ushort, ushort>? _emoteOfTimeline;

    /// <summary>Emotes by the animation they play.</summary>
    private ushort? EmoteOf(ushort timeline)
    {
        if (_emoteOfTimeline is null)
        {
            _emoteOfTimeline = [];
            foreach (var emote in _data.GetExcelSheet<Lumina.Excel.Sheets.Emote>())
            {
                foreach (var line in emote.ActionTimeline)
                {
                    if (line.RowId != 0 && emote.Name.ExtractText().Length > 0)
                        _emoteOfTimeline.TryAdd((ushort)line.RowId, (ushort)emote.RowId);
                }
            }
        }

        return _emoteOfTimeline.TryGetValue(timeline, out var found) ? found : null;
    }

    private async Task<string> PlayFeteAsync(FeteFate fate, FeteGame game, FeteRequest request, Ruri.Core.Interfaces.INavigator navigator, CancellationToken cancellationToken)
    {
        Report($"庆典：{FetePlanner.Name(game)} 开始");
        _log.Information($"[Fete] {fate.FateId} at {fate.Location} r{fate.Radius}");
        await GoToFeteAsync(fate, game, navigator, cancellationToken).ConfigureAwait(false);
        var (eobjs, bnpcs) = FetePlanner.Watched(game);
        var eventItem = game switch { FeteGame.Yak => FetePlanner.YakHairItem, FeteGame.LuckyDoll => FetePlanner.LuckyDollItem, _ => 0u };
        var holdingDoll = false;
        var heldGift = GiftKind.None;
        var target = FetePlanner.GoldScore(game) + Math.Max(0, request.ExtraPoints);
        var lastEmotes = string.Empty;
        var attempts = new FeteAttempts();
        var prompts = new FetePrompt();
        var nextJoin = DateTime.MinValue;
        var lastJoin = string.Empty;
        async Task MarkInteractionAsync()
            => prompts.MarkInteraction(DateTime.UtcNow, await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false));

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = (await _game.Fete.ReadFetesAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(f => f.FateId == fate.FateId);
            // After the end there is half a minute to hand in what one carries.
            var carrying = holdingDoll || heldGift != GiftKind.None
                || (eventItem != 0 && await _game.Fete.EventItemCountAsync(eventItem, cancellationToken).ConfigureAwait(false) > 0);
            var handInTime = carrying && now is not null && now.State.Contains("Ending", StringComparison.OrdinalIgnoreCase);
            if (now is null || (!handInTime && !now.State.Contains("Running", StringComparison.OrdinalIgnoreCase)))
                return $"结束（进度 {now?.Progress ?? fate.Progress}，交付 {now?.HandInCount ?? fate.HandInCount}）";
            // The button toggles: only while the status of taking part is missing.
            if (DateTime.UtcNow >= nextJoin
                && !(await _game.Fete.PlayerStatusesAsync(cancellationToken).ConfigureAwait(false)).Contains(FetePlanner.TakingPartStatus))
            {
                nextJoin = DateTime.UtcNow.AddSeconds(5);
                var join = await _game.Fete.JoinAsync(cancellationToken).ConfigureAwait(false);
                if (join != lastJoin)
                    _log.Information($"[Fete] Join: {join}");
                lastJoin = join;
            }

            FeteStatus = $"{FetePlanner.Name(game)}：进度 {now.Progress}%，交付 {now.HandInCount}（目标 {target}）";

            // Windows that can pop up: the hand-in window, confirmations, talk.
            if (await _game.IsAddonReadyAsync(NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false))
            {
                // Only the fête's own event item may be handed over; any other request is the player's.
                if (eventItem == 0 || await _game.Fete.EventItemCountAsync(eventItem, cancellationToken).ConfigureAwait(false) == 0)
                {
                    FeteStatus = "有别的上交窗口开着，没动它";
                    await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // A prompt the hand-over opens may be there already when it returns.
                var openBefore = await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false);
                await Trade.FillAndHandOverAsync(cancellationToken).ConfigureAwait(false);
                prompts.MarkInteraction(DateTime.UtcNow, openBefore);
                continue;
            }

            // Only a prompt the loop's own interaction just opened; invites, trades, raises and the
            // player's own prompts are neither confirmed nor declined.
            var prompt = await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false);
            if ((prompts.MayConfirm(DateTime.UtcNow, prompt) && await ConfirmFetePromptAsync(prompt!, cancellationToken).ConfigureAwait(false))
                || await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (game == FeteGame.Emote)
            {
                var emotes = await _game.Fete.ReadMascotEmotesAsync(cancellationToken).ConfigureAwait(false);
                if (emotes != lastEmotes)
                    _log.Information($"[Fete] Mascots: {emotes}; 得分 {now.HandInCount} 进度 {now.Progress}");
                lastEmotes = emotes;
                var mascots = await _game.Fete.ReadMascotsAsync(cancellationToken).ConfigureAwait(false);
                var me = (await _game.Fete.ReadObjectsAsync(eobjs, bnpcs, cancellationToken).ConfigureAwait(false)).Player;
                var shown = mascots.Select(m => (Mascot: m, Emote: EmoteOf(m.Timeline))).Where(static m => m.Emote is not null)
                    .OrderBy(m => Vector3.Distance(m.Mascot.Position, me)).FirstOrDefault();
                if (shown.Emote is { } wanted)
                {
                    if (Vector3.Distance(shown.Mascot.Position, me) > 4f)
                        await navigator.TravelTo(shown.Mascot.Position, cancellationToken: cancellationToken).ConfigureAwait(false);
                    var did = await _game.Fete.EmoteAtAsync(shown.Mascot.Id, wanted, cancellationToken).ConfigureAwait(false);
                    _log.Information($"[Fete] Emote {wanted} (timeline {shown.Mascot.Timeline}) at {shown.Mascot.NameId}: {did}");
                    await Task.Delay(2500, cancellationToken).ConfigureAwait(false);
                }
                else if (mascots.Count > 0 && mascots.All(m => Vector3.Distance(m.Position, me) > 8f))
                {
                    await navigator.TravelTo(mascots.OrderBy(m => Vector3.Distance(m.Position, me)).First().Position, cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (await _game.Fete.IsBusyAsync(cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var (objects, player) = await _game.Fete.ReadObjectsAsync(eobjs, bnpcs, cancellationToken).ConfigureAwait(false);
            var items = eventItem == 0 ? 0 : await _game.Fete.EventItemCountAsync(eventItem, cancellationToken).ConfigureAwait(false);
            var usable = objects.Where(o => attempts.MayTry(o.GameObjectId, DateTime.UtcNow)).ToArray();
            var step = FetePlanner.Next(new FeteView(game, usable, player, items, holdingDoll, heldGift));
            if (step.Target is null || step.Kind == FeteActionKind.Wait)
            {
                // Seen from afar only: the things to use are not in sight from here.
                if (_feteSpots.TryGetValue(game, out var place) && Vector3.Distance(place, player) > 25f)
                    await navigator.TravelTo(place, cancellationToken: cancellationToken).ConfigureAwait(false);
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var reach = step.Kind == FeteActionKind.Razor ? FetePlanner.RazorRange - 3f : 3f;
            if (Vector3.Distance(player, step.Target.Position) > reach)
            {
                await navigator.TravelTo(step.Target.Position, cancellationToken: cancellationToken).ConfigureAwait(false);
                continue;
            }

            Report($"庆典：{step.Why}");
            attempts.Note(step.Target.GameObjectId, $"{now.HandInCount}/{items}/{holdingDoll}/{heldGift}", DateTime.UtcNow);
            await MarkInteractionAsync().ConfigureAwait(false);
            var acted = step.Kind == FeteActionKind.Razor
                ? await _game.Fete.UseActionOnAsync(FetePlanner.RazorAction, step.Target.GameObjectId, cancellationToken).ConfigureAwait(false)
                : await _game.Fete.InteractAsync(step.Target.GameObjectId, cancellationToken).ConfigureAwait(false);
            // A short human-like pause between moves.
            await Task.Delay(700 + FeteJitter.Next(0, 600), cancellationToken).ConfigureAwait(false);
            if (!acted)
                continue;

            // Track what the player now carries.
            switch (game)
            {
                case FeteGame.Doll when step.Target.DataId == FetePlanner.Doll:
                    holdingDoll = true;
                    break;
                case FeteGame.Doll when step.Target.DataId == FetePlanner.Cart:
                    holdingDoll = false;
                    break;
                case FeteGame.Gifts when !step.Target.BattleNpc:
                    heldGift = FetePlanner.KindOfPile(step.Target.DataId);
                    break;
                case FeteGame.Gifts:
                    heldGift = GiftKind.None;
                    break;
            }
        }
    }

    /// <summary>
    /// Logs what changes around the fêtes (FATE states, watched objects, event items, statuses, windows)
    /// without doing anything: the first real round is for the data.
    /// </summary>
    public async Task<string> WatchFeteAsync(int minutes, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 240));
        var all = Enum.GetValues<FeteGame>().Select(FetePlanner.Watched).ToArray();
        var eobjs = all.SelectMany(static w => w.EObjs).ToHashSet();
        var bnpcs = all.SelectMany(static w => w.BNpcs).ToHashSet();
        var last = new Dictionary<string, string>();
        var changes = 0;
        void Log(string what, string value)
        {
            if (last.TryGetValue(what, out var before) && before == value)
                return;
            last[what] = value;
            changes++;
            _log.Information($"[Fete] {what}：{value}");
        }

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fates = await _game.Fete.ReadFetesAsync(cancellationToken).ConfigureAwait(false);
            Log("场次", fates.Count == 0 ? "没有" : string.Join("；", fates.Select(f => $"{f.FateId} {FetePlanner.Name(FetePlanner.GameForFate(f.FateId))} {f.State} 进度{f.Progress} 交付{f.HandInCount} @{f.Location} r{f.Radius}")));
            var (objects, _) = await _game.Fete.ReadObjectsAsync(eobjs, bnpcs, cancellationToken).ConfigureAwait(false);
            Log("对象", string.Join(" ", objects.GroupBy(static o => (o.BattleNpc, Id: o.BattleNpc ? o.NameId : o.DataId))
                .OrderBy(static g => g.Key.Id).Select(static g => $"{(g.Key.BattleNpc ? "B" : "E")}{g.Key.Id}×{g.Count()}(可选{g.Count(static o => o.Targetable)})")));
            Log("事件道具", $"牦牛毛{await _game.Fete.EventItemCountAsync(FetePlanner.YakHairItem, cancellationToken).ConfigureAwait(false)} 幸运玩偶{await _game.Fete.EventItemCountAsync(FetePlanner.LuckyDollItem, cancellationToken).ConfigureAwait(false)}");
            Log("状态", string.Join(",", await _game.Fete.PlayerStatusesAsync(cancellationToken).ConfigureAwait(false)));
            Log("窗口", string.Join(" ", (await _game.DescribeAddonsAsync(cancellationToken).ConfigureAwait(false)).Split(' ')
                .Where(static n => n.StartsWith("Fate", StringComparison.Ordinal) || n.StartsWith("_Fate", StringComparison.Ordinal) || n.Contains("Hwd", StringComparison.Ordinal)
                                   || n is "SelectYesno" or "SelectString" or "Request" or "Talk" or "_ActionContents" or "ActionContents")));
            Log("吉祥物", await _game.Fete.ReadMascotEmotesAsync(cancellationToken).ConfigureAwait(false));
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        return $"记录了 {changes} 次变化，见日志 [Fete]。";
    }

    private async Task<bool> ConfirmFetePromptAsync(string prompt, CancellationToken cancellationToken)
    {
        _log.Information($"[Fete] Confirming: {prompt.ReplaceLineEndings(" ")}");
        return await _game.ConfirmYesnoAsync([prompt], cancellationToken).ConfigureAwait(false);
    }
}
