using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public sealed class RouterOwnership
{
    private sealed record Registration(PeerIdentity Peer, string RegistrationId);

    private readonly Dictionary<string, Registration> owners = new(StringComparer.Ordinal);
    private readonly Func<ServerProcess, CancellationToken, Task<long?>> getGeneration;

    public RouterOwnership(ZooKeeperProxy zooKeeper)
    {
        ArgumentNullException.ThrowIfNull(zooKeeper);
        getGeneration = zooKeeper.GetProcessGenerationAsync;
    }

    internal RouterOwnership(Func<ServerProcess, CancellationToken, Task<long?>> getGeneration)
    {
        ArgumentNullException.ThrowIfNull(getGeneration);
        this.getGeneration = getGeneration;
    }

    public void Bind(PeerRpcMethods methods)
    {
        methods.Bind<EntityRegistration, Empty>(RegisterAsync);
        methods.Bind<EntityWithdrawal, Empty>(WithdrawAsync);
    }

    internal async Task<Empty> RegisterAsync(PeerIdentity peer, EntityRegistration request, CancellationToken stop)
    {
        var id = request.EntityId;
        var registrationId = request.RegistrationId;
        ValidateId(id, nameof(request.EntityId));
        ValidateId(registrationId, nameof(request.RegistrationId));

        while (true)
        {
            var observed = Find(id);
            var otherOwnerIsCurrent = false;
            if (observed is not null && observed.Peer.Process != peer.Process)
            {
                otherOwnerIsCurrent = await IsCurrentAsync(observed.Peer, stop).ConfigureAwait(false);
            }

            // 最后核验请求方。同名进程只有一个当前代际，这次读取也判定了同名旧归属是否失效。
            await RequireCurrentAsync(peer, stop).ConfigureAwait(false);
            lock (owners)
            {
                stop.ThrowIfCancellationRequested();
                if (!ReferenceEquals(owners.GetValueOrDefault(id), observed))
                {
                    // 等待 ZooKeeper 期间登记已变，旧的代际结果不能用于新记录。
                    continue;
                }

                if (observed?.Peer == peer && observed.RegistrationId == registrationId)
                {
                    return new Empty();
                }

                if (observed?.Peer == peer || otherOwnerIsCurrent)
                {
                    throw new RpcException(new Status(StatusCode.AlreadyExists, $"Entity {id} already has a live registration."));
                }

                owners[id] = new Registration(peer, registrationId);
                return new Empty();
            }
        }
    }

    internal async Task<Empty> WithdrawAsync(PeerIdentity peer, EntityWithdrawal request, CancellationToken stop)
    {
        var id = request.EntityId;
        var registrationId = request.RegistrationId;
        ValidateId(id, nameof(request.EntityId));
        ValidateId(registrationId, nameof(request.RegistrationId));

        await RequireCurrentAsync(peer, stop).ConfigureAwait(false);
        lock (owners)
        {
            stop.ThrowIfCancellationRequested();
            var current = owners.GetValueOrDefault(id);
            if (current?.Peer == peer && current.RegistrationId == registrationId)
            {
                owners.Remove(id);
            }
        }

        return new Empty();
    }

    internal async Task<PeerIdentity?> FindEntityOwnerAsync(string id, CancellationToken stop)
    {
        ValidateId(id, nameof(id));
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var observed = Find(id);
            if (observed is null)
            {
                return null;
            }

            var isCurrent = await IsCurrentAsync(observed.Peer, stop).ConfigureAwait(false);
            lock (owners)
            {
                stop.ThrowIfCancellationRequested();
                if (!ReferenceEquals(owners.GetValueOrDefault(id), observed))
                {
                    continue;
                }

                if (isCurrent)
                {
                    return observed.Peer;
                }

                owners.Remove(id);
                return null;
            }
        }
    }

    private Registration? Find(string id)
    {
        lock (owners)
        {
            return owners.GetValueOrDefault(id);
        }
    }

    private async Task RequireCurrentAsync(PeerIdentity peer, CancellationToken stop)
    {
        if (!await IsCurrentAsync(peer, stop).ConfigureAwait(false))
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"Process {peer.Name} no longer holds its claim."));
        }
    }

    private async Task<bool> IsCurrentAsync(PeerIdentity peer, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var generation = await getGeneration(peer.Process, stop).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        return generation == peer.Generation;
    }

    private static void ValidateId(string value, string field)
    {
        if (!IdText.IsValid(value))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Invalid {field}."));
        }
    }
}
