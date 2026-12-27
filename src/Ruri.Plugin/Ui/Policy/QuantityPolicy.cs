using System;

namespace Ruri.Ui.Policy;

/// <summary>Bounded quantity arithmetic for steppers (never overflows, never leaves [min, max]).</summary>
internal static class QuantityPolicy
{
    public const int OrderMinimum = 1;
    public const int OrderMaximum = 999_999;

    /// <summary>Quick picks offered next to order quantity steppers.</summary>
    public static readonly int[] OrderQuickPicks = [1, 5, 10, 20, 99];

    public static int Clamp(int value, int min, int max)
    {
        if (max < min)
            (min, max) = (max, min);
        return Math.Clamp(value, min, max);
    }

    public static int Step(int value, int delta, int min, int max)
        => Clamp((int)Math.Clamp((long)value + delta, int.MinValue, int.MaxValue), min, max);
}

/// <summary>
/// Explains what an order quantity means for "本次新增" (absolute) versus "补到库存总量"
/// (restock) using the inventory count the player already has.
/// </summary>
internal static class QuantityIntentPolicy
{
    public readonly record struct Explanation(int ToProduce, bool AlreadySatisfied, string Text);

    public static Explanation Explain(bool restock, int quantity, int owned, string unit = "个")
    {
        quantity = Math.Max(0, quantity);
        owned = Math.Max(0, owned);
        if (!restock)
        {
            return new Explanation(
                quantity,
                false,
                owned > 0
                    ? $"库存已有 {owned:N0}{unit}，本次再新增 {quantity:N0}{unit}（完成后共 {owned + (long)quantity:N0}{unit}）。"
                    : $"本次新增 {quantity:N0}{unit}。");
        }

        var missing = Math.Max(0, quantity - owned);
        return missing == 0
            ? new Explanation(0, true, $"库存已有 {owned:N0}{unit}，已达到目标 {quantity:N0}{unit}，无需再生产。")
            : new Explanation(missing, false, $"库存已有 {owned:N0}{unit}，补到 {quantity:N0}{unit} 还需新增 {missing:N0}{unit}。");
    }
}
