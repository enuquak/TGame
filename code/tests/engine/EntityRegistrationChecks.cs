using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal static class EntityRegistrationChecks
{
    private sealed class Probe(string id) : EntityBase(id)
    {
        internal bool Initialized { get; private set; }

        protected internal override async Task OnInitializeAsync(CancellationToken stop)
        {
            await Task.Yield();
            stop.ThrowIfCancellationRequested();
            Initialized = true;
        }
    }

    // 使用真实的 ServerNode、PeerLink 和 RPC 帧，只在内存里控制 Router 回复的时机。
    private sealed class Router(int index, long creationId) : IAsyncDisposable
    {
        private readonly FrameStream stream = new();
        private Task link = Task.CompletedTask;

        internal DiscoveredProcess Member { get; } = new(
            new ServerProcess(ProcessType.RouterSvr, index), "http://127.0.0.1:12345", creationId);

        internal void Connect(ServerNode node, CancellationToken stop)
        {
            stream.Input.Writer.TryWrite(TestNodes.Hello(Member.Process));
            link = node.RunLinkAsync(Member.Process, creationId.ToString(), stream, stream, stop,
                zkNodeCreationId: Member.ZkNodeCreationId);
        }

        internal async Task<RpcRequest> NextAsync(CancellationToken stop)
        {
            var frame = await stream.Output.Reader.ReadAsync(stop);
            return frame.Request;
        }

        internal void Reply(RpcRequest request, StatusCode status = StatusCode.OK)
        {
            var frame = RpcFrames.Reply(new Empty(), request.RequestId);
            if (status != StatusCode.OK)
            {
                frame.Reply.Payload = null;
                frame.Reply.Error = new RpcError { StatusCode = (int)status };
            }

            stream.Input.Writer.TryWrite(frame);
        }

        public async ValueTask DisposeAsync()
        {
            stream.Input.Writer.TryComplete();
            await link;
        }
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        await using var logic = new LogicThread(LogicThreadChecks.CreateConfiguration());
        logic.Start();
        var node = services.CreateNode(new ServerProcess(ProcessType.LoginSvr, 1), TestNodes.LoadConfiguration());
        var manager = new EntityManager(logic, services.IdGenerator, node);
        try
        {
            await manager.CreateAsync(id => new Probe(id), stop);
            throw new Exception("没有 Router 时实体创建成功。");
        }
        catch (InvalidOperationException)
        {
        }

        await using var first = new Router(1, 11);
        await using var second = new Router(2, 22);
        first.Connect(node, stop);
        node.UpdateRouterMembership([first.Member, second.Member]);
        var creation = manager.CreateAsync(id => new Probe(id), stop);
        var request = await first.NextAsync(stop);
        var registration = request.Payload.Unpack<EntityRegistration>();
        first.Reply(request);
        if (creation.IsCompleted || await FindAsync(registration.EntityId) is not null)
        {
            throw new Exception("断线的 Router 尚未确认，实体就已可见。");
        }

        second.Connect(node, stop);
        var secondRequest = await second.NextAsync(stop);
        if (!registration.Equals(secondRequest.Payload.Unpack<EntityRegistration>()) || creation.IsCompleted)
        {
            throw new Exception("两个 Router 必须确认同一笔登记。");
        }

        second.Reply(secondRequest);
        var entity = await creation.WaitAsync(stop);
        if (!entity.Initialized || entity.Id != registration.EntityId || await FindAsync(entity.Id) != entity)
        {
            throw new Exception("全体确认后没有激活初始化完成的实体。");
        }

        await CheckRollbackAsync(false);
        await CheckRollbackAsync(true);

        var pending = manager.CreateAsync(id => new Probe(id), stop);
        var next = await first.NextAsync(stop);
        first.Reply(next);
        await second.NextAsync(stop);
        node.UpdateRouterMembership([first.Member]);
        var remaining = await pending.WaitAsync(stop);
        if (await FindAsync(remaining.Id) != remaining)
        {
            throw new Exception("成员退出后，应按剩余成员完成激活。");
        }

        await CheckMaintenanceAsync(services, logic, stop);

        Task<EntityBase?> FindAsync(string id) => logic.InvokeAsync(() => Task.FromResult(manager.Find(id)), stop);

        async Task CheckRollbackAsync(bool cancel)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var failed = manager.CreateAsync(id => new Probe(id), lifetime.Token);
            var accepted = await first.NextAsync(stop);
            var original = accepted.Payload.Unpack<EntityRegistration>();
            first.Reply(accepted);
            var last = await second.NextAsync(stop);
            if (cancel)
            {
                lifetime.Cancel();
            }
            else
            {
                second.Reply(last, StatusCode.AlreadyExists);
            }

            // 丢失确认的请求也可能已在 Router 上生效，两个目标都要撤销。
            foreach (var router in new[] { first, second })
            {
                var withdrawal = await router.NextAsync(stop);
                var removal = withdrawal.Payload.Unpack<EntityWithdrawal>();
                if (removal.EntityId != original.EntityId || removal.RegistrationId != original.RegistrationId)
                {
                    throw new Exception("撤销没有匹配原登记。");
                }

                router.Reply(withdrawal);
            }

            try
            {
                await failed.WaitAsync(stop);
                throw new Exception("取消或被拒绝的实体仍创建成功。");
            }
            catch (OperationCanceledException) when (cancel && !stop.IsCancellationRequested)
            {
            }
            catch (RpcException error) when (!cancel && error.StatusCode == StatusCode.AlreadyExists)
            {
            }

            if (await FindAsync(original.EntityId) is not null)
            {
                throw new Exception("回滚后实体仍可见。");
            }
        }
    }

    private static async Task CheckMaintenanceAsync(TestServices services, LogicThread logic, CancellationToken stop)
    {
        var node = services.CreateNode(new ServerProcess(ProcessType.LoginSvr, 1), TestNodes.LoadConfiguration());
        var manager = new EntityManager(logic, services.IdGenerator, node);
        await using var first = new Router(1, 11);
        first.Connect(node, stop);
        node.UpdateRouterMembership([first.Member]);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var maintenance = manager.MaintainRegistrationsAsync(lifetime.Token);
        try
        {
            var failed = manager.CreateAsync(id => new Probe(id), stop);
            first.Reply(await first.NextAsync(stop), StatusCode.AlreadyExists);
            var withdrawal = await first.NextAsync(stop);
            first.Reply(withdrawal, StatusCode.Unavailable);
            try
            {
                await failed.WaitAsync(stop);
                throw new Exception("登记失败未传回调用方。");
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.AlreadyExists)
            {
            }

            var retry = await first.NextAsync(stop);
            if (!withdrawal.Payload.Unpack<EntityWithdrawal>().Equals(retry.Payload.Unpack<EntityWithdrawal>()))
            {
                throw new Exception("重试撤销时没有沿用原登记。");
            }

            first.Reply(retry);
            var creation = manager.CreateAsync(id => new Probe(id), stop);
            var original = await first.NextAsync(stop);
            var registration = original.Payload.Unpack<EntityRegistration>();
            first.Reply(original);
            await creation.WaitAsync(stop);

            await using (var joined = new Router(2, 22))
            {
                node.UpdateRouterMembership([first.Member, joined.Member]);
                joined.Connect(node, stop);
                var initial = await joined.NextAsync(stop);
                joined.Reply(initial, StatusCode.Unavailable);
                var next = await joined.NextAsync(stop);
                if (!registration.Equals(initial.Payload.Unpack<EntityRegistration>()) ||
                    !registration.Equals(next.Payload.Unpack<EntityRegistration>()))
                {
                    throw new Exception("新 Router 补登记或重试时更换了登记 ID。");
                }

                joined.Reply(next);
            }

            await using var replacement = new Router(2, 23);
            node.UpdateRouterMembership([first.Member, replacement.Member]);
            replacement.Connect(node, stop);
            var restored = await replacement.NextAsync(stop);
            if (!registration.Equals(restored.Payload.Unpack<EntityRegistration>()))
            {
                throw new Exception("同名 Router 重启后未补齐原登记。");
            }

            replacement.Reply(restored);
        }
        finally
        {
            lifetime.Cancel();
            try
            {
                await maintenance.WaitAsync(stop);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
            }
        }
    }
}
