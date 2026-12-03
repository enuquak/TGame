using TGame;
using TGame.Server.Engine;

internal static class ProcessSinglePointChecks
{
    private sealed class Probe(string id, Task finishDestroy) : ProcessSinglePointBase(id)
    {
        internal TaskCompletionSource Destroying { get; } = NewSignal();

        protected internal override Task OnDestroyAsync(CancellationToken stop)
        {
            Destroying.TrySetResult();
            return finishDestroy;
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static RouterMember Member(int index) =>
        new(new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), index), index), true);

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var logic = new LogicThread(TestNodes.LoadConfiguration());
        logic.Start();
        await logic.InvokeAsync(() => CheckUnselectedAsync(logic, services, token), token);
        await logic.InvokeAsync(() => CheckSelectedAsync(logic, services, token), token);
    }

    private static async Task CheckSelectedAsync(LogicThread logic, TestServices services, CancellationToken stop)
    {
        var routers = new MemoryEntityRouters();
        var entities = new EntityManager(logic, services.Ids, routers);
        var registering = NewSignal();
        var confirm = NewSignal();
        var finishDestroy = NewSignal();
        routers.BeforeRegister = (_, token) =>
        {
            registering.TrySetResult();
            return confirm.Task.WaitAsync(token);
        };

        Probe? probe = null;
        var creations = 0;
        var points = new ProcessSinglePoints(logic, entities, routers, id =>
        {
            logic.VerifyAccess();
            creations++;
            probe = new Probe(id, finishDestroy.Task);
            return probe;
        });

        using var background = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var maintenance = entities.MaintainRegistrationsAsync(background.Token);
        var run = points.RunAsync(lifetime.Token);
        var repeat = points.RunAsync(lifetime.Token);
        var first = Member(1);
        var joined = Member(2);
        try
        {
            await logic.InvokeAsync(() => Task.CompletedTask, stop);
            if (creations != 0 ||
                points.Current is not null ||
                run.IsCompleted ||
                repeat.IsCompleted)
            {
                throw new Exception("零 Router 时应等待成员出现，再创建进程单点。");
            }

            routers.SetMembers(first);
            await registering.Task.WaitAsync(stop);
            var point = probe ?? throw new Exception("登记开始时工厂尚未创建单点。");
            if (points.Current is not null || entities.Find(point.Id) is not null)
            {
                throw new Exception("Router 尚未确认登记，单点已可见。");
            }

            confirm.SetResult();
            var initial = await routers.NextAsync(stop);
            // 登记确认先于 Current 发布，给启动续体执行机会。
            while (points.Current is null)
            {
                stop.ThrowIfCancellationRequested();
                await Task.Yield();
            }

            if (points.Current != point ||
                entities.Find(point.Id) != point ||
                initial.Peer != first.Peer ||
                initial.Id != point.Id)
            {
                throw new Exception("单点入口、活跃实体和首次 Router 登记不一致。");
            }

            routers.SetMembers(first, joined);
            var added = await routers.NextAsync(stop);
            if (added.Peer != joined.Peer || added.Id != point.Id || added.Registration != initial.Registration)
            {
                throw new Exception("新 Router 未补齐原单点的登记。");
            }

            _ = logic.StopAsync();
            lifetime.Cancel();
            await point.Destroying.Task.WaitAsync(stop);
            if (points.Current is not null || run.IsCompleted || repeat.IsCompleted)
            {
                throw new Exception("销毁期间应清空单点入口，两个运行任务都应等待销毁完成。");
            }

            finishDestroy.SetResult();
            await AwaitStopAsync(Task.WhenAll(run, repeat), stop);
            if (points.Current is not null ||
                entities.Find(point.Id) is not null ||
                routers.Contains(first.Peer, point.Id) ||
                routers.Contains(joined.Peer, point.Id))
            {
                throw new Exception("单点关闭后仍可访问，或 Router 仍保留登记。");
            }

            if (creations != 1)
            {
                throw new Exception("重复运行创建了多个进程单点。");
            }
        }
        finally
        {
            confirm.TrySetResult();
            finishDestroy.TrySetResult();
            lifetime.Cancel();
            try
            {
                await AwaitStopAsync(Task.WhenAll(run, repeat), stop);
            }
            finally
            {
                background.Cancel();
                await AwaitStopAsync(maintenance, stop);
            }
        }
    }

    private static async Task CheckUnselectedAsync(LogicThread logic, TestServices services, CancellationToken stop)
    {
        var routers = new MemoryEntityRouters(Member(1));
        var entities = new EntityManager(logic, services.Ids, routers);
        var registering = NewSignal();
        routers.BeforeRegister = (_, _) =>
        {
            registering.TrySetResult();
            return Task.CompletedTask;
        };

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var points = new ProcessSinglePoints(logic, entities, routers, null);
        var run = points.RunAsync(lifetime.Token);
        try
        {
            await logic.InvokeAsync(() => Task.CompletedTask, stop);
            if (points.Current is not null)
            {
                throw new Exception("未选角色发布了进程单点。");
            }
        }
        finally
        {
            lifetime.Cancel();
            await AwaitStopAsync(run, stop);
        }

        if (registering.Task.IsCompleted)
        {
            throw new Exception("未选角色尝试向 Router 登记单点。");
        }
    }

    private static async Task AwaitStopAsync(Task task, CancellationToken stop)
    {
        try
        {
            await task.WaitAsync(stop);
        }
        catch (OperationCanceledException) when (task.IsCanceled && !stop.IsCancellationRequested)
        {
        }
    }
}
