using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal sealed class WorldCoordinatorChecks(IServiceProvider gm, IServiceProvider anchor, IServiceProvider worker,
    SceneDefinition definition, SceneLocation location, ServerProcess target, WorldCoordinatorChecks.DelayedDirectory delay,
    long generation)
{
    internal sealed class DelayedDirectory(ISceneDirectory actual) : ISceneDirectory
    {
        private Func<Task>? next;
        internal void OnNext(Func<Task> action) => Interlocked.Exchange(ref next, action);
        public Task<IAsyncDisposable> PublishAsync(SceneDefinition scene, SceneLocation location, CancellationToken stop) =>
            actual.PublishAsync(scene, location, stop);
        public async Task<SceneLocation?> ResolveAsync(SceneDefinition scene, CancellationToken stop)
        {
            var live = await actual.ResolveAsync(scene, stop);
            var pause = Interlocked.Exchange(ref next, null);
            if (pause != null)
            {
                await pause().WaitAsync(stop);
            }
            return live;
        }
    }

    private long epoch;
    private string activation = "";
    private Task<CoordinatorReply> Move(string host, long term, CancellationToken stop) =>
        gm.GetRequiredService<WorldCoordinatorRpc>().ManageAsync(definition.Name, location.EntryId, term, host, stop);

    private Task<SceneEventResult> Event(long term, bool trigger, CancellationToken stop) =>
        gm.GetRequiredService<IEntityCalls>().CallAsync<SceneEventResult>(location.EntryId,
            new SceneEventRequest { ExpectedCoordinatorEpoch = term, Trigger = trigger }, stop);

    internal async Task MoveOutAsync(CancellationToken stop)
    {
        await Reject(StatusCode.PermissionDenied, () => worker.GetRequiredService<WorldCoordinatorRpc>()
            .ManageAsync(definition.Name, location.EntryId, 1, target.Name, stop));
        await Reject(StatusCode.Unavailable, () => Move(new ServerProcess(ProcessType.SceneSvr, 3).Name, 1, stop));
        // 探测已成功，安装未确认。源须先撤销在途世代，才可恢复写入。
        delay.OnNext(() =>
        {
            delay.OnNext(() => throw new RpcException(new Status(StatusCode.Unavailable, "Injected install failure.")));
            return Task.CompletedTask;
        });
        await Reject(StatusCode.Unavailable, () => Move(target.Name, 1, stop));
        await Reject(StatusCode.Unavailable, () => Event(1, true, stop));
        // 原安装包在源收到错误后仍抵达目标，撤销必须清理这个实际激活。
        var install = new CoordinatorCall
        {
            World = definition.Name, SceneId = location.SceneId, EntryId = location.EntryId,
            Epoch = 2, InstallTriggered = false
        };
        var source = anchor.GetRequiredService<WorldCoordinatorRpc>();
        var orphan = await source.SendAsync(target.Name, generation, install, stop);
        var rolledBack = await Move(definition.Host, 1, stop);
        await Reject(StatusCode.FailedPrecondition, () => source.SendAsync(target.Name, generation, install, stop));
        await worker.GetRequiredService<LogicThread>().InvokeAsync(() =>
        {
            if (worker.GetRequiredService<EntityManager>().Find(orphan.ActivationId) != null)
            {
                throw new Exception("Rollback left a registered target activation.");
            }
            return Task.CompletedTask;
        });
        if (rolledBack.Epoch != 3 || (await Event(3, false, stop)).Triggered)
        {
            throw new Exception("Unconfirmed installation was not fenced and rolled back.");
        }

        var reply = await Move(target.Name, rolledBack.Epoch, stop);
        epoch = reply.Epoch;
        activation = reply.ActivationId;
        if (reply.EntryId != location.EntryId || reply.SceneId != location.SceneId ||
            reply.Host != target.Name || activation == location.EntryId)
        {
            throw new Exception("Coordinator relocation changed the logical address or kept the physical activation.");
        }
        await Reject(StatusCode.FailedPrecondition, () => Event(rolledBack.Epoch, true, stop));
        if (!(await Event(epoch, true, stop)).Triggered)
        {
            throw new Exception("Stable entry did not dispatch the event to the worker.");
        }
        await worker.GetRequiredService<LogicThread>().InvokeAsync(() =>
        {
            if (worker.GetRequiredService<EntityManager>().Find(activation) is not WorldEventActivation { Triggered: true } ||
                worker.GetRequiredService<SceneInstances>().Find(location.SceneId) != null)
            {
                throw new Exception("Remote activation or anchored scene invariant failed.");
            }
            return Task.CompletedTask;
        });
        await anchor.GetRequiredService<LogicThread>().InvokeAsync(() =>
        {
            var scene = anchor.GetRequiredService<SceneInstances>().Find(location.SceneId);
            if (scene?.Entry is not SceneSinglePoint point || point.Properties.EventTriggered)
            {
                throw new Exception("Anchor also executed the remote event.");
            }
            return Task.CompletedTask;
        });
    }

    internal async Task ReturnAsync(CancellationToken stop)
    {
        // 模拟已发出且延迟到达的旧指令：等冻结回包与管理提交后才恢复工作端处理。
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        delay.OnNext(() => { entered.SetResult(); return release.Task; });
        var delayed = anchor.GetRequiredService<WorldCoordinatorRpc>().SendAsync(target.Name, generation, new CoordinatorCall
        {
            World = definition.Name, SceneId = location.SceneId, EntryId = location.EntryId, Epoch = epoch, Trigger = true
        }, stop);
        await entered.Task.WaitAsync(stop);
        CoordinatorReply home;
        try
        {
            home = await Move(definition.Host, epoch, stop);
        }
        finally
        {
            release.TrySetResult();
        }
        await Reject(StatusCode.FailedPrecondition, () => delayed);
        if (home.Epoch != epoch + 1 || home.ActivationId != location.EntryId ||
            !(await Event(home.Epoch, false, stop)).Triggered)
        {
            throw new Exception("Freeze failed to restore the acknowledged event at its logical entry.");
        }
        await worker.GetRequiredService<LogicThread>().InvokeAsync(() =>
        {
            if (worker.GetRequiredService<EntityManager>().Find(activation) != null)
            {
                throw new Exception("Retired activation is still live.");
            }
            return Task.CompletedTask;
        });
        Console.WriteLine($"PASS coordinator entry={location.EntryId} remote={target.Name}/{activation} epoch={epoch} returned={home.Epoch}; late writer fenced.");
    }

    private static async Task Reject(StatusCode status, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (RpcException ex) when (ex.StatusCode == status)
        {
            return;
        }
        throw new Exception($"Expected coordinator error {status}.");
    }
}
