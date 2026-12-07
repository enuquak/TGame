using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private static void SettleFarmWater(SavedFarmPlotState plot, FarmOptions farm, long day, long? sprinklerAt)
    {
        if (farm.Weather is null && sprinklerAt is null)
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
        // 没有设备的日期按雨日累计，启用后的每个完整游戏日都浇一次。
        long sprinklerDay = day;
        if (sprinklerAt is { } starts)
        {
            long firstActiveDay = farm.GameDayAt(starts);
            if (firstActiveDay * farm.DayMilliseconds < starts)
            {
                firstActiveDay++;
            }
            sprinklerDay = Math.Clamp(firstActiveDay, firstDay, day);
        }
        long wetDays = day - sprinklerDay + (farm.Weather?.CountRain(firstDay, sprinklerDay) ?? 0);
        if (wetDays > 0)
        {
            plot.WaterCount += (int)Math.Min(wetDays, remaining);
        }
        plot.RainFromAt = todayAt;
    }
}
