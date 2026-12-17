using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

internal sealed record EntityRegistrationInfo(PeerIdentity Peer, string RegistrationId);

public sealed class EntityRouterRegistryManager : IDisposable
{
    private readonly Dictionary<string, EntityRegistrationInfo> registrations = new(StringComparer.Ordinal);
    // 宿主历史不足时只重建这次占号的归属，避免对每个恢复请求扫描全服实体。
    private readonly Dictionary<PeerIdentity, HashSet<string>> owned = [];
    private readonly Func<IReadOnlyDictionary<ServerProcess, DiscoveredProcess>> getProcessSnapshot;
    private readonly RouterOptions options;
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly TaskCompletionSource storageFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RouterJournal? journal;
    private long operationId;
    private int requests;

    public EntityRouterRegistryManager(ZooKeeperProxy zooKeeper, RouterOptions options)
        : this(zooKeeper.GetProcessSnapshot, options)
    {
    }

    internal EntityRouterRegistryManager(Func<IReadOnlyDictionary<ServerProcess, DiscoveredProcess>> getProcessSnapshot,
        RouterOptions? options = null)
    {
        this.getProcessSnapshot = getProcessSnapshot;
        this.options = options ?? new RouterOptions();
    }

    public Task StorageFailure => storageFailure.Task;

    public long RestoreAndBind(PeerRpcMethods methods)
    {
        var recovered = Restore();
        Bind(methods);
        return recovered;
    }

    internal long Restore()
    {
        lock (registrations)
        {
            if (journal is not null || operationId != 0)
            {
                throw new InvalidOperationException("Router recovery must run once, before binding.");
            }

            journal = new RouterJournal(options.DataDirectory);
            operationId = journal.Restore((peer, batch, snapshot) =>
            {
                ValidateBatch(batch, RouterOptions.MaximumBatchSize);
                if (snapshot && (batch.ResetOwner || batch.Changes.Any(c => c.Withdraw || registrations.ContainsKey(c.EntityId))))
                {
                    throw new InvalidDataException("Invalid Router snapshot entry.");
                }

                Apply(peer, batch);
            });
            return operationId;
        }
    }

    internal void Bind(PeerRpcMethods methods)
    {
        methods.Bind<EntityRegistration, EntityReceipt>((peer, request, stop) =>
            SubmitAsync(() => Register(peer, request, stop), stop));
        methods.Bind<EntityWithdrawal, EntityReceipt>((peer, request, stop) =>
            SubmitAsync(() => Withdraw(peer, request, stop), stop));
        methods.Bind<EntityBatch, EntityReceipt>((peer, request, stop) =>
            SubmitAsync(() => Commit(peer, request, stop), stop));
    }

    private async Task<EntityReceipt> SubmitAsync(Func<EntityReceipt> commit, CancellationToken stop)
    {
        var admitted = Interlocked.Increment(ref requests);
        try
        {
            if (admitted > options.MaxConcurrentRequests)
            {
                throw new RpcException(new Status(StatusCode.ResourceExhausted, "Router is busy."));
            }

            // 单写者刷盘。其余连接异步等待，不占用处理网络读写的线程。
            await writer.WaitAsync(stop);
            try
            {
                return commit();
            }
            finally
            {
                writer.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref requests);
        }
    }

    internal EntityReceipt Register(PeerIdentity peer, EntityRegistration request, CancellationToken stop)
    {
        var change = new EntityChange { EntityId = request.EntityId, RegistrationId = request.RegistrationId };
        return Commit(peer, new EntityBatch { Changes = { change } }, stop);
    }

    internal EntityReceipt Withdraw(PeerIdentity peer, EntityWithdrawal request, CancellationToken stop)
    {
        var change = new EntityChange { EntityId = request.EntityId, RegistrationId = request.RegistrationId, Withdraw = true };
        return Commit(peer, new EntityBatch { Changes = { change } }, stop);
    }

