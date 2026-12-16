using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

internal sealed record EntityRegistrationInfo(PeerIdentity Peer, string RegistrationId);

public sealed class EntityRouterRegistryManager
{
    private readonly Dictionary<string, EntityRegistrationInfo> registrations = new(StringComparer.Ordinal);
    private readonly Func<IReadOnlyDictionary<ServerProcess, DiscoveredProcess>> getProcessSnapshot;

    public EntityRouterRegistryManager(ZooKeeperProxy zooKeeper)
    {
        ArgumentNullException.ThrowIfNull(zooKeeper);
        getProcessSnapshot = zooKeeper.GetProcessSnapshot;
    }

    internal EntityRouterRegistryManager(Func<IReadOnlyDictionary<ServerProcess, DiscoveredProcess>> getProcessSnapshot)
    {
        ArgumentNullException.ThrowIfNull(getProcessSnapshot);
        this.getProcessSnapshot = getProcessSnapshot;
    }

    public void Bind(PeerRpcMethods methods)
    {
        methods.Bind<EntityRegistration, Empty>((peer, request, stop) =>
            Task.FromResult(Register(peer, request, stop)));
        methods.Bind<EntityWithdrawal, Empty>((peer, request, stop) =>
            Task.FromResult(Withdraw(peer, request, stop)));
    }

    internal Empty Register(PeerIdentity peer, EntityRegistration request, CancellationToken stop)
    {
        var id = request.EntityId;
        var registrationId = request.RegistrationId;
        ValidateId(id, nameof(request.EntityId));
        ValidateId(registrationId, nameof(request.RegistrationId));

        lock (registrations)
        {
            // 请求方和原宿主必须按同一份进程快照判断，避免两次校验之间发生刷新。
            var snapshot = RequireCurrent(peer, stop);
            var lastRegistrationInfo = registrations.GetValueOrDefault(id);
            if (lastRegistrationInfo?.Peer == peer && lastRegistrationInfo.RegistrationId == registrationId)
            {
                return new Empty();
            }

            if (lastRegistrationInfo is not null && IsCurrent(lastRegistrationInfo.Peer, snapshot))
            {
                throw new RpcException(new Status(StatusCode.AlreadyExists, $"Entity {id} already has a live registration."));
            }

            registrations[id] = new EntityRegistrationInfo(peer, registrationId);
            return new Empty();
        }
    }

    internal Empty Withdraw(PeerIdentity peer, EntityWithdrawal request, CancellationToken stop)
    {
        var id = request.EntityId;
        var registrationId = request.RegistrationId;
        ValidateId(id, nameof(request.EntityId));
        ValidateId(registrationId, nameof(request.RegistrationId));

        lock (registrations)
        {
            RequireCurrent(peer, stop);
            var current = registrations.GetValueOrDefault(id);
            if (current?.Peer == peer && current.RegistrationId == registrationId)
            {
                registrations.Remove(id);
            }
        }

        return new Empty();
    }

    internal EntityRegistrationInfo? FindEntityRegistration(string id, CancellationToken stop)
    {
        ValidateId(id, nameof(id));
        lock (registrations)
        {
            stop.ThrowIfCancellationRequested();
            if (!registrations.TryGetValue(id, out var registration))
            {
                return null;
            }

            var snapshot = ReadProcessSnapshot(stop);
            if (IsCurrent(registration.Peer, snapshot))
            {
                return registration;
            }

            registrations.Remove(id);
            return null;
        }
    }

    private IReadOnlyDictionary<ServerProcess, DiscoveredProcess> RequireCurrent(PeerIdentity peer, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var snapshot = ReadProcessSnapshot(stop);
        if (!IsCurrent(peer, snapshot))
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"Process {peer.Name} no longer holds its claim."));
        }

        return snapshot;
    }

    private IReadOnlyDictionary<ServerProcess, DiscoveredProcess> ReadProcessSnapshot(CancellationToken stop)
    {
        try
        {
            var snapshot = getProcessSnapshot();
            stop.ThrowIfCancellationRequested();
            return snapshot;
        }
        catch (InvalidOperationException error)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Process discovery is unavailable.", error));
        }
    }

    private static bool IsCurrent(PeerIdentity peer, IReadOnlyDictionary<ServerProcess, DiscoveredProcess> snapshot)
    {
        return snapshot.GetValueOrDefault(peer.Process)?.ZkNodeCreationId == peer.ZkNodeCreationId;
    }

    private static void ValidateId(string value, string field)
    {
        if (!IdText.IsValid(value))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Invalid {field}."));
        }
    }
}
