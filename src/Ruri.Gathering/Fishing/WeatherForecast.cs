using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using Ruri.Gathering.Data;

namespace Ruri.Gathering.Fishing;

/// <summary>
/// Eorzean weather forecast. Weather changes every 8 Eorzean hours (1400 real seconds); the
/// weather of a period is a deterministic function of its start time and the territory's
/// weather rate table.
/// </summary>
public sealed class WeatherForecast
{
    public const long PeriodMilliseconds = EorzeaTime.RealMillisecondsPerEorzeaHour * 8;

    private readonly FrozenDictionary<uint, (uint Weather, int Cumulative)[]> _rates;

    private WeatherForecast(FrozenDictionary<uint, (uint, int)[]> rates)
        => _rates = rates;

    public static WeatherForecast Load(IDataManager data)
    {
        var rates = new Dictionary<uint, (uint, int)[]>();
        foreach (var row in data.GetExcelSheet<WeatherRate>())
        {
            var list = new List<(uint, int)>();
            var sum  = 0;
            for (var i = 0; i < row.Rate.Count && i < row.Weather.Count; i++)
            {
                if (row.Rate[i] == 0)
                    continue;
                sum += row.Rate[i];
                list.Add((row.Weather[i].RowId, sum));
            }

            if (list.Count > 0)
                rates[row.RowId] = list.ToArray();
        }

        return new WeatherForecast(rates.ToFrozenDictionary());
    }

    /// <summary>Start of the weather period containing <paramref name="time"/>.</summary>
    public static DateTimeOffset PeriodStart(DateTimeOffset time)
    {
        var ms = time.ToUnixTimeMilliseconds();
        return DateTimeOffset.FromUnixTimeMilliseconds(ms - ms % PeriodMilliseconds);
    }

    /// <summary>Weather id for the period starting at <paramref name="periodStart"/>, or 0 if unknown.</summary>
    public uint WeatherAt(uint weatherRateId, DateTimeOffset periodStart)
    {
        if (!_rates.TryGetValue(weatherRateId, out var rates))
            return 0;

        var target = Target(periodStart);
        foreach (var (weather, cumulative) in rates)
            if (target < cumulative)
                return weather;
        return rates[^1].Weather;
    }

    /// <summary>The 0..99 roll the client derives from the period start.</summary>
    private static uint Target(DateTimeOffset periodStart)
    {
        var seconds = periodStart.ToUnixTimeSeconds();
        var bell    = seconds / 175;
        var increment = (uint)(bell + 8 - bell % 8) % 24;
        var day       = (uint)(seconds / 4200);
        var calcBase  = day * 100 + increment;
        var step1     = (calcBase << 11) ^ calcBase;
        var step2     = (step1 >> 8) ^ step1;
        return step2 % 100;
    }
}
