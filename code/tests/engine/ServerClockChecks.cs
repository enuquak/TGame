using TGame.Server.Engine;

internal static class ServerClockChecks
{
    internal static async Task RunAsync(CancellationToken stop)
    {
        var clock = new ServerClock();
        var start = clock.GetUtcNow();
        var timestamp = clock.GetTimestamp();
        var date = clock.DelayUntilAsync(start.AddDays(2), stop);
        var relative = Task.Delay(TimeSpan.FromHours(30), clock, stop);
        var far = clock.DelayUntilAsync(start.AddDays(180), stop);
        using var ticks = new SemaphoreSlim(0);
        using var repeat = clock.CreateTimer(_ => ticks.Release(), null, TimeSpan.FromDays(1), TimeSpan.FromDays(1));

        clock.ApplyOffset(TimeSpan.FromHours(80));
        await Task.WhenAll(date, relative, ticks.WaitAsync(stop));
        Check(clock.GetUtcNow() >= start.AddHours(80) && !far.IsCompleted, "只有到期任务可以被调时唤醒。");
        Check(clock.GetElapsedTime(timestamp) < TimeSpan.FromMinutes(1), "单调时间不得随 GM 指令跳变。");

        // 第一、二、三天合并一次，下一次仍在第四天，而非从调时点再等一天。
        clock.ApplyOffset(TimeSpan.FromHours(90));
        clock.ApplyOffset(TimeSpan.FromHours(80));
        await Task.Delay(TimeSpan.FromMilliseconds(15), clock, stop);
        Check(ticks.CurrentCount == 0 && clock.Offset == TimeSpan.FromHours(90), "重复或过期通知不应补发周期回调。");
        clock.ApplyOffset(TimeSpan.FromHours(97));
        await ticks.WaitAsync(stop);
        await repeat.DisposeAsync();

        using var canceled = new CancellationTokenSource();
        var pending = clock.DelayUntilAsync(start.AddDays(15), canceled.Token);
        canceled.Cancel();
        try
        {
            await pending;
            throw new InvalidOperationException("已取消的定时器仍然完成。");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested)
        {
        }

        int called = 0;
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var once = clock.CreateTimerAt(start.AddDays(150), _ =>
        {
            Interlocked.Increment(ref called);
            signal.TrySetResult();
        });
        once.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        clock.ApplyOffset(TimeSpan.FromDays(200));
        await far;
        Check(Volatile.Read(ref called) == 0, "禁用的定时器不能被调时唤醒。");
        once.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        await signal.Task.WaitAsync(stop);
        await once.DisposeAsync();
        Check(!once.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan) && called == 1, "已释放的定时器不能重新启动。");

        await clock.DelayUntilAsync(start, stop);

        await using var logic = new LogicThread(LogicThreadChecks.CreateConfiguration());
        logic.Start();
        var scheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = logic.InvokeAsync(async () =>
        {
            var deadline = clock.DelayUntilAsync(clock.GetUtcNow().AddDays(1), stop);
            scheduled.SetResult();
            await deadline;
            logic.VerifyAccess();
        }, stop);
        await scheduled.Task.WaitAsync(stop);
        clock.ApplyOffset(TimeSpan.FromDays(202));
        await work.WaitAsync(stop);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
