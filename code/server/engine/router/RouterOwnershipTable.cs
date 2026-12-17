using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

internal sealed record EntityRegistrationInfo(PeerIdentity Peer, string RegistrationId);

// 在线服务和后台回放使用相同的归属规则，各自持有独立的表。
internal sealed class RouterOwnershipTable
{
    private readonly Dictionary<string, EntityRegistrationInfo> registrations = new(StringComparer.Ordinal);
    // 宿主历史不足时只重建这次占号的归属，避免对每个恢复请求扫描全服实体。
    private readonly Dictionary<PeerIdentity, HashSet<string>> owned = [];

    internal int Count => registrations.Count;
    internal bool HasOwner(PeerIdentity peer) => owned.ContainsKey(peer);
    internal EntityRegistrationInfo? Find(string id) => registrations.GetValueOrDefault(id);

    internal void Replay(PeerIdentity peer, EntityBatch batch, bool snapshot)
    {
        ValidateBatch(batch, RouterOptions.MaximumBatchSize);
        if (snapshot && (batch.ResetOwner || batch.Changes.Any(c => c.Withdraw || registrations.ContainsKey(c.EntityId))))
        {
            throw new InvalidDataException("Invalid Router snapshot entry.");
        }

        Apply(peer, batch);
    }

    internal void Apply(PeerIdentity peer, EntityBatch batch)
    {
        if (batch.ResetOwner)
        {
            if (owned.Remove(peer, out var previous))
            {
                foreach (var id in previous)
                {
                    registrations.Remove(id);
                }
            }

            return;
        }

        foreach (var change in batch.Changes)
        {
            var id = change.EntityId;
            Remove(id);
            if (change.Withdraw)
            {
                continue;
            }

            registrations.Add(id, new EntityRegistrationInfo(peer, change.RegistrationId));
            if (!owned.TryGetValue(peer, out var entries))
            {
                entries = new HashSet<string>(StringComparer.Ordinal);
                owned.Add(peer, entries);
            }

            entries.Add(id);
        }
    }

    private void Remove(string id)
    {
        if (!registrations.Remove(id, out var old))
        {
            return;
        }

        var ids = owned[old.Peer];
        ids.Remove(id);
        if (ids.Count == 0)
        {
            owned.Remove(old.Peer);
        }
    }

    // 只扫描回放得到的副本，保留失效登记的完整身份，供快照发布后清理在线缓存。
    internal List<KeyValuePair<string, EntityRegistrationInfo>> ExcludeExpiredOwners(
        IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        var expired = new List<KeyValuePair<string, EntityRegistrationInfo>>();
        foreach (var (peer, ids) in owned)
        {
            if (IsCurrent(peer, processes))
            {
                continue;
            }

            foreach (var id in ids)
            {
                expired.Add(new(id, registrations[id]));
                registrations.Remove(id);
            }

            owned.Remove(peer);
        }

        return expired;
    }

    internal void RemoveIfUnchanged(string id, EntityRegistrationInfo old)
    {
        if (Find(id) == old)
        {
            Remove(id);
        }
    }

    internal IEnumerable<RouterCommit> Snapshot(long operationId)
    {
        foreach (var (peer, ids) in owned)
        {
            var batch = new EntityBatch();
            foreach (var id in ids)
            {
                batch.Changes.Add(new EntityChange { EntityId = id, RegistrationId = registrations[id].RegistrationId });
                if (batch.Changes.Count == RouterOptions.MaximumBatchSize)
                {
                    yield return MakeCommit(peer, batch, operationId);
                    batch = new EntityBatch();
                }
            }

            if (batch.Changes.Count != 0)
            {
                yield return MakeCommit(peer, batch, operationId);
            }
        }
    }

    internal static RouterCommit MakeCommit(PeerIdentity peer, EntityBatch batch, long id) => new()
    {
        Process = peer.Name,
        ZkNodeCreationId = peer.ZkNodeCreationId,
        OperationId = id,
        Batch = batch
    };

    internal static void ValidateBatch(EntityBatch batch, int limit)
    {
        if (batch.ResetOwner)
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
