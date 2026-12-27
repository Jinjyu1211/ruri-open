using System;
using Ruri.Ui.Lumin;

namespace Ruri.Ui.Policy;

/// <summary>
/// What the status header adds for the operation watchdog: an optional chip override
/// (stopping), a hint line (current phase / stop progress) and an optional banner
/// (suspected stall, abandoned operation). Null members mean "keep the default".
/// </summary>
internal readonly record struct OperationWatchText(
    string? ChipLabel,
    LuminTone ChipTone,
    bool ChipPulse,
    string? Hint,
    LuminTone HintTone,
    string? Banner,
    LuminTone BannerTone);

/// <summary>Pure text composition for the watchdog state shown in the main window header.</summary>
internal static class OperationWatchPolicy
{
    private static readonly OperationWatchText None = new(null, LuminTone.Neutral, false, null, LuminTone.Neutral, null, LuminTone.Neutral);

    public static OperationWatchText Describe(
        bool running,
        PluginOperationStatus? status,
        AbandonedOperationInfo? abandoned)
    {
        if (running && status is not null)
        {
            if (status.IsStopping)
            {
                var waited = status.SinceStopRequested ?? TimeSpan.Zero;
                return None with
                {
                    ChipLabel = "停止中",
                    ChipTone = LuminTone.Warn,
                    ChipPulse = true,
                    Hint = $"正在等待任务安全退出（已等待 {UiFormat.Duration(waited)}）；长时间不退出会被强制释放并锁定紧急停止。",
                    HintTone = LuminTone.Warn,
                };
            }

            var phase = string.IsNullOrWhiteSpace(status.Phase) ? null : status.Phase.Trim();
            var progressAge = status.SinceLastProgress < TimeSpan.FromSeconds(5)
                ? "刚刚有进展"
                : $"{UiFormat.Duration(status.SinceLastProgress)}前有进展";
            var hint = phase is null ? null : $"当前阶段：{phase} · {progressAge}";
            if (status.IsStalled)
            {
                return None with
                {
                    Hint = hint,
                    HintTone = LuminTone.Info,
                    Banner = $"任务已 {UiFormat.Duration(status.SinceLastProgress)} 没有新进展（阶段：{phase ?? "未报告"}）。"
                        + "可能卡住：请检查游戏画面和外部插件；钓鱼或限时采集点的长时间等待属于正常。需要时点“停止任务”。",
                    BannerTone = LuminTone.Warn,
                };
            }

            return None with { Hint = hint, HintTone = LuminTone.Info };
        }

        if (!running && abandoned is { HasExited: false })
        {
            return None with
            {
                Banner = $"任务“{UiText.OperationName(abandoned.Name)}”停止超时，已被强制释放（最后阶段：{abandoned.Phase ?? "未报告"}）。"
                    + "残留任务退出前不能复位紧急停止；若长时间不退出，请重载插件。",
                BannerTone = LuminTone.Bad,
            };
        }

        return None;
    }
}
