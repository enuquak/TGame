using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

internal sealed record EntityRegistrationInfo(PeerIdentity Peer, string RegistrationId);

public sealed class EntityRouterRegistryManager
{
    private readonly Dictionary<string, EntityRegistrationInfo> registrations = new(StringComparer.Ordinal);
    private readonly ZooKeeperProxy.ProcessClaims claims;

    public EntityRouterRegistryManager(ZooKeeperProxy zooKeeper)
    {
        ArgumentNullException.ThrowIfNull(zooKeeper);
        claims = zooKeeper.Claims;
    }

    internal EntityRouterRegistryManager(ZooKeeperProxy.ProcessClaims claims)
    {
        this.claims = claims;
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
            var lastRegistrationInfo = Find(id);
            var previousPeer = lastRegistrationInfo?.Peer;
            var takeover = previousPeer is not null && previousPeer != peer;
            ZooKeeperProxy.ProcessClaim? previousClaim = null;
            if (previousPeer is not null && previousPeer.Process != peer.Process)
            {
                previousClaim = await claims.GetAsync(previousPeer.Process, refresh: true, stop);
            }

            // 发生接管时最后重查请求方。同名进程共用一次读取即可判定新旧身份。
            var claim = await claims.GetAsync(peer.Process, refresh: takeover, stop);
            lock (claims.SyncRoot)
            {
                claims.CheckActive(stop);
                if (claim?.Changed.IsCompleted == true ||
                    previousClaim?.Changed.IsCompleted == true ||
                    !ReferenceEquals(registrations.GetValueOrDefault(id), lastRegistrationInfo))
                {
                    // 等待核验期间，占号或实体登记已变。
                    continue;
                }

                RequireCurrent(peer, claim);
                if (lastRegistrationInfo?.Peer == peer && lastRegistrationInfo.RegistrationId == registrationId)
                {
                    return new Empty();
                }

                if (previousPeer?.Process == peer.Process)
                {
                    previousClaim = claim;
                }

                if (previousPeer is not null && IsCurrent(previousPeer, previousClaim))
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

        while (true)
        {
            var claim = await claims.GetAsync(peer.Process, refresh: false, stop);
            lock (claims.SyncRoot)
            {
                claims.CheckActive(stop);
                if (claim?.Changed.IsCompleted == true)
                {
                    continue;
                }

                RequireCurrent(peer, claim);
                var current = registrations.GetValueOrDefault(id);
                if (current?.Peer == peer && current.RegistrationId == registrationId)
                {
                    registrations.Remove(id);
                }

                return new Empty();
            }
        }
    }

    internal async Task<EntityRegistrationInfo?> FindEntityRegistrationAsync(string id, CancellationToken stop)
    {
        ValidateId(id, nameof(id));
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var lastRegistrationInfo = Find(id);
            if (lastRegistrationInfo is null)
            {
                return null;
            }

            var claim = await claims.GetAsync(lastRegistrationInfo.Peer.Process, refresh: false, stop);
            lock (claims.SyncRoot)
            {
                claims.CheckActive(stop);
                if (claim?.Changed.IsCompleted == true ||
                    !ReferenceEquals(registrations.GetValueOrDefault(id), lastRegistrationInfo))
                {
                    continue;
                }

                if (IsCurrent(lastRegistrationInfo.Peer, claim))
                {
                    return lastRegistrationInfo;
                }

                registrations.Remove(id);
                return null;
            }
        }
    }

    private EntityRegistrationInfo? Find(string id)
    {
        lock (claims.SyncRoot)
        {
            return registrations.GetValueOrDefault(id);
        }
    }

    private static void RequireCurrent(PeerIdentity peer, ZooKeeperProxy.ProcessClaim? claim)
    {
        if (!IsCurrent(peer, claim))
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"Process {peer.Name} no longer holds its claim."));
        }
    }

    private static bool IsCurrent(PeerIdentity peer, ZooKeeperProxy.ProcessClaim? claim)
    {
        if (claim?.ZkNodeCreationId < peer.ZkNodeCreationId)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"Cannot confirm the claim for {peer.Name}."));
        }

        return claim?.ZkNodeCreationId == peer.ZkNodeCreationId;
    }

    private static void ValidateId(string value, string field)
    {
        if (!IdText.IsValid(value))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Invalid {field}."));
        }
    }
}
