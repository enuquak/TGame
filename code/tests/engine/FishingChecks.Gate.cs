using System.Net.WebSockets;
using System.Text.Json;
using TGame;

internal static partial class FishingChecks
{
    private static async Task CheckGateAsync(Uri address, ServerConfiguration config, CancellationToken stop)
    {
        async Task<JsonElement> Call(ClientWebSocket socket, string op, object data)
        {
            var reply = await GateWebSocketChecks.CallAsync(socket, op, data, stop);
            if (!reply.GetProperty("ok").GetBoolean())
            {
                throw new Exception($"钓鱼联调 {op} 失败：{reply.GetProperty("error")}。");
            }
            return reply.GetProperty("data");
        }

        using var main = new ClientWebSocket();
        using var scene = new ClientWebSocket();
        await main.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = "/play/main" }.Uri, stop);
        var password = Guid.NewGuid().ToString("N");
        const string name = "RiverRod";
        await Call(main, "register", new { name, password, requestId = "angler" });
        await Call(main, "login", new { name, password });
        var role = await Call(main, "createRole", new { name, requestId = "role" });
        var admission = await Call(main, "selectRole", new { id = role.GetProperty("id").GetString() });
        var version = admission.GetProperty("version").GetString();
        await scene.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = "/play/scene" }.Uri, stop);
        var frame = await Call(scene, "attach", new { ticket = admission.GetProperty("ticket").GetString() });
        var actors = frame.GetProperty("entities").EnumerateArray();
        var rod = actors.Single(actor => actor.GetProperty("spawnKey").GetString() == "river-bend");
        var deep = actors.Single(actor => actor.GetProperty("spawnKey").GetString() == "deep-water").GetProperty("deepFishing");
        var board = frame.GetProperty("dockBoard");
        var tip = board.GetProperty("deck").EnumerateArray().Last();
        if (board.GetProperty("stage").GetString() != "Ruined" || (tip.GetProperty("x").GetInt32(), tip.GetProperty("y").GetInt32()) != (8, 6))
        {
            throw new Exception("出生首帧丢失深水抛竿需要的码头阶段或桥端坐标。");
        }
        if (deep.GetProperty("sunnyItem").GetString() != "river_perch" ||
            deep.GetProperty("rainItem").GetString() != "cloud_eel" ||
            rod.TryGetProperty("deepFishing", out _))
        {
            throw new Exception("角色出生首帧未区分普通钓点与深水鱼种。");
        }
        var targetId = rod.GetProperty("id").GetString();
        int x = rod.GetProperty("x").GetInt32();
        int y = rod.GetProperty("y").GetInt32();
        for (int step = 0; step < x + y; step++)
        {
            await Task.Delay(config.SceneSpace.MoveIntervalMilliseconds + 15, stop);
            await Call(scene, "move", new { version, sequence = step + 1, dx = step < y ? 0 : 1, dy = step < y ? 1 : 0 });
        }

        const string requestId = "web-rod";
        var waiting = await Call(scene, "interact", new { targetId, version, requestId, fishing = "Cast" });
        if (waiting.GetProperty("fishingPhase").GetString() != "Waiting")
        {
            throw new Exception("抛竿后浏览器没有收到等待状态。");
        }
        while (true)
        {
            frame = await Call(scene, "snapshot", new { });
            var line = frame.GetProperty("fishing");
            if (line.GetProperty("requestId").GetString() != requestId || line.GetProperty("targetId").GetString() != targetId)
            {
                throw new Exception("浮漂不属于当前这次抛竿。");
            }
            var phase = line.GetProperty("phase").GetString();
            if (phase == "Bite")
            {
                break;
            }
            if (phase != "Waiting")
            {
                throw new Exception($"预期咬钩，收到 {phase}。");
            }
            await Task.Delay(60, stop);
        }
        var reel = new { targetId, version, requestId, fishing = "Reel" };
        var caught = await Call(scene, "interact", reel);
        var replay = await Call(scene, "interact", reel);
        var inventory = await Call(main, "inventory", new { });
        var stack = inventory.GetProperty("inventory").GetProperty("items").EnumerateArray().Single();
        if (replay.GetRawText() != caught.GetRawText() ||
            caught.GetProperty("fishingPhase").GetString() != "Caught" ||
            stack.GetProperty("itemId").GetString() != "river_perch" ||
            stack.GetProperty("quantity").GetInt64() != 1)
        {
            throw new Exception("WebSocket 收竿回执与本人背包不符。");
        }
        await scene.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
        await main.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
    }
}
