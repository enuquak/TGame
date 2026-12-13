using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

internal sealed record EntityRegistrationInfo(PeerIdentity Peer, string RegistrationId);

public sealed class EntityRouterRegistryManager
{
    private readonly Dictionary<string, EntityRegistrationInfo> registrations = new(StringComparer.Ordinal);
    private readonly Func<ServerProcess, CancellationToken, Task<long?>> getZkNodeCreationId;

    public EntityRouterRegistryManager(ZooKeeperProxy zooKeeper)
    {
        ArgumentNullException.ThrowIfNull(zooKeeper);
        getZkNodeCreationId = zooKeeper.GetZkNodeCreationIdAsync;
    }

    internal EntityRouterRegistryManager(Func<ServerProcess, CancellationToken, Task<long?>> getZkNodeCreationId)
    {
        ArgumentNullException.ThrowIfNull(getZkNodeCreationId);
        this.getZkNodeCreationId = getZkNodeCreationId;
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
            lock (registrations)
            {
                stop.ThrowIfCancellationRequested();
                if (!ReferenceEquals(registrations.GetValueOrDefault(id), observed))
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

                registrations[id] = new EntityRegistrationInfo(peer, registrationId);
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
        lock (registrations)
        {
            stop.ThrowIfCancellationRequested();
            var current = registrations.GetValueOrDefault(id);
            if (current?.Peer == peer && current.RegistrationId == registrationId)
            {
                registrations.Remove(id);
            }
        }

        return new Empty();
    }

    internal async Task<EntityRegistrationInfo?> FindEntityRegistrationAsync(string id, CancellationToken stop)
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
            lock (registrations)
            {
                stop.ThrowIfCancellationRequested();
                if (!ReferenceEquals(registrations.GetValueOrDefault(id), observed))
                {
                    continue;
                }

                if (isCurrent)
                {
                    return observed;
                }

                registrations.Remove(id);
                return null;
            }
        }
    }

    private EntityRegistrationInfo? Find(string id)
    {
        lock (registrations)
        {
            return registrations.GetValueOrDefault(id);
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
        var zkNodeCreationId = await getZkNodeCreationId(peer.Process, stop).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        return zkNodeCreationId == peer.ZkNodeCreationId;
    }

    private static void ValidateId(string value, string field)
    {
        if (!IdText.IsValid(value))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Invalid {field}."));
        }
    }
}
