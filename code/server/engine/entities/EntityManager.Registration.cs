using System.Threading.Channels;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public sealed partial class EntityManager
{
    private sealed record PendingRouterChange(
        RouterEntityChange Change,
        EntityBase? PendingEntity = null,
        TaskCompletionSource? Completion = null)
    {
        internal bool WasSent { get; set; }
    }

    private sealed record ConfirmedRouterChange(long OperationId, RouterEntityChange Change);

    // 只有连接通知跨线程。归属、待确认请求和已确认历史全部由逻辑线程维护。
    private readonly Channel<byte> sendSignal = Channel.CreateBounded<byte>(1);
    private readonly LinkedList<PendingRouterChange> pendingRouterChanges = [];
    private readonly LinkedList<ConfirmedRouterChange> confirmedChanges = [];
    private long? routerZkNodeCreationId;
    // 低于该操作号，已丢弃的变更或上一次清理宿主的操作无法单靠历史重放。
    private long historyFloorOperationId;
    private bool clearHostRegistrations;
    private bool registrationLoopRunning;

    public async Task<T> CreateAsync<T>(Func<string, T> factory, CancellationToken stop = default) where T : EntityBase
    {
        VerifyRegistrationAccess(stop);
        if (pendingEntities.Count >= options.MaxPendingCreations)
        {
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "Too many pending entity creations."));
        }

        // 本次登记单独发号，重试和撤销都必须沿用。实体 ID 由 BeginCreation 生成。
        var registrationId = idGenerator.GenId();
        var entity = BeginCreation(factory);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = new RouterEntityChange
        {
            EntityId = entity.Id,
            RegistrationId = registrationId,
            ChangeType = RouterEntityChangeType.Register
        };

        var pending = QueueRouterChange(new PendingRouterChange(registration, entity, completion));
        try
        {
            await completion.Task.WaitAsync(stop);
            return entity;
        }
        catch (OperationCanceledException)
        {
            // 应答与取消并发时，已由逻辑线程提交的激活优先。
            if (ReferenceEquals(Find(entity.Id), entity))
            {
                return entity;
            }

            StopCreation(entity);
            if (!pending.Value.WasSent)
            {
                pendingRouterChanges.Remove(pending);
            }
            else if (registrationLoopRunning)
            {
                QueueRouterChange(new PendingRouterChange(CreateCancellation(registration)));
            }

            throw;
        }
        catch
        {
            StopCreation(entity);
            throw;
        }
    }

    public Task DestroyAsync(EntityBase entity, CancellationToken stop = default)
    {
        VerifyRegistrationAccess(stop);
        ArgumentNullException.ThrowIfNull(entity);
        var active = activeEntities.GetValueOrDefault(entity.Id);
        if (active is null || !ReferenceEquals(active.Entity, entity))
        {
            throw new InvalidOperationException("The entity is not active on this host.");
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        activeEntities.Remove(entity.Id);
        var cancellation = CreateCancellation(active.Registration);
        QueueRouterChange(new PendingRouterChange(cancellation, Completion: completion));

        // 销毁已在本地生效。调用方取消只结束等待，不能丢失撤销请求。
        return completion.Task.WaitAsync(stop);
    }

    private void VerifyRegistrationAccess(CancellationToken stop)
    {
        logicThread.VerifyAccess();
        stop.ThrowIfCancellationRequested();
        if (!registrationLoopRunning)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Entity registration is not running."));
        }
    }

    private static RouterEntityChange CreateCancellation(RouterEntityChange registration) => new()
    {
        EntityId = registration.EntityId,
        RegistrationId = registration.RegistrationId,
        ChangeType = RouterEntityChangeType.CancelRegister
    };

    private LinkedListNode<PendingRouterChange> QueueRouterChange(PendingRouterChange pendingChange)
    {
        var item = pendingRouterChanges.AddLast(pendingChange);
        SignalRouterSender();
        return item;
    }

    private void SignalRouterSender() => sendSignal.Writer.TryWrite(0);

    public async Task MaintainRouterRegistrationsAsync(CancellationToken stop)
    {
        logicThread.VerifyAccess();
        if (registrationLoopRunning)
        {
            throw new InvalidOperationException("Entity registration is already running.");
        }

        registrationLoopRunning = true;
        node.RouterConnected += SignalRouterSender;
        SignalRouterSender();
        try
        {
            while (true)
            {
                await sendSignal.Reader.ReadAsync(stop);
                await SendPendingChangesAsync(stop);
            }
        }
        finally
        {
            node.RouterConnected -= SignalRouterSender;
            registrationLoopRunning = false;
            foreach (var item in pendingRouterChanges)
            {
                item.Completion?.TrySetCanceled(stop);
            }
        }
    }

    private async Task SendPendingChangesAsync(CancellationToken stop)
    {
        var batchLimit = options.BatchSize;
        while (node.RouterLink is { } link)
        {
            stop.ThrowIfCancellationRequested();
            PrepareRouterRecovery(link);
            if (!clearHostRegistrations && pendingRouterChanges.Count == 0)
            {
                return;
            }

            var batch = BuildRegistrationBatch(batchLimit);
            if (!batch.ClearHostRegistrations && batch.Changes.Count == 0)
            {
                return;
            }

            try
            {
                // 使用提供恢复点的原连接。断线后绝不把旧批次直接转投新 Router。
                var response = await link.CallAsync<RspRouterEntityRegistration>(batch, idGenerator.GenId(), stop);
                ConfirmRegistrationBatch(batch, response.OperationId);
                batchLimit = options.BatchSize;
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.AlreadyExists)
            {
                // 整批失败未写入，拆成单项定位冲突。已激活实体的冲突不能当作成功。
                if (batch.Changes.Count > 1)
                {
                    batchLimit = 1;
                    continue;
                }

                var conflict = pendingRouterChanges.First?.Value;
                if (conflict?.PendingEntity is null || conflict.Completion is null)
                {
                    throw;
                }

                pendingRouterChanges.RemoveFirst();
                conflict.Completion.TrySetException(error);
                batchLimit = options.BatchSize;
            }
            catch (Exception error) when (CanRetryRegistration(error))
            {
                // 请求可能已落盘。保留原 registration_id 和顺序，错开各宿主的下一次尝试。
                var jitter = Random.Shared.Next(options.RecoveryJitterMilliseconds);
                var retryDelay = TimeSpan.FromMilliseconds((long)options.RetryMilliseconds + jitter);
                await Task.Delay(retryDelay, stop);
            }
        }
    }

    private static bool CanRetryRegistration(Exception error)
    {
        if (error is IOException or TimeoutException)
        {
            return true;
        }

        if (error is not RpcException rpcError)
        {
            return false;
        }

        return rpcError.StatusCode is StatusCode.Unavailable
            or StatusCode.ResourceExhausted
            or StatusCode.DeadlineExceeded
            or StatusCode.Cancelled;
    }

    private void PrepareRouterRecovery(PeerLink link)
    {
        if (routerZkNodeCreationId == link.ZkNodeCreationId)
        {
            return;
        }

        routerZkNodeCreationId = link.ZkNodeCreationId;
        var recoveredOperationId = link.RecoveredOperationId;
        if (recoveredOperationId < historyFloorOperationId)
        {
            QueueFullHostRegistration();
            return;
        }

        // 全局操作号允许夹着其他进程的提交。倒序摘下后插到队首，保留本宿主的提交顺序。
        while (confirmedChanges.Last is { } last && last.Value.OperationId > recoveredOperationId)
        {
            var change = last.Value.Change;
            confirmedChanges.RemoveLast();
            if (change.ChangeType == RouterEntityChangeType.CancelRegister ||
                activeEntities.ContainsKey(change.EntityId))
            {
                pendingRouterChanges.AddFirst(new PendingRouterChange(change));
            }
        }
    }

    private void QueueFullHostRegistration()
    {
        confirmedChanges.Clear();
        historyFloorOperationId = 0;
        clearHostRegistrations = true;

        // 丢掉队首过时的补发项，保留仍有调用方等待的创建和销毁请求。
        while (pendingRouterChanges.First?.Value is { Completion: null })
        {
            pendingRouterChanges.RemoveFirst();
        }

        foreach (var active in activeEntities.Values)
        {
            pendingRouterChanges.AddFirst(new PendingRouterChange(active.Registration));
        }
    }

    private ReqBatchChangeRouterEntities BuildRegistrationBatch(int batchLimit)
    {
        if (clearHostRegistrations)
        {
            return new ReqBatchChangeRouterEntities { ClearHostRegistrations = true };
        }

        var batch = new ReqBatchChangeRouterEntities();
        var entityIdsInBatch = new HashSet<string>(StringComparer.Ordinal);
        var current = pendingRouterChanges.First;
        while (current is not null && batch.Changes.Count < batchLimit)
        {
            var pendingChange = current.Value;
            var next = current.Next;
            var entityId = pendingChange.Change.EntityId;
            if (IsObsoleteRegistration(pendingChange.Change))
            {
                // 排队时取消的创建或补发前已销毁的实体不应再注册。
                pendingRouterChanges.Remove(current);
                current = next;
                continue;
            }

            if (!entityIdsInBatch.Add(entityId))
            {
                break;
            }

            pendingChange.WasSent = true;
            batch.Changes.Add(pendingChange.Change);
            current = next;
        }

        return batch;
    }

    private bool IsObsoleteRegistration(RouterEntityChange change)
    {
        if (change.ChangeType != RouterEntityChangeType.Register)
        {
            return false;
        }

        return !pendingEntities.ContainsKey(change.EntityId) && !activeEntities.ContainsKey(change.EntityId);
    }

    private void ConfirmRegistrationBatch(ReqBatchChangeRouterEntities batch, long operationId)
    {
        var previousOperationId = confirmedChanges.Last?.Value.OperationId ?? 0;
        if (operationId < previousOperationId)
        {
            throw new InvalidDataException("Router acknowledgement moved backwards.");
        }

        if (batch.ClearHostRegistrations)
        {
            clearHostRegistrations = false;
            historyFloorOperationId = operationId;
            return;
        }

        foreach (var change in batch.Changes)
        {
            var item = pendingRouterChanges.First!.Value;
            pendingRouterChanges.RemoveFirst();
            confirmedChanges.AddLast(new ConfirmedRouterChange(operationId, change));
            if (confirmedChanges.Count > options.HistoryCapacity)
            {
                historyFloorOperationId = confirmedChanges.First!.Value.OperationId;
                confirmedChanges.RemoveFirst();
            }

            if (item.PendingEntity is { } entity && pendingEntities.ContainsKey(entity.Id))
            {
                Activate(entity, change);
            }

            item.Completion?.TrySetResult();
        }
    }
}
