using Grpc.Core;
using org.apache.zookeeper;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal static class EntityRouterRegistryManagerChecks
{
    internal static async Task RunAsync(CancellationToken stop)
    {
        var host = new PeerIdentity(new ServerProcess(ProcessType.BaseSvr, 1), 11);
        var other = new PeerIdentity(new ServerProcess(ProcessType.BaseSvr, 2), 22);
        var restarted = host with { ZkNodeCreationId = host.ZkNodeCreationId + 1 };
        var zkNodeCreationIds = new Dictionary<ServerProcess, long?>
        {
            [host.Process] = host.ZkNodeCreationId,
            [other.Process] = other.ZkNodeCreationId
        };
        var reads = new List<ServerProcess>();
        var watches = new Dictionary<ServerProcess, ZooKeeperProxy.ProcessClaim>();
        var session = new ZooKeeperSession();
        var unavailable = false;
        session.StateChanged(Watcher.Event.KeeperState.SyncConnected);
        using var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var claims = new ZooKeeperProxy.ProcessClaims(session, (process, watch, token) =>
        {
            if (watch is not null)
            {
                watches[process] = watch;
            }

            if (token == cancelRead.Token)
            {
                cancelRead.Cancel();
            }

            reads.Add(process);
            if (unavailable && process == host.Process)
            {
                throw new IOException("Claim read unavailable.");
            }

            return Task.FromResult(zkNodeCreationIds.GetValueOrDefault(process));
        });
        var registry = new EntityRouterRegistryManager(claims);

        var first = new EntityRegistration { EntityId = "101", RegistrationId = "201" };
        var next = new EntityRegistration { EntityId = first.EntityId, RegistrationId = "202" };
        var removeFirst = new EntityWithdrawal { EntityId = first.EntityId, RegistrationId = first.RegistrationId };
        var removeNext = new EntityWithdrawal { EntityId = next.EntityId, RegistrationId = next.RegistrationId };
        Task<EntityRegistrationInfo?> FindEntityRegistrationAsync() => registry.FindEntityRegistrationAsync(first.EntityId, stop);

        await ExpectStatusAsync(StatusCode.InvalidArgument, registry.RegisterAsync(host, new EntityRegistration(), stop));
        // 握手已建立占号监听，同一进程登记多个实体、查询、撤销均不应再请求 ZooKeeper。
        await claims.GetAsync(host.Process, true, stop);
        await claims.GetAsync(other.Process, true, stop);
        reads.Clear();
        await registry.RegisterAsync(host, first, stop);
        await registry.RegisterAsync(host with { }, first.Clone(), stop);
        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), host);
        await registry.RegisterAsync(host, new EntityRegistration { EntityId = "102", RegistrationId = "203" }, stop);
        await registry.WithdrawAsync(host, new EntityWithdrawal { EntityId = "102", RegistrationId = "203" }, stop);
        if (reads.Count != 0)
        {
            throw new Exception("Registration, lookup or withdrawal reread an unchanged process claim.");
        }

        await ExpectStatusAsync(StatusCode.AlreadyExists, registry.RegisterAsync(other, first, stop));
        if (!reads.SequenceEqual([host.Process, other.Process]))
        {
            throw new Exception("A conflicting registration did not recheck both processes.");
        }

        var methods = new PeerRpcMethods();
        registry.Bind(methods);
        unavailable = true;
        var uncertain = await methods.DispatchAsync(other, RpcFrames.Request(first, "4").Request, stop);
        if (uncertain.Error?.StatusCode != (int)StatusCode.Unavailable)
        {
            throw new Exception("An unverified claim allowed takeover.");
        }

        unavailable = false;
        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), host);
        await ExpectStatusAsync(StatusCode.AlreadyExists, registry.RegisterAsync(host, next, stop));
        await registry.WithdrawAsync(other, removeFirst, stop);
        watches[host.Process].Invalidate();
        try
        {
            await registry.WithdrawAsync(host, removeFirst, cancelRead.Token);
            throw new Exception("Withdrawal succeeded after its ZooKeeper node creation ID read was cancelled.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancelRead.Token)
        {
        }

        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), host);
        await registry.WithdrawAsync(host, removeFirst, stop);
        await registry.WithdrawAsync(host, removeFirst, stop);
        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), null);
        await registry.RegisterAsync(host, next, stop);
        await registry.WithdrawAsync(host, removeFirst, stop);
        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), host);

        zkNodeCreationIds[host.Process] = restarted.ZkNodeCreationId;
        watches[host.Process].Invalidate();
        await registry.RegisterAsync(restarted, next, stop);
        await ExpectStatusAsync(StatusCode.Unavailable, registry.RegisterAsync(host, next, stop));
        await ExpectStatusAsync(StatusCode.Unavailable, registry.WithdrawAsync(host, removeNext, stop));
        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), restarted);

        zkNodeCreationIds.Remove(host.Process);
        watches[host.Process].Invalidate();
        await ExpectStatusAsync(StatusCode.Unavailable, registry.RegisterAsync(restarted, next, stop));
        await registry.RegisterAsync(other, first, stop);
        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), other);
        zkNodeCreationIds.Remove(other.Process);
        watches[other.Process].Invalidate();
        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), null);
        var readsAfterExpiry = reads.Count;
        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), null);
        if (reads.Count != readsAfterExpiry)
        {
            throw new Exception("Resolving an expired entry left its registration in the registry.");
        }

        await CheckDelayedReadsAsync(host, restarted, first, stop);
        zkNodeCreationIds[host.Process] = host.ZkNodeCreationId;
        await registry.RegisterAsync(host, first, stop);
        session.Invalidate();
        var reply = await methods.DispatchAsync(host, RpcFrames.Request(first, "5").Request, stop);
        if (reply.Error?.StatusCode != (int)StatusCode.Unavailable)
        {
            throw new Exception("A cached process claim survived ZooKeeper session loss.");
        }

        Console.WriteLine("PASS E04/E04.5 registration, cached claims, takeover checks, expiry, concurrency and cancellation.");
    }

    private static async Task CheckDelayedReadsAsync(PeerIdentity host, PeerIdentity restarted,
        EntityRegistration registration, CancellationToken stop)
    {
        var answer = Task.FromResult<long?>(host.ZkNodeCreationId);
        var session = new ZooKeeperSession();
        session.StateChanged(Watcher.Event.KeeperState.SyncConnected);
        var reads = 0;
        var claims = new ZooKeeperProxy.ProcessClaims(session, (_, _, token) =>
        {
            reads++;
            return answer.WaitAsync(token);
        });
        var registry = new EntityRouterRegistryManager(claims);
        await registry.RegisterAsync(host, registration, stop);
        var claim = await claims.GetAsync(host.Process, refresh: false, stop);
        claim!.Invalidate();

        // 等待同一次重读时，取消查询不能中断登记。后发的新进程核验不能被旧读取阻塞。
        var oldSession = new TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously);
        answer = oldSession.Task;
        var lateRegistration = registry.RegisterAsync(host, registration, stop);
        using var cancelLookup = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var lookup = registry.FindEntityRegistrationAsync(registration.EntityId, cancelLookup.Token);
        if (reads != 2)
        {
            throw new Exception("Concurrent registration and lookup duplicated the pending claim read.");
        }

        cancelLookup.Cancel();
        try
        {
            await lookup;
            throw new Exception("Cancelled lookup returned a registration.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancelLookup.Token)
        {
        }

        answer = Task.FromResult<long?>(restarted.ZkNodeCreationId);
        try
        {
            await registry.RegisterAsync(restarted, registration, stop);
        }
        finally
        {
            oldSession.TrySetResult(host.ZkNodeCreationId);
        }

        await ExpectStatusAsync(StatusCode.Unavailable, lateRegistration);
        await ExpectRegisteredHostAsync(registry.FindEntityRegistrationAsync(registration.EntityId, stop), restarted);

        // 新登记生效后才交付旧查询的查空结果，不能把新记录删除。
        claim = await claims.GetAsync(host.Process, refresh: false, stop);
        claim!.Invalidate();
        var expired = new TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously);
        answer = expired.Task;
        var lateLookup = registry.FindEntityRegistrationAsync(registration.EntityId, stop);
        var latest = restarted with { ZkNodeCreationId = restarted.ZkNodeCreationId + 1 };
        answer = Task.FromResult<long?>(latest.ZkNodeCreationId);
        await registry.RegisterAsync(latest, registration, stop);
        expired.SetResult(null);
        await ExpectRegisteredHostAsync(lateLookup, latest);
        await ExpectRegisteredHostAsync(registry.FindEntityRegistrationAsync(registration.EntityId, stop), latest);
    }

    private static async Task ExpectStatusAsync(StatusCode expected, Task operation)
    {
        try
        {
            await operation;
        }
        catch (RpcException error) when (error.StatusCode == expected)
        {
            return;
        }

        throw new Exception($"Expected router ownership status {expected}.");
    }

    private static async Task ExpectRegisteredHostAsync(Task<EntityRegistrationInfo?> lookup, PeerIdentity? expected)
    {
        var actual = (await lookup)?.Peer;
        if (actual != expected)
        {
            throw new Exception($"Expected entity owner [{expected}], got [{actual}].");
        }
    }
}
