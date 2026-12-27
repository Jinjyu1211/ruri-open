using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Models;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>What only exists in and around solo duties.</summary>
public interface IQuestSoloDutyGame
{
    Task<bool> HasConditionAsync(QuestSoloDutyCondition condition, CancellationToken ct);

    /// <summary>True when the player is in no party (any more).</summary>
    Task<bool> LeavePartyAsync(CancellationToken ct);

    /// <summary>Answers the duty finder's confirmation when it is open.</summary>
    Task<bool> CommenceAsync(CancellationToken ct);
}

/// <summary>A solo duty to be played.</summary>
/// <param name="Plugin">The player's choice.</param>
/// <param name="InData">The quest data says that BossMod gets through it, or the player allowed it.</param>
public sealed record QuestSoloDutyRequest(QuestDutyInfo Duty, QuestSoloDutyPlugin Plugin, bool InData);

/// <summary>How the fighting plugin gets on.</summary>
/// <param name="Text">For the player; empty when there is nothing to tell.</param>
/// <param name="Lost">Why it does not play any more, null while it does.</param>
public readonly record struct QuestSoloDutyPulse(string? Text, string? Lost);

/// <summary>A plugin that plays solo duties.</summary>
public interface IQuestSoloDutyPlugin
{
    string Name { get; }

    /// <summary>Null when it can play the duty, otherwise why not (goes after the name).</summary>
    Task<string?> WhyNotAsync(QuestSoloDutyRequest request, CancellationToken ct);

    /// <summary>It needs no help with walking and interacting in the duty.</summary>
    Task<bool> PlaysWholeDutyAsync(QuestDutyInfo duty, CancellationToken ct);

    /// <summary>Called before the duty is entered, or inside it. Null on success, otherwise why not.</summary>
    Task<string?> ArmAsync(QuestDutyInfo duty, CancellationToken ct);

    /// <summary>Called inside the duty. Null on success, otherwise why not.</summary>
    Task<string?> EnableAsync(QuestSoloDutyAi mode, CancellationToken ct);

    /// <summary>Called about every second while enabled: keeps it at it after it stopped by itself.</summary>
    /// <param name="busy">Loading, cutscene or lying on the ground.</param>
    Task<QuestSoloDutyPulse> KeepAsync(bool busy, CancellationToken ct);

    /// <summary>Stops it and gives back everything that was changed. Safe to call when not enabled.</summary>
    Task DisableAsync();
}

/// <summary>Plays solo duties with whichever plugin can.</summary>
public interface IQuestSoloDuty : IQuestSoloDutyGame
{
    /// <summary>The armed plugin needs no help with walking and interacting.</summary>
    bool PlaysWholeDuty { get; }

    /// <summary>Null when some plugin can play the duty, otherwise why not.</summary>
    Task<string?> WhyNotAsync(QuestSoloDutyRequest request, CancellationToken ct);

    /// <summary>Chooses the plugin and readies it. Null on success (also when it is ready already), otherwise why not.</summary>
    Task<string?> ArmAsync(QuestSoloDutyRequest request, CancellationToken ct);

    /// <summary>Null on success, otherwise why not.</summary>
    Task<string?> EnableAsync(QuestSoloDutyAi mode, CancellationToken ct);

    /// <param name="busy">Loading, cutscene or lying on the ground.</param>
    Task<QuestSoloDutyPulse> KeepAsync(bool busy, CancellationToken ct);

    /// <summary>Stops the plugin for a while; <see cref="EnableAsync"/> goes on with it.</summary>
    Task PauseAsync();

    /// <summary>Stops the plugin and gives back everything that was changed. Safe to call when not armed.</summary>
    Task DisableAsync();
}

