using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

// 激活 ID 随宿主变化，调用方始终持有锚点的逻辑入口 ID。
internal sealed class WorldEventActivation(string id, bool triggered) : SinglePointBase(id)
{
    internal bool Triggered { get; set; } = triggered;
}

public sealed class WorldCoordinatorWorker(EntityManager entities, ISceneDirectory directory, ServerConfiguration config)
{
    private sealed record Slot(string Scene, string Entry, long SourceGeneration, long Epoch,
        WorldEventActivation? Active, bool FrozenValue);

    private readonly Dictionary<string, Slot> worlds = [];
    private readonly SemaphoreSlim serial = new(1);

    internal async Task<CoordinatorReply> ApplyAsync(CoordinatorCall call, long sourceGeneration, CancellationToken stop)
    {
        await serial.WaitAsync(stop);
        try
        {
            worlds.TryGetValue(call.World, out var slot);
            if (call.Epoch < 2 || (slot != null && sourceGeneration < slot.SourceGeneration))
            {
                throw WorldCoordinatorRpc.Stale();
            }
            bool same = slot?.Scene == call.SceneId && slot.Entry == call.EntryId && slot.SourceGeneration == sourceGeneration;
            if (call.HasProbe)
            {
                return new CoordinatorReply();
            }
            if (call.HasInstallTriggered || call.HasAbortInstall)
            {
                // 在串行区复核目录，避免等待期间另一活世界已经替换本槽位。
                var live = await directory.ResolveAsync(config.Scenes[call.World], stop);
                if (live?.SceneId != call.SceneId || live.EntryId != call.EntryId)
                {
                    throw WorldCoordinatorRpc.Stale();
                }
            }
            if ((call.HasInstallTriggered || call.HasAbortInstall) && (!same || call.Epoch > slot!.Epoch))
            {
                if (slot?.Active != null)
                {
                    // 活世界换代必须先冻结；锚点重启后的新世界实例可清理旧激活。
                    if (same)
                    {
                        throw WorldCoordinatorRpc.Stale();
                    }
                    await entities.DestroyAsync(slot.Active.Id, stop);
                }
                WorldEventActivation? activation = null;
                if (call.HasInstallTriggered)
                {
                    activation = await entities.CreateAsync(id => new WorldEventActivation(id, call.InstallTriggered), stop);
                }
                slot = new Slot(call.SceneId, call.EntryId, sourceGeneration, call.Epoch, activation, false);
                worlds[call.World] = slot;
                same = true;
            }
            if (!same || call.Epoch != slot!.Epoch)
            {
                throw WorldCoordinatorRpc.Stale();
            }
            if (call.HasFreeze || call.HasAbortInstall)
            {
                if (slot.Active != null)
                {
                    var value = slot.Active.Triggered;
                    var id = slot.Active.Id;
                    worlds[call.World] = slot = slot with { Active = null, FrozenValue = value };
                    // 先撤写权，再排空物理激活；调用方断线不能取消清理。
                    await entities.DestroyAsync(id);
                }
                return new CoordinatorReply { Triggered = slot.FrozenValue };
            }
            if (slot.Active == null || !(call.HasTrigger || call.HasInstallTriggered))
            {
                throw WorldCoordinatorRpc.Stale();
            }
            if (call.HasTrigger && call.Trigger)
            {
                slot.Active.Triggered = true;
            }
            return new CoordinatorReply { Triggered = slot.Active.Triggered, ActivationId = slot.Active.Id };
        }
        finally
        {
            serial.Release();
        }
    }
}
