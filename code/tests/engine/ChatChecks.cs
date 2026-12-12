using System.Net.WebSockets;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class ChatChecks
{
    internal static async Task RunAsync(int port, Func<Uri, CancellationToken, Task>? scenario = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var stop = timeout.Token;
        var name = "chat_check_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        var variable = "TGAME_" + name;
        using var client = new MongoClient($"mongodb://127.0.0.1:{port}/?serverSelectionTimeoutMS=2000");
        var database = client.GetDatabase(name);
        var folder = Directory.CreateTempSubdirectory("tgame-chat-");
        bool created = false;
        try
        {
            await database.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                { "createUser", name }, { "pwd", password }, { "roles", new BsonArray { "readWrite" } }
            }, cancellationToken: stop);
            created = true;
            Environment.SetEnvironmentVariable(variable, password);
            foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "config"), "*.yaml"))
            {
                File.Copy(file, Path.Combine(folder.FullName, Path.GetFileName(file)));
            }
            var ops = Path.Combine(folder.FullName, "ops.yaml");
            File.WriteAllText(ops, File.ReadAllText(ops).Replace("127.0.0.1:37017", $"127.0.0.1:{port}")
                .Replace("guildCollectionName: guilds", "guildCollectionName: chat_check_guilds")
                .Replace("tgame_test", name).Replace("TGAME_DBMGR_MONGO_PASSWORD", variable));
            var config = ServerConfiguration.Load(Path.Combine(folder.FullName, "server.yaml"));
            await using var services = new TestServices();
            await services.Ids.InitializeAsync(stop);
            if (scenario != null)
            {
                await DistributedGateChecks.RunAsync(services, stop, config, uri => scenario(uri, stop));
                return;
            }
            using var legacy = new MongoAccountStore(config, new EntityStorageOptions(), new PhysicalTimeSource());
            var guilds = new GuildStore(database.GetCollection<BsonDocument>("chat_check_guilds"));
            await DistributedGateChecks.RunAsync(services, stop, config, uri => BrowserAsync(uri, guilds, legacy, stop));
            Console.WriteLine("PASS three authenticated roles, offline private history, scene admission, guild removal, Mongo cursor and idempotent sends.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            if (created)
            {
                await database.RunCommandAsync<BsonDocument>(new BsonDocument("dropAllUsersFromDatabase", 1));
                await client.DropDatabaseAsync(name);
            }
            folder.Delete(true);
        }
    }

    private static async Task BrowserAsync(Uri address, GuildStore guilds, MongoAccountStore legacy, CancellationToken stop)
    {
        var endpoint = new UriBuilder(address) { Scheme = "ws", Path = "/play/main" }.Uri;
        var sockets = new List<ClientWebSocket>();
        async Task<ClientWebSocket> Connect()
        {
            var socket = new ClientWebSocket();
            sockets.Add(socket);
            await socket.ConnectAsync(endpoint, stop);
            return socket;
        }

        async Task<JsonElement> Call(ClientWebSocket socket, string op, object data, string? rejected = null)
        {
            var reply = await GateWebSocketChecks.CallAsync(socket, op, data, stop);
            if (!reply.GetProperty("ok").GetBoolean())
            {
                var error = reply.GetProperty("error").GetString();
                if (error == rejected)
                {
                    return default;
                }
                throw new Exception($"{op} failed with {error}.");
            }
            if (rejected != null)
            {
                throw new Exception($"{op} should have failed with {rejected}.");
            }
            return reply.GetProperty("data");
        }

        var secret = Guid.NewGuid().ToString("N");
        async Task<(ClientWebSocket Main, string Id, string Version)> Register(string name)
        {
            var main = await Connect();
            await Call(main, "chat", new { action = "list", channel = "scene" }, "FailedPrecondition");
            await Call(main, "register", new { name, password = secret, requestId = "register" });
            await Call(main, "login", new { name, password = secret });
            var role = await Call(main, "createRole", new { name, requestId = "role" });
            var id = role.GetProperty("id").GetString()!;
            var admission = await Call(main, "selectRole", new { id });
            return (main, id, admission.GetProperty("version").GetString()!);
        }

        static string Scope(JsonElement page) => page.GetProperty("scope").GetString()!;
        static JsonElement Messages(JsonElement page) => page.GetProperty("messages");
        try
        {
            var a = await Register("chatA");
            var b = await Register("chatB");
            var c = await Register("chatC");
            var pm = Scope(await Call(a.Main, "chat", new { action = "list", channel = "private", recipient = b.Id }));
            await b.Main.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
            var send = new { action = "send", channel = "private", recipient = b.Id, scope = pm, requestId = "offline", text = "<你好>" };
            var first = await Call(a.Main, "chat", send);
            var retry = await Call(a.Main, "chat", send);
            if (Messages(first).GetRawText() != Messages(retry).GetRawText())
            {
                throw new Exception("Duplicate send did not return the persisted message.");
            }
            await Call(a.Main, "chat", send with { text = "changed" }, "AlreadyExists");
            await Call(a.Main, "chat", send with { requestId = "long", text = new string('x', 501) }, "InvalidArgument");
            await Call(c.Main, "chat", new { action = "list", channel = "private", recipient = a.Id, scope = pm }, "FailedPrecondition");

            var back = await Connect();
            await Call(back, "login", new { name = "chatB", password = secret });
            await Call(back, "selectRole", new { id = b.Id });
            var offline = await Call(back, "chat", new { action = "list", channel = "private", recipient = a.Id });
            if (Messages(offline).GetArrayLength() != 1 || Messages(offline)[0].GetProperty("sender").GetString() != a.Id)
            {
                throw new Exception("Offline recipient lost the authenticated sender.");
            }

            var world = Scope(await Call(a.Main, "chat", new { action = "list", channel = "scene" }));
            await Call(a.Main, "chat", new { action = "list", channel = "scene", sceneId = "123" }, "InvalidArgument");
            await Call(c.Main, "enterDungeon", new { version = c.Version, requestId = "dungeon" });
            await Call(c.Main, "chat", new { action = "list", channel = "scene", scope = world }, "FailedPrecondition");
            async Task Post(ClientWebSocket socket, string prefix)
            {
                for (int i = 0; i < 16; i++)
                {
                    await Call(socket, "chat", new { action = "send", channel = "scene", scope = world, requestId = prefix + i, text = "行 " + i });
                }
            }
            await Task.WhenAll(Post(a.Main, "a"), Post(back, "b"));
            var page = await Call(a.Main, "chat", new { action = "list", channel = "scene" });
            var rest = await Call(back, "chat", new { action = "list", channel = "scene", scope = world, after = page.GetProperty("nextCursor").GetString() });
            var numbers = Messages(page).EnumerateArray().Concat(Messages(rest).EnumerateArray())
                .Select(message => int.Parse(message.GetProperty("sequence").GetString()!)).ToArray();
            if (!page.GetProperty("hasMore").GetBoolean() || !numbers.SequenceEqual(Enumerable.Range(1, 32)))
            {
                throw new Exception("Concurrent senders lost or reordered a committed page.");
            }

            var guild = await guilds.ExecuteAsync(a.Id, new GuildCommand
            {
                Operation = GuildOperation.Create, Name = "River", RequestId = Guid.NewGuid().ToString("N")
            }, stop);
            await guilds.ExecuteAsync(b.Id, new GuildCommand { Operation = GuildOperation.Join, GuildId = guild.GuildId, RequestId = Guid.NewGuid().ToString("N") }, stop);
            if (await legacy.FindGuildIdAsync(a.Id, stop) != null)
            {
                throw new Exception("另一组的默认公会集合不应含有该角色的会籍。");
            }
            var room = Scope(await Call(back, "chat", new { action = "list", channel = "guild" }));
            await Call(a.Main, "chat", new { action = "send", channel = "guild", scope = room, requestId = "hall", text = "会内" });
            if (Messages(await Call(back, "chat", new { action = "list", channel = "guild" })).GetArrayLength() != 1)
            {
                throw new Exception("Current guild member missed its history.");
            }
            await guilds.ExecuteAsync(a.Id, new GuildCommand
            {
                Operation = GuildOperation.Remove, Target = b.Id, GuildId = guild.GuildId, RequestId = Guid.NewGuid().ToString("N")
            }, stop);
            await Call(back, "chat", new { action = "list", channel = "guild", scope = room }, "PermissionDenied");
            await Call(back, "chat", new { action = "send", channel = "guild", scope = room, requestId = "stale", text = "旧频道" }, "PermissionDenied");
        }
        finally
        {
            foreach (var socket in sockets)
            {
                if (socket.State == WebSocketState.Open && !stop.IsCancellationRequested)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
                }
                socket.Dispose();
            }
        }
    }
}
