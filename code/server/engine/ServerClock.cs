namespace TGame.Server.Engine;

/// <summary>进程的游戏时间。UTC 和游戏定时器采用同一偏移，GetTimestamp 仍用于测量真实耗时。</summary>
public sealed partial class ServerClock : TimeProvider
{
    private readonly Lock gate = new();
    private readonly HashSet<ServerTimer> scheduled = [];
    private long offsetTicks;

    public TimeSpan Offset => TimeSpan.FromTicks(Volatile.Read(ref offsetTicks));

    public override DateTimeOffset GetUtcNow()
    {
        long now = DateTime.UtcNow.Ticks;
        long offset = Math.Min(Volatile.Read(ref offsetTicks), DateTime.MaxValue.Ticks - now);
        return new DateTimeOffset(now + offset, TimeSpan.Zero);
    }

    /// <summary>应用共享时钟记录。重复和较旧的通知不会再次触发定时器。</summary>
    public void ApplyOffset(TimeSpan offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset.Ticks);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset.Ticks, DateTime.MaxValue.Ticks);
        lock (gate)
        {
            if (offset.Ticks <= offsetTicks)
            {
                return;
            }

            Volatile.Write(ref offsetTicks, offset.Ticks);
            long now = GetUtcNow().UtcTicks;
            foreach (var timer in scheduled)
            {
                timer.Arm(now);
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ServerTimer.Validate(dueTime, period);
        var timer = new ServerTimer(this, callback, state);
        timer.SetRelative(dueTime, period);
        return timer;
    }

    /// <summary>在指定的服务器时刻触发一次。回调在线程池运行。</summary>
    public ITimer CreateTimerAt(DateTimeOffset dueAt, TimerCallback callback, object? state = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ServerTimer(this, callback, state);
        lock (gate)
        {
            timer.SetDeadline(dueAt.UtcTicks, 0, GetUtcNow().UtcTicks);
        }
        return timer;
    }

    /// <summary>等待服务器时间到达截止时刻。实体可在自己的逻辑线程上 await 此任务。</summary>
    public async Task DelayUntilAsync(DateTimeOffset dueAt, CancellationToken stop = default)
    {
        stop.ThrowIfCancellationRequested();
        if (dueAt <= GetUtcNow())
        {
            return;
        }

        var due = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timer = CreateTimerAt(dueAt, static state => ((TaskCompletionSource)state!).TrySetResult(), due);
        await due.Task.WaitAsync(stop).ConfigureAwait(false);
    }
}
