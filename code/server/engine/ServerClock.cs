namespace TGame.Server.Engine;

/// <summary>进程的游戏时间。UTC 和游戏定时器采用同一偏移，GetTimestamp 仍用于测量真实耗时。</summary>
public sealed partial class ServerClock : TimeProvider
{
    private static readonly TimeSpan ClockCheckInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ForwardJumpThreshold = TimeSpan.FromMilliseconds(250);
    private readonly Lock gate = new();
    private readonly ITimer clockCheck;
    private readonly TimeProvider physical;
    private readonly HashSet<ServerTimer> scheduled = [];
    private long offsetTicks;
    private long sampledUtcTicks;
    private long sampledTimestamp;

    public ServerClock() : this(TimeProvider.System)
    {
    }

    internal ServerClock(TimeProvider physical)
    {
        this.physical = physical;
        clockCheck = physical.CreateTimer(static state => ((ServerClock)state!).CheckPhysicalClock(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public TimeSpan Offset => TimeSpan.FromTicks(Volatile.Read(ref offsetTicks));

    public override long TimestampFrequency => physical.TimestampFrequency;

    public override long GetTimestamp() => physical.GetTimestamp();

    // 物理 UTC 与合法偏移之和可由 long 表示，只有对外的日历值需要封顶。
    private long GetTimerTicks() => physical.GetUtcNow().UtcTicks + Volatile.Read(ref offsetTicks);

    private long LastReachableTimerTicks => DateTime.MaxValue.Ticks + offsetTicks;

    public override DateTimeOffset GetUtcNow()
    {
        return new DateTimeOffset(Math.Min(GetTimerTicks(), DateTime.MaxValue.Ticks), TimeSpan.Zero);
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
            RearmTimers();
        }
    }

    private void Track(ServerTimer timer, long now)
    {
        if (scheduled.Add(timer) && scheduled.Count == 1)
        {
            // 以首次挂载的同一次 UTC 读数为基准，避免漏掉挂载期间的前拨。
            sampledUtcTicks = now - offsetTicks;
            sampledTimestamp = physical.GetTimestamp();
            clockCheck.Change(ClockCheckInterval, ClockCheckInterval);
        }
    }

    private void Untrack(ServerTimer timer)
    {
        if (scheduled.Remove(timer) && scheduled.Count == 0)
        {
            clockCheck.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void CheckPhysicalClock()
    {
        lock (gate)
        {
            if (scheduled.Count == 0)
            {
                return;
            }

            long utcTicks = physical.GetUtcNow().UtcTicks;
            long timestamp = physical.GetTimestamp();
            long utcElapsed = utcTicks - sampledUtcTicks;
            long elapsed = physical.GetElapsedTime(sampledTimestamp, timestamp).Ticks;
            sampledUtcTicks = utcTicks;
            sampledTimestamp = timestamp;

            if (utcElapsed - elapsed >= ForwardJumpThreshold.Ticks)
            {
                RearmTimers();
            }
        }
    }

    private void RearmTimers()
    {
        long now = GetTimerTicks();
        foreach (var timer in scheduled)
        {
            timer.Arm(now);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ServerTimer(this, callback, state);
        try
        {
            timer.Change(dueTime, period);
            return timer;
        }
        catch
        {
            timer.Dispose();
            throw;
        }
    }

    /// <summary>在指定的服务器时刻触发一次。回调在线程池运行。</summary>
    public ITimer CreateTimerAt(DateTimeOffset dueAt, TimerCallback callback, object? state = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ServerTimer(this, callback, state);
        lock (gate)
        {
            timer.SetDeadline(dueAt.UtcTicks, 0, GetTimerTicks());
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
