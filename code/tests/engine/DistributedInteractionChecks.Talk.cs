using System.Net.WebSockets;
using System.Text.Json;
using Grpc.Core;

internal static partial class DistributedInteractionChecks
{
    internal static async Task TalkAsync(ClientWebSocket scene, JsonElement snapshot, string version,
        Func<ClientWebSocket, string, object, Task<JsonElement>> call, CancellationToken stop)
    {
        var actors = snapshot.GetProperty("entities");
        var npc = actors.EnumerateArray().Single(actor => actor.GetProperty("kind").GetString() == "npc");
        var targetId = npc.GetProperty("id").GetString();
        var command = new { targetId, version, requestId = "ask-guide" };
        var stale = await GateWebSocketChecks.CallAsync(scene, "interact", new { targetId, version = "0", command.requestId }, stop);
        var far = await GateWebSocketChecks.CallAsync(scene, "interact", command, stop);
        if (stale.GetProperty("error").GetString() != nameof(StatusCode.FailedPrecondition) ||
            far.GetProperty("error").GetString() != nameof(StatusCode.OutOfRange))
        {
            throw new Exception("交谈必须核对入场版本与距离。");
        }

        for (int i = 0; i < 6; i++)
        {
            await Task.Delay(120, stop);
            await call(scene, "move", new { dx = i < 3 ? -1 : 0, dy = i < 3 ? 0 : -1, sequence = i + 4, version });
        }

        var first = await call(scene, "interact", command);
        var retry = await call(scene, "interact", command);
        var dialogue = first.GetProperty("dialogue");
        var confirmation = dialogue.GetProperty("confirmation");
        if (first.GetRawText() != retry.GetRawText() ||
            first.GetProperty("pending").GetBoolean() ||
            dialogue.GetProperty("text").GetString()!.Length == 0 ||
            dialogue.GetProperty("npcId").GetString() != "guide" ||
            confirmation.GetProperty("eventId").GetString() != dialogue.GetProperty("eventId").GetString() ||
            confirmation.GetProperty("matchedSteps").GetProperty("meet_guide").GetInt32() != 1)
        {
            throw new Exception("交谈确认未按原事件投递到真实角色任务。");
        }
    }
}
