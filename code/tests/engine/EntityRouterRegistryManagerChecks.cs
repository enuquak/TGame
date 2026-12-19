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

        var register = new ReqRegisterRouterEntity { EntityId = "101" };
        var cancel = new ReqCancelRegisterRouterEntity { EntityId = register.EntityId };

        var invalid = new ReqRegisterRouterEntity();
        await ExpectStatusAsync(StatusCode.InvalidArgument, () => registry.RegisterEntityAsync(host, invalid, stop));
        var first = await registry.RegisterEntityAsync(host, register, stop);
        var retry = await registry.RegisterEntityAsync(host with { }, register.Clone(), stop);
        if (first.OperationId != 1 || retry.OperationId != first.OperationId)
        {
            throw new Exception("Repeated registration advanced the Router operation ID.");
        }

        var readsBeforeConflict = reads;
        await ExpectStatusAsync(StatusCode.AlreadyExists, () => registry.RegisterEntityAsync(other, register, stop));
        if (reads != readsBeforeConflict + 1)
        {
            throw new Exception("The caller and the existing owner must be checked against one process snapshot.");
        }

        await registry.CancelEntityRegistrationAsync(other, cancel, stop);
        await ExpectRegisteredHostAsync(host);

        using var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(stop);
        onRead = cancelRead.Cancel;
        try
        {
            await registry.CancelEntityRegistrationAsync(host, cancel, cancelRead.Token);
            throw new Exception("Registration was removed after cancellation during the snapshot read.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancelRead.Token)
        {
        }

        // 无法读取快照时不能把宿主当作已退出，也不能允许其他进程接管。
        onRead = () => throw new InvalidOperationException("Process discovery is unavailable.");
        await ExpectStatusAsync(StatusCode.Unavailable, () => registry.FindEntityRegistrationAsync(register.EntityId, stop));
        await ExpectStatusAsync(StatusCode.Unavailable, () => registry.RegisterEntityAsync(other, register, stop));
        await ExpectStatusAsync(StatusCode.Unavailable, () => registry.CancelEntityRegistrationAsync(host, cancel, stop));
        onRead = null;

        await ExpectRegisteredHostAsync(host);
        var removed = await registry.CancelEntityRegistrationAsync(host, cancel, stop);
        var repeated = await registry.CancelEntityRegistrationAsync(host, cancel, stop);
        if (removed.OperationId != 2 || repeated.OperationId != removed.OperationId)
        {
            throw new Exception("Repeated cancellation advanced the Router operation ID.");
        }

        await ExpectRegisteredHostAsync(null);

        // 确认撤销完成后，同一个进程可用原实体 ID 再次登记。
        await registry.RegisterEntityAsync(host, register, stop);
        await ExpectRegisteredHostAsync(host);

        await CheckConcurrentRegistrationAsync(registry, host, other, stop);
        snapshot[host.Process] = snapshot[host.Process] with { Address = "http://127.0.0.1:12347" };
        await ExpectRegisteredHostAsync(host);
        snapshot[host.Process] = snapshot[host.Process] with { ZkNodeCreationId = restarted.ZkNodeCreationId };
        await registry.RegisterEntityAsync(restarted, register, stop);
        await ExpectStatusAsync(StatusCode.Unavailable, () => registry.RegisterEntityAsync(host, register, stop));
        await ExpectStatusAsync(StatusCode.Unavailable, () => registry.CancelEntityRegistrationAsync(host, cancel, stop));
        await ExpectRegisteredHostAsync(restarted);

        snapshot.Remove(host.Process);
        await ExpectStatusAsync(StatusCode.Unavailable, () => registry.RegisterEntityAsync(restarted, register, stop));
        await registry.RegisterEntityAsync(other, register, stop);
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
            var actual = await registry.FindEntityRegistrationAsync(register.EntityId, stop);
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
        var request = new ReqRegisterRouterEntity { EntityId = "102" };
        var first = TryRegisterAsync(host);
        var second = TryRegisterAsync(other);
        start.SetResult();
        var results = await Task.WhenAll(first, second);
        var winner = results.Single(peer => peer is not null);
        var registeredProcess = await registry.FindEntityRegistrationAsync(request.EntityId, stop);
        if (registeredProcess != winner)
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
