using Grpc.Core;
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
        var snapshot = new Dictionary<ServerProcess, DiscoveredProcess>
        {
            [host.Process] = new(host.Process, "http://127.0.0.1:12345", host.ZkNodeCreationId),
            [other.Process] = new(other.Process, "http://127.0.0.1:12346", other.ZkNodeCreationId)
        };
        var reads = 0;
        Action? onRead = null;
        using var log = new GameLog();
        using var registry = new EntityRouterRegistryManager(() =>
        {
            reads++;
            onRead?.Invoke();
            return snapshot;
        }, new RouterOptions(), log);

        var first = new ReqRegisterRouterEntity { EntityId = "101", RegistrationId = "201" };
        var next = new ReqRegisterRouterEntity { EntityId = first.EntityId, RegistrationId = "202" };
        var removeFirst = new ReqCancelRegisterRouterEntity
        {
            EntityId = first.EntityId,
            RegistrationId = first.RegistrationId
        };
        var removeNext = new ReqCancelRegisterRouterEntity
        {
            EntityId = next.EntityId,
            RegistrationId = next.RegistrationId
        };

        var invalid = new ReqRegisterRouterEntity();
        await ExpectStatusAsync(StatusCode.InvalidArgument, () => registry.RegisterEntityAsync(host, invalid, stop));
        await registry.RegisterEntityAsync(host, first, stop);
        await registry.RegisterEntityAsync(host with { }, first.Clone(), stop);
        var readsBeforeConflict = reads;
        await ExpectStatusAsync(StatusCode.AlreadyExists, () => registry.RegisterEntityAsync(other, first, stop));
        if (reads != readsBeforeConflict + 1)
        {
            throw new Exception("The caller and the existing owner must be checked against one process snapshot.");
        }

        await ExpectStatusAsync(StatusCode.AlreadyExists, () => registry.RegisterEntityAsync(host, next, stop));
        await registry.CancelEntityRegistrationAsync(other, removeFirst, stop);
        using var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(stop);
        onRead = cancelRead.Cancel;
        try
        {
            await registry.CancelEntityRegistrationAsync(host, removeFirst, cancelRead.Token);
            throw new Exception("Withdrawal succeeded after cancellation during the snapshot read.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancelRead.Token)
        {
        }

        // 无法读取快照时不能把宿主当作已退出，也不能允许其他进程接管。
        onRead = () => throw new InvalidOperationException("Process discovery is unavailable.");
        await ExpectStatusAsync(StatusCode.Unavailable, () => registry.FindEntityRegistrationAsync(first.EntityId, stop));
        await ExpectStatusAsync(StatusCode.Unavailable, () => registry.RegisterEntityAsync(other, first, stop));
        await ExpectStatusAsync(StatusCode.Unavailable, () => registry.CancelEntityRegistrationAsync(host, removeFirst, stop));
        onRead = null;

        await ExpectRegisteredHostAsync(host);
        await registry.CancelEntityRegistrationAsync(host, removeFirst, stop);
        await registry.CancelEntityRegistrationAsync(host, removeFirst, stop);
        await ExpectRegisteredHostAsync(null);
        await registry.RegisterEntityAsync(host, next, stop);
        await registry.CancelEntityRegistrationAsync(host, removeFirst, stop);
        await ExpectRegisteredHostAsync(host);

        await CheckConcurrentRegistrationAsync(registry, host, other, stop);
        snapshot[host.Process] = snapshot[host.Process] with { Address = "http://127.0.0.1:12347" };
        await ExpectRegisteredHostAsync(host);
        snapshot[host.Process] = snapshot[host.Process] with { ZkNodeCreationId = restarted.ZkNodeCreationId };
        await registry.RegisterEntityAsync(restarted, next, stop);
        await ExpectStatusAsync(StatusCode.Unavailable, () => registry.RegisterEntityAsync(host, next, stop));
        await ExpectStatusAsync(StatusCode.Unavailable, () => registry.CancelEntityRegistrationAsync(host, removeNext, stop));
        await ExpectRegisteredHostAsync(restarted);

        snapshot.Remove(host.Process);
        await ExpectStatusAsync(StatusCode.Unavailable, () => registry.RegisterEntityAsync(restarted, next, stop));
        await registry.RegisterEntityAsync(other, first, stop);
        await ExpectRegisteredHostAsync(other);
        snapshot.Remove(other.Process);
        await ExpectRegisteredHostAsync(null);
        var readsAfterExpiry = reads;
        await ExpectRegisteredHostAsync(null);
        if (reads != readsAfterExpiry)
        {
            throw new Exception("Resolving an expired entry left its registration in the registry.");
        }

        Console.WriteLine("PASS E04 router registration, shared snapshot, takeover, expiry, concurrency and cancellation.");

        async Task ExpectRegisteredHostAsync(PeerIdentity? expected)
        {
            var registration = await registry.FindEntityRegistrationAsync(first.EntityId, stop);
            var actual = registration?.Peer;
            if (actual != expected)
            {
                throw new Exception($"Expected entity owner [{expected}], got [{actual}].");
            }
        }
    }

    private static async Task CheckConcurrentRegistrationAsync(EntityRouterRegistryManager registry,
        PeerIdentity host, PeerIdentity other, CancellationToken stop)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new ReqRegisterRouterEntity { EntityId = "102", RegistrationId = "203" };
        var first = TryRegisterAsync(host);
        var second = TryRegisterAsync(other);
        start.SetResult();
        var results = await Task.WhenAll(first, second);
        var winner = results.Single(peer => peer is not null);
        var registration = await registry.FindEntityRegistrationAsync(request.EntityId, stop);
        if (registration?.Peer != winner)
        {
            throw new Exception("Concurrent registration lost the successful caller.");
        }

        async Task<PeerIdentity?> TryRegisterAsync(PeerIdentity peer)
        {
            await start.Task.WaitAsync(stop);
            try
            {
                await registry.RegisterEntityAsync(peer, request, stop);
                return peer;
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.AlreadyExists)
            {
                return null;
            }
        }
    }

    private static async Task ExpectStatusAsync(StatusCode expected, Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (RpcException error) when (error.StatusCode == expected)
        {
            return;
        }

        throw new Exception($"Expected router ownership status {expected}.");
    }
}
