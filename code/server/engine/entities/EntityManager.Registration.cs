using System.Threading.Channels;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public sealed partial class EntityManager
{
    private sealed record Submission(EntityChange Change, EntityBase? Creation = null, TaskCompletionSource? Completion = null)
    {
        internal bool Attempted { get; set; }
    }

    private sealed record Confirmed(long OperationId, EntityChange Change);

    // 只有连接通知跨线程。归属、待确认请求和已确认历史全部由逻辑线程维护。
    private readonly Channel<byte> wake = Channel.CreateBounded<byte>(1);
    private readonly LinkedList<Submission> outgoing = [];
    private readonly LinkedList<Confirmed> history = [];
    private long? routerCreationId;
    private long discardedThrough;
    private bool resetOwner;
    private bool maintaining;

    public async Task<T> CreateAsync<T>(Func<string, T> factory, CancellationToken stop = default) where T : EntityBase
    {
        VerifyHost(stop);
        if (pendingEntities.Count >= options.MaxPendingCreations)
        {
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "Too many pending entity creations."));
        }

        var registrationId = idGenerator.GenId();
        var entity = BeginCreation(factory);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = new EntityChange { EntityId = entity.Id, RegistrationId = registrationId };
        var pending = Enqueue(new Submission(registration, entity, completion));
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
            if (!pending.Value.Attempted)
            {
                outgoing.Remove(pending);
            }
            else if (maintaining)
            {
                Enqueue(new Submission(Withdrawal(registration)));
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
        VerifyHost(stop);
        ArgumentNullException.ThrowIfNull(entity);
        var active = activeEntities.GetValueOrDefault(entity.Id);
        if (active is null || !ReferenceEquals(active.Entity, entity))
        {
            throw new InvalidOperationException("The entity is not active on this host.");
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        activeEntities.Remove(entity.Id);
        Enqueue(new Submission(Withdrawal(active.Registration), Completion: completion));
        // 销毁已在本地生效。调用方取消只结束等待，不能丢失撤销请求。
        return completion.Task.WaitAsync(stop);
    }

    private void VerifyHost(CancellationToken stop)
    {
        logicThread.VerifyAccess();
        stop.ThrowIfCancellationRequested();
        if (!maintaining)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Entity registration is not running."));
        }
    }

    private static EntityChange Withdrawal(EntityChange registration) => new()
    {
        EntityId = registration.EntityId,
        RegistrationId = registration.RegistrationId,
        Withdraw = true
    };

    private LinkedListNode<Submission> Enqueue(Submission work)
    {
        var item = outgoing.AddLast(work);
        WakeSender();
        return item;
    }

    private void WakeSender() => wake.Writer.TryWrite(0);

    public async Task MaintainRegistrationsAsync(CancellationToken stop)
    {
        logicThread.VerifyAccess();
        if (maintaining)
        {
            throw new InvalidOperationException("Entity registration is already running.");
        }

        maintaining = true;
        node.RouterConnected += WakeSender;
        WakeSender();
        try
        {
            while (true)
            {
                await wake.Reader.ReadAsync(stop);
                await SendPendingAsync(stop);
            }
        }
        finally
        {
            node.RouterConnected -= WakeSender;
            maintaining = false;
            foreach (var item in outgoing)
            {
                item.Completion?.TrySetCanceled(stop);
            }
        }
    }

    private async Task SendPendingAsync(CancellationToken stop)
    {
        var limit = options.BatchSize;
        while (node.RouterLink is { } link)
        {
            stop.ThrowIfCancellationRequested();
            PrepareRecovery(link);
            if (!resetOwner && outgoing.Count == 0)
            {
                return;
            }

            var batch = NextBatch(limit);
            if (!batch.ResetOwner && batch.Changes.Count == 0)
            {
                return;
            }

            try
            {
                // 使用提供恢复点的原连接。断线后绝不把旧批次直接转投新 Router。
                var receipt = await link.CallAsync<EntityReceipt>(batch, idGenerator.GenId(), stop);
                Confirm(batch, receipt.OperationId);
                limit = options.BatchSize;
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.AlreadyExists)
            {
                // 整批失败未写入，拆成单项定位冲突。已激活实体的冲突不能当作成功。
                if (batch.Changes.Count > 1)
                {
                    limit = 1;
                    continue;
                }

                if (outgoing.First?.Value is not { Creation: not null, Completion: { } completion })
                {
                    throw;
                }

                outgoing.RemoveFirst();
                completion.TrySetException(error);
                limit = options.BatchSize;
            }
            catch (Exception error) when (error is IOException or TimeoutException || error is RpcException
                {
                    StatusCode: StatusCode.Unavailable or StatusCode.ResourceExhausted or StatusCode.DeadlineExceeded
                        or StatusCode.Cancelled
                })
            {
                // 请求可能已落盘。保留原 registration_id 和顺序，错开各宿主的下一次尝试。
                var jitter = Random.Shared.Next(options.RecoveryJitterMilliseconds);
                await Task.Delay(TimeSpan.FromMilliseconds((long)options.RetryMilliseconds + jitter), stop);
            }
        }
    }

    private void PrepareRecovery(PeerLink link)
    {
        if (routerCreationId == link.ZkNodeCreationId)
        {
            return;
        }

        routerCreationId = link.ZkNodeCreationId;
        var recovered = link.RecoveredOperationId;
        if (recovered < discardedThrough)
        {
            // 旧的补发项已不能覆盖缺口。保留尚在等待的创建和销毁请求，按当前活动表重建。
            history.Clear();
            discardedThrough = 0;
            resetOwner = true;
            while (outgoing.First?.Value is { Completion: null })
            {
                outgoing.RemoveFirst();
            }

            foreach (var active in activeEntities.Values)
            {
                outgoing.AddFirst(new Submission(active.Registration));
            }

            return;
        }

        // 全局操作号允许夹着其他进程的提交。倒序摘下后插到队首，保留本宿主的提交顺序。
        while (history.Last is { } last && last.Value.OperationId > recovered)
        {
            var change = last.Value.Change;
            history.RemoveLast();
            if (change.Withdraw || activeEntities.ContainsKey(change.EntityId))
            {
                outgoing.AddFirst(new Submission(change));
            }
        }
    }

    private EntityBatch NextBatch(int limit)
    {
        if (resetOwner)
        {
            return new EntityBatch { ResetOwner = true };
        }

        var batch = new EntityBatch();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = outgoing.First;
        while (current is not null && batch.Changes.Count < limit)
        {
            var work = current.Value;
            var next = current.Next;
            var id = work.Change.EntityId;
            if (!work.Change.Withdraw && !pendingEntities.ContainsKey(id) && !activeEntities.ContainsKey(id))
            {
                // 排队时取消的创建或补发前已销毁的实体不应再注册。
                outgoing.Remove(current);
                current = next;
                continue;
            }

            if (!seen.Add(id))
            {
                break;
            }

            work.Attempted = true;
            batch.Changes.Add(work.Change);
            current = next;
        }

        return batch;
    }

    private void Confirm(EntityBatch batch, long operationId)
    {
        if (operationId < 0 || (history.Last is { } last && operationId < last.Value.OperationId))
        {
            throw new InvalidDataException("Router acknowledgement moved backwards.");
        }

        if (batch.ResetOwner)
        {
            resetOwner = false;
            discardedThrough = operationId;
            return;
        }

        foreach (var change in batch.Changes)
        {
            var item = outgoing.First!.Value;
            outgoing.RemoveFirst();
            history.AddLast(new Confirmed(operationId, change));
            if (history.Count > options.HistoryCapacity)
            {
                discardedThrough = history.First!.Value.OperationId;
                history.RemoveFirst();
            }

            if (item.Creation is { } entity && pendingEntities.ContainsKey(entity.Id))
            {
                Activate(entity, change);
            }

            item.Completion?.TrySetResult();
        }
    }
}
