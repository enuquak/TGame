using TGame.Business;

namespace TGame.Server.Gate;

public sealed partial class ServerGatePlayerBackend : IGatePlayerActions
{
    public Task<InteractionResult> InteractAsync(GateSceneCall scene, string targetId, string requestId, CancellationToken stop) =>
        CallAsync<InteractionResult>(scene.Destination.SceneHost, new InteractWithTarget
        {
            Control = Control(Get(scene.SessionId), scene.Player),
            SceneId = scene.Destination.SceneId, Version = scene.Destination.Version,
            TargetId = targetId, RequestId = requestId
        }, stop);

    public Task<QuestSnapshot> ReadQuestsAsync(Guid sessionId, GatePlayer player, CancellationToken stop) =>
        CallAsync<QuestSnapshot>(player.BaseHost, new ReadGateQuests { Control = Control(Get(sessionId), player) }, stop);

    public Task<PlayerInventoryView> ReadInventoryAsync(Guid sessionId, GatePlayer player, CancellationToken stop) =>
        CallAsync<PlayerInventoryView>(player.BaseHost, new ReadGateInventory { Control = Control(Get(sessionId), player) }, stop);
}
