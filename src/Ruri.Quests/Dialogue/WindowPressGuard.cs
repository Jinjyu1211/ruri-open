using System;
using System.Collections.Generic;

namespace Ruri.Quests.Dialogue;

/// <summary>
/// Keeps a window from being answered twice. A window is known by its name, its opening and what
/// it shows; the same one is pressed again only after the retry time, and only a few times.
/// </summary>
public sealed class WindowPressGuard
{
    public const int DefaultPresses = 4;
    public static readonly TimeSpan DefaultRetry = TimeSpan.FromSeconds(1.5);

    private readonly Dictionary<string, Press> _last = [];

    private readonly record struct Press(long Opening, string Content, DateTimeOffset At, int Count)
    {
        public bool Is(long opening, string content) => Opening == opening && Content == content;
    }

    public bool MayPress(string window, long opening, string content, DateTimeOffset now, TimeSpan? retry = null, int presses = DefaultPresses)
        => !_last.TryGetValue(window, out var last)
           || !last.Is(opening, content)
           || (last.Count < presses && now - last.At >= (retry ?? DefaultRetry));

    /// <summary>Notes a press.</summary>
    public void Pressed(string window, long opening, string content, DateTimeOffset now)
    {
        var count = _last.TryGetValue(window, out var last) && last.Is(opening, content) ? last.Count + 1 : 1;
        _last[window] = new Press(opening, content, now, count);
    }

    /// <summary>The window has been pressed as often as allowed and is still there.</summary>
    public bool IsExhausted(string window, long opening, string content, int presses = DefaultPresses)
        => _last.TryGetValue(window, out var last) && last.Is(opening, content) && last.Count >= presses;

    /// <summary>The window is closed.</summary>
    public void Forget(string window) => _last.Remove(window);

    public void Clear() => _last.Clear();
}
