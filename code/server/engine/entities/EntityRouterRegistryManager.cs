using System.Collections.Concurrent;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

internal sealed record EntityRegistrationInfo(PeerIdentity Peer, string RegistrationId);

public sealed class EntityRouterRegistryManager : IDisposable
{
    private const string WalWriteFailed = "ROUTER_WAL_WRITE_FAILED";
    private const string SnapshotFailed = "ROUTER_SNAPSHOT_FAILED";

    private readonly GameLog log;
    private readonly RouterOptions options;
    private readonly Func<IReadOnlyDictionary<ServerProcess, DiscoveredProcess>> getProcessSnapshot;
    private readonly Dictionary<string, EntityRegistrationInfo> registrationsByEntityId = new(StringComparer.Ordinal);
    // 进程身份包含本次占号的 czxid，清理范围限定在本次占号。
    private readonly Dictionary<PeerIdentity, HashSet<string>> entityIdsByProcess = [];

    private readonly Lock admission = new();
    private readonly BlockingCollection<Action> pendingRequests = new();
    private Thread? writerThread;
    private int inFlightRequests;
    private bool stopping;

    private RouterJournal? journal;
    private long lastAppliedOperationId;
    private bool walFailureReported;

    public EntityRouterRegistryManager(ZooKeeperProxy zooKeeper, RouterOptions options, GameLog log)
        : this(zooKeeper.GetProcessSnapshot, options, log)
    {
    }

    internal EntityRouterRegistryManager(
        Func<IReadOnlyDictionary<ServerProcess, DiscoveredProcess>> getProcessSnapshot,
        RouterOptions options,
        GameLog log)
    {
        this.log = log;
        this.options = options;
        this.getProcessSnapshot = getProcessSnapshot;
    }

    public long RestoreAndBind(PeerRpcMethods methods)
    {
        if (journal is not null || writerThread is not null)
        {
            throw new InvalidOperationException("Router recovery must run once, before binding.");
        }

        journal = new RouterJournal(options.DataDirectory);
        lastAppliedOperationId = journal.Restore(ReplayJournalEntry);
        Bind(methods);
        return lastAppliedOperationId;
    }

    private void ReplayJournalEntry(PeerIdentity process, ReqBatchChangeRouterEntities batch, bool isSnapshotEntry)
    {
        ValidateBatch(batch, RouterOptions.MaximumBatchSize);
        if (isSnapshotEntry)
        {
            ValidateSnapshotEntries(batch);
        }

        ApplyRegistrationChanges(process, batch);
    }

    private void ValidateSnapshotEntries(ReqBatchChangeRouterEntities batch)
    {
        if (batch.ClearProcessRegistrations)
        {
            throw new InvalidDataException("Router snapshot cannot clear process registrations.");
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

    internal void Bind(PeerRpcMethods methods)
    {
        methods.Bind<ReqRegisterRouterEntity, RspRegisterRouterEntity>(RegisterEntityAsync);
        methods.Bind<ReqCancelRegisterRouterEntity, RspCancelRegisterRouterEntity>(CancelEntityRegistrationAsync);
        methods.Bind<ReqBatchChangeRouterEntities, RspBatchChangeRouterEntities>(BatchChangeRouterEntitiesAsync);
    }

    internal async Task<RspRegisterRouterEntity> RegisterEntityAsync(
        PeerIdentity process,
        ReqRegisterRouterEntity request,
        CancellationToken stop)
    {
        var registration = new RouterEntityChange
        {
            EntityId = request.EntityId,
            RegistrationId = request.RegistrationId,
            ChangeType = RouterEntityChangeType.Register
        };

        var batch = new ReqBatchChangeRouterEntities { Changes = { registration } };
        var operationId = await ApplyRegistrationBatchAsync(process, batch, stop);
        return new RspRegisterRouterEntity { OperationId = operationId };
    }

    internal async Task<RspCancelRegisterRouterEntity> CancelEntityRegistrationAsync(
        PeerIdentity process,
        ReqCancelRegisterRouterEntity request,
        CancellationToken stop)
    {
        var cancellation = new RouterEntityChange
        {
            EntityId = request.EntityId,
            RegistrationId = request.RegistrationId,
            ChangeType = RouterEntityChangeType.CancelRegister
        };

        var batch = new ReqBatchChangeRouterEntities { Changes = { cancellation } };
        var operationId = await ApplyRegistrationBatchAsync(process, batch, stop);
        return new RspCancelRegisterRouterEntity { OperationId = operationId };
    }

    private async Task<RspBatchChangeRouterEntities> BatchChangeRouterEntitiesAsync(
        PeerIdentity process,
        ReqBatchChangeRouterEntities request,
        CancellationToken stop)
    {
        var operationId = await ApplyRegistrationBatchAsync(process, request, stop);
        return new RspBatchChangeRouterEntities { OperationId = operationId };
    }

    private Task<long> ApplyRegistrationBatchAsync(
        PeerIdentity process,
        ReqBatchChangeRouterEntities request,
        CancellationToken stop)
    {
        return EnqueueRequestAsync(() => ApplyRegistrationBatch(process, request, stop), stop);
    }

    private long ApplyRegistrationBatch(
        PeerIdentity process,
        ReqBatchChangeRouterEntities request,
        CancellationToken stop)
    {
        ValidateBatch(request, options.BatchSize);
        var processes = ReadProcessSnapshot(stop);
        if (process.ZkNodeCreationId <= 0 || !HasCurrentClaim(process, processes))
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"Process {process.Name} no longer holds its claim."));
        }

