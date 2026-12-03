namespace TGame.Server.Engine;

public sealed partial class EntityManager
{
    private CancellationToken creationLifetime;

    public Task DrainPersistentOnStopAsync(EntityStorageOptions options, ServerProcess process, GameLog log, CancellationToken stop)
    {
        return logic.InvokeAsync(async () =>
        {
            creationLifetime = stop;
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // 进程关门，已接纳的根任务仍可等待存档和重连。
            }

            // 先为每个实体发起关闭，一个等待回调或存储确认的实体不会阻止其他实体收尾。
            var ids = GetPersistentEntityIds().Concat(GetClosingPersistentIds()).ToArray();
            await Task.WhenAll(ids.Select(DrainAsync));

            async Task DrainAsync(string id)
            {
                while (true)
                {
                    try
                    {
                        await DestroyAsync(id);
                        return;
                    }
                    catch (Exception error)
                    {
                        log.Error(ServerLogEvents.FinalSaveFailed, process.Role, entity: id, detail: error.ToString());
                    }

                    await Task.Delay(options.FinalRetryMilliseconds);
                }
            }
        });
    }
}
