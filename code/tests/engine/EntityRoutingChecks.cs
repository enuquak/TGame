using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class EntityRoutingChecks
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);

    private sealed class Probe(string id, LogicThread logic,
        Func<string, long, CancellationToken, Task<CounterValue>> adjust) : EntityBase(id), IBaseEntityActions
    {
        internal TaskCompletionSource<string> Notice { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CounterValue> AdjustAsync(string key, long amount, CancellationToken stop)
        {
            logic.VerifyAccess();
            var result = await adjust(key, amount, stop);
            logic.VerifyAccess();
            return result;
        }

        public Task ReceiveNoticeAsync(string text, CancellationToken stop)
        {
            logic.VerifyAccess();
            Notice.TrySetResult(text);
            return Task.CompletedTask;
        }
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(CheckTimeout);
        var token = deadline.Token;
        var config = TestNodes.LoadConfiguration();
        var routerProcess = new ServerProcess(ProcessType.RouterSvr, 1);
        var router = services.CreateNode(routerProcess, config);
        var source = services.CreateNode(new ServerProcess(ProcessType.BaseSvr, 1), config);
        var scene = services.CreateNode(new ServerProcess(ProcessType.SceneSvr, 1), config);
        var member = new DiscoveredProcess(routerProcess, string.Empty, 11);
        const long baseGeneration = 12;
        const long sceneGeneration = 13;
        var generations = new Dictionary<string, long?>
        {
            [router.Name] = member.Generation,
            [source.Name] = baseGeneration,
            [scene.Name] = sceneGeneration
        };

        Task<long?> CurrentGeneration(string name, CancellationToken _) => Task.FromResult(generations.GetValueOrDefault(name));

        var ownership = new RouterOwnership(CurrentGeneration);
        ownership.Bind(router.Methods);
        source.UpdateRouterMembership([member]);
        scene.UpdateRouterMembership([member]);

        await using var routerLogic = new LogicThread(config);
        await using var sourceLogic = new LogicThread(config);
        await using var sceneLogic = new LogicThread(config);
        Bind(router, routerLogic, ownership, out _);
        var sourceCalls = Bind(source, sourceLogic, new RouterOwnership(CurrentGeneration), out var sourceEntities);
        var sceneCalls = Bind(scene, sceneLogic, new RouterOwnership(CurrentGeneration), out var sceneEntities);

        await using var baseLink = new MemoryPeerConnection(source, baseGeneration, router, member.Generation,
            services.Ids.GenId(), token);
        await using var sceneLink = new MemoryPeerConnection(scene, sceneGeneration, router, member.Generation,
            services.Ids.GenId(), token);

        var callback = await sourceEntities.CreateAsync(id => new Probe(id, sourceLogic,
            (_, amount, _) => Task.FromResult(new CounterValue { Value = amount + 1 })), token).WaitAsync(token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sceneEntity = await sceneEntities.CreateAsync(id => new Probe(id, sceneLogic, HandleSceneAsync), token)
            .WaitAsync(token);

        const long amount = 4_294_967_297L;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var waiting = sourceCalls.AdjustAsync(sceneEntity.Id, "wait", amount, caller.Token);
        try
        {
            await entered.Task.WaitAsync(token);
            var nested = await sourceCalls.AdjustAsync(sceneEntity.Id, callback.Id, amount, token).WaitAsync(token);
            await sourceCalls.ReceiveNoticeAsync(sceneEntity.Id, "继续", token).WaitAsync(token);
            if (nested.Value != amount + 1 || await sceneEntity.Notice.Task.WaitAsync(token) != "继续" || waiting.IsCompleted)
            {
                throw new Exception("同一连接上的嵌套调用或通知未在独立请求等待期间正确完成。");
            }

            caller.Cancel();
            try
            {
                await waiting.WaitAsync(token);
                throw new Exception("已取消的实体调用返回成功。");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Cancelled)
            {
            }

            await cancelled.Task.WaitAsync(token);
            await ExpectStatusAsync(StatusCode.FailedPrecondition, () =>
                sourceCalls.AdjustAsync(sceneEntity.Id, "error", amount, token), token, "scene rejected");
            await ExpectStatusAsync(StatusCode.Unavailable, () =>
                sourceCalls.AdjustAsync(services.Ids.GenId(), callback.Id, amount, token), token);

            // 模拟归属已登记、宿主尚未激活的窗口，确保错误来自实际投递端。
            var creating = await sceneLogic.InvokeAsync(() =>
                Task.FromResult(sceneEntities.BeginCreation(id => new Probe(id, sceneLogic, HandleSceneAsync))), token)
                .WaitAsync(token);
            await scene.RegisterAsync(new PeerIdentity(router.Name, member.Generation), creating.Id, services.Ids.GenId(), token)
                .WaitAsync(token);
            await ExpectStatusAsync(StatusCode.Unavailable, () =>
                sourceCalls.AdjustAsync(creating.Id, callback.Id, amount, token), token);
        }
        finally
        {
            release.TrySetResult();
        }

        IEntityCalls Bind(ServerNode node, LogicThread logic, RouterOwnership table, out EntityManager manager)
        {
            logic.Start();
            manager = new EntityManager(logic, services.Ids, node);
            var methods = new EntityMethods();
            BaseEntityProtocol.Bind(methods);
            var routing = new EntityRouting(node, new EntityDispatcher(logic, manager, methods, services.Log), table);
            routing.Bind();
            return routing;
        }

        async Task<CounterValue> HandleSceneAsync(string key, long value, CancellationToken requestStop)
        {
            if (key == "error")
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "scene rejected"));
            }

            if (key == "wait")
            {
                entered.TrySetResult();
                try
                {
                    await release.Task.WaitAsync(requestStop);
                }
                catch (OperationCanceledException) when (requestStop.IsCancellationRequested)
                {
                    cancelled.TrySetResult();
                    throw;
                }

                return new CounterValue { Value = value };
            }

            return await sceneCalls.AdjustAsync(key, "callback", value, requestStop);
        }
    }

    private static async Task ExpectStatusAsync(StatusCode code, Func<Task> call, CancellationToken stop, string? detail = null)
    {
        try
        {
            await call().WaitAsync(stop);
        }
        catch (RpcException error) when (error.StatusCode == code && (detail is null || error.Status.Detail == detail))
        {
            return;
        }

        throw new Exception($"实体路由应返回 {code}。");
    }
}
