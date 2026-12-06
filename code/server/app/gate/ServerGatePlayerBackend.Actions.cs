using TGame.Business;

namespace TGame.Server.Gate;

public sealed partial class ServerGatePlayerBackend : IGatePlayerActions
{
    public async Task<WorldBlocksView> ReadWorldBlocksAsync(GateSceneCall scene, CancellationToken stop)
    {
        var destination = scene.Destination;
        var result = await CallAsync<WorldBlocksView>(destination.SceneHost, new GetWorldBlocks
        {
            SoulId = scene.Player.SoulId, SceneId = destination.SceneId, Version = destination.Version
        }, stop);
        if (result.SceneId != destination.SceneId || result.Version != destination.Version)
        {
            throw GateWire.WrongState();
        }
        foreach (var block in result.Blocks)
        {
            if (block.Host.Length == 0)
            {
                block.Host = destination.SceneHost.Name;
            }
        }
        return result;
    }

    public async Task<GateSnapshot> RetryWaveAsync(GateSceneCall scene, string requestId, string token, CancellationToken stop)
    {
        var view = await CallAsync<SceneView>(scene.Destination.SceneHost, new RetryChallengeWave
        {
            SoulId = scene.Player.SoulId, Version = scene.Destination.Version, SceneId = scene.Destination.SceneId,
            RequestId = requestId, RetryToken = token
        }, stop);
        return Snapshot(scene, view);
    }

    public async Task<AttackResult> AttackAsync(GateSceneCall scene, string targetId, long sequence, CancellationToken stop)
    {
        var receipt = await CallAsync<AttackResult>(scene.Destination.SceneHost, new AttackTarget
        {
            SoulId = scene.Player.SoulId, SceneId = scene.Destination.SceneId, Version = scene.Destination.Version,
            TargetId = targetId, Sequence = sequence
        }, stop);
        if (receipt.Sequence != sequence || receipt.TargetId != targetId)
        {
            throw new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.DataLoss, "Mismatched Scene receipt."));
        }

        if (receipt.Accepted && receipt.Hit && receipt.Dead && !receipt.RepeatDeath)
        {
            if (string.IsNullOrEmpty(receipt.KilledSpawn) || receipt.KilledSceneId != scene.Destination.SceneId)
            {
                throw new InvalidDataException("Invalid Scene identity or spawn key in lethal receipt.");
            }

            await SendStoryAsync(scene, new GateStory { KilledSpawn = receipt.KilledSpawn, KilledSceneId = receipt.KilledSceneId }, stop);
        }

        return receipt;
    }

    public Task<StoryFrame> ReadStoryAsync(GateSceneCall scene, StoryChoice? choice, CancellationToken stop)
    {
        var request = new GateStory();
        if (choice != null)
        {
            request.Choice = choice;
        }

        return SendStoryAsync(scene, request, stop);
    }

    private Task<StoryFrame> SendStoryAsync(GateSceneCall scene, GateStory request, CancellationToken stop)
    {
        request.Control = Control(Get(scene.SessionId), scene.Player);
        request.Version = scene.Destination.Version;
        return CallAsync<StoryFrame>(scene.Player.BaseHost, request, stop);
    }

    public Task<InteractionResult> InteractAsync(GateSceneCall scene, string targetId, string requestId, CancellationToken stop,
        FishingAction fishing = FishingAction.None) =>
        CallAsync<InteractionResult>(scene.Destination.SceneHost, new InteractWithTarget
        {
            Control = Control(Get(scene.SessionId), scene.Player),
            SceneId = scene.Destination.SceneId, Version = scene.Destination.Version,
            TargetId = targetId, RequestId = requestId, Fishing = fishing
        }, stop);

    public Task<QuestSnapshot> ReadQuestsAsync(Guid sessionId, GatePlayer player, CancellationToken stop) =>
        CallAsync<QuestSnapshot>(player.BaseHost, new ReadGateQuests { Control = Control(Get(sessionId), player) }, stop);

    public Task<PlayerInventoryView> ReadInventoryAsync(Guid sessionId, GatePlayer player, CancellationToken stop) =>
        CallAsync<PlayerInventoryView>(player.BaseHost, new ReadGateInventory { Control = Control(Get(sessionId), player) }, stop);
}
