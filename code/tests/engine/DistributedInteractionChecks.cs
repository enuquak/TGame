using System.Net.WebSockets;
using System.Text.Json;
using Grpc.Core;

internal static partial class DistributedInteractionChecks
{
    internal static async Task HarvestAsync(ClientWebSocket main, ClientWebSocket scene, JsonElement snapshot, string version,
        Func<ClientWebSocket, string, object, Task<JsonElement>> call, CancellationToken stop)
    {
        var actors = snapshot.GetProperty("entities");
        var target = actors.EnumerateArray().Single(actor => actor.GetProperty("kind").GetString() == "grass");
        var command = new { targetId = target.GetProperty("id").GetString(), version, requestId = "first-grass" };
        var far = await GateWebSocketChecks.CallAsync(scene, "interact", command, stop);
        if (far.GetProperty("error").GetString() != nameof(StatusCode.OutOfRange))
        {
            throw new Exception("远距离请求应在消耗资源前拒绝。");
        }

        // B02 重连时位置为 (1,0)，靠近 (2,3) 的草点。
        for (int step = 2; step <= 3; step++)
        {
            await Task.Delay(120, stop);
            await call(scene, "move", new { dx = 0, dy = 1, sequence = step, version });
        }

        var first = await call(scene, "interact", command);
        var retry = await call(scene, "interact", command);
        var receipt = first.GetProperty("harvest");
        var inventory = await call(main, "inventory", new { });
        var stack = inventory.GetProperty("inventory").GetProperty("items").EnumerateArray().Single();
        if (first.GetRawText() != retry.GetRawText() ||
            first.GetProperty("pending").GetBoolean() ||
            receipt.GetProperty("settlementId").GetString()!.Length == 0 ||
            stack.GetProperty("itemId").GetString() != receipt.GetProperty("itemId").GetString() ||
            stack.GetProperty("quantity").GetInt64() != receipt.GetProperty("quantity").GetInt64())
        {
            throw new Exception("场景结算重投改变了入包收据或角色背包。");
        }
    }
}
