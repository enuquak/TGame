using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

// 逻辑入口留在锚点。只有全场事件状态可转移；场景、居民和块租约不经过此对象。
internal sealed class WorldEventHandoff(SceneSinglePoint point, SceneDefinition definition, WorldCoordinatorRpc rpc) : IAsyncDisposable
{
    private readonly SemaphoreSlim serial = new(1);
    private string owner = definition.Host;
    private long epoch = 1;
    private long generation;
    private string? pending;
    private string activationId = point.Id;
    private bool closing;
    private bool aborting;

    private CoordinatorCall Call(long term) => new()
    {
        World = definition.Name, SceneId = point.Scene.Id, EntryId = point.Id, Epoch = term
    };

    internal async Task<SceneEventResult> EventAsync(SceneEventRequest request, CancellationToken stop)
    {
        await serial.WaitAsync(stop);
        try
        {
            if (request.HasExpectedCoordinatorEpoch && request.ExpectedCoordinatorEpoch != epoch)
            {
                throw WorldCoordinatorRpc.Stale();
            }
            if (pending != null || closing)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "World event handoff in progress."));
            }
            if (owner == definition.Host)
            {
                if (request.Trigger)
                {
                    point.Properties.EventTriggered = true;
                }
                return new SceneEventResult { Triggered = point.Properties.EventTriggered };
            }
            var call = Call(epoch);
            call.Trigger = request.Trigger;
            var reply = await rpc.SendAsync(owner, generation, call, stop);
            return new SceneEventResult { Triggered = reply.Triggered };
        }
        finally
        {
            serial.Release();
        }
    }

    internal async Task<CoordinatorReply> ManageAsync(CoordinatorCall request, CancellationToken stop)
    {
        await serial.WaitAsync(stop);
        try
        {
            if (request.HasMoveTo)
            {
                if (request.Epoch != epoch || closing || (aborting && request.MoveTo != owner))
                {
                    throw WorldCoordinatorRpc.Stale();
                }
                if (owner == definition.Host && pending != null && request.MoveTo == owner)
                {
                    await AbortInstallAsync(stop);
                }
                else if (pending != null && request.MoveTo != pending)
                {
                    throw WorldCoordinatorRpc.Stale();
                }
                else if (request.MoveTo != owner)
                {
                    await MoveAsync(request.MoveTo, stop);
                }
            }
            var pendingHost = aborting ? owner : pending;
            return new CoordinatorReply { Host = owner, Epoch = epoch, PendingHost = pendingHost ?? "",
                EntryId = point.Id, SceneId = point.Scene.Id, ActivationId = activationId };
        }
        finally
        {
            serial.Release();
        }
    }

    private async Task AbortInstallAsync(CancellationToken stop)
    {
        // 先在目标保留已撤销世代，迟到的 install 无法重新激活。源尚未放行过远程写。
        var abort = Call(checked(epoch + 1));
        abort.AbortInstall = true;
        aborting = true;
        await rpc.SendAsync(pending!, generation, abort, stop);
        epoch = checked(abort.Epoch + 1);
        pending = null;
        aborting = false;
        generation = 0;
    }

    public async ValueTask DisposeAsync()
    {
        await serial.WaitAsync();
        try
        {
            closing = true;
            if (owner != definition.Host)
            {
                await MoveAsync(definition.Host, CancellationToken.None);
            }
            else if (pending != null)
            {
                await AbortInstallAsync(CancellationToken.None);
            }
        }
        finally
        {
            serial.Release();
        }
    }

    private async Task MoveAsync(string target, CancellationToken stop)
    {
        if (target != definition.Host && owner != definition.Host)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Return to the anchor before changing workers."));
        }
        var next = checked(epoch + 1);
        if (target == definition.Host)
        {
            // 回应丢失后只能向同一宿主代次重取冻结快照，不能凭超时恢复本地写权。
            pending = target;
            var freeze = Call(epoch);
            freeze.Freeze = true;
            var snapshot = await rpc.SendAsync(owner, generation, freeze, stop);
            point.Properties.EventTriggered = snapshot.Triggered;
            activationId = point.Id;
            generation = 0;
        }
        else
        {
            if (pending == null)
            {
                var probe = Call(next);
                probe.Probe = true;
                var ready = await rpc.SendAsync(target, 0, probe, stop);
                generation = ready.Generation;
                pending = target;
            }
            var install = Call(next);
            install.InstallTriggered = point.Properties.EventTriggered;
            var installed = await rpc.SendAsync(target, generation, install, stop);
            activationId = installed.ActivationId;
            point.Properties.EventTriggered = false;
        }
        owner = target;
        epoch = next;
        pending = null;
    }
}
