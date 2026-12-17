using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

internal sealed record RouterEntityRegistration(PeerIdentity Peer, string RegistrationId);

// 在线服务和后台回放使用相同的归属规则，各自持有独立的表。
internal sealed class RouterOwnershipTable
{
    private readonly Dictionary<string, RouterEntityRegistration> registrationsByEntityId = new(StringComparer.Ordinal);
    // 宿主历史不足时只重建这次占号的归属，避免对每个恢复请求扫描全服实体。
    private readonly Dictionary<PeerIdentity, HashSet<string>> entityIdsByHost = [];

    internal int Count => registrationsByEntityId.Count;
    internal bool HasRegistrations(PeerIdentity peer) => entityIdsByHost.ContainsKey(peer);
    internal RouterEntityRegistration? Find(string entityId) => registrationsByEntityId.GetValueOrDefault(entityId);

    internal void Replay(PeerIdentity peer, ReqBatchChangeRouterEntities batch, bool snapshot)
    {
        ValidateBatch(batch, RouterOptions.MaximumBatchSize);
        if (snapshot)
        {
            ValidateSnapshotEntries(batch);
        }

        Apply(peer, batch);
    }

    private void ValidateSnapshotEntries(ReqBatchChangeRouterEntities batch)
    {
        if (batch.ClearHostRegistrations)
        {
            throw new InvalidDataException("Router snapshot cannot clear host registrations.");
        }

        foreach (var change in batch.Changes)
        {
            if (change.ChangeType != RouterEntityChangeType.Register)
            {
                throw new InvalidDataException("Router snapshot cannot cancel a registration.");
            }

            if (registrationsByEntityId.ContainsKey(change.EntityId))
            {
                throw new InvalidDataException($"Duplicate Router snapshot entity {change.EntityId}.");
            }
        }
    }

    internal void Apply(PeerIdentity peer, ReqBatchChangeRouterEntities batch)
    {
        if (batch.ClearHostRegistrations)
        {
            if (entityIdsByHost.Remove(peer, out var previousEntityIds))
            {
                foreach (var entityId in previousEntityIds)
                {
                    registrationsByEntityId.Remove(entityId);
                }
            }

            return;
        }

        foreach (var change in batch.Changes)
        {
            var entityId = change.EntityId;
            Remove(entityId);
            if (change.ChangeType == RouterEntityChangeType.CancelRegister)
            {
                continue;
            }

            registrationsByEntityId.Add(entityId, new RouterEntityRegistration(peer, change.RegistrationId));
            if (!entityIdsByHost.TryGetValue(peer, out var hostEntityIds))
            {
                hostEntityIds = new HashSet<string>(StringComparer.Ordinal);
                entityIdsByHost.Add(peer, hostEntityIds);
            }

            hostEntityIds.Add(entityId);
        }
    }

    private void Remove(string entityId)
    {
        if (!registrationsByEntityId.Remove(entityId, out var old))
        {
            return;
        }

        var entityIds = entityIdsByHost[old.Peer];
        entityIds.Remove(entityId);
        if (entityIds.Count == 0)
        {
            entityIdsByHost.Remove(old.Peer);
        }
    }

    // 只扫描回放得到的副本，保留失效登记的完整身份，供快照发布后清理在线缓存。
    internal List<KeyValuePair<string, RouterEntityRegistration>> ExcludeExpiredOwners(
        IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        var expired = new List<KeyValuePair<string, RouterEntityRegistration>>();
        foreach (var (peer, entityIds) in entityIdsByHost)
        {
            if (IsCurrent(peer, processes))
            {
                continue;
            }

            foreach (var entityId in entityIds)
            {
                expired.Add(new(entityId, registrationsByEntityId[entityId]));
                registrationsByEntityId.Remove(entityId);
            }

            entityIdsByHost.Remove(peer);
        }

        return expired;
    }

    internal void RemoveIfUnchanged(string entityId, RouterEntityRegistration old)
    {
        if (Find(entityId) == old)
        {
            Remove(entityId);
        }
    }

    internal IEnumerable<RouterJournalEntry> Snapshot(long operationId)
    {
        foreach (var (peer, entityIds) in entityIdsByHost)
        {
            var batch = new ReqBatchChangeRouterEntities();
            foreach (var entityId in entityIds)
            {
                batch.Changes.Add(new RouterEntityChange
                {
                    EntityId = entityId,
                    RegistrationId = registrationsByEntityId[entityId].RegistrationId,
                    ChangeType = RouterEntityChangeType.Register
                });
                if (batch.Changes.Count == RouterOptions.MaximumBatchSize)
                {
                    yield return CreateJournalEntry(peer, batch, operationId);
                    batch = new ReqBatchChangeRouterEntities();
                }
            }

            if (batch.Changes.Count != 0)
            {
                yield return CreateJournalEntry(peer, batch, operationId);
            }
        }
    }

    internal static RouterJournalEntry CreateJournalEntry(PeerIdentity peer, ReqBatchChangeRouterEntities batch, long operationId) => new()
    {
        Process = peer.Name,
        ZkNodeCreationId = peer.ZkNodeCreationId,
        OperationId = operationId,
        Batch = batch
    };

    internal static void ValidateBatch(ReqBatchChangeRouterEntities batch, int limit)
    {
        if (batch.ClearHostRegistrations)
        {
            if (batch.Changes.Count != 0)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Owner reset must be a separate request."));
            }

            return;
        }

        if (batch.Changes.Count == 0 || batch.Changes.Count > limit)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid Router batch size."));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in batch.Changes)
        {
            if (change.ChangeType is not (RouterEntityChangeType.Register or RouterEntityChangeType.CancelRegister))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Unknown Router entity change type."));
            }

            ValidateId(change.EntityId, nameof(change.EntityId));
            ValidateId(change.RegistrationId, nameof(change.RegistrationId));
            if (!seen.Add(change.EntityId))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Duplicate entity in Router batch."));
            }
        }
    }

    internal static bool IsCurrent(PeerIdentity peer, IReadOnlyDictionary<ServerProcess, DiscoveredProcess> snapshot)
    {
        return snapshot.GetValueOrDefault(peer.Process)?.ZkNodeCreationId == peer.ZkNodeCreationId;
    }

    internal static void ValidateId(string value, string field)
    {
        if (!IdText.IsValid(value))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Invalid {field}."));
        }
    }
}
