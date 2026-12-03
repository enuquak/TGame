using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class ProcessBroadcastChecks
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(100);

    private sealed class Probe(string id, Action<string> record, Task release)
        : ProcessSinglePointBase(id), IEntityNoticeReceiver
    {
        public Task ReceiveNoticeAsync(string text, CancellationToken stop)
        {
            record(text);
            return release.WaitAsync(stop);
        }
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(CheckTimeout);
        var token = deadline.Token;
        var config = TestNodes.LoadConfiguration();
        await using var logic = new LogicThread(config);
        logic.Start();

        var methods = new EntityMethods();
        BaseEntityProtocol.Bind(methods);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unexpected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        const string text = "进程广播";
        var hosts = new[]
        {
            new ServerProcess(ProcessType.DBMgrSvr, 1),
            new ServerProcess(ProcessType.BaseSvr, 1),
            new ServerProcess(ProcessType.BaseSvr, 2)
        };
        var routers = new[]
        {
            new DiscoveredProcess(new ServerProcess(ProcessType.RouterSvr, 1), string.Empty, 1),
            new DiscoveredProcess(new ServerProcess(ProcessType.RouterSvr, 2), string.Empty, 2)
        };
        var routerNodes = new List<ServerNode>();
        const long hostGeneration = 1;
        var generations = hosts.ToDictionary(host => host.Name, _ => (long?)hostGeneration);
        foreach (var router in routers)
        {
            var node = services.CreateNode(router.Process, config);
            new RouterOwnership((name, _) => Task.FromResult(generations.GetValueOrDefault(name))).Bind(node.Methods);
            Bind(node, null);
            routerNodes.Add(node);
        }

        var links = new List<MemoryPeerConnection>();
        var runs = new List<Task>();
        var arrivals = new List<Task>();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        ProcessBroadcast? sender = null;
        try
        {
            foreach (var host in hosts)
            {
                var node = services.CreateNode(host, config);
                node.UpdateRouterMembership(routers);
                for (var i = 0; i < routers.Length; i++)
                {
                    links.Add(new MemoryPeerConnection(node, hostGeneration, routerNodes[i],
                        routers[i].Generation, services.Ids.GenId(), token));
                }

                var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var (broadcast, points) = Bind(node, id => new Probe(id, Record, release.Task));
                if (host.Type == ProcessType.BaseSvr)
                {
                    arrivals.Add(arrived.Task);
                }
                else
                {
                    sender = broadcast;
                }

                var run = points.RunAsync(lifetime.Token);
                runs.Add(run);
                while (points.Current is null)
                {
                    token.ThrowIfCancellationRequested();
                    if (run.IsCompleted)
                    {
                        await run;
                        throw new Exception($"{host.Name} 的单点生命周期提前结束。");
                    }

                    await Task.Yield();
                }

                void Record(string received)
                {
                    logic.VerifyAccess();
                    if (host.Type != ProcessType.BaseSvr || received != text || !arrived.TrySetResult())
                    {
                        unexpected.TrySetResult($"{host.Name} 收到了非目标、内容错误或重复的广播：{received}");
                    }
                }
            }

            // 所有单点已在两个 Router 登记。发送完成且两个 Base 均已进入处理后才放行业务。
            var sent = sender!.SendAsync(ProcessType.BaseSvr, new EntityNotice { Text = text }, token);
            var delivered = Task.WhenAll(arrivals.Append(sent));
            await Task.WhenAny(delivered, unexpected.Task).WaitAsync(token);
            if (!unexpected.Task.IsCompleted)
            {
                await delivered;
                release.TrySetResult();
                await Task.WhenAny(unexpected.Task, Task.Delay(QuietPeriod, token));
                token.ThrowIfCancellationRequested();
            }

            if (unexpected.Task.IsCompleted)
            {
                throw new Exception(await unexpected.Task);
            }
        }
        finally
        {
            release.TrySetResult();
            lifetime.Cancel();
            try
            {
                await Task.WhenAll(runs).WaitAsync(CheckTimeout);
            }
            finally
            {
                foreach (var link in links)
                {
                    await link.DisposeAsync();
                }
            }
        }

        (ProcessBroadcast Broadcast, ProcessSinglePoints Points) Bind(ServerNode node,
            Func<string, ProcessSinglePointBase>? factory)
        {
            var entities = new EntityManager(logic, services.Ids, node);
            var points = new ProcessSinglePoints(logic, entities, node, factory);
            var dispatcher = new EntityDispatcher(logic, entities, methods, services.Log);
            var broadcast = new ProcessBroadcast(node, points, dispatcher, services.Log);
            broadcast.Bind();
            return (broadcast, points);
        }
    }
}
