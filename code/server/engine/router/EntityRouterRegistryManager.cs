using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public sealed class EntityRouterRegistryManager : IDisposable
{
    private readonly RouterOwnershipTable table = new();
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

    internal Task Checkpoint { get; private set; } = Task.CompletedTask;
    public Task StorageFailure => storageFailure.Task;

    public long RestoreAndBind(PeerRpcMethods methods)
    {
        var recovered = Restore();
        Bind(methods);
        return recovered;
    }

    internal long Restore()
    {
        lock (table)
        {
            if (journal is not null || operationId != 0)
            {
                throw new InvalidOperationException("Router recovery must run once, before binding.");
            }

            journal = new RouterJournal(options.DataDirectory);
            operationId = journal.Restore(table.Replay);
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
        RouterOwnershipTable.ValidateBatch(request, options.BatchSize);
        lock (table)
        {
            // 整批使用同一份进程快照。先排除冲突，避免失败的请求只生效一半。
            var snapshot = RequireCurrent(peer, stop);
            var batch = new EntityBatch { ResetOwner = request.ResetOwner && table.HasOwner(peer) };
            foreach (var change in request.Changes)
            {
                var current = table.Find(change.EntityId);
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
                else if (current is not null && RouterOwnershipTable.IsCurrent(current.Peer, snapshot))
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
        RouterOwnershipTable.ValidateId(id, nameof(id));
        lock (table)
        {
            stop.ThrowIfCancellationRequested();
            EnsureAvailable();
            var registration = table.Find(id);
            if (registration is null)
            {
                return null;
            }

            var snapshot = ReadProcessSnapshot(stop);
            if (RouterOwnershipTable.IsCurrent(registration.Peer, snapshot))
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
            journal?.Append(RouterOwnershipTable.MakeCommit(peer, batch, next));
            table.Apply(peer, batch);
            operationId = next;

            // 上一次合并期间的变更继续写入当前日志。完成后若达到阈值，下一次提交就切段。
            if (journal is { } storage && Checkpoint.IsCompleted && next - storage.LastCut >= options.SnapshotInterval)
            {
                storage.Rotate(next);
                Checkpoint = Task.Run(() => Compact(storage, next, snapshot));
            }
        }
        catch (Exception error)
        {
            // 写入结果不确定时禁止再次写入或应答，由宿主停服后重新读盘。
            storageFailure.TrySetException(error);
            throw;
        }
    }

    private void Compact(RouterJournal storage, long through, IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        try
        {
            var expired = storage.Compact(through, processes);
            // 新快照已经发布。分批清理失效的在线记录，不能误删切段后接管的新宿主。
            foreach (var batch in expired.Chunk(options.BatchSize))
            {
                lock (table)
                {
                    foreach (var (id, old) in batch)
                    {
                        table.RemoveIfUnchanged(id, old);
                    }
                }
            }
        }
        catch (Exception error)
        {
            storageFailure.TrySetException(error);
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
        if (peer.ZkNodeCreationId <= 0 || !RouterOwnershipTable.IsCurrent(peer, snapshot))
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

    public void Dispose()
    {
        // 目录锁必须覆盖后台替换快照和清理旧日志的整个过程。
        Checkpoint.GetAwaiter().GetResult();
        writer.Dispose();
        journal?.Dispose();
    }
}
