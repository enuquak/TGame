using Grpc.Core;
using TGame;
using TGame.Server.Engine;

internal static class AssignedEntityChecks
{
    private const string EntityId = "9007199254740993";

    // 临时实体只依赖新建初始化，测试无需配置存档服务。
    private sealed class Probe(string id) : EntityBase(id)
    {
        internal bool Initialized { get; private set; }

        protected internal override Task OnInitializeAsync(CancellationToken stop)
        {
            Initialized = true;
            return Task.CompletedTask;
        }
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var logic = new LogicThread(LogicThreadChecks.CreateConfiguration());
        logic.Start();

        RouterMember Member(int index) =>
            new(new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), index), index), true);

        var first = Member(1);
        var second = Member(2);
        var routers = new MemoryEntityRouters(first, second);
        var manager = new EntityManager(logic, services.Ids, routers);
        Task<Probe> Create() => manager.CreateWithIdAsync(EntityId, id => new Probe(id), token);
        Task<EntityBase?> Find() => logic.InvokeAsync(() => Task.FromResult(manager.Find(EntityId)), token);

        try
        {
            await manager.CreateWithIdAsync<Probe>(EntityId + "\0",
                _ => throw new Exception("非法 ID 已进入实体工厂。"), token);
            throw new Exception("接受了带尾部空字符的实体 ID。");
        }
        catch (ArgumentException)
        {
        }

        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        routers.BeforeRegister = (peer, ct) => peer == second.Peer ? reply.Task.WaitAsync(ct) : Task.CompletedTask;
        var creation = Create();
        try
        {
            var confirmed = await routers.NextAsync(token);
            if (confirmed.Peer != first.Peer || confirmed.Id != EntityId)
            {
                throw new Exception("首个 Router 未按指定 ID 登记。");
            }

            if (await Find() != null || creation.IsCompleted)
            {
                throw new Exception("第二个 Router 确认前已发布临时实体。");
            }

            try
            {
                await Create().WaitAsync(token);
                throw new Exception("登记中的 ID 被竞争创建成功。");
            }
            catch (InvalidOperationException)
            {
            }

            reply.SetException(new RpcException(new Status(StatusCode.AlreadyExists, "登记冲突")));
            try
            {
                await creation.WaitAsync(token);
                throw new Exception("Router 拒绝登记后创建仍成功。");
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.AlreadyExists)
            {
            }
        }
        finally
        {
            reply.TrySetCanceled();
        }

        if (routers.Contains(first.Peer, EntityId) || await Find() != null)
        {
            throw new Exception("登记失败后仍残留 Router 登记或本地实体。");
        }

        routers.BeforeRegister = null;
        var entity = await Create().WaitAsync(token);
        if (entity.Id != EntityId ||
            !entity.Initialized ||
            await Find() != entity ||
            !routers.Contains(first.Peer, EntityId) ||
            !routers.Contains(second.Peer, EntityId))
        {
            throw new Exception("重试未以原 ID 完成临时实体初始化、登记和发布。");
        }
    }
}
