using Grpc.Core;

namespace TGame.Server.Logic;

internal static class FarmProduction
{
    internal static long ReadyAt(FarmOptions farm, long now, int days)
    {
        var readyAt = ((Int128)farm.GameDayAt(now) + days) * farm.DayMilliseconds;
        if (readyAt > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            throw AccountDirectory.Error(StatusCode.OutOfRange, "完工时间超出游戏日历。");
        }
        return (long)readyAt;
    }
}