/// <summary>
/// Chooses who plays a solo duty: MasterPlayer when it has modules for it, else BossMod, else the player. Only one of
/// them is ever on.
/// </summary>
public sealed class QuestSoloDuty(
    IQuestSoloDutyGame game, IQuestSoloDutyPlugin masterPlayer, IQuestSoloDutyPlugin bossMod, Action<string>? log = null) : IQuestSoloDuty
{
    private readonly Action<string> _log = log ?? (static _ => { });
    private volatile IQuestSoloDutyPlugin? _armed;
    private volatile bool _playing;
    private uint _duty;

    /// <summary>A plugin plays the duty right now, so that no other may fight.</summary>
    public bool IsPlaying => _playing;

    public bool PlaysWholeDuty { get; private set; }

    public async Task<string?> WhyNotAsync(QuestSoloDutyRequest request, CancellationToken ct)
    {
        var reasons = new List<string>();
        foreach (var plugin in Candidates(request))
        {
            if (await plugin.WhyNotAsync(request, ct).ConfigureAwait(false) is not { } why)
                return null;
            reasons.Add($"{plugin.Name} {why}");
        }

        return LeftToPlayer(request, reasons);
    }

    public async Task<string?> ArmAsync(QuestSoloDutyRequest request, CancellationToken ct)
    {
        if (_armed is not null && _duty == request.Duty.Id)
            return null;
        await DisableAsync().ConfigureAwait(false);
        var reasons = new List<string>();
        foreach (var plugin in Candidates(request))
        {
            var why = await plugin.WhyNotAsync(request, ct).ConfigureAwait(false);
            if (why is null)
            {
                // Noted first, so that a start that is cut off is stopped as well.
                _duty = request.Duty.Id;
                _armed = plugin;
                PlaysWholeDuty = await plugin.PlaysWholeDutyAsync(request.Duty, ct).ConfigureAwait(false);
                why = await plugin.ArmAsync(request.Duty, ct).ConfigureAwait(false);
                if (why is null)
                {
                    _log($"{plugin.Name} plays duty {request.Duty.Id} \"{request.Duty.Name}\" (choice {request.Plugin}, whole {PlaysWholeDuty}, in data {request.InData}).");
                    return null;
                }

                await DisableAsync().ConfigureAwait(false);
            }

            _log($"{plugin.Name} does not play duty {request.Duty.Id} \"{request.Duty.Name}\": {why}.");
            reasons.Add($"{plugin.Name} {why}");
        }

        return LeftToPlayer(request, reasons);
    }

    public async Task<string?> EnableAsync(QuestSoloDutyAi mode, CancellationToken ct)
    {
        if (_armed is not { } plugin)
            return "没有选好由谁来打";
        _playing = true;
        if (await plugin.EnableAsync(mode, ct).ConfigureAwait(false) is not { } refused)
            return null;
        _playing = false;
        return $"{plugin.Name} 没能开始打：{refused}";
    }

    public async Task<QuestSoloDutyPulse> KeepAsync(bool busy, CancellationToken ct)
    {
        if (_armed is not { } plugin)
            return default;
        var pulse = await plugin.KeepAsync(busy, ct).ConfigureAwait(false);
        return new QuestSoloDutyPulse(
            string.IsNullOrEmpty(pulse.Text) ? null : $"{plugin.Name}：{pulse.Text}",
            pulse.Lost is { } lost ? $"{plugin.Name} 打不下去了：{lost}" : null);
    }

    public async Task PauseAsync()
    {
        _playing = false;
        if (_armed is { } plugin)
            await plugin.DisableAsync().ConfigureAwait(false);
    }

    public async Task DisableAsync()
    {
        _playing = false;
        if (_armed is not { } plugin)
            return;
        _armed = null;
        _duty = 0;
        PlaysWholeDuty = false;
        await plugin.DisableAsync().ConfigureAwait(false);
    }

    public Task<bool> HasConditionAsync(QuestSoloDutyCondition condition, CancellationToken ct) => game.HasConditionAsync(condition, ct);

    public Task<bool> LeavePartyAsync(CancellationToken ct) => game.LeavePartyAsync(ct);

    public Task<bool> CommenceAsync(CancellationToken ct) => game.CommenceAsync(ct);

    private IReadOnlyList<IQuestSoloDutyPlugin> Candidates(QuestSoloDutyRequest request) => request.Plugin switch
    {
        QuestSoloDutyPlugin.None => [],
        QuestSoloDutyPlugin.MasterPlayer => [masterPlayer],
        QuestSoloDutyPlugin.BossMod => [bossMod],
        _ => [masterPlayer, bossMod],
    };

    private static string LeftToPlayer(QuestSoloDutyRequest request, IReadOnlyList<string> reasons) =>
        $"{(reasons.Count == 0 ? "设置里选了单人副本自己打" : string.Join('，', reasons))}，请自己打单人任务「{request.Duty.Name}」";
}
