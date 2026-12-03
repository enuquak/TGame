using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;

internal static class EntityDestructionChecks
{
    private sealed class Probe(string id, LogicThread logic, EntityManager entities, bool destroySelf, CancellationToken deadline)
        : EntityBase(id)
    {
        internal TaskCompletionSource HandlerEntered { get; } = NewSignal();
        internal TaskCompletionSource SelfDestroyReturned { get; } = NewSignal();
        internal TaskCompletionSource ReleaseHandler { get; } = NewSignal();
        internal TaskCompletionSource CallbackEntered { get; } = NewSignal();
        internal TaskCompletionSource ReleaseCallback { get; } = NewSignal();
        internal CancellationToken HandlerToken { get; private set; }
        internal bool HandlerExited { get; private set; }
        internal bool CallbackExited { get; private set; }
        internal int CallbackCount { get; private set; }
        internal int NoticeCount { get; private set; }

        internal async Task HandleAsync(CancellationToken stop)
        {
            logic.VerifyAccess();
            NoticeCount++;
            HandlerToken = stop;
            HandlerEntered.TrySetResult();
            if (destroySelf && NoticeCount == 1)
            {
                await entities.DestroyAsync(Id).WaitAsync(deadline);
                logic.VerifyAccess();
                if (entities.Find(Id) is not null || !stop.IsCancellationRequested)
                {
                    throw new Exception("自身销毁返回时仍可查找实体，或处理令牌尚未取消。");
                }

                SelfDestroyReturned.SetResult();
            }

            // 业务收到取消后仍有退出工作，其完成时机由测试控制。
            await ReleaseHandler.Task.WaitAsync(deadline);
            logic.VerifyAccess();
            HandlerExited = true;
        }

        protected internal override async Task OnDestroyAsync(CancellationToken stop)
        {
            logic.VerifyAccess();
            CallbackCount++;
            CallbackEntered.TrySetResult();
            await ReleaseCallback.Task.WaitAsync(deadline);
            logic.VerifyAccess();
            CallbackExited = true;
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var logic = new LogicThread(LogicThreadChecks.CreateConfiguration());
        logic.Start();

        var peer = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var routers = new MemoryEntityRouters(new RouterMember(peer, true));
        var entities = new EntityManager(logic, services.Ids, routers);
        var methods = new EntityMethods();
        methods.BindNotice<Probe, EntityNotice>((entity, _, handlerStop) => entity.HandleAsync(handlerStop));
        methods.BindRequest<Probe, CounterAdjustment, CounterValue>((_, _, _) => Task.FromResult(new CounterValue()));
        var calls = new EntityDispatcher(logic, entities, methods, services.Log);

        await logic.InvokeAsync(() => CheckAsync(false), token).WaitAsync(token);
        await logic.InvokeAsync(() => CheckAsync(true), token).WaitAsync(token);

        async Task CheckAsync(bool destroySelf)
        {
            var entity = await entities.CreateAsync(id => new Probe(id, logic, entities, destroySelf, token), token);
            if (!routers.Contains(peer, entity.Id))
            {
                throw new Exception("测试实体尚未登记到 Router。");
            }

            try
            {
                await calls.NotifyAsync(entity.Id, new EntityNotice(), token).WaitAsync(token);
                await entity.HandlerEntered.Task.WaitAsync(token);
                if (destroySelf)
                {
                    await entity.SelfDestroyReturned.Task.WaitAsync(token);
                }

                // 与处理函数共用逻辑线程，但这里是独立的外部等待者。
                var destroyed = entities.DestroyAsync(entity.Id, token);
                try
                {
                    await calls.CallAsync<CounterValue>(entity.Id, new CounterAdjustment(), token).WaitAsync(token);
                    throw new Exception("销毁开始后仍接受了新请求。");
                }
                catch (RpcException error) when (error.StatusCode == StatusCode.Unavailable)
                {
                }

                await calls.NotifyAsync(entity.Id, new EntityNotice(), token).WaitAsync(token);
                logic.VerifyAccess();
                if (entities.Find(entity.Id) is not null || !entity.HandlerToken.IsCancellationRequested)
                {
                    throw new Exception("销毁开始后实体仍可见，或已有处理未收到取消。");
                }

                if (destroyed.IsCompleted || entity.CallbackCount != 0 || entity.NoticeCount != 1)
                {
                    throw new Exception("处理仍在等待退出时已收尾，或关闭后执行了通知。");
                }

                entity.ReleaseHandler.SetResult();
                await entity.CallbackEntered.Task.WaitAsync(token);
                if (!entity.HandlerExited || destroyed.IsCompleted)
                {
                    throw new Exception("处理退出、销毁回调与外部等待者的完成顺序错误。");
                }

                entity.ReleaseCallback.SetResult();
                await destroyed.WaitAsync(token);
                if (!entity.CallbackExited || entity.CallbackCount != 1 || routers.Contains(peer, entity.Id))
                {
                    throw new Exception("销毁完成时回调未完整执行一次，或 Router 仍保留登记。");
                }
            }
            finally
            {
                entity.ReleaseHandler.TrySetResult();
                entity.ReleaseCallback.TrySetResult();
            }
        }
    }
}
