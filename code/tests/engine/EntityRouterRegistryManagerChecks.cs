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
        using var registry = new EntityRouterRegistryManager(() =>
        {
            reads++;
            onRead?.Invoke();
            return snapshot;
        });

        var first = new EntityRegistration { EntityId = "101", RegistrationId = "201" };
        var next = new EntityRegistration { EntityId = first.EntityId, RegistrationId = "202" };
        var removeFirst = new EntityWithdrawal { EntityId = first.EntityId, RegistrationId = first.RegistrationId };
        var removeNext = new EntityWithdrawal { EntityId = next.EntityId, RegistrationId = next.RegistrationId };

        ExpectStatus(StatusCode.InvalidArgument, () => registry.Register(host, new EntityRegistration(), stop));
        registry.Register(host, first, stop);
        registry.Register(host with { }, first.Clone(), stop);
        var readsBeforeConflict = reads;
        ExpectStatus(StatusCode.AlreadyExists, () => registry.Register(other, first, stop));
        if (reads != readsBeforeConflict + 1)
        {
            throw new Exception("The caller and the existing owner must be checked against one process snapshot.");
        }

        ExpectStatus(StatusCode.AlreadyExists, () => registry.Register(host, next, stop));
        registry.Withdraw(other, removeFirst, stop);
        using var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(stop);
        onRead = cancelRead.Cancel;
        try
        {
            registry.Withdraw(host, removeFirst, cancelRead.Token);
            throw new Exception("Withdrawal succeeded after cancellation during the snapshot read.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancelRead.Token)
        {
        }

        // 无法读取快照时不能把宿主当作已退出，也不能允许其他进程接管。
        onRead = () => throw new InvalidOperationException("Process discovery is unavailable.");
        ExpectStatus(StatusCode.Unavailable, () => registry.FindEntityRegistration(first.EntityId, stop));
        ExpectStatus(StatusCode.Unavailable, () => registry.Register(other, first, stop));
        ExpectStatus(StatusCode.Unavailable, () => registry.Withdraw(host, removeFirst, stop));
        onRead = null;

        ExpectRegisteredHost(host);
        registry.Withdraw(host, removeFirst, stop);
        registry.Withdraw(host, removeFirst, stop);
        ExpectRegisteredHost(null);
        registry.Register(host, next, stop);
        registry.Withdraw(host, removeFirst, stop);
        ExpectRegisteredHost(host);

        await CheckConcurrentRegistrationAsync(registry, host, other, stop);
        snapshot[host.Process] = snapshot[host.Process] with { Address = "http://127.0.0.1:12347" };
        ExpectRegisteredHost(host);
        snapshot[host.Process] = snapshot[host.Process] with { ZkNodeCreationId = restarted.ZkNodeCreationId };
        registry.Register(restarted, next, stop);
        ExpectStatus(StatusCode.Unavailable, () => registry.Register(host, next, stop));
        ExpectStatus(StatusCode.Unavailable, () => registry.Withdraw(host, removeNext, stop));
        ExpectRegisteredHost(restarted);

        snapshot.Remove(host.Process);
        ExpectStatus(StatusCode.Unavailable, () => registry.Register(restarted, next, stop));
        registry.Register(other, first, stop);
        ExpectRegisteredHost(other);
        snapshot.Remove(other.Process);
        ExpectRegisteredHost(null);
        var readsAfterExpiry = reads;
        ExpectRegisteredHost(null);
        if (reads != readsAfterExpiry)
        {
            throw new Exception("Resolving an expired entry left its registration in the registry.");
        }

        Console.WriteLine("PASS E04 router registration, shared snapshot, takeover, expiry, concurrency and cancellation.");

        void ExpectRegisteredHost(PeerIdentity? expected)
        {
            var actual = registry.FindEntityRegistration(first.EntityId, stop)?.Peer;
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
        var request = new EntityRegistration { EntityId = "102", RegistrationId = "203" };
        var first = TryRegisterAsync(host);
        var second = TryRegisterAsync(other);
        start.SetResult();
        var results = await Task.WhenAll(first, second);
        var winner = results.Single(peer => peer is not null);
        if (registry.FindEntityRegistration(request.EntityId, stop)?.Peer != winner)
        {
            throw new Exception("Concurrent registration lost the successful caller.");
        }

        async Task<PeerIdentity?> TryRegisterAsync(PeerIdentity peer)
        {
            await start.Task.WaitAsync(stop);
            try
            {
                registry.Register(peer, request, stop);
                return peer;
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.AlreadyExists)
            {
                return null;
            }
        }
    }

    private static void ExpectStatus(StatusCode expected, Action operation)
    {
        try
        {
            operation();
        }
        catch (RpcException error) when (error.StatusCode == expected)
        {
            return;
        }

        throw new Exception($"Expected router ownership status {expected}.");
    }
}
