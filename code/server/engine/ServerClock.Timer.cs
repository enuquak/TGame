namespace TGame.Server.Engine;

public sealed partial class ServerClock
{
    private sealed class ServerTimer : ITimer
    {
        private const long Disabled = -1;
        // 系统定时器每次最多等待约 49.7 天。更远的服务器截止点由同一个定时器分段等待。
        private const long MaxWakeTicks = (uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond;
        private readonly Timer wake;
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
            wake = new Timer(static timer => ((ServerTimer)timer!).OnWake(), this, Timeout.Infinite, Timeout.Infinite);
        }

        internal static void Validate(TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime < TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(dueTime));
            }
            if (period < TimeSpan.Zero && period != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(period));
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Validate(dueTime, period);
            return SetRelative(dueTime, period);
        }

        internal bool SetRelative(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock.gate)
            {
                if (disposed)
                {
                    return false;
                }
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    Disable();
                    wake.Change(Timeout.Infinite, Timeout.Infinite);
                    return true;
                }

                long now = clock.GetUtcNow().UtcTicks;
                SetDeadline(Add(now, dueTime.Ticks), Math.Max(0, period.Ticks), now);
                return true;
            }
        }

        // 调用方持有时钟锁，挂载与调时按同一顺序生效。
        internal void SetDeadline(long deadline, long period, long now)
        {
            dueTicks = deadline;
            periodTicks = period;
            clock.scheduled.Add(this);
            Arm(now);
        }

        internal void Arm(long now)
        {
            long remaining = Math.Clamp(dueTicks - now, 0, MaxWakeTicks);
            long milliseconds = (remaining + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
            wake.Change(milliseconds, Timeout.Infinite);
        }

        private void OnWake()
        {
            lock (clock.gate)
            {
                if (dueTicks == Disabled)
                {
                    return;
                }

                long now = clock.GetUtcNow().UtcTicks;
                if (now < dueTicks)
                {
                    Arm(now);
                    return;
                }

                if (periodTicks == 0)
                {
                    Disable();
                }
                else
                {
                    // 跳过的周期合并为一次，下一期仍对齐最初的时间表。
                    long elapsedInPeriod = (now - dueTicks) % periodTicks;
                    dueTicks = Add(now, periodTicks - elapsedInPeriod);
                    Arm(now);
                }
            }
            callback(state);
        }

        private static long Add(long now, long duration) => now + Math.Min(duration, long.MaxValue - now);

        private void Disable()
        {
            dueTicks = Disabled;
            clock.scheduled.Remove(this);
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
