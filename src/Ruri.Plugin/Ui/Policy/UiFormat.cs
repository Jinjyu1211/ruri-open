using System;

namespace Ruri.Ui.Policy;

/// <summary>Number / duration formatting shared by every screen.</summary>
internal static class UiFormat
{
    /// <summary>"2小时05分" / "3分07秒" / "12秒"; negative durations clamp to zero.</summary>
    public static string Duration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
            duration = TimeSpan.Zero;
        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours}小时{duration.Minutes:D2}分";
        if (duration.TotalMinutes >= 1)
            return $"{(int)duration.TotalMinutes}分{duration.Seconds:D2}秒";
        return $"{Math.Max(0, (int)Math.Ceiling(duration.TotalSeconds))}秒";
    }

    /// <summary>"12,345 金币"; <paramref name="atLeast"/> prefixes "至少 " for partially priced totals.</summary>
    public static string Gil(long gil, bool atLeast = false)
        => $"{(atLeast ? "至少 " : string.Empty)}{gil:N0} 金币";

    /// <summary>Elapsed time since <paramref name="since"/> as "刚刚" / "3分07秒前".</summary>
    public static string Age(DateTimeOffset since, DateTimeOffset now)
    {
        var age = now > since ? now - since : TimeSpan.Zero;
        return age < TimeSpan.FromSeconds(5) ? "刚刚" : $"{Duration(age)}前";
    }

    /// <summary>Quantity with a multiplication sign, e.g. "×12".</summary>
    public static string Times(int quantity) => $"×{quantity:N0}";
}
