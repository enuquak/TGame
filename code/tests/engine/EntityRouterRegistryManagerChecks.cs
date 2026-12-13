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
        var zkNodeCreationIds = new Dictionary<ServerProcess, long?>
        {
            [host.Process] = host.ZkNodeCreationId,
            [other.Process] = other.ZkNodeCreationId
        };
        var reads = 0;
        using var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var registry = new EntityRouterRegistryManager((process, token) =>
        {
            if (token == cancelRead.Token)
            {
                cancelRead.Cancel();
            }

            reads++;
            return Task.FromResult(zkNodeCreationIds.GetValueOrDefault(process));
        });

        var first = new EntityRegistration { EntityId = "101", RegistrationId = "201" };
        var next = new EntityRegistration { EntityId = first.EntityId, RegistrationId = "202" };
        var removeFirst = new EntityWithdrawal { EntityId = first.EntityId, RegistrationId = first.RegistrationId };
        var removeNext = new EntityWithdrawal { EntityId = next.EntityId, RegistrationId = next.RegistrationId };
        Task<EntityRegistrationInfo?> FindEntityRegistrationAsync() => registry.FindEntityRegistrationAsync(first.EntityId, stop);

        await ExpectStatusAsync(StatusCode.InvalidArgument, registry.RegisterAsync(host, new EntityRegistration(), stop));
        await registry.RegisterAsync(host, first, stop);
        await registry.RegisterAsync(host with { }, first.Clone(), stop);
        await ExpectStatusAsync(StatusCode.AlreadyExists, registry.RegisterAsync(other, first, stop));
        await ExpectStatusAsync(StatusCode.AlreadyExists, registry.RegisterAsync(host, next, stop));
        await registry.WithdrawAsync(other, removeFirst, stop);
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
        await registry.RegisterAsync(restarted, next, stop);
        await ExpectStatusAsync(StatusCode.Unavailable, registry.RegisterAsync(host, next, stop));
        await ExpectStatusAsync(StatusCode.Unavailable, registry.WithdrawAsync(host, removeNext, stop));
        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), restarted);

        zkNodeCreationIds.Remove(host.Process);
        await ExpectStatusAsync(StatusCode.Unavailable, registry.RegisterAsync(restarted, next, stop));
        await registry.RegisterAsync(other, first, stop);
        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), other);
        zkNodeCreationIds.Remove(other.Process);
        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), null);
        var readsAfterExpiry = reads;
        await ExpectRegisteredHostAsync(FindEntityRegistrationAsync(), null);
        if (reads != readsAfterExpiry)
        {
            throw new Exception("Resolving an expired entry left its registration in the registry.");
        }

        await CheckDelayedReadsAsync(host, restarted, first, stop);
        Console.WriteLine("PASS E04 router ownership registration, withdrawal, expiry, concurrency and cancellation.");
    }

    private static async Task CheckDelayedReadsAsync(PeerIdentity host, PeerIdentity restarted,
        EntityRegistration registration, CancellationToken stop)
    {
        var answer = Task.FromResult<long?>(host.ZkNodeCreationId);
        var registry = new EntityRouterRegistryManager((_, token) => answer.WaitAsync(token));
        await registry.RegisterAsync(host, registration, stop);

        // 新进程登记成功后，才交付旧请求的认证结果和旧归属的失效结果。
        var oldSession = new TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expired = new TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously);
        answer = oldSession.Task;
        var lateRegistration = registry.RegisterAsync(host, registration, stop);
        answer = expired.Task;
        var lateLookup = registry.FindEntityRegistrationAsync(registration.EntityId, stop);
        answer = Task.FromResult<long?>(restarted.ZkNodeCreationId);
        try
        {
            await registry.RegisterAsync(restarted, registration, stop);
        }
        finally
        {
            oldSession.TrySetResult(host.ZkNodeCreationId);
            expired.TrySetResult(null);
        }

        await ExpectStatusAsync(StatusCode.Unavailable, lateRegistration);
        await ExpectRegisteredHostAsync(lateLookup, restarted);
        await ExpectRegisteredHostAsync(registry.FindEntityRegistrationAsync(registration.EntityId, stop), restarted);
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
