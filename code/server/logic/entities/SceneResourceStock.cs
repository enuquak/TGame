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
            stock.RefillAtUnixMs = now.AddSeconds(resource.Spawn.RefillSeconds).ToUnixTimeMilliseconds();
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
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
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
            if (earliest == long.MaxValue)
            {
                await refillChanged.Task.WaitAsync(stop);
                continue;
            }

            var wait = TimeSpan.FromMilliseconds(Math.Min(int.MaxValue, earliest - now));
            try
            {
                await refillChanged.Task.WaitAsync(wait, stop);
            }
            catch (TimeoutException)
            {
                // 到最早截止时间后重新检查，重复唤醒不会重复推进轮次。
            }
        }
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
