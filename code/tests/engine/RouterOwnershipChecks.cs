using Grpc.Core;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal static class RouterOwnershipChecks
{
    internal static async Task RunAsync(CancellationToken stop)
    {
        var owner = new PeerIdentity(new ServerProcess(ProcessType.BaseSvr, 1), 11);
        var other = new PeerIdentity(new ServerProcess(ProcessType.BaseSvr, 2), 22);
        var restarted = owner with { Generation = owner.Generation + 1 };
        var generations = new Dictionary<ServerProcess, long?>
        {
            [owner.Process] = owner.Generation,
            [other.Process] = other.Generation
        };
        var reads = 0;
        using var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var router = new RouterOwnership((process, token) =>
        {
            if (token == cancelRead.Token)
            {
                cancelRead.Cancel();
            }

            reads++;
            return Task.FromResult(generations.GetValueOrDefault(process));
        });

        var first = new EntityRegistration { EntityId = "101", RegistrationId = "201" };
        var next = new EntityRegistration { EntityId = first.EntityId, RegistrationId = "202" };
        var removeFirst = new EntityWithdrawal { EntityId = first.EntityId, RegistrationId = first.RegistrationId };
        var removeNext = new EntityWithdrawal { EntityId = next.EntityId, RegistrationId = next.RegistrationId };
        Task<PeerIdentity?> FindEntityOwnerAsync() => router.FindEntityOwnerAsync(first.EntityId, stop);

        await ExpectStatusAsync(StatusCode.InvalidArgument, router.RegisterAsync(owner, new EntityRegistration(), stop));
        await router.RegisterAsync(owner, first, stop);
        await router.RegisterAsync(owner with { }, first.Clone(), stop);
        await ExpectStatusAsync(StatusCode.AlreadyExists, router.RegisterAsync(other, first, stop));
        await ExpectStatusAsync(StatusCode.AlreadyExists, router.RegisterAsync(owner, next, stop));
        await router.WithdrawAsync(other, removeFirst, stop);
        try
        {
            await router.WithdrawAsync(owner, removeFirst, cancelRead.Token);
            throw new Exception("Withdrawal succeeded after its generation read was cancelled.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancelRead.Token)
        {
        }

        await ExpectOwnerAsync(FindEntityOwnerAsync(), owner);
        await router.WithdrawAsync(owner, removeFirst, stop);
        await router.WithdrawAsync(owner, removeFirst, stop);
        await ExpectOwnerAsync(FindEntityOwnerAsync(), null);
        await router.RegisterAsync(owner, next, stop);
        await router.WithdrawAsync(owner, removeFirst, stop);
        await ExpectOwnerAsync(FindEntityOwnerAsync(), owner);

        generations[owner.Process] = restarted.Generation;
        await router.RegisterAsync(restarted, next, stop);
        await ExpectStatusAsync(StatusCode.Unavailable, router.RegisterAsync(owner, next, stop));
        await ExpectStatusAsync(StatusCode.Unavailable, router.WithdrawAsync(owner, removeNext, stop));
        await ExpectOwnerAsync(FindEntityOwnerAsync(), restarted);

        generations.Remove(owner.Process);
        await ExpectStatusAsync(StatusCode.Unavailable, router.RegisterAsync(restarted, next, stop));
        await router.RegisterAsync(other, first, stop);
        await ExpectOwnerAsync(FindEntityOwnerAsync(), other);
        generations.Remove(other.Process);
        await ExpectOwnerAsync(FindEntityOwnerAsync(), null);
        var readsAfterExpiry = reads;
        await ExpectOwnerAsync(FindEntityOwnerAsync(), null);
        if (reads != readsAfterExpiry)
        {
            throw new Exception("Resolving an expired entry left its registration in the router.");
        }

        await CheckDelayedReadsAsync(owner, restarted, first, stop);
        Console.WriteLine("PASS E04 router ownership registration, withdrawal, expiry, concurrency and cancellation.");
    }

    private static async Task CheckDelayedReadsAsync(PeerIdentity owner, PeerIdentity restarted,
        EntityRegistration registration, CancellationToken stop)
    {
        var answer = Task.FromResult<long?>(owner.Generation);
        var router = new RouterOwnership((_, token) => answer.WaitAsync(token));
        await router.RegisterAsync(owner, registration, stop);

        // 新进程登记成功后，才交付旧请求的认证结果和旧归属的失效结果。
        var oldSession = new TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expired = new TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously);
        answer = oldSession.Task;
        var lateRegistration = router.RegisterAsync(owner, registration, stop);
        answer = expired.Task;
        var lateLookup = router.FindEntityOwnerAsync(registration.EntityId, stop);
        answer = Task.FromResult<long?>(restarted.Generation);
        try
        {
            await router.RegisterAsync(restarted, registration, stop);
        }
        finally
        {
            oldSession.TrySetResult(owner.Generation);
            expired.TrySetResult(null);
        }

        await ExpectStatusAsync(StatusCode.Unavailable, lateRegistration);
        await ExpectOwnerAsync(lateLookup, restarted);
        await ExpectOwnerAsync(router.FindEntityOwnerAsync(registration.EntityId, stop), restarted);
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

    private static async Task ExpectOwnerAsync(Task<PeerIdentity?> lookup, PeerIdentity? expected)
    {
        var actual = await lookup;
        if (actual != expected)
        {
            throw new Exception($"Expected entity owner [{expected}], got [{actual}].");
        }
    }
}
