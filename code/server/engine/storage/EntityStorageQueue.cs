using Grpc.Core;

namespace TGame.Server.Engine;

public sealed class EntityStorageQueue(EntityStorageOptions options)
{
    private readonly object gate = new();
    private readonly Dictionary<string, LinkedList<TaskCompletionSource>> queues = new(StringComparer.Ordinal);
    private int pending;

    public Task<T> RunAsync<T>(string entityId, Func<CancellationToken, Task<T>> operation, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (stop.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(stop);
        }

        LinkedListNode<TaskCompletionSource> entry;
        lock (gate)
        {
            if (pending >= options.QueueCapacity)
            {
                var status = new Status(StatusCode.ResourceExhausted, "The entity storage queue is full.");
                return Task.FromException<T>(new RpcException(status));
            }

            if (!queues.TryGetValue(entityId, out var queue))
            {
                queue = new LinkedList<TaskCompletionSource>();
                queues.Add(entityId, queue);
            }

            entry = queue.AddLast(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            pending++;
            if (entry == queue.First)
            {
                entry.Value.SetResult();
            }
        }

        // 已接纳的请求即使取消也要进入 finally，不能用 stop 取消线程池调度。
        return Task.Run(async () =>
        {
            try
            {
                await entry.Value.Task.WaitAsync(stop);
                stop.ThrowIfCancellationRequested();
                return await operation(stop);
            }
            finally
            {
                lock (gate)
                {
                    var queue = queues[entityId];
                    bool wasFirst = queue.First == entry;
                    queue.Remove(entry);
                    pending--;
                    if (queue.Count == 0)
                    {
                        queues.Remove(entityId);
                    }
                    else if (wasFirst)
                    {
                        queue.First!.Value.SetResult();
                    }
                }
            }
        });
    }
}
