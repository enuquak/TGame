namespace TGame.Server.Engine;

public sealed class EntitySaveScheduler
{
    private const string SaveFailed = "ENTITY_PERIODIC_SAVE_FAILED";
    private readonly Lock gate = new();
    private readonly GameLog log;
    private readonly LogicThread logic;
    private readonly EntityManager entities;
    private readonly ServerProcess process;
    private readonly EntitySaveOptions options;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private Task? lifetime;

    public EntitySaveScheduler(LogicThread logic, EntityManager entities, EntitySaveOptions options,
        ServerProcess process, GameLog log)
        : this(logic, entities, options, process, log, Task.Delay)
    {
    }

    internal EntitySaveScheduler(LogicThread logic, EntityManager entities, EntitySaveOptions options,
        ServerProcess process, GameLog log, Func<TimeSpan, CancellationToken, Task> delay)
    {
        options.Validate();
        this.log = log;
        this.logic = logic;
        this.entities = entities;
        this.process = process;
        this.options = options;
        this.delay = delay;
    }

    public Task RunAsync(CancellationToken stop)
    {
        lock (gate)
        {
            return lifetime ??= logic.InvokeAsync(() => RunLoopAsync(stop), stop);
        }
    }

    private async Task RunLoopAsync(CancellationToken stop)
    {
        var inFlight = new List<Task>();
        int interval = options.IntervalMilliseconds;
        try
        {
            // 黄金比例乘法散列让相邻实例编号的首批保存分散在整个周期内。
            const uint goldenRatio = 2654435769u;
            uint phase = unchecked((uint)process.ChannelId * goldenRatio);
            long offset = ((long)phase * interval) >> 32;
            await delay(TimeSpan.FromMilliseconds(offset), stop);

            while (!stop.IsCancellationRequested)
            {
                var ids = entities.GetPersistentEntityIds();
                int batches = ids.Length == 0 ? 1 : 1 + (ids.Length - 1) / options.BatchSize;
                int index = 0;
                for (int batch = 0; batch < batches; batch++)
                {
                    int end = index + Math.Min(options.BatchSize, ids.Length - index);
                    while (index < end)
                    {
                        stop.ThrowIfCancellationRequested();
                        if (inFlight.Count == options.MaxConcurrency)
                        {
                            var finished = await Task.WhenAny(inFlight);
                            inFlight.Remove(finished);
                            await finished;
                            stop.ThrowIfCancellationRequested();
                        }

                        // 等到有空位才重新查找，等待期间实体可能已被移除或另行存盘。
                        if (entities.Find(ids[index++]) is IPersistentEntity entity &&
                            !entity.Archive.IsSaving && entity.Archive.NeedsPeriodicSave)
                        {
                            inFlight.Add(SaveAsync(entity.Archive, stop));
                        }
                    }

                    long startTime = (long)batch * interval / batches;
                    long nextTime = (batch + 1L) * interval / batches;
                    await delay(TimeSpan.FromMilliseconds(Math.Max(1, nextTime - startTime)), stop);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // 停止接纳新保存，仍在同一个逻辑根内等待已经发起的写入。
        }
        finally
        {
            await Task.WhenAll(inFlight);
        }
    }

    private async Task SaveAsync(EntityArchiveSession archive, CancellationToken stop)
    {
        try
        {
            await archive.SaveAsync(stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // 停机取消由调度循环统一收尾。
        }
        catch (Exception error)
        {
            log.Error(SaveFailed, process.Role, entity: archive.Id, detail: error.ToString());
        }
    }
}
