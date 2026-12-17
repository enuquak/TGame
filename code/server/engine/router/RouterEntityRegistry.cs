using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public sealed class RouterEntityRegistry : IDisposable
{
    private readonly RouterOwnershipTable ownership = new();
    private readonly Func<IReadOnlyDictionary<ServerProcess, DiscoveredProcess>> getProcessSnapshot;
    private readonly RouterOptions options;
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly GameLog log;
    private bool walFailureReported;
    private RouterJournal? journal;
    private long lastAppliedOperationId;
    private int inFlightRequests;

    public RouterEntityRegistry(ZooKeeperProxy zooKeeper, GameLog log, RouterOptions options)
        : this(zooKeeper.GetProcessSnapshot, log, options)
    {
    }

    internal RouterEntityRegistry(
        Func<IReadOnlyDictionary<ServerProcess, DiscoveredProcess>> getProcessSnapshot,
        GameLog log,
        RouterOptions? options = null)
    {
        this.log = log;
        this.getProcessSnapshot = getProcessSnapshot;
        this.options = options ?? new RouterOptions();
    }

    internal Task SnapshotTask { get; private set; } = Task.CompletedTask;

    public long RestoreAndBind(PeerRpcMethods methods)
    {
        var recoveredOperationId = Restore();
        Bind(methods);
        return recoveredOperationId;
    }

    internal long Restore()
    {
        lock (ownership)
        {
            if (journal is not null || lastAppliedOperationId != 0)
            {
                throw new InvalidOperationException("Router recovery must run once, before binding.");
            }

            journal = new RouterJournal(options.DataDirectory);
            lastAppliedOperationId = journal.RestoreInto(ownership);
            return lastAppliedOperationId;
        }
    }

    internal void Bind(PeerRpcMethods methods)
    {
        methods.Bind<ReqRegisterRouterEntity, RspRouterEntityRegistration>((host, request, stop) =>
            SubmitRegistrationAsync(() => RegisterEntity(host, request, stop), stop));
        methods.Bind<ReqCancelRegisterRouterEntity, RspRouterEntityRegistration>((host, request, stop) =>
            SubmitRegistrationAsync(() => CancelEntityRegistration(host, request, stop), stop));
        methods.Bind<ReqBatchChangeRouterEntities, RspRouterEntityRegistration>((host, request, stop) =>
            SubmitRegistrationAsync(() => ApplyRegistrationBatch(host, request, stop), stop));
    }

    private async Task<RspRouterEntityRegistration> SubmitRegistrationAsync(Func<RspRouterEntityRegistration> applyChanges, CancellationToken stop)
    {
        var admitted = Interlocked.Increment(ref inFlightRequests);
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
                return applyChanges();
            }
            finally
            {
                writer.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref inFlightRequests);
        }
    }

    internal RspRouterEntityRegistration RegisterEntity(
        PeerIdentity host,
        ReqRegisterRouterEntity request,
        CancellationToken stop)
    {
        var change = new RouterEntityChange
        {
            EntityId = request.EntityId,
            RegistrationId = request.RegistrationId,
            ChangeType = RouterEntityChangeType.Register
        };

        var batch = new ReqBatchChangeRouterEntities { Changes = { change } };
        return ApplyRegistrationBatch(host, batch, stop);
    }

    internal RspRouterEntityRegistration CancelEntityRegistration(
        PeerIdentity host,
        ReqCancelRegisterRouterEntity request,
        CancellationToken stop)
    {
        var change = new RouterEntityChange
        {
            EntityId = request.EntityId,
            RegistrationId = request.RegistrationId,
            ChangeType = RouterEntityChangeType.CancelRegister
        };

        var batch = new ReqBatchChangeRouterEntities { Changes = { change } };
        return ApplyRegistrationBatch(host, batch, stop);
    }

    internal RspRouterEntityRegistration ApplyRegistrationBatch(
        PeerIdentity host,
        ReqBatchChangeRouterEntities request,
        CancellationToken stop)
    {
        RouterOwnershipTable.ValidateBatch(request, options.BatchSize);
        lock (ownership)
        {
            var processes = GetProcessesForCurrentHost(host, stop);
            var changes = ownership.SelectEffectiveChanges(host, request, processes);
            PersistRegistrationChanges(host, changes, processes);

            return new RspRouterEntityRegistration { OperationId = lastAppliedOperationId };
        }
    }

    internal RouterEntityRegistration? FindEntityRegistration(string entityId, CancellationToken stop)
    {
        RouterOwnershipTable.ValidateId(entityId, nameof(entityId));
        lock (ownership)
        {
            stop.ThrowIfCancellationRequested();
            var registration = ownership.Find(entityId);
            if (registration is null)
            {
                return null;
            }

            var processes = ReadProcessSnapshot(stop);
            if (RouterOwnershipTable.HasCurrentClaim(registration.Peer, processes))
            {
                return registration;
            }

            var expired = new RouterEntityChange
            {
                EntityId = entityId,
                RegistrationId = registration.RegistrationId,
                ChangeType = RouterEntityChangeType.CancelRegister
            };
            var cancellation = new ReqBatchChangeRouterEntities { Changes = { expired } };
            PersistRegistrationChanges(registration.Peer, cancellation, processes);
            return null;
        }
    }

    private void PersistRegistrationChanges(
        PeerIdentity host,
        ReqBatchChangeRouterEntities batch,
        IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        long nextOperationId;
        try
        {
            // 即使这批变更无需落盘，也不能在旧的未确认帧仍可能生效时返回成功。
            journal?.DiscardFailedAppend();
            if (!batch.ClearHostRegistrations && batch.Changes.Count == 0)
            {
                return;
            }

            nextOperationId = checked(lastAppliedOperationId + 1);
            if (journal is not null)
            {
                var entry = RouterOwnershipTable.CreateJournalEntry(host, batch, nextOperationId);
                journal.AppendAndFlush(entry);
                walFailureReported = false;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 多个宿主会不断重试。同一轮故障只报警一次，写入成功后重新允许报警。
            if (!walFailureReported)
            {
                walFailureReported = true;
                ReportStorageError(ServerLogEvents.RouterWalWriteFailed, lastAppliedOperationId, error);
            }

            throw new RpcException(new Status(StatusCode.Unavailable, "Router WAL write failed.", error));
        }

        ownership.ApplyChanges(host, batch);
        lastAppliedOperationId = nextOperationId;
        StartSnapshotIfDue(processes);
    }

    private void StartSnapshotIfDue(IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        if (journal is null || !SnapshotTask.IsCompleted)
        {
            return;
        }

        var operationsSinceLastCut = lastAppliedOperationId - journal.LastSegmentBoundary;
        if (operationsSinceLastCut < options.SnapshotInterval)
        {
            return;
        }

        // 固定切段位置，之后的提交只写入新段。
        var snapshotOperationId = lastAppliedOperationId;
        try
        {
            journal.StartNextLogSegment(snapshotOperationId);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 本批已经刷盘，切段失败不影响本次回执。
            ReportStorageError(ServerLogEvents.RouterSnapshotFailed, snapshotOperationId, error);
            return;
        }

        SnapshotTask = Task.Run(() => BuildSnapshot(journal, snapshotOperationId, processes));
    }

    private void BuildSnapshot(
        RouterJournal storage,
        long snapshotOperationId,
        IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        try
        {
            var expiredRegistrations = storage.MergeSealedSegments(snapshotOperationId, processes);

            // 新快照已经发布。分批清理失效的在线记录，不能误删切段后接管的新宿主。
            foreach (var batch in expiredRegistrations.Chunk(options.BatchSize))
            {
                lock (ownership)
                {
                    foreach (var (entityId, previousRegistration) in batch)
                    {
                        ownership.RemoveExpiredRegistrationIfUnchanged(entityId, previousRegistration);
                    }
                }
            }
        }
        catch (Exception error)
        {
            ReportStorageError(ServerLogEvents.RouterSnapshotFailed, snapshotOperationId, error);
        }
    }

    private void ReportStorageError(string eventName, long operationId, Exception error)
    {
        var detail = $"数据目录 {options.DataDirectory}，操作号 {operationId}，{error}";
        log.Error(eventName, RouterOptions.Instance.Role, detail: detail, bothPrintConsole: true);
    }

    private IReadOnlyDictionary<ServerProcess, DiscoveredProcess> GetProcessesForCurrentHost(PeerIdentity host, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var processes = ReadProcessSnapshot(stop);
        if (host.ZkNodeCreationId <= 0 || !RouterOwnershipTable.HasCurrentClaim(host, processes))
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"Process {host.Name} no longer holds its claim."));
        }

        return processes;
    }

    private IReadOnlyDictionary<ServerProcess, DiscoveredProcess> ReadProcessSnapshot(CancellationToken stop)
    {
        try
        {
            var processes = getProcessSnapshot();
            stop.ThrowIfCancellationRequested();
            return processes;
        }
        catch (InvalidOperationException error)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Process discovery is unavailable.", error));
        }
    }

    public void Dispose()
    {
        // 目录锁必须覆盖后台替换快照和清理旧日志的整个过程。
        SnapshotTask.GetAwaiter().GetResult();
        writer.Dispose();
        journal?.Dispose();
    }
}
