using Grpc.Core;

namespace TGame.Server.Engine;

public sealed partial class EntityManager
{
    private sealed class HandlerState
    {
        internal readonly CancellationTokenSource Stop = new();
        internal int Count;
        internal TaskCompletionSource? Drained;
        internal Task? Destruction;
        internal IPersistentEntity? ClosingPersistent;
        internal bool RetryFinalSave;
    }

    private sealed class HandlerScope(HandlerState state, HandlerScope? parent)
    {
        internal readonly HandlerState State = state;
        internal readonly HandlerScope? Parent = parent;
        internal bool Running = true;
    }

    private readonly AsyncLocal<HandlerScope?> currentHandler = new();
    private readonly Dictionary<string, HandlerState> handlers = new(StringComparer.Ordinal);

    internal string[] GetClosingPersistentIds()
    {
        logic.VerifyAccess();
        return handlers.Where(pair => pair.Value.ClosingPersistent is not null).Select(pair => pair.Key).ToArray();
    }

    private HandlerState GetHandlerState(string id)
    {
        if (!handlers.TryGetValue(id, out var state))
        {
            state = new HandlerState();
            handlers.Add(id, state);
        }

        return state;
    }

    // 进程 RPC 持有本机实体引用时，与路由调用共用同一存活检查、取消与排空。
    public Task<T> InvokeHandlerAsync<T>(EntityBase entity, Func<CancellationToken, Task<T>> handler, CancellationToken stop)
    {
        if (logic.IsCurrent)
        {
            return RunHandlerAsync(entity, handler, stop);
        }

        return PeerRpcMethods.InvokeOnLogicAsync(logic, () => RunHandlerAsync(entity, handler, stop), stop);
    }

    internal async Task<T> RunHandlerAsync<T>(EntityBase entity, Func<CancellationToken, Task<T>> handler,
        CancellationToken stop)
    {
        logic.VerifyAccess();
        if (!ReferenceEquals(Find(entity.Id), entity))
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"Entity {entity.Id} is unavailable."));
        }

        stop.ThrowIfCancellationRequested();
        var state = GetHandlerState(entity.Id);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, state.Stop.Token);
        var scope = new HandlerScope(state, currentHandler.Value);
        currentHandler.Value = scope;
        state.Count++;
        try
        {
            return await handler(linked.Token);
        }
        finally
        {
            scope.Running = false;
            currentHandler.Value = scope.Parent;
            state.Count--;
            if (state.Count == 0)
            {
                state.Drained?.TrySetResult();
            }
        }
    }

    internal Task RunHandlerAsync(EntityBase entity, Func<CancellationToken, Task> handler, CancellationToken stop)
    {
        return RunHandlerAsync<bool>(entity, async token =>
        {
            await handler(token);
            return true;
        }, stop);
    }

    public Task DestroyAsync(string entityId, CancellationToken stop = default)
    {
        // 逻辑队列不传递调用方上下文，入队前保留处理栈。
        var caller = currentHandler.Value;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (stop.IsCancellationRequested)
        {
            return Task.FromCanceled(stop);
        }

        // 已接纳的生命周期工作可在逻辑线程关门后继续收尾。
        var work = logic.IsCurrent ? CloseAsync() : logic.InvokeAsync(CloseAsync, stop);
        if (caller is null)
        {
            return work;
        }

        return Task.WhenAny(closed.Task, work).Unwrap();

        async Task CloseAsync()
        {
            Task destruction;
            HandlerState state;
            if (active.Remove(entityId, out var entity))
            {
                if (entity is SceneMember member)
                {
                    member.MoveTo(null);
                }

                state = GetHandlerState(entityId);
                state.ClosingPersistent = entity as IPersistentEntity;
                destruction = StartAttempt(state, () => FinishDestructionAsync(entity, state));
            }
            else if (handlers.TryGetValue(entityId, out var pending) && pending.Destruction is not null)
            {
                state = pending;
                destruction = pending.Destruction;
                if (destruction.IsCompleted && state.RetryFinalSave)
                {
                    destruction = StartAttempt(state, () => RetryFinalSaveAsync(entityId, state));
                }
            }
            else
            {
                return;
            }

            for (var scope = caller; scope is not null; scope = scope.Parent)
            {
                if (scope.Running && scope.State == state)
                {
                    closed.TrySetResult();
                    break;
                }
            }

            try
            {
                await destruction;
            }
            catch when (closed.Task.IsCompletedSuccessfully)
            {
                // 自身处理只等关闭入口，外部调用仍可取得原始销毁异常。
            }
        }
    }

    private static Task StartAttempt(HandlerState state, Func<Task> start)
    {
        // 先公布本次任务，销毁回调同步重入时也能找到它。
        var attempt = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var destruction = attempt.Task.Unwrap();
        state.Destruction = destruction;
        attempt.SetResult(start());
        return destruction;
    }

    private async Task RetryFinalSaveAsync(string id, HandlerState state)
    {
        await state.ClosingPersistent!.Archive.SaveFinalAsync();
        handlers.Remove(id);
        state.Stop.Dispose();
    }

    private async Task FinishDestructionAsync(EntityBase entity, HandlerState state)
    {
        if (state.Count > 0)
        {
            state.Drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var cancellation = state.Stop.CancelAsync();
        var withdrawal = WithdrawRegistrationAsync(entity.Id);
        var finalSaveFailed = false;
        var callback = DrainAndDestroyAsync();
        try
        {
            await Task.WhenAll(cancellation, withdrawal, callback);
        }
        catch
        {
            // 只有存盘单独失败时才可重试。收尾错误由后续调用继续观察。
            state.RetryFinalSave = finalSaveFailed && cancellation.IsCompletedSuccessfully && withdrawal.IsCompletedSuccessfully;
            if (state.ClosingPersistent is null)
            {
                state.Stop.Dispose();
            }

            throw;
        }

        handlers.Remove(entity.Id);
        state.Stop.Dispose();

        async Task DrainAndDestroyAsync()
        {
            if (state.Drained is not null)
            {
                await state.Drained.Task;
            }

            // 销毁回调可重入 DestroyAsync，也必须能从自己的收尾中返回。
            var scope = new HandlerScope(state, currentHandler.Value);
            currentHandler.Value = scope;
            try
            {
                await entity.OnDestroyAsync(CancellationToken.None);
            }
            finally
            {
                scope.Running = false;
                currentHandler.Value = scope.Parent;
            }

            if (state.ClosingPersistent is { } persistent)
            {
                try
                {
                    await persistent.Archive.SaveFinalAsync();
                }
                catch
                {
                    finalSaveFailed = true;
                    throw;
                }
            }
        }
    }
}
