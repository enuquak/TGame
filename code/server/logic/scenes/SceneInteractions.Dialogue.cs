using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class SceneInteractions
{
    private async Task<InteractionResult> TalkAsync(SceneSinglePoint point, PlayerSoul actor, SceneNpc npc,
        InteractionResult result, CancellationToken stop)
    {
        if (string.IsNullOrWhiteSpace(npc.Spawn.Dialogue))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "No dialogue configured."));
        }

        var key = SceneSinglePoint.HarvestKey(actor.BaseId, result.RequestId);
        var talks = point.Properties.TalkTargets;
        if (point.FindHarvest(actor.BaseId, result.RequestId) != null ||
            (talks.TryGetValue(key, out var previous) && previous != npc.Id))
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "Interaction request already bound to another target."));
        }

        talks[key] = npc.Id;
        var dialogue = new NpcDialogue
        {
            NpcId = npc.Spawn.Key, Text = npc.Spawn.Dialogue, EventId = $"{point.Id}/{key}"
        };
        result.Dialogue = dialogue;
        try
        {
            dialogue.Confirmation = await routes.CallAsync<QuestEventResult>(actor.BaseId, new ConfirmedNpcTalk
            {
                BaseId = actor.BaseId, EventId = dialogue.EventId, NpcId = dialogue.NpcId,
                SceneKey = point.Properties.DefinitionName
            }, stop);
            if (dialogue.Confirmation.EventId != dialogue.EventId || dialogue.Confirmation.TargetId != dialogue.NpcId)
            {
                throw new InvalidDataException("Quest confirmation conflicts with the NPC dialogue.");
            }
            if (dialogue.Confirmation.ChapterDialogue.Length > 0)
            {
                dialogue.Text = dialogue.Confirmation.ChapterDialogue;
            }
        }
        catch (RpcException error) when (error.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
        {
            result.Pending = true;
        }

        return result;
    }
}
