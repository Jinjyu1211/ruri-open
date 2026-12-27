using System;
using System.Threading;
using Ruri.Quests.Steps.Interactions;

namespace Ruri.Quests.Engine;

/// <summary>
/// Passes on what the player has to do: as a report, and as an alert. A step that is done again does not alert again
/// at once.
/// </summary>
public sealed class QuestNotifier : IQuestNotifier
{
    public static readonly TimeSpan Repeat = TimeSpan.FromMinutes(1);

    private readonly Lock _sync = new();
    private readonly Action<string> _report;
    private readonly Action<string>? _alert;
    private readonly Func<DateTimeOffset> _now;
    private (string Text, DateTimeOffset At)? _last;

    /// <param name="alert">Shows the text where the player sees it without the plugin window; called from any thread.</param>
    public QuestNotifier(Action<string> report, Action<string>? alert, Func<DateTimeOffset>? now = null)
    {
        _report = report ?? throw new ArgumentNullException(nameof(report));
        _alert = alert;
        _now = now ?? (static () => DateTimeOffset.UtcNow);
    }

    public void NeedsPlayer(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        _report(text);
        lock (_sync)
        {
            var now = _now();
            if (_last is { } last && last.Text == text && now - last.At < Repeat)
                return;
            _last = (text, now);
        }

        _alert?.Invoke(text);
    }
}
