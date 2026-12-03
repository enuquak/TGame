using System.Collections.Concurrent;
using System.Threading.Channels;
using Grpc.Core;
using TGame;
using TGame.Server.Engine;

internal sealed class MemoryEntityRouters(params RouterMember[] members) : IEntityRouters
{
    private readonly Lock gate = new();
    private RouterSnapshot snapshot = new(members);
    private readonly ConcurrentDictionary<(PeerIdentity, string), string> registrations = new();
    private readonly Channel<(PeerIdentity Peer, string Id, string Registration)> confirmed =
        Channel.CreateUnbounded<(PeerIdentity, string, string)>();

    internal Func<PeerIdentity, CancellationToken, Task>? BeforeRegister { get; set; }

    public RouterSnapshot Snapshot => Volatile.Read(ref snapshot);

    internal void SetMembers(params RouterMember[] current)
    {
        lock (gate)
        {
            var previous = snapshot;
            Volatile.Write(ref snapshot, new RouterSnapshot(current));
            previous.SignalChange();
        }
    }

    public bool IfCurrent(RouterSnapshot expected, Action action)
    {
        lock (gate)
        {
            if (!ReferenceEquals(expected, snapshot))
            {
                return false;
            }

            action();
            return true;
        }
    }

    public async Task RegisterAsync(PeerIdentity router, string entityId, string registrationId, CancellationToken stop)
    {
        if (!Snapshot.Members.Contains(new RouterMember(router, true)))
        {
            throw new RpcException(new Status(StatusCode.Unavailable, router.Name));
        }

        if (BeforeRegister is { } before)
        {
            await before(router, stop);
        }

        stop.ThrowIfCancellationRequested();
        registrations[(router, entityId)] = registrationId;
        confirmed.Writer.TryWrite((router, entityId, registrationId));
    }

    public Task WithdrawAsync(PeerIdentity router, string entityId, string registrationId, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        registrations.TryRemove(new KeyValuePair<(PeerIdentity, string), string>((router, entityId), registrationId));
        return Task.CompletedTask;
    }

    internal bool Contains(PeerIdentity peer, string id) => registrations.ContainsKey((peer, id));

    internal ValueTask<(PeerIdentity Peer, string Id, string Registration)> NextAsync(CancellationToken stop) =>
        confirmed.Reader.ReadAsync(stop);
}

internal static class EntityRegistrationChecks
{
    private sealed class Probe(string id) : EntityBase(id) { }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await using var logic = new LogicThread(LogicThreadChecks.CreateConfiguration());
        logic.Start();
        var first = Member(1);
        var second = Member(2);
        var token = deadline.Token;

        var empty = new EntityManager(logic, services.Ids, new MemoryEntityRouters());
        try
        {
            await empty.CreateAsync(id => new Probe(id), token).WaitAsync(token);
            throw new Exception("零 Router 时创建成功。");
        }
        catch (Exception error) when (error is InvalidOperationException or RpcException)
        {
        }

        await CheckBarrierAsync(logic, services, first, second, token);
        await CheckDepartureAsync(logic, services, first, second, token);
        await CheckRollbackAsync(logic, services, first, second, false, token);
        await CheckRollbackAsync(logic, services, first, second, true, token);
    }

    private static RouterMember Member(int index) =>
        new(new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), index), index), true);

    private static Task<EntityBase?> FindAsync(LogicThread logic, EntityManager manager, string id) =>
        logic.InvokeAsync(() => Task.FromResult(manager.Find(id)));

    private static TaskCompletionSource HoldSecondRegistration(MemoryEntityRouters routers)
    {
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        routers.BeforeRegister = (_, token) =>
        {
            if (Interlocked.Increment(ref attempts) == 2)
            {
                return response.Task.WaitAsync(token);
            }

            return Task.CompletedTask;
        };
        return response;
    }

    private static async Task CheckBarrierAsync(LogicThread logic, TestServices services,
        RouterMember first, RouterMember second, CancellationToken stop)
    {
        var routers = new MemoryEntityRouters(first, second);
        var manager = new EntityManager(logic, services.Ids, routers);
        var release = HoldSecondRegistration(routers);

        var creation = manager.CreateAsync(id => new Probe(id), stop);
        var acknowledged = await routers.NextAsync(stop);
        try
        {
            if (await FindAsync(logic, manager, acknowledged.Id) is not null || creation.IsCompleted)
            {
                throw new Exception("只有一个 Router 确认时实体已发布。");
            }
        }
        finally
        {
            release.TrySetResult();
        }

        var entity = await creation.WaitAsync(stop);
        var other = await routers.NextAsync(stop);
        if (other.Peer == acknowledged.Peer || other.Id != entity.Id ||
            acknowledged.Id != entity.Id || other.Registration != acknowledged.Registration ||
            await FindAsync(logic, manager, entity.Id) != entity)
        {
            throw new Exception("当前成员未全部登记同一活跃实体。");
        }

        using var background = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var maintenance = manager.MaintainRegistrationsAsync(background.Token);
        var joined = Member(3);
        try
        {
            routers.SetMembers(first, second, joined);
            while (true)
            {
                var registration = await routers.NextAsync(stop);
                if (registration.Peer == joined.Peer && registration.Id == entity.Id)
                {
                    if (registration.Registration != acknowledged.Registration)
                    {
                        throw new Exception("新成员补登记时更换了登记标识。");
                    }

                    break;
                }
            }
        }
        finally
        {
            background.Cancel();
            try
            {
                await maintenance.WaitAsync(stop);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
            }
        }
    }

    private static async Task CheckDepartureAsync(LogicThread logic, TestServices services,
        RouterMember first, RouterMember second, CancellationToken stop)
    {
        var routers = new MemoryEntityRouters(first, second with { Connected = false });
        var manager = new EntityManager(logic, services.Ids, routers);
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var creation = manager.CreateAsync(id =>
        {
            started.SetResult(id);
            return new Probe(id);
        }, stop);

        var id = await started.Task.WaitAsync(stop);
        if (await FindAsync(logic, manager, id) is not null || creation.IsCompleted)
        {
            throw new Exception("仍在成员表内的断线 Router 被跳过。");
        }

        routers.SetMembers(first);
        var entity = await creation.WaitAsync(stop);
        if (!routers.Contains(first.Peer, id) || await FindAsync(logic, manager, id) != entity)
        {
            throw new Exception("成员离开后未按剩余成员完成创建。");
        }
    }

    private static async Task CheckRollbackAsync(LogicThread logic, TestServices services,
        RouterMember first, RouterMember second, bool cancel, CancellationToken stop)
    {
        var routers = new MemoryEntityRouters(first, second);
        var manager = new EntityManager(logic, services.Ids, routers);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var reject = HoldSecondRegistration(routers);

        var creation = manager.CreateAsync(id => new Probe(id), request.Token);
        var confirmed = await routers.NextAsync(stop);
        if (cancel)
        {
            request.Cancel();
        }
        else
        {
            reject.SetException(new RpcException(new Status(StatusCode.AlreadyExists, "登记冲突")));
        }

        try
        {
            await creation.WaitAsync(stop);
            throw new Exception("取消或登记失败后创建仍成功。");
        }
        catch (OperationCanceledException) when (cancel && !stop.IsCancellationRequested)
        {
        }
        catch (RpcException error) when (!cancel && error.StatusCode == StatusCode.AlreadyExists)
        {
        }

        if (routers.Contains(confirmed.Peer, confirmed.Id) || await FindAsync(logic, manager, confirmed.Id) is not null)
        {
            throw new Exception("创建回滚后仍有残留登记或活跃实体。");
        }
    }
}
