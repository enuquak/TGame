using System.Net.WebSockets;
using System.Text.Json;
using TGame;

internal static class YardChecks
{
    internal static Task RunAsync(TestServices services, CancellationToken stop) =>
        DistributedGateChecks.RunAsync(services, stop, scenario: uri => CheckAsync(uri, stop));

    private static async Task CheckAsync(Uri uri, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var farm = config.Farm!;
        async Task<ClientWebSocket> Open(string path)
        {
            var socket = new ClientWebSocket();
            await socket.ConnectAsync(new UriBuilder(uri) { Scheme = "ws", Path = path }.Uri, stop);
            return socket;
        }

        async Task<JsonElement> Call(ClientWebSocket socket, string op, object args)
        {
            var response = await GateWebSocketChecks.CallAsync(socket, op, args, stop);
            if (!response.GetProperty("ok").GetBoolean())
            {
                throw new Exception($"{op} failed: {response.GetProperty("error")}");
            }
            return response.GetProperty("data");
        }

        using var main = await Open("/play/main");
        const string name = "YardOwner";
        var password = Guid.NewGuid().ToString("N");
        await Call(main, "register", new { name, password, requestId = "account" });
        await Call(main, "login", new { name, password });
        var role = await Call(main, "createRole", new { name, requestId = "character" });
        var world = await Call(main, "selectRole", new { id = role.GetProperty("id").GetString() });
        var version = world.GetProperty("version").GetString();
        using var street = await Open("/play/scene");
        await Call(street, "attach", new { ticket = world.GetProperty("ticket").GetString() });
        long sequence = 0;
        async Task Step(ClientWebSocket scene, int dx, int dy)
        {
            await Task.Delay(config.SceneSpace.MoveIntervalMilliseconds + 15, stop);
            await Call(scene, "move", new { version, dx, dy, sequence = ++sequence });
        }

        for (int x = 0; x > farm.Point.X; x--)
        {
            await Step(street, -1, 0);
        }
        for (int y = 0; y > farm.Point.Y; y--)
        {
            await Step(street, 0, -1);
        }
        var old = await Call(street, "farm", new { version, action = "read" });
        if (old.GetProperty("pickaxe").GetProperty("cost").GetInt32() != farm.Pickaxe!.Cost)
        {
            throw new Exception("主世界菜圃工坊应提供正式铜镐配方。");
        }
        var seed = await Call(street, "farm", new { version, action = "claim", expectedRevision = old.GetProperty("revision").GetInt64(), requestId = "claim" });
        await Call(street, "farm", new { version, action = "plant", crop = "river_radish", plot = 1,
            expectedRevision = seed.GetProperty("revision").GetInt64(), requestId = "plant-before-entry" });
        var enter = new { version, requestId = "own-yard" };
        var yard = await Call(main, "enterYard", enter);
        var again = await Call(main, "enterYard", enter);
        var owner = role.GetProperty("id").GetString();
        if (yard.GetProperty("yardOwner").GetString() != owner ||
            yard.GetProperty("sceneId").GetString() == world.GetProperty("sceneId").GetString() ||
            yard.GetProperty("yardPlots").GetArrayLength() != farm.PlotCount ||
            again.GetProperty("sceneId").GetString() != yard.GetProperty("sceneId").GetString())
        {
            throw new Exception("个人小院应是对应主人的独立场景，重试应进入同一个院子。");
        }

        using var garden = await Open("/play/scene");
        var frame = await Call(garden, "attach", new { ticket = yard.GetProperty("ticket").GetString() });
        version = yard.GetProperty("version").GetString();
        var state = await Call(garden, "farm", new { version, action = "read" });
        if (state.GetProperty("plots")[0].GetProperty("crop").GetString() != "river_radish" ||
            frame.TryGetProperty("combat", out var combat) && combat.ValueKind != JsonValueKind.Null ||
            frame.TryGetProperty("encounter", out var encounter) && encounter.ValueKind != JsonValueKind.Null ||
            frame.TryGetProperty("mineFloor", out var floor) && floor.ValueKind != JsonValueKind.Null)
        {
            throw new Exception("原存档的萝卜应出现在小院里，小院不能带战斗状态或暗泉楼层。");
        }

        var pave = new { version, action = "Pave", x = 1, requestId = "path" };
        await Call(garden, "land", pave);
        var changed = await Call(garden, "land", pave);
        var remote = await GateWebSocketChecks.CallAsync(garden, "land",
            new { version, action = "Till", x = 5, revision = 1, requestId = "far" }, stop);
        if (changed.GetProperty("tiles")[0].GetProperty("ground").GetString() != "Path" ||
            changed.GetProperty("revision").GetInt64() != 1 ||
            remote.GetProperty("error").GetString() != "OutOfRange")
        {
            throw new Exception("小院铺路、重放或距离校验异常。");
        }
        var tooFar = await GateWebSocketChecks.CallAsync(garden, "farm", new { version, action = "water", plot = 1,
            expectedRevision = state.GetProperty("revision").GetInt64(), requestId = "far" }, stop);
        if (tooFar.GetProperty("ok").GetBoolean() || tooFar.GetProperty("error").GetString() != "OutOfRange")
        {
            throw new Exception("院门外不能隔空操作地块。");
        }
        var back = await Call(main, "exitDungeon", new { version, requestId = "leave-yard" });
        if (back.GetProperty("sceneId").GetString() != world.GetProperty("sceneId").GetString())
        {
            throw new Exception("离开小院应回到原来的河湾。");
        }

        var dungeon = await Call(main, "enterDungeon", new { version = back.GetProperty("version").GetString(), requestId = "default-dungeon" });
        using var cave = await Open("/play/scene");
        var upper = await Call(cave, "attach", new { ticket = dungeon.GetProperty("ticket").GetString() });
        if (dungeon.GetProperty("name").GetString() != config.DefaultDungeon!.Name ||
            upper.GetProperty("mineFloor").GetInt32() != 1 ||
            upper.GetProperty("combat").ValueKind != JsonValueKind.Object)
        {
            throw new Exception("离院后从河湾进入默认副本，应看到暗泉一层及自己的战斗状态。");
        }
        await main.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
    }
}
