using System;
using System.Collections.Generic;
using System.IO;

namespace TGame;

public sealed class FarmWeatherCycle
{
    private readonly int[] rainPrefix;
    private int Period => rainPrefix.Length - 1;

    internal FarmWeatherCycle(IReadOnlyList<string> days)
    {
        if (days.Count == 0)
        {
            throw new InvalidDataException("farm.weatherCycle 至少需要一天。");
        }
        rainPrefix = new int[days.Count + 1];
        for (int i = 0; i < days.Count; i++)
        {
            int rain = days[i] switch
            {
                "晴" => 0,
                "雨" => 1,
                _ => throw new InvalidDataException("farm.weatherCycle 只接受晴或雨。")
            };
            rainPrefix[i + 1] = rainPrefix[i] + rain;
        }
    }

    public long? NextRainAfter(long day)
    {
        for (int offset = 1; offset <= Period; offset++)
        {
            if (RainsOn(day + offset))
            {
                return day + offset;
            }
        }
        return null;
    }

    public bool RainsOn(long day) => CountRain(day, day + 1) != 0;

    // 两端累计值相减得到 [firstDay, endDay) 的雨日数，快进只需两次周期换算。
    public long CountRain(long firstDay, long endDay) => RainBefore(endDay) - RainBefore(firstDay);

    private long RainBefore(long day)
    {
        long cycles = Math.DivRem(day, Period, out long index);
        if (index < 0)
        {
            cycles--;
            index += Period;
        }
        return cycles * rainPrefix[^1] + rainPrefix[index];
    }
}
