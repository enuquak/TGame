using System.Net.WebSockets;
using System.Text.Json;

internal static partial class DistributedInteractionChecks
{
    internal static void AssertGuide(JsonElement snapshot, bool completed)
    {
        var guide = snapshot.GetProperty("quests").EnumerateArray().Single(q => q.GetProperty("questId").GetString() == "meet_guide");
        if (guide.GetProperty("stepNumber").GetInt32() != 2 ||
            guide.GetProperty("count").GetInt32() != (completed ? 1 : 0) ||
            guide.GetProperty("completed").GetBoolean() != completed)
        {
            throw new Exception("任务进度与已确认的交谈和入包记录不符。");
        }
    }

    internal static async Task CompleteQuestAsync(ClientWebSocket main, ClientWebSocket scene, JsonElement snapshot, string version,
        Func<ClientWebSocket, string, object, Task<JsonElement>> call, CancellationToken stop)
    {
        AssertGuide(await call(main, "quests", new { }), false);
        var fish = snapshot.GetProperty("entities").EnumerateArray().Single(actor => actor.GetProperty("kind").GetString() == "fish");
        for (int i = 0; i < 7; i++)
        {
            await Task.Delay(120, stop);
            await call(scene, "move", new { dx = i < 6 ? 1 : 0, dy = i < 6 ? 0 : 1, sequence = 10 + i, version });
        }

        await call(scene, "interact", new { targetId = fish.GetProperty("id").GetString(), version, requestId = "quest-fish" });
        AssertGuide(await call(main, "quests", new { }), true);
    }
}
