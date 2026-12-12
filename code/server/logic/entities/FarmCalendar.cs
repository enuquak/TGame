namespace TGame.Server.Logic;

internal static class FarmCalendar
{
    // 沿用全服天气的游戏日，不为离线农场启动定时器。
    internal static string DateLabel(this FarmOptions farm, long day)
    {
        const string seasons = "春夏秋冬";
        var season = seasons[(int)(day / farm.SeasonDays % seasons.Length)];
        return $"{season}季 {day % farm.SeasonDays + 1} 日";
    }
}
