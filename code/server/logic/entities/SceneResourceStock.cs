using TGame.Server.Engine;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class SceneSinglePoint
{
    private TaskCompletionSource refillChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private SceneResource CreateResource(string id, SceneSpawn spawn)
    {
        if (!Properties.ResourceStocks.ContainsKey(spawn.Key))
        {
            Properties.ResourceStocks.Add(spawn.Key, new ResourceStockState(logic, schema)
            {
                Round = 1,
                Remaining = spawn.Capacity
            });
        }
        return new SceneResource(id, spawn, this);
    }

    internal bool TryConsume(SceneResource resource, long round, DateTimeOffset now)
    {
        logic.VerifyAccess();
        if (Scene.Entry != this || resource.Scene != Scene || Hosting?.Routed(resource.X, resource.Y) == true)
        {
            return false;
        }

        var stock = resource.Stock;
        RefillIfDue(resource.Spawn, stock, now.ToUnixTimeMilliseconds());
        if (stock.Round != round || stock.Remaining < 1)
        {
            return false;
        }

        stock.Remaining--;
        if (stock.Remaining == 0)
        {
            stock.RefillAtUnixMs = RefillDeadline(resource.Spawn, now);
            refillChanged.TrySetResult();
        }
        return true;
    }

    internal async Task RunRefillsAsync(SceneDefinition definition, CancellationToken stop)
    {
        var resources = definition.Spawns.Where(spawn => spawn.IsResource).ToArray();
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var now = GameClock.GetUtcNow().ToUnixTimeMilliseconds();
            long earliest = long.MaxValue;
            foreach (var spawn in resources)
            {
                if (Hosting?.Routed(spawn.X, spawn.Y) == true)
                {
                    continue;
                }
                var stock = Properties.ResourceStocks[spawn.Key];
                RefillIfDue(spawn, stock, now);
                if (stock.Remaining == 0)
                {
                    earliest = Math.Min(earliest, stock.RefillAtUnixMs);
                }
            }

            if (refillChanged.Task.IsCompleted)
            {
                refillChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            using var timer = ScheduleRefill(earliest, refillChanged);
            await refillChanged.Task.WaitAsync(stop);
        }
    }

    internal static long RefillDeadline(SceneSpawn spawn, DateTimeOffset now) =>
        now.ToUnixTimeMilliseconds() + spawn.RefillSeconds * TimeSpan.MillisecondsPerSecond;

    private ITimer? ScheduleRefill(long dueAt, TaskCompletionSource changed)
    {
        static void Wake(object? state) => ((TaskCompletionSource)state!).TrySetResult();

        // 没有待补货资源，或游戏钟已接近 UTC 上限、无法到达下一轮的截止。
        if (dueAt > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            return null;
        }
        if (GameClock is ServerClock serverClock)
        {
            // 调时可能与扫描交错，直接挂到库存已保存的截止，回调只唤醒本轮扫描。
            return serverClock.CreateTimerAt(DateTimeOffset.FromUnixTimeMilliseconds(dueAt), Wake, changed);
        }

        var remaining = Math.Clamp(dueAt - GameClock.GetUtcNow().ToUnixTimeMilliseconds(), 0, int.MaxValue);
        var timer = GameClock.CreateTimer(Wake, changed, TimeSpan.FromMilliseconds(remaining), Timeout.InfiniteTimeSpan);
        if (GameClock.GetUtcNow().ToUnixTimeMilliseconds() >= dueAt)
        {
            changed.TrySetResult();
        }
        return timer;
    }

    private static void RefillIfDue(SceneSpawn spawn, ResourceStockState stock, long now)
    {
        if (stock.Remaining == 0 && stock.RefillAtUnixMs > 0 && now >= stock.RefillAtUnixMs)
        {
            stock.Round = checked(stock.Round + 1);
            stock.Remaining = spawn.Capacity;
            stock.RefillAtUnixMs = 0;
        }
    }
}
