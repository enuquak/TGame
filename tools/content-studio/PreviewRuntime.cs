using TGame;
using TGame.Server.Engine;

// 每次预演使用独立的逻辑线程、离线 ID worker 和实体登记，无网络或游戏存档。
sealed class PreviewRuntime : IAsyncDisposable
{
    public LogicThread Logic { get; }
    public IdGenerator Ids { get; }
    public EntityManager Entities { get; }

    public PreviewRuntime(ServerConfiguration config)
    {
        Logic = new LogicThread(config);
        Ids = new IdGenerator(stop =>
        {
            stop.ThrowIfCancellationRequested();
            return Task.FromResult(new SnowflakeIdGenerator(0, TimeProvider.System));
        });
        Entities = new EntityManager(Logic, Ids, new LocalRouters());
    }

    public async Task StartAsync()
    {
        await Ids.InitializeAsync();
        Logic.Start();
    }

    public async ValueTask DisposeAsync()
    {
        await Logic.DisposeAsync();
        await Ids.DisposeAsync();
    }

    private sealed class LocalRouters : IEntityRouters
    {
        public RouterSnapshot Snapshot { get; } = new([new RouterMember(
            new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1), true)]);
        public bool IfCurrent(RouterSnapshot snapshot, Action action)
        {
            if (snapshot != Snapshot)
            {
                return false;
            }
            action();
            return true;
        }
        public Task RegisterAsync(PeerIdentity router, string entityId, string registrationId, CancellationToken stop) => Task.CompletedTask;
        public Task WithdrawAsync(PeerIdentity router, string entityId, string registrationId, CancellationToken stop) => Task.CompletedTask;
    }
}
