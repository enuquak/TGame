using System.Collections.Concurrent;
using Grpc.Core;

namespace TGame.Server.Engine;

// WAL 的同步刷盘只占用这一条线程。入队和 RPC 续体都不在写入线程里执行。
internal sealed class RouterRegistrationWriter(RouterOptions options) : IDisposable
{
    private readonly Lock admission = new();
    private readonly BlockingCollection<Action> pending = new();
    private Thread? writerThread;
    private int inFlightRequests;
    private bool stopping;

    internal Task<T> EnqueueAsync<T>(Func<T> operation, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (admission)
        {
            if (stopping)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "Router writer is stopping."));
            }

            // 数量包含已经出队、正在刷盘的那一批。
            if (inFlightRequests >= options.MaxConcurrentRequests)
            {
                throw new RpcException(new Status(StatusCode.ResourceExhausted, "Router is busy."));
            }

            if (writerThread is null)
            {
                writerThread = new Thread(ProcessRequests)
                {
                    IsBackground = true,
                    Name = nameof(RouterRegistrationWriter)
                };
                writerThread.Start();
            }

            inFlightRequests++;
            pending.Add(Execute);
        }

        return completion.Task.WaitAsync(stop);

        void Execute()
        {
            try
            {
                var result = ExecuteAndReleaseSlot(operation, stop);
                completion.SetResult(result);
            }
            catch (OperationCanceledException error)
            {
                completion.SetCanceled(error.CancellationToken);
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        }
    }

    private T ExecuteAndReleaseSlot<T>(Func<T> operation, CancellationToken stop)
    {
        try
        {
            stop.ThrowIfCancellationRequested();
            return operation();
        }
        finally
        {
            lock (admission)
            {
                inFlightRequests--;
            }
        }
    }

    private void ProcessRequests()
    {
        foreach (var execute in pending.GetConsumingEnumerable())
        {
            execute();
        }
    }

    public void Dispose()
    {
        lock (admission)
        {
            if (stopping)
            {
                return;
            }

            stopping = true;
            pending.CompleteAdding();
        }

        writerThread?.Join();
        pending.Dispose();
    }
}
