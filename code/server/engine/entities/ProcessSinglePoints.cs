using Grpc.Core;

namespace TGame.Server.Engine;

public sealed class ProcessSinglePoints(LogicThread logic, EntityManager entities, IEntityRouters routers,
    Func<string, ProcessSinglePointBase>? factory)
{
    private readonly Lock gate = new();
    private Task? lifetime;
    private volatile ProcessSinglePointBase? current;

    public ProcessSinglePointBase? Current => current;

    public Task RunAsync(CancellationToken stop)
    {
        lock (gate)
        {
            // 首次调用持有进程生命周期，后续调用等待同一项工作。
            return lifetime ??= logic.InvokeAsync(() => RunLifetimeAsync(stop), stop);
        }
    }

    private async Task RunLifetimeAsync(CancellationToken stop)
    {
        ProcessSinglePointBase? point = null;
        try
        {
            if (factory is not null)
            {
                while (point is null)
                {
                    stop.ThrowIfCancellationRequested();
                    var snapshot = routers.Snapshot;
                    if (snapshot.Members.Count == 0)
                    {
                        await snapshot.Changed.WaitAsync(stop);
                        continue;
                    }

                    try
                    {
                        point = await entities.CreateAsync(factory, stop);
                    }
                    catch (NoEntityRouterException)
                    {
                        // 发现与登记之间的最后一个成员离开，等新成员重新创建。
                    }
                    catch (Exception error) when (error is IOException or TimeoutException ||
                        error is RpcException { StatusCode: StatusCode.Unavailable or StatusCode.DeadlineExceeded })
                    {
                        await Task.WhenAny(snapshot.Changed, Task.Delay(TimeSpan.FromSeconds(1), stop));
                    }
                }

                stop.ThrowIfCancellationRequested();
                current = point;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // 停机时在已接纳的逻辑线程根任务内收尾。
        }
        finally
        {
            current = null;
            if (point is not null)
            {
                await entities.DestroyAsync(point.Id);
            }
        }
    }
}
