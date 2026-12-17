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
    internal RouterEntityRegistration? Find(string entityId) => registrationsByEntityId.GetValueOrDefault(entityId);

    // 整批核对完毕才能写 WAL。相同登记的重试和不匹配的撤销都无需再写。
    internal ReqBatchChangeRouterEntities SelectEffectiveChanges(
        PeerIdentity host,
        ReqBatchChangeRouterEntities request,
        IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        var effectiveChanges = new ReqBatchChangeRouterEntities();
        if (request.ClearHostRegistrations)
        {
            effectiveChanges.ClearHostRegistrations = entityIdsByHost.ContainsKey(host);
            return effectiveChanges;
        }

        foreach (var change in request.Changes)
        {
            if (!ShouldApplyChange(host, change, processes))
            {
                continue;
            }

            // 不把来自网络的未知 protobuf 字段带入本地文件。
            effectiveChanges.Changes.Add(new RouterEntityChange
            {
                EntityId = change.EntityId,
                RegistrationId = change.RegistrationId,
                ChangeType = change.ChangeType
            });
        }

        return effectiveChanges;
    }

    private bool ShouldApplyChange(
        PeerIdentity host,
        RouterEntityChange change,
        IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        var current = Find(change.EntityId);
        if (current is null)
        {
            return change.ChangeType == RouterEntityChangeType.Register;
        }

        var sameRegistration = current.Peer == host && current.RegistrationId == change.RegistrationId;
        if (change.ChangeType == RouterEntityChangeType.CancelRegister)
        {
            return sameRegistration;
        }

        if (sameRegistration)
        {
            return false;
        }

        if (HasCurrentClaim(current.Peer, processes))
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists,
                $"Entity {change.EntityId} already has a live registration."));
        }

        return true;
    }

    internal void ReplayEntry(PeerIdentity host, ReqBatchChangeRouterEntities batch, bool isSnapshotEntry)
    {
        ValidateBatch(batch, RouterOptions.MaximumBatchSize);
        if (isSnapshotEntry)
        {
            ValidateSnapshotEntries(batch);
        }

        ApplyChanges(host, batch);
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

    internal void ApplyChanges(PeerIdentity host, ReqBatchChangeRouterEntities batch)
    {
        if (batch.ClearHostRegistrations)
        {
            ClearHostRegistrations(host);
            return;
        }

        foreach (var change in batch.Changes)
        {
            var entityId = change.EntityId;
            RemoveRegistration(entityId);
            if (change.ChangeType == RouterEntityChangeType.CancelRegister)
            {
                continue;
            }

            registrationsByEntityId.Add(entityId, new RouterEntityRegistration(host, change.RegistrationId));
            if (!entityIdsByHost.TryGetValue(host, out var hostEntityIds))
            {
                hostEntityIds = new HashSet<string>(StringComparer.Ordinal);
                entityIdsByHost.Add(host, hostEntityIds);
            }

            hostEntityIds.Add(entityId);
        }
    }

    private void ClearHostRegistrations(PeerIdentity host)
    {
        if (!entityIdsByHost.Remove(host, out var entityIds))
        {
            return;
        }

        foreach (var entityId in entityIds)
        {
            registrationsByEntityId.Remove(entityId);
        }
    }

    private void RemoveRegistration(string entityId)
    {
        if (!registrationsByEntityId.Remove(entityId, out var previousRegistration))
        {
            return;
        }

        var entityIds = entityIdsByHost[previousRegistration.Peer];
        entityIds.Remove(entityId);
        if (entityIds.Count == 0)
        {
            entityIdsByHost.Remove(previousRegistration.Peer);
        }
    }

    // 只扫描回放得到的副本，保留失效登记的完整身份，供快照发布后清理在线缓存。
    internal List<KeyValuePair<string, RouterEntityRegistration>> ExcludeExpiredOwners(
        IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        var expired = new List<KeyValuePair<string, RouterEntityRegistration>>();
        foreach (var (host, entityIds) in entityIdsByHost)
        {
            if (HasCurrentClaim(host, processes))
            {
                continue;
            }

            foreach (var entityId in entityIds)
            {
                expired.Add(new(entityId, registrationsByEntityId[entityId]));
                registrationsByEntityId.Remove(entityId);
            }

            entityIdsByHost.Remove(host);
        }

        return expired;
    }

    internal void RemoveExpiredRegistrationIfUnchanged(string entityId, RouterEntityRegistration previousRegistration)
    {
        if (Find(entityId) == previousRegistration)
        {
            RemoveRegistration(entityId);
        }
    }

    internal IEnumerable<RouterJournalEntry> CreateSnapshotEntries(long operationId)
    {
        foreach (var (host, entityIds) in entityIdsByHost)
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
                    yield return CreateJournalEntry(host, batch, operationId);
                    batch = new ReqBatchChangeRouterEntities();
                }
            }

            if (batch.Changes.Count != 0)
            {
                yield return CreateJournalEntry(host, batch, operationId);
            }
        }
    }

    internal static RouterJournalEntry CreateJournalEntry(PeerIdentity host, ReqBatchChangeRouterEntities batch, long operationId) => new()
    {
        Process = host.Name,
        ZkNodeCreationId = host.ZkNodeCreationId,
        OperationId = operationId,
        Batch = batch
    };

    internal static void ValidateBatch(ReqBatchChangeRouterEntities batch, int batchSizeLimit)
    {
        if (batch.ClearHostRegistrations)
        {
            if (batch.Changes.Count != 0)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Owner reset must be a separate request."));
            }

            return;
        }

        if (batch.Changes.Count == 0 || batch.Changes.Count > batchSizeLimit)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid Router batch size."));
        }

        var entityIdsInBatch = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in batch.Changes)
        {
            if (change.ChangeType is not (RouterEntityChangeType.Register or RouterEntityChangeType.CancelRegister))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Unknown Router entity change type."));
            }

            ValidateId(change.EntityId, nameof(change.EntityId));
            ValidateId(change.RegistrationId, nameof(change.RegistrationId));
            if (!entityIdsInBatch.Add(change.EntityId))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Duplicate entity in Router batch."));
            }
        }
    }

    internal static bool HasCurrentClaim(PeerIdentity host, IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        return processes.GetValueOrDefault(host.Process)?.ZkNodeCreationId == host.ZkNodeCreationId;
    }

    internal static void ValidateId(string value, string field)
    {
        if (!IdText.IsValid(value))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Invalid {field}."));
        }
    }
}
