using System.Diagnostics.CodeAnalysis;

namespace TGame.Server.Engine;

/// <summary>在进程的一条专用线程上按占位顺序执行同步工作。</summary>
public sealed class LogicThread : IAsyncDisposable
{
    private readonly int capacity;
    private readonly Lock lifecycle = new();
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private MpscRing<WorkItem>? ring;

    public LogicThread(ServerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        capacity = configuration.LogicThreadQueueCapacity;
    }

    public void Start()
    {
        lock (lifecycle)
        {
            if (ring is not null || stopped.Task.IsCompleted)
            {
                throw new InvalidOperationException("The logic thread can only be started once.");
            }

            var queue = new MpscRing<WorkItem>(capacity);
            var worker = new Thread(() => Run(queue)) { IsBackground = true, Name = nameof(LogicThread) };
            worker.Start();
            Volatile.Write(ref ring, queue);
        }
    }

    /// <summary>仅接收同步委托。队满或入口未开放时返回 false，接收后可等待该项的执行结果。</summary>
    public bool TryPost(Action work, [NotNullWhen(true)] out Task? completion)
    {
        ArgumentNullException.ThrowIfNull(work);
        completion = null;
        var queue = Volatile.Read(ref ring);
        if (queue is null || !queue.TryGetWritePosition(out var position))
        {
            return false;
        }

        // 在占位前完成分配，以免准备工作失败而留下无法发布的空洞。
        var item = new WorkItem(work);
        if (!queue.TryReserve(ref position))
        {
            return false;
        }

        queue.Publish(position, item);
        completion = item.Completion.Task;
        return true;
    }

    public Task StopAsync()
    {
        lock (lifecycle)
        {
            if (ring is null)
            {
                stopped.TrySetResult();
            }
            else
            {
                ring.Close();
            }

            return stopped.Task;
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private void Run(MpscRing<WorkItem> queue)
    {
        while (queue.Take() is { } item)
        {
            try
            {
                item.Work();
            }
            catch (Exception error)
            {
                item.Completion.SetException(error);
                continue;
            }

            item.Completion.SetResult();
        }

        stopped.SetResult();
    }

    private sealed class WorkItem(Action work)
    {
        public Action Work { get; } = work;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
