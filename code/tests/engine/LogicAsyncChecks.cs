using TGame.Server.Engine;

internal static class LogicAsyncChecks
{
    public static Task RunAsync(TimeSpan timeout) => CheckAsync(timeout).WaitAsync(timeout);

    private static async Task CheckAsync(TimeSpan timeout)
    {
        await using var logic = new LogicThread(LogicThreadChecks.CreateConfiguration());
        if (logic.IsCurrent)
        {
            throw new Exception("The caller must not own the logic thread.");
        }

        try
        {
            logic.VerifyAccess();
            throw new Exception("Off-thread access was allowed.");
        }
        catch (InvalidOperationException)
        {
        }

        Task UnexpectedWork() => throw new Exception("Rejected or canceled work ran.");
        await ExpectRejectionAsync(logic.InvokeAsync(UnexpectedWork));
        logic.Start();

        var failure = new ApplicationException("work failed after await");
        var faulted = logic.InvokeAsync(async () =>
        {
            await Task.Yield();
            logic.VerifyAccess();
            throw failure;
        });
        try
        {
            await faulted;
            throw new Exception("The exception was lost.");
        }
        catch (ApplicationException error) when (ReferenceEquals(error, failure))
        {
        }

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await ExpectCanceledAsync(logic.InvokeAsync(UnexpectedWork, canceled.Token), canceled.Token);
        await ExpectCanceledAsync(logic.InvokeAsync(async () =>
        {
            await Task.Yield();
            canceled.Token.ThrowIfCancellationRequested();
        }), canceled.Token);

        // 先让一个任务等模拟 RPC，再让第二条消息占住线程，精确控制队满和关门的时刻。
        var reply = new TaskCompletionSource<int>();
        var lastReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var queuedStop = new CancellationTokenSource();
        int state = 0;
        var original = logic.InvokeAsync(async () =>
        {
            logic.VerifyAccess();
            var worker = Thread.CurrentThread;
            entered.SetResult();
            var value = await reply.Task;
            logic.VerifyAccess();
            await Task.Yield();
            logic.VerifyAccess();
            if (Thread.CurrentThread != worker || worker.IsThreadPoolThread || state != 1)
            {
                throw new Exception("The continuation must see the new message on the original dedicated thread.");
            }

            return value + state;
        });

        try
        {
            await entered.Task;
            if (!logic.TryPost(() =>
            {
                logic.VerifyAccess();
                state = 1;
                processing.SetResult();
                if (!release.Wait(timeout))
                {
                    throw new TimeoutException("The test did not release the message handler.");
                }
            }, out var message))
            {
                throw new Exception("A suspended RPC blocked admission.");
            }

            await processing.Task;
            var skip = logic.InvokeAsync(UnexpectedWork, queuedStop.Token);
            var accepted = logic.InvokeAsync(async () =>
            {
                await Task.Yield();
                logic.VerifyAccess();
                await ExpectRejectionAsync(logic.InvokeAsync(UnexpectedWork));
                await lastReply.Task;
                logic.VerifyAccess();
            });
            await ExpectRejectionAsync(logic.InvokeAsync(UnexpectedWork));
            queuedStop.Cancel();

            var stopping = logic.StopAsync();
            reply.SetResult(41);
            if (original.IsCompleted || stopping.IsCompleted)
            {
                throw new Exception("A continuation escaped the occupied worker or shutdown completed early.");
            }

            release.Set();
            await original;
            if (stopping.IsCompleted || accepted.IsCompleted)
            {
                throw new Exception("Shutdown must wait for the outstanding asynchronous root.");
            }

            lastReply.SetResult();
            await stopping;
            if (!original.IsCompletedSuccessfully || await original != 42 ||
                !accepted.IsCompletedSuccessfully || !message.IsCompletedSuccessfully)
            {
                throw new Exception("Shutdown must drain accepted work and preserve the result.");
            }

            await ExpectCanceledAsync(skip, queuedStop.Token);
            await ExpectRejectionAsync(logic.InvokeAsync(UnexpectedWork));
        }
        finally
        {
            release.Set();
            reply.TrySetResult(41);
            lastReply.TrySetResult();
        }

        Console.WriteLine("PASS E02 asynchronous dispatch, thread affinity, failure, cancellation and shutdown drain.");
    }

    private static async Task ExpectRejectionAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (InvalidOperationException) when (task.IsFaulted)
        {
            return;
        }

        throw new Exception("Expected the logic thread to reject the new root.");
    }

    private static async Task ExpectCanceledAsync(Task task, CancellationToken token)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException error) when (task.IsCanceled && error.CancellationToken == token)
        {
            return;
        }

        throw new Exception("Expected a canceled task with the original token.");
    }
}
