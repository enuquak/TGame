using TGame.Business;

namespace TGame.Server.Gate;

public interface IGatePlayerActions
{
    Task<WorldBlocksView> ReadWorldBlocksAsync(GateSceneCall scene, CancellationToken stop);
    Task<GateSnapshot> RetryWaveAsync(GateSceneCall scene, string requestId, string token, CancellationToken stop);
    Task<StoryFrame> ReadStoryAsync(GateSceneCall scene, StoryChoice? choice, CancellationToken stop);
    Task<AttackResult> AttackAsync(GateSceneCall scene, string targetId, long sequence, CancellationToken stop);
    Task<QuestSnapshot> ReadQuestsAsync(Guid sessionId, GatePlayer player, CancellationToken stop);
    Task<PlayerInventoryView> ReadInventoryAsync(Guid sessionId, GatePlayer player, CancellationToken stop);
    Task<InteractionResult> InteractAsync(GateSceneCall scene, string targetId, string requestId, CancellationToken stop,
        FishingAction fishing = FishingAction.None);
}
