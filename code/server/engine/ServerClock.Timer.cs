namespace TGame.Server.Engine;

public sealed partial class ServerClock
{
    private sealed class ServerTimer : ITimer
    {
        private const long Disabled = -1;
        // 系统定时器每次最多等待约 49.7 天。更远的服务器截止点由同一个定时器分段等待。
        private const long MaxWakeTicks = (uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond;
        private readonly ITimer wake;
        private readonly ServerClock clock;
        private readonly TimerCallback callback;
        private readonly object? state;
        private long dueTicks = Disabled;
        private long periodTicks;
        private bool disposed;

        internal ServerTimer(ServerClock clock, TimerCallback callback, object? state)
        {
            this.clock = clock;
            this.callback = callback;
            this.state = state;
            wake = clock.physical.CreateTimer(static timer => ((ServerTimer)timer!).OnWake(), this,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime < TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(dueTime));
            }
            if (period < TimeSpan.Zero && period != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(period));
            }

            lock (clock.gate)
            {
                if (disposed)
                {
                    return false;
                }
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    Disable();
                    wake.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    return true;
                }

                long now = clock.GetTimerTicks();
                long last = clock.LastReachableTimerTicks;
                ArgumentOutOfRangeException.ThrowIfGreaterThan(dueTime.Ticks, last - now, nameof(dueTime));

                long deadline = now + dueTime.Ticks;
                ArgumentOutOfRangeException.ThrowIfGreaterThan(period.Ticks, last - deadline, nameof(period));
                SetDeadline(deadline, Math.Max(0, period.Ticks), now);
                return true;
            }
        }

        // 调用方持有时钟锁，挂载与调时按同一顺序生效。
        internal void SetDeadline(long deadline, long period, long now)
        {
            dueTicks = deadline;
            periodTicks = period;
            clock.Track(this, now);
            Arm(now);
        }

        internal void Arm(long now)
        {
            long remaining = Math.Clamp(dueTicks - now, 0, MaxWakeTicks);
            long milliseconds = (remaining + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
            wake.Change(TimeSpan.FromMilliseconds(milliseconds), Timeout.InfiniteTimeSpan);
        }

        private void OnWake()
        {
            lock (clock.gate)
            {
                if (dueTicks == Disabled)
                {
                    return;
                }

                long now = clock.GetTimerTicks();
                if (now < dueTicks)
                {
                    Arm(now);
                    return;
                }

                long nextDelay = 0;
                if (periodTicks > 0)
                {
                    // 跨过的周期合并为一次，下一期仍对齐最初的时间表。
                    nextDelay = periodTicks - (now - dueTicks) % periodTicks;
                }

                if (nextDelay == 0 || nextDelay > clock.LastReachableTimerTicks - now)
                {
                    Disable();
                }
                else
                {
                    dueTicks = now + nextDelay;
                    Arm(now);
                }
            }
            callback(state);
        }

        private void Disable()
        {
            dueTicks = Disabled;
            clock.Untrack(this);
        }

        private void Detach()
        {
            lock (clock.gate)
            {
                disposed = true;
                Disable();
            }
        }

        public void Dispose()
        {
            Detach();
            wake.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Detach();
            return wake.DisposeAsync();
        }
    }
}
