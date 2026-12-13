using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace TGame.Server.Engine;

/// <summary>在进程的一条专用线程上串行执行根工作与异步续体。</summary>
public sealed class LogicThread : IAsyncDisposable
{
    private readonly int capacity;
    private readonly Lock lifecycle = new();
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private MpscRing<Action>? ring;
    private Thread? worker;
    // 只由逻辑线程修改，包含已开始且仍在等待的异步工作。
    private int active;

    public LogicThread(ServerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        capacity = configuration.LogicThreadQueueCapacity;
    }

    public bool IsCurrent => Thread.CurrentThread == Volatile.Read(ref worker);

    public void VerifyAccess()
    {
        if (!IsCurrent)
        {
            throw new InvalidOperationException("This operation requires the logic thread.");
        }
    }

    public void Start()
    {
        lock (lifecycle)
        {
            if (ring is not null || stopped.Task.IsCompleted)
            {
                throw new InvalidOperationException("The logic thread can only be started once.");
            }

            var queue = new MpscRing<Action>(capacity);
            worker = new Thread(() => Run(queue)) { IsBackground = true, Name = nameof(LogicThread) };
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

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void RunWork()
        {
            try
            {
                work();
                done.SetResult();
            }
            catch (Exception error)
            {
                done.SetException(error);
            }
        }

        // 在占位前完成委托分配，避免准备工作失败留下空洞。
        Action run = RunWork;
        if (!queue.TryReserve(ref position))
        {
            return false;
        }

        queue.Publish(position, run);
        completion = done.Task;
        return true;
    }

    /// <summary>提交异步根工作。入口未开放或已满时返回失败任务；取消令牌在开始前检查，开始后由工作协作取消。</summary>
    public Task<T> InvokeAsync<T>(Func<Task<T>> work, CancellationToken stop = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (stop.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(stop);
        }

        var queue = Volatile.Read(ref ring);
        if (queue is null || !queue.TryGetWritePosition(out var position))
        {
            return Rejected();
        }

        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task RunWorkAsync()
        {
            active++;
            try
            {
                stop.ThrowIfCancellationRequested();
                done.SetResult(await work());
            }
            catch (OperationCanceledException error)
            {
                done.SetCanceled(error.CancellationToken);
            }
            catch (Exception error)
            {
                done.SetException(error);
            }
            finally
            {
                active--;
            }
        }

        Action run = () => _ = RunWorkAsync();
        if (!queue.TryReserve(ref position))
        {
            return Rejected();
        }

        queue.Publish(position, run);
        return done.Task;

        static Task<T> Rejected() => Task.FromException<T>(
            new InvalidOperationException("The logic thread is not accepting work or its queue is full."));
    }

    public Task InvokeAsync(Func<Task> work, CancellationToken stop = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return InvokeAsync(async () =>
        {
            await work();
            return true;
        }, stop);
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

    private void Run(MpscRing<Action> queue)
    {
        var context = new LogicContext(this, queue);
        bool CanStop() => active == 0 && queue.IsDrained;
        bool ShouldWake() => context.Callbacks.TryPeek(out _) || CanStop();
        Func<bool> shouldWake = ShouldWake;

        while (true)
        {
            // 每轮各取一项，根工作持续涌入或续体反复 Yield 都不会饿死另一侧。
            var root = queue.TryTake();
            if (root is not null)
            {
                SynchronizationContext.SetSynchronizationContext(context);
                root();
            }

            if (context.Callbacks.TryRead(out var callback))
            {
                SynchronizationContext.SetSynchronizationContext(context);
                callback.Run(callback.State);
                continue;
            }

            if (CanStop())
            {
                context.Complete();
                // 关闭与 Post 竞争时，仍执行通道关闭前已写入的回调。
                if (!context.Callbacks.TryPeek(out _))
                {
                    break;
                }
            }

            if (root is null)
            {
                queue.WaitForWork(shouldWake);
            }
        }

        SynchronizationContext.SetSynchronizationContext(null);
        stopped.SetResult();
    }

    private sealed class LogicContext(LogicThread owner, MpscRing<Action> queue) : SynchronizationContext
    {
        private readonly Channel<(SendOrPostCallback Run, object? State)> callbacks =
            Channel.CreateUnbounded<(SendOrPostCallback, object?)>(new UnboundedChannelOptions { SingleReader = true });

        internal ChannelReader<(SendOrPostCallback Run, object? State)> Callbacks => callbacks.Reader;

        internal void Complete() => callbacks.Writer.TryComplete();

        public override void Post(SendOrPostCallback d, object? state)
        {
            ArgumentNullException.ThrowIfNull(d);
            if (!callbacks.Writer.TryWrite((d, state)))
            {
                throw new InvalidOperationException("The logic thread has stopped.");
            }

            queue.WakeReader();
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            owner.VerifyAccess();
            d(state);
        }

        public override SynchronizationContext CreateCopy() => this;
    }
}
