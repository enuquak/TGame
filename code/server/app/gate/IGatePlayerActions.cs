using TGame.Business;

namespace TGame.Server.Gate;

public interface IGatePlayerActions
{
    Task<QuestSnapshot> ReadQuestsAsync(Guid sessionId, GatePlayer player, CancellationToken stop);
    Task<PlayerInventoryView> ReadInventoryAsync(Guid sessionId, GatePlayer player, CancellationToken stop);
    Task<InteractionResult> InteractAsync(GateSceneCall scene, string targetId, string requestId, CancellationToken stop);
}
