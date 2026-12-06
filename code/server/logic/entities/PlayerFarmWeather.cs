using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private static void SettleFarmRain(SavedFarmPlotState plot, FarmOptions farm, long day)
    {
        if (farm.Weather is not { } weather)
        {
            return;
        }
        int remaining = farm.Crops[plot.Crop].GrowthDays - plot.WaterCount;
        if (remaining <= 0)
        {
            return;
        }

        long todayAt = day * farm.DayMilliseconds;
        if (!plot.HasRainFromAt)
        {
            // 旧地块只能从已知浇水的到期边界补雨。缺少时间记录时从今天接管。
            plot.RainFromAt = plot.HasGrowthDueAt ? plot.GrowthDueAt : todayAt;
        }
        long fromAt = plot.RainFromAt;
        if (plot.HasGrowthDueAt)
        {
            // 人工浇水已计入 WaterCount，换过日长也要保留它原定的 UTC 到期时刻。
            fromAt = Math.Max(fromAt, plot.GrowthDueAt);
        }
        if (fromAt >= todayAt)
        {
            return;
        }

        long firstDay = farm.GameDayAt(fromAt);
        if (firstDay * farm.DayMilliseconds < fromAt)
        {
            firstDay++;
        }
        long rain = weather.CountRain(firstDay, day);
        if (rain > 0)
        {
            plot.WaterCount += (int)Math.Min(rain, remaining);
        }
        plot.RainFromAt = todayAt;
    }
}