        // 请求方和原归属进程共用一份快照。先检查整批冲突，再一次性写入 WAL。
        var changes = SelectEffectiveChanges(process, request, processes);
        PersistRegistrationChanges(process, changes, processes);
        return lastAppliedOperationId;
    }

    private ReqBatchChangeRouterEntities SelectEffectiveChanges(
        PeerIdentity process,
        ReqBatchChangeRouterEntities request,
        IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        var effectiveBatch = new ReqBatchChangeRouterEntities();
        if (request.ClearProcessRegistrations)
        {
            effectiveBatch.ClearProcessRegistrations = entityIdsByProcess.ContainsKey(process);
            return effectiveBatch;
        }

        foreach (var change in request.Changes)
        {
            if (!ShouldApplyChange(process, change, processes))
            {
                continue;
            }

            // 只保留已校验字段，避免把网络请求中的未知字段写入 WAL。
            effectiveBatch.Changes.Add(new RouterEntityChange
            {
                EntityId = change.EntityId,
                RegistrationId = change.RegistrationId,
                ChangeType = change.ChangeType
            });
        }

        return effectiveBatch;
    }

    private bool ShouldApplyChange(
        PeerIdentity process,
        RouterEntityChange change,
        IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        if (!registrationsByEntityId.TryGetValue(change.EntityId, out var current))
        {
            return change.ChangeType == RouterEntityChangeType.Register;
        }

        var sameRegistration = current.Peer == process && current.RegistrationId == change.RegistrationId;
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

    internal Task<EntityRegistrationInfo?> FindEntityRegistrationAsync(string entityId, CancellationToken stop)
    {
        // 查询发现进程失效时也会写入撤销日志。
        return EnqueueRequestAsync(() => FindCurrentRegistration(entityId, stop), stop);
    }

    private EntityRegistrationInfo? FindCurrentRegistration(string entityId, CancellationToken stop)
    {
        ValidateId(entityId, nameof(entityId));
        if (!registrationsByEntityId.TryGetValue(entityId, out var registration))
        {
            return null;
        }

        var processes = ReadProcessSnapshot(stop);
        if (HasCurrentClaim(registration.Peer, processes))
        {
            return registration;
        }

        var cancellation = new RouterEntityChange
        {
            EntityId = entityId,
            RegistrationId = registration.RegistrationId,
            ChangeType = RouterEntityChangeType.CancelRegister
        };

        var batch = new ReqBatchChangeRouterEntities { Changes = { cancellation } };
        PersistRegistrationChanges(registration.Peer, batch, processes);
        return null;
    }

    private void PersistRegistrationChanges(
        PeerIdentity process,
        ReqBatchChangeRouterEntities batch,
        IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        long nextOperationId;
        try
        {
            // 即使是幂等重试，返回成功前也必须确保旧的失败帧不会再次被回放。
            journal?.DiscardFailedAppend();
            if (!batch.ClearProcessRegistrations && batch.Changes.Count == 0)
            {
                return;
            }

            nextOperationId = checked(lastAppliedOperationId + 1);
            if (journal is not null)
            {
                var entry = CreateJournalEntry(process, batch, nextOperationId);
                journal.AppendAndFlush(entry);
                walFailureReported = false;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!walFailureReported)
            {
                walFailureReported = true;
                ReportStorageError(WalWriteFailed, error);
            }

            throw new RpcException(new Status(StatusCode.Unavailable, "Router WAL write failed.", error));
        }

        ApplyRegistrationChanges(process, batch);
        lastAppliedOperationId = nextOperationId;
        WriteSnapshotIfDue(processes);
    }

    private void WriteSnapshotIfDue(IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        if (journal is null || lastAppliedOperationId % options.SnapshotInterval != 0)
        {
            return;
        }

        foreach (var process in entityIdsByProcess.Keys.ToArray())
        {
            if (!HasCurrentClaim(process, processes))
            {
                ClearProcessRegistrations(process);
            }
        }

        try
        {
            journal.WriteSnapshot(lastAppliedOperationId, registrationsByEntityId.Count, CreateSnapshotEntries());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 当前批次已经刷盘。保留原文件，下一次达到快照间隔时再尝试。
            ReportStorageError(SnapshotFailed, error);
        }
    }

    private void ReportStorageError(string eventName, Exception error)
    {
        var detail = $"数据目录 {options.DataDirectory}，最后成功操作号 {lastAppliedOperationId}，{error}";
        log.Error(eventName, RouterOptions.Instance.Role, detail: detail, bothPrintConsole: true);
    }

    private void ClearProcessRegistrations(PeerIdentity process)
    {
        if (!entityIdsByProcess.Remove(process, out var entityIds))
        {
            return;
        }

        foreach (var entityId in entityIds)
        {
            registrationsByEntityId.Remove(entityId);
        }
    }

    private void ApplyRegistrationChanges(PeerIdentity process, ReqBatchChangeRouterEntities batch)
    {
        if (batch.ClearProcessRegistrations)
        {
            ClearProcessRegistrations(process);
            return;
        }

        foreach (var change in batch.Changes)
        {
            RemoveRegistration(change.EntityId);
            if (change.ChangeType == RouterEntityChangeType.CancelRegister)
            {
                continue;
            }

            var registration = new EntityRegistrationInfo(process, change.RegistrationId);
            registrationsByEntityId.Add(change.EntityId, registration);
            if (!entityIdsByProcess.TryGetValue(process, out var entityIds))
            {
                entityIds = new HashSet<string>(StringComparer.Ordinal);
                entityIdsByProcess.Add(process, entityIds);
            }

            entityIds.Add(change.EntityId);
        }
    }

    private void RemoveRegistration(string entityId)
    {
        if (!registrationsByEntityId.Remove(entityId, out var previous))
        {
            return;
        }

        var entityIds = entityIdsByProcess[previous.Peer];
        entityIds.Remove(entityId);
        if (entityIds.Count == 0)
        {
            entityIdsByProcess.Remove(previous.Peer);
        }
    }

    private IEnumerable<RouterJournalEntry> CreateSnapshotEntries()
    {
        foreach (var (process, entityIds) in entityIdsByProcess)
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
                    yield return CreateJournalEntry(process, batch, lastAppliedOperationId);
                    batch = new ReqBatchChangeRouterEntities();
                }
            }

            if (batch.Changes.Count > 0)
            {
                yield return CreateJournalEntry(process, batch, lastAppliedOperationId);
            }
        }
    }

    private static RouterJournalEntry CreateJournalEntry(
        PeerIdentity process,
        ReqBatchChangeRouterEntities batch,
        long operationId) => new()
    {
        Process = process.Name,
        ZkNodeCreationId = process.ZkNodeCreationId,
        OperationId = operationId,
        Batch = batch
    };

    private static void ValidateBatch(ReqBatchChangeRouterEntities batch, int limit)
    {
        if (batch.ClearProcessRegistrations)
        {
            if (batch.Changes.Count != 0)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Clearing process registrations requires a separate request."));
            }

            return;
        }

        if (batch.Changes.Count == 0 || batch.Changes.Count > limit)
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

    private static bool HasCurrentClaim(PeerIdentity identity, IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        var current = processes.GetValueOrDefault(identity.Process);
        return current?.ZkNodeCreationId == identity.ZkNodeCreationId;
    }

    private static void ValidateId(string value, string field)
    {
        if (!IdText.IsValid(value))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Invalid {field}."));
        }
    }

    // 将同步刷盘移出 RPC 处理线程。执行中的请求也计入并发上限。
    private Task<T> EnqueueRequestAsync<T>(Func<T> operation, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (admission)
        {
            if (stopping)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "Router writer is stopping."));
            }

            // 数量包含已经出队、正在刷盘的那一批。
            if (inFlightRequests >= options.MaxConcurrentRequests)
            {
                throw new RpcException(new Status(StatusCode.ResourceExhausted, "Router is busy."));
            }

            if (writerThread is null)
            {
                writerThread = new Thread(ProcessRequests)
                {
                    IsBackground = true,
                    Name = nameof(EntityRouterRegistryManager)
                };
                writerThread.Start();
            }

            inFlightRequests++;
            pendingRequests.Add(Execute);
        }

        return completion.Task.WaitAsync(stop);

        void Execute()
        {
            try
            {
                var result = ExecuteAndReleaseSlot(operation, stop);
                completion.SetResult(result);
            }
            catch (OperationCanceledException error)
            {
                completion.SetCanceled(error.CancellationToken);
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        }
    }

    private T ExecuteAndReleaseSlot<T>(Func<T> operation, CancellationToken stop)
    {
        try
        {
            stop.ThrowIfCancellationRequested();
            return operation();
        }
        finally
        {
            lock (admission)
            {
                inFlightRequests--;
            }
        }
    }

    private void ProcessRequests()
    {
        foreach (var execute in pendingRequests.GetConsumingEnumerable())
        {
            execute();
        }
    }

    public void Dispose()
    {
        lock (admission)
        {
            if (stopping)
            {
                return;
            }

            stopping = true;
            pendingRequests.CompleteAdding();
        }

        writerThread?.Join();
        pendingRequests.Dispose();
        journal?.Dispose();
    }
}
