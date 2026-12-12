using System.Net.WebSockets;
using System.Text.Json;
using TGame.Server.Logic;

internal static class GuildGateChecks
{
    internal static async Task RunAsync(Uri address, GuildStore store, CancellationToken stop)
    {
        var endpoint = new UriBuilder(address) { Scheme = "ws", Path = "/play/main" }.Uri;
        var password = Guid.NewGuid().ToString("N");
        async Task<JsonElement> Call(ClientWebSocket socket, string op, object data)
        {
            var reply = await GateWebSocketChecks.CallAsync(socket, op, data, stop);
            if (!reply.GetProperty("ok").GetBoolean())
            {
                throw new Exception($"{op} failed: {reply}");
            }
            return reply.GetProperty("data");
        }
        async Task<string> Open(ClientWebSocket socket, string name)
        {
            await socket.ConnectAsync(endpoint, stop);
            await Call(socket, "register", new { name, password, requestId = "account" });
            await Call(socket, "login", new { name, password });
            var role = await Call(socket, "createRole", new { name, requestId = "role" });
            var id = role.GetProperty("id").GetString()!;
            await Call(socket, "selectRole", new { id });
            return id;
        }
        Task<JsonElement> Guild(ClientWebSocket socket, string action, string guildId = "", string target = "", string name = "") =>
            Call(socket, "guild", new { action, guildId, target, name, requestId = Guid.NewGuid().ToString("N") });
        async Task Reject(ClientWebSocket socket, object data, string expected)
        {
            var reply = await GateWebSocketChecks.CallAsync(socket, "guild", data, stop);
            if (reply.GetProperty("error").GetString() != expected)
            {
                throw new Exception($"Expected {expected}: {reply}");
            }
        }

        using var first = new ClientWebSocket();
        using var second = new ClientWebSocket();
        using var outsider = new ClientWebSocket();
        var a = await Open(first, "RiverA");
        var b = await Open(second, "RiverB");
        var c = await Open(outsider, "RiverC");
        var empty = await Guild(first, "mine");
        if (empty.GetProperty("guildId").GetString() != "")
        {
            throw new Exception("New character has a guild.");
        }
        var id = (await Guild(first, "create", name: "Harbor")).GetProperty("guildId").GetString()!;
        await Guild(second, "join", id);
        await Reject(outsider, new { action = "mine", actor = a }, "InvalidArgument");
        await Reject(outsider, new { action = "remove", guildId = id, target = b, requestId = Guid.NewGuid().ToString("N") }, "PermissionDenied");
        var build = new { action = "buildHall", guildId = id, requestId = Guid.NewGuid().ToString("N") };
        var post = new { action = "postNotice", guildId = id, notice = "周末来收菜", requestId = Guid.NewGuid().ToString("N") };
        await Reject(outsider, build, "PermissionDenied");
        await Call(first, "guild", build);
        await Call(first, "guild", build);
        await Reject(first, post, "FailedPrecondition");
        await Guild(second, "buildHall", id);
        await Reject(second, post, "PermissionDenied");
        await Call(first, "guild", post);
        var found = await Guild(outsider, "find", name: "Harbor");
        if (found.TryGetProperty("hall", out var hall) && hall.ValueKind != JsonValueKind.Null)
        {
            throw new Exception("非成员不应看到内部公告。");
        }
        await Guild(first, "transfer", id, b);
        await Guild(second, "remove", id, a);
        await Reject(first, new { action = "remove", guildId = id, target = b, requestId = Guid.NewGuid().ToString("N") }, "PermissionDenied");
        if (await store.FindGuildIdAsync(a, stop) != null || await store.FindGuildIdAsync(c, stop) != null)
        {
            throw new Exception("Channel membership still authorizes a non-member.");
        }
        await second.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
        using var restored = new ClientWebSocket();
        await restored.ConnectAsync(endpoint, stop);
        await Call(restored, "login", new { name = "RiverB", password });
        await Call(restored, "selectRole", new { id = b });
        var mine = await Guild(restored, "mine");
        if (mine.GetProperty("leader").GetString() != b || mine.GetProperty("members").GetArrayLength() != 1)
        {
            throw new Exception("Relogin lost authoritative guild state.");
        }
        var restoredHall = mine.GetProperty("hall");
        if (restoredHall.GetProperty("builders").GetInt32() != 2 || restoredHall.GetProperty("notice").GetString() != post.notice)
        {
            throw new Exception("重登或离会丢失了会馆建设进度。");
        }
        await Guild(restored, "leave", id);
        await restored.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
        await first.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
        await outsider.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
        Console.WriteLine("PASS three Gate WebSocket clients: create/join/transfer/remove, forged identity denied, relogin and dissolve.");
    }
}
