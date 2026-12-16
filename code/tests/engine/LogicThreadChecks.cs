using Microsoft.Extensions.DependencyInjection;
using TGame;
using TGame.Server;
using TGame.Server.Engine;
using YamlDotNet.Serialization;

internal static class LogicThreadChecks
{
    public static async Task RunAsync(TimeSpan timeout)
    {
        var configuration = CreateConfiguration();
        using var log = new GameLog();
        var services = new ServiceCollection();
        ServerServices.AddProcessServices(services, configuration, log, new ServerProcess(ProcessType.RouterSvr, 1));
        await using var root = services.BuildServiceProvider();
        var logic = root.GetRequiredService<LogicThread>();
        if (!ReferenceEquals(logic, root.GetRequiredService<LogicThread>()))
        {
            throw new Exception("The process must share one logic thread.");
        }

        var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<int>();
        using var advance = new SemaphoreSlim(0);
        void WaitForRelease()
        {
            if (!advance.Wait(timeout))
            {
                throw new TimeoutException("The test did not release the logic thread.");
            }
        }

        void MustReject()
        {
            if (logic.TryPost(() => order.Add(-1), out var result) || result is not null)
            {
                throw new Exception("Rejected work must have no completion task.");
            }
        }

        MustReject();
        logic.Start();
        ExpectStartRejected(logic);
        var postingThread = Environment.CurrentManagedThreadId;
        var first = Post(logic, () =>
        {
            entered.SetResult(Environment.CurrentManagedThreadId);
            WaitForRelease();
            order.Add(1);
        });

        try
        {
            var worker = await entered.Task.WaitAsync(timeout);
            void Record(int value)
            {
                if (worker == postingThread || Environment.CurrentManagedThreadId != worker || Thread.CurrentThread.IsThreadPoolThread)
                {
                    throw new Exception("Callbacks must run on the same dedicated thread.");
                }

                order.Add(value);
            }

            var failure = new InvalidOperationException("work failed");
            var second = Post(logic, () =>
            {
                Record(2);
                secondEntered.SetResult();
                WaitForRelease();
                throw failure;
            });
            var third = Post(logic, () => Record(3));
            MustReject();

            // 第二项开始后队列已有空位，此时的拒绝只能来自停机。
            advance.Release();
            await secondEntered.Task.WaitAsync(timeout);
            var stopping = root.DisposeAsync().AsTask();
            MustReject();
            if (stopping.IsCompleted || second.IsCompleted || third.IsCompleted)
            {
                throw new Exception("Shutdown must wait for accepted work.");
            }

            advance.Release();
            await stopping.WaitAsync(timeout);
            if (!first.IsCompletedSuccessfully ||
                !third.IsCompletedSuccessfully ||
                !second.IsFaulted ||
                !ReferenceEquals(second.Exception!.InnerException, failure) ||
                !order.SequenceEqual([1, 2, 3]))
            {
                throw new Exception("Shutdown must drain FIFO work and preserve each callback's own result.");
            }

            MustReject();
        }
        finally
        {
            advance.Release(2);
            await logic.StopAsync().WaitAsync(timeout);
        }

        await using var unstarted = new LogicThread(configuration);
        await unstarted.StopAsync().WaitAsync(timeout);
        ExpectStartRejected(unstarted);

        await Task.Run(() => CheckIdleWorkerAsync(configuration, timeout)).WaitAsync(timeout);
        await MpscRingChecks.RunAsync(timeout);
        Console.WriteLine("PASS E01 dedicated thread, FIFO, bounded admission, per-work failure, wakeup and shutdown drain.");
    }

    internal static ServerConfiguration CreateConfiguration()
    {
        var path = Path.GetTempFileName();
        try
        {
            var document = ConfigurationFixture.CreateDocument();
            document["logicThreadQueueCapacity"] = 2;
            File.WriteAllText(path, new SerializerBuilder().Build().Serialize(document));
            return new ServerConfiguration(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task CheckIdleWorkerAsync(ServerConfiguration configuration, TimeSpan timeout)
    {
        await using var logic = new LogicThread(configuration);
        logic.Start();
        Thread? worker = null;
        await Post(logic, () => worker = Thread.CurrentThread).WaitAsync(timeout);

        void WaitForIdle()
        {
            if (!SpinWait.SpinUntil(() => (worker!.ThreadState & ThreadState.WaitSleepJoin) != 0, timeout))
            {
                throw new TimeoutException("The empty logic thread did not enter a wait.");
            }
        }

        WaitForIdle();
        await Post(logic, () => { }).WaitAsync(timeout);
        WaitForIdle();
        await logic.StopAsync().WaitAsync(timeout);
        await logic.StopAsync().WaitAsync(timeout);
    }

    private static void ExpectStartRejected(LogicThread logic)
    {
        try
        {
            logic.Start();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        throw new Exception("A running or stopped instance must reject another start.");
    }

    private static Task Post(LogicThread logic, Action work)
    {
        if (!logic.TryPost(work, out var result))
        {
            throw new Exception("Expected the logic thread to accept work.");
        }

        return result;
    }
}