    internal EntityReceipt Commit(PeerIdentity peer, EntityBatch request, CancellationToken stop)
    {
        ValidateBatch(request, options.BatchSize);
        lock (registrations)
        {
            // 整批使用同一份进程快照。先排除冲突，避免失败的请求只生效一半。
            var snapshot = RequireCurrent(peer, stop);
            var batch = new EntityBatch { ResetOwner = request.ResetOwner && owned.ContainsKey(peer) };
            foreach (var change in request.Changes)
            {
                var current = registrations.GetValueOrDefault(change.EntityId);
                var matches = current?.Peer == peer && current.RegistrationId == change.RegistrationId;
                if (change.Withdraw)
                {
                    if (!matches)
                    {
                        continue;
                    }
                }
                else if (matches)
                {
                    continue;
                }
                else if (current is not null && IsCurrent(current.Peer, snapshot))
                {
                    throw new RpcException(new Status(StatusCode.AlreadyExists,
                        $"Entity {change.EntityId} already has a live registration."));
                }

                // 日志只写入已校验的字段，避免把请求中未知的 protobuf 字段带入持久化文件。
                batch.Changes.Add(new EntityChange
                {
                    EntityId = change.EntityId,
                    RegistrationId = change.RegistrationId,
                    Withdraw = change.Withdraw
                });
            }

            if (batch.ResetOwner || batch.Changes.Count != 0)
            {
                Persist(peer, batch, snapshot);
            }

            return new EntityReceipt { OperationId = operationId };
        }
    }

    internal EntityRegistrationInfo? FindEntityRegistration(string id, CancellationToken stop)
    {
        ValidateId(id, nameof(id));
        lock (registrations)
        {
            stop.ThrowIfCancellationRequested();
            EnsureAvailable();
            if (!registrations.TryGetValue(id, out var registration))
            {
                return null;
            }

            var snapshot = ReadProcessSnapshot(stop);
            if (IsCurrent(registration.Peer, snapshot))
            {
                return registration;
            }

            var expired = new EntityChange { EntityId = id, RegistrationId = registration.RegistrationId, Withdraw = true };
            Persist(registration.Peer, new EntityBatch { Changes = { expired } }, snapshot);
            return null;
        }
    }

    private void Persist(PeerIdentity peer, EntityBatch batch, IReadOnlyDictionary<ServerProcess, DiscoveredProcess> snapshot)
    {
        try
        {
            var next = checked(operationId + 1);
            journal?.Append(MakeCommit(peer, batch, next));
            Apply(peer, batch);
            operationId = next;
            if (journal is not null && operationId % options.SnapshotInterval == 0)
            {
                // 即使某个旧实体以后再也没有被查询，也不会把失效的占号带入新快照。
                foreach (var owner in owned.Keys.ToArray())
                {
                    if (!IsCurrent(owner, snapshot))
                    {
                        RemoveOwner(owner);
                    }
                }

                journal.Checkpoint(operationId, registrations.Count, Snapshot());
            }
        }
        catch (Exception error)
        {
            // 写入结果不确定时禁止再次写入或应答，由宿主停服后重新读盘。
            storageFailure.TrySetException(error);
            throw;
        }
    }

    private void RemoveOwner(PeerIdentity peer)
    {
        if (owned.Remove(peer, out var previous))
        {
            foreach (var id in previous)
            {
                registrations.Remove(id);
            }
        }
    }

    private void Apply(PeerIdentity peer, EntityBatch batch)
    {
        if (batch.ResetOwner)
        {
            RemoveOwner(peer);
            return;
        }

        foreach (var change in batch.Changes)
        {
            var id = change.EntityId;
            if (registrations.Remove(id, out var old))
            {
                var ids = owned[old.Peer];
                ids.Remove(id);
                if (ids.Count == 0)
                {
                    owned.Remove(old.Peer);
                }
            }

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

    private IEnumerable<RouterCommit> Snapshot()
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

    private static RouterCommit MakeCommit(PeerIdentity peer, EntityBatch batch, long id) => new()
    {
        Process = peer.Name,
        ZkNodeCreationId = peer.ZkNodeCreationId,
        OperationId = id,
        Batch = batch
    };

    private static void ValidateBatch(EntityBatch batch, int limit)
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

    private void EnsureAvailable()
    {
        if (StorageFailure.IsCompleted)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Router storage failed."));
        }
    }

    private IReadOnlyDictionary<ServerProcess, DiscoveredProcess> RequireCurrent(PeerIdentity peer, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        EnsureAvailable();
        var snapshot = ReadProcessSnapshot(stop);
        if (peer.ZkNodeCreationId <= 0 || !IsCurrent(peer, snapshot))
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

    public void Dispose()
    {
        writer.Dispose();
        journal?.Dispose();
    }
}
