using Grpc.Core;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal static class RouterEntityRegistryChecks
{
    internal static async Task RunAsync(GameLog log, CancellationToken stop)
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
        using var registry = new RouterEntityRegistry(() =>
        {
            reads++;
            onRead?.Invoke();
            return snapshot;
        }, log);

        var first = new ReqRegisterRouterEntity { EntityId = "101", RegistrationId = "201" };
        var next = new ReqRegisterRouterEntity { EntityId = first.EntityId, RegistrationId = "202" };
        var removeFirst = new ReqCancelRegisterRouterEntity { EntityId = first.EntityId, RegistrationId = first.RegistrationId };
        var removeNext = new ReqCancelRegisterRouterEntity { EntityId = next.EntityId, RegistrationId = next.RegistrationId };

        ExpectStatus(StatusCode.InvalidArgument, () => registry.RegisterEntity(host, new ReqRegisterRouterEntity(), stop));
        registry.RegisterEntity(host, first, stop);
        registry.RegisterEntity(host with { }, first.Clone(), stop);
        var readsBeforeConflict = reads;
        ExpectStatus(StatusCode.AlreadyExists, () => registry.RegisterEntity(other, first, stop));
        if (reads != readsBeforeConflict + 1)
        {
            throw new Exception("The caller and the existing owner must be checked against one process snapshot.");
        }

        ExpectStatus(StatusCode.AlreadyExists, () => registry.RegisterEntity(host, next, stop));
        registry.CancelEntityRegistration(other, removeFirst, stop);
        using var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(stop);
        onRead = cancelRead.Cancel;
        try
        {
            registry.CancelEntityRegistration(host, removeFirst, cancelRead.Token);
            throw new Exception("Withdrawal succeeded after cancellation during the snapshot read.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancelRead.Token)
        {
        }

        // 无法读取快照时不能把宿主当作已退出，也不能允许其他进程接管。
        onRead = () => throw new InvalidOperationException("Process discovery is unavailable.");
        ExpectStatus(StatusCode.Unavailable, () => registry.FindEntityRegistration(first.EntityId, stop));
        ExpectStatus(StatusCode.Unavailable, () => registry.RegisterEntity(other, first, stop));
        ExpectStatus(StatusCode.Unavailable, () => registry.CancelEntityRegistration(host, removeFirst, stop));
        onRead = null;

        ExpectRegisteredHost(host);
        registry.CancelEntityRegistration(host, removeFirst, stop);
        registry.CancelEntityRegistration(host, removeFirst, stop);
        ExpectRegisteredHost(null);
        registry.RegisterEntity(host, next, stop);
        registry.CancelEntityRegistration(host, removeFirst, stop);
        ExpectRegisteredHost(host);

        await CheckConcurrentRegistrationAsync(registry, host, other, stop);
        snapshot[host.Process] = snapshot[host.Process] with { Address = "http://127.0.0.1:12347" };
        ExpectRegisteredHost(host);
        snapshot[host.Process] = snapshot[host.Process] with { ZkNodeCreationId = restarted.ZkNodeCreationId };
        registry.RegisterEntity(restarted, next, stop);
        ExpectStatus(StatusCode.Unavailable, () => registry.RegisterEntity(host, next, stop));
        ExpectStatus(StatusCode.Unavailable, () => registry.CancelEntityRegistration(host, removeNext, stop));
        ExpectRegisteredHost(restarted);

        snapshot.Remove(host.Process);
        ExpectStatus(StatusCode.Unavailable, () => registry.RegisterEntity(restarted, next, stop));
        registry.RegisterEntity(other, first, stop);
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

    private static async Task CheckConcurrentRegistrationAsync(RouterEntityRegistry registry,
        PeerIdentity host, PeerIdentity other, CancellationToken stop)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new ReqRegisterRouterEntity { EntityId = "102", RegistrationId = "203" };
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
                registry.RegisterEntity(peer, request, stop);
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
