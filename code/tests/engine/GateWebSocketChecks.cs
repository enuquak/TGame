using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using System.Net.WebSockets;
using System.Text.Json;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Gate;

internal static class GateWebSocketChecks
{
    private const string WorldVersion = "90071992547409931235";
    private const string DungeonVersion = "90071992547409931234";
    private const string ReturnVersion = "90071992547409931236";

    internal static async Task RunAsync(CancellationToken stop)
    {
        await FarmSceneChecks.RunAsync(stop);
        var clock = new GateClock();
        var backend = new ControlledBackend();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UseWebSockets();
        new GateWebSockets(backend, app.Services.GetRequiredService<IMeterFactory>(), clock).MapGateEndpoints(app);
        await app.StartAsync(stop);
        var address = new Uri(app.Urls.Single());
        async Task<ClientWebSocket> Connect(string path)
        {
            var socket = new ClientWebSocket();
            await socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = "/play/" + path }.Uri, stop);
            return socket;
        }

        async Task<JsonElement> Ok(ClientWebSocket socket, string op, object data)
        {
            var reply = await CallAsync(socket, op, data, stop);
            Check(reply.GetProperty("ok").GetBoolean(), op);
            return reply.GetProperty("data");
        }

        async Task Reject(ClientWebSocket socket, string op, object data, StatusCode code)
        {
            var reply = await CallAsync(socket, op, data, stop);
            Check(!reply.GetProperty("ok").GetBoolean() && reply.GetProperty("error").GetString() == code.ToString(), op);
        }

        using var main = await Connect("main");
        using var scene = await Connect("scene");
        await Reject(main, GateOperation.Activities, new { }, StatusCode.FailedPrecondition);
        await Reject(scene, "snapshot", new { }, StatusCode.FailedPrecondition);
        await Reject(scene, "attach", new { ticket = "invalid" }, StatusCode.Unauthenticated);
        await Reject(main, "friends", new { action = "list" }, StatusCode.FailedPrecondition);
        var credentials = new { name = "tester", password = Guid.NewGuid().ToString() };
        var registered = await Ok(main, "register", new { credentials.name, credentials.password, requestId = "register-1" });
        Check(registered.GetProperty("accountId").GetString() == "account", "register");
        var authenticated = await Ok(main, "login", credentials);
        Check(authenticated.GetProperty("roles").GetArrayLength() == 0, "roles");
        var role = await Ok(main, "createRole", new { name = "Tester", requestId = "create-1" });
        Check(role.GetProperty("name").GetString() == "Tester", "role display name");
        var select = new { id = role.GetProperty("id").GetString() };
        await Reject(main, "selectRole", new { id = "foreign-role" }, StatusCode.PermissionDenied);
        await Reject(main, "selectRole", select, StatusCode.Unavailable);
        await Reject(main, "selectRole", new { id = "other" }, StatusCode.FailedPrecondition);
        await Reject(main, "selectRole", select, StatusCode.Unavailable);
        var world = await Ok(main, "selectRole", select);
        await Reject(main, "friends", new { action = "list", owner = "other" }, StatusCode.InvalidArgument);
        await Reject(main, "friends", new { action = "unrecognized" }, StatusCode.InvalidArgument);
        var friends = await Ok(main, "friends", new { action = "list" });
        var entry = friends.GetProperty("entries")[0];
        Check(entry.GetProperty("status").GetString() == "Pending" && entry.GetProperty("incoming").GetBoolean(), "friend row");
        foreach (var action in new[] { "inspect", "apply", "accept", "reject", "remove" })
        {
            await Ok(main, "friends", new { action, otherId = "20", applicationId = "original", applyToken = "closed" });
        }
        var board = await Ok(main, GateOperation.Activities, new { season = "gather/trial" });
        Check(board.GetProperty("owner").GetString() == world.GetProperty("baseId").GetString(), "activity owner");
        Check(board.GetProperty("seasons")[0].GetProperty("phase").GetString() == "Open", "activity phase");
        await Reject(main, GateOperation.Activities, new { score = 500 }, StatusCode.InvalidArgument);
        await Reject(main, GateOperation.Activities, new { owner = "other" }, StatusCode.InvalidArgument);
        var firstTicket = world.GetProperty("ticket").GetString();
        Check(backend.Handoffs == 2 && backend.Entries == 2, "handoff retry");
        Check(world.GetProperty("version").GetString() == WorldVersion && world.GetProperty("kind").GetString() == "World", "world receipt");
        var entrance = world.GetProperty("travelPoint");
        Check(entrance.GetProperty("x").GetInt32() == -1 && entrance.GetProperty("y").GetInt32() == 3 &&
            world.GetProperty("interactionRadius").GetInt32() == 2, "configured entrance");
        Check(!world.TryGetProperty("sceneHost", out _), "server route leaked");
        var snapshot = await Ok(scene, "attach", new { ticket = firstTicket });
        Check(world.GetProperty("farmPoint").GetProperty("x").GetInt32() == 2, "farm admission");
        await Reject(main, GateOperation.Farm, new { action = "read", version = WorldVersion }, StatusCode.FailedPrecondition);
        await Reject(scene, GateOperation.Farm, new { action = "read", version = DungeonVersion }, StatusCode.FailedPrecondition);
        await Reject(scene, GateOperation.Farm, new { action = "buy", version = WorldVersion, price = 1 }, StatusCode.InvalidArgument);
        var farm = await Ok(scene, GateOperation.Farm, new { action = "read", version = WorldVersion });
        Check(farm.GetProperty("revision").GetInt64() == 7 && farm.GetProperty("version").GetString() == WorldVersion, "farm JSON");
        await Ok(scene, GateOperation.Farm, new { action = "plant", version = WorldVersion, requestId = "plant-1",
            plot = 2, crop = "river_radish", expectedRevision = 7 });
        await Ok(scene, GateOperation.Farm, new { action = "put-jar", version = WorldVersion, requestId = "jar-1",
            crop = "river_radish", expectedRevision = 7 });
        await Ok(scene, GateOperation.Farm, new { action = "collect-jar", version = WorldVersion, requestId = "jar-2", expectedRevision = 8 });
        await Ok(scene, GateOperation.Farm, new { action = "ship-jar", version = WorldVersion, requestId = "jar-3",
            crop = "river_radish", quantity = 2, expectedRevision = 9 });
        await Ok(scene, GateOperation.Farm, new { action = "cook", version = WorldVersion, requestId = "cook-1",
            crop = "bean_omelet", expectedRevision = 10 });
        await Reject(scene, GateOperation.Farm, new { action = "eat", version = WorldVersion }, StatusCode.FailedPrecondition);
        Check(snapshot.GetProperty("selfId").GetString() == "soul", "attached soul");
        await Reject(scene, "snapshot", new { entityId = "other" }, StatusCode.InvalidArgument);
        await Reject(scene, "callPeer", new { }, StatusCode.FailedPrecondition);
        await Ok(scene, "snapshot", new { });
        await Reject(scene, "move", new { dx = 2, dy = 0, sequence = 1, version = WorldVersion }, StatusCode.InvalidArgument);
        await Reject(scene, "move", new { dx = 1, dy = 0, sequence = 1, version = 9 }, StatusCode.InvalidArgument);
        var movement = new { dx = 1, dy = 0, sequence = 1, version = WorldVersion };
        clock.Advance(TimeSpan.FromSeconds(3));
        var moved = await Ok(scene, "move", movement);
        Check(moved.GetProperty("entities")[0].GetProperty("x").GetDouble() == 1, "bounded server movement");
        await Reject(scene, "move", movement, StatusCode.FailedPrecondition);

        using var resumed = await Connect("scene");
        await Ok(resumed, "attach", new { ticket = firstTicket });
        await ExpectClosedAsync(scene, stop);
        await Reject(resumed, "move", movement, StatusCode.FailedPrecondition);
        var stationary = await Ok(resumed, "move", new { dx = 1, dy = 0, sequence = 2, version = WorldVersion });
        Check(stationary.GetProperty("entities")[0].GetProperty("x").GetDouble() == 1, "same tick movement");

        clock.Advance(TimeSpan.FromMinutes(2));
        using var next = await Connect("scene");
        await Reject(next, "attach", new { ticket = firstTicket }, StatusCode.Unauthenticated);
        var refreshed = await Ok(main, "selectRole", select);
        var refreshedTicket = refreshed.GetProperty("ticket").GetString();
        Check(firstTicket != refreshedTicket, "ticket renewal");
        await Ok(next, "attach", new { ticket = refreshedTicket });
        var enter = new { version = WorldVersion, requestId = "enter-1" };
        await Reject(main, "enterDungeon", enter, StatusCode.Unavailable);
        await Reject(main, "selectRole", select, StatusCode.FailedPrecondition);
        await ExpectClosedAsync(next, stop);
        var dungeon = await Ok(main, "enterDungeon", enter);
        Check(!dungeon.TryGetProperty("farmPoint", out _), "Dungeon farm point");
        var replay = await Ok(main, "enterDungeon", enter);
        Check(dungeon.GetRawText() == replay.GetRawText() && backend.Changes == 2, "change receipt replay");
        var exit = dungeon.GetProperty("travelPoint");
        Check(exit.GetProperty("x").GetInt32() == 0 && exit.GetProperty("y").GetInt32() == 0, "configured exit");
        Check(dungeon.GetProperty("version").GetString() == DungeonVersion, "opaque version");
        await Reject(main, "enterDungeon", new { version = WorldVersion, requestId = "different" }, StatusCode.FailedPrecondition);
        using var current = await Connect("scene");
        await Reject(current, "attach", new { ticket = refreshedTicket }, StatusCode.Unauthenticated);
        await Ok(current, "attach", new { ticket = dungeon.GetProperty("ticket").GetString() });
        await Ok(current, GateOperation.Farm, new { action = "read-meals", version = DungeonVersion });
        await Ok(current, GateOperation.Farm, new { action = "eat", version = DungeonVersion, requestId = "eat-1",
            crop = "bean_omelet", expectedRevision = 11 });
        await Reject(current, GateOperation.Farm, new { action = "cook", version = DungeonVersion }, StatusCode.FailedPrecondition);
        await Reject(current, "move", movement, StatusCode.FailedPrecondition);
        var returned = await Ok(main, "exitDungeon", new { version = DungeonVersion, requestId = "exit-1" });
        Check(returned.GetProperty("version").GetString() == ReturnVersion, "return to world");
        var finalTicket = returned.GetProperty("ticket").GetString();
        using var final = await Connect("scene");
        await Ok(final, "attach", new { ticket = finalTicket });
        await main.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
        await backend.Closed.Task.WaitAsync(stop);
        await ExpectClosedAsync(final, stop);
        using var orphan = await Connect("scene");
        await Reject(orphan, "attach", new { ticket = finalTicket }, StatusCode.Unauthenticated);
        await orphan.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
        await app.StopAsync(stop);
    }

    internal static async Task<JsonElement> CallAsync(ClientWebSocket socket, string op, object data, CancellationToken stop)
    {
        var id = Guid.NewGuid().ToString("N");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id, op, data });
        await socket.SendAsync(bytes.AsMemory(0, 3), WebSocketMessageType.Text, false, stop);
        await socket.SendAsync(bytes.AsMemory(3), WebSocketMessageType.Text, true, stop);
        var buffer = new byte[4096];
        using var response = new MemoryStream();
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(buffer.AsMemory(), stop);
            Check(frame.MessageType == WebSocketMessageType.Text, "text reply");
            Check(response.Length + frame.Count <= 1024 * 1024, "bounded response");
            response.Write(buffer.AsSpan(0, frame.Count));
        }
        while (!frame.EndOfMessage);

        using var document = JsonDocument.Parse(response.ToArray());
        var reply = document.RootElement;
        Check(reply.GetProperty("id").GetString() == id, "reply correlation");
        return reply.Clone();
    }

    private static async Task ExpectClosedAsync(ClientWebSocket socket, CancellationToken stop)
    {
        try
        {
            var frame = await socket.ReceiveAsync(new byte[32].AsMemory(), stop);
            Check(frame.MessageType == WebSocketMessageType.Close, "scene connection revoked");
        }
        catch (WebSocketException)
        {
            // 撤销可能直接中断底层传输。
        }
    }

    private static void Check(bool condition, string operation)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Gate check failed: {operation}");
        }
    }

    private sealed class GateClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref ticks, elapsed.Ticks);
    }

    private sealed class ControlledBackend : IGatePlayerBackend, IGateFriends, IGateActivities, IGateFarm
    {
        private static readonly PeerIdentity LoginHost = new(new ServerProcess(ProcessType.LoginSvr, 1).Name, 1);
        private static readonly PeerIdentity BaseHost = new(new ServerProcess(ProcessType.BaseSvr, 1).Name, 1);
        private static readonly PeerIdentity SceneHost = new(new ServerProcess(ProcessType.SceneSvr, 1).Name, 1);
        private readonly GatePlayer player = new("role", "base", "soul", BaseHost);
        private Guid session;
        private double x;
        internal int Handoffs;
        internal int Entries;
        internal int Changes;
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<FarmResult> UseFarmAsync(GateSceneCall scene, FarmCommand command, CancellationToken stop)
        {
            Check(scene.SessionId == session && scene.Player == player, "farm session");
            var expected = command.RequestId switch
            {
                "" when scene.Destination.Kind == SceneKind.Dungeon => new FarmCommand { Operation = FarmOperation.ReadMeals },
                "cook-1" => new FarmCommand { Operation = FarmOperation.Cook, Crop = "bean_omelet", ExpectedRevision = 10 },
                "eat-1" => new FarmCommand { Operation = FarmOperation.Eat, Crop = "bean_omelet", ExpectedRevision = 11 },
                "" => new FarmCommand { Operation = FarmOperation.Read },
                "plant-1" => new FarmCommand { Operation = FarmOperation.Plant, Plot = 2, Crop = "river_radish", ExpectedRevision = 7 },
                "jar-1" => new FarmCommand { Operation = FarmOperation.JarStart, Crop = "river_radish", ExpectedRevision = 7 },
                "jar-2" => new FarmCommand { Operation = FarmOperation.JarCollect, ExpectedRevision = 8 },
                "jar-3" => new FarmCommand { Operation = FarmOperation.JarShip, Crop = "river_radish", Quantity = 2, ExpectedRevision = 9 },
                _ => throw new Exception("Unknown farm request ID.")
            };
            expected.RequestId = command.RequestId;
            Check(command.Equals(expected), "farm command fields");
            return Task.FromResult(new FarmResult { BaseId = player.BaseId, SceneId = scene.Destination.SceneId,
                Version = scene.Destination.Version, Revision = 7 });
        }

        public Task<FriendResult> FriendsAsync(Guid sessionId, GatePlayer actor, FriendCommand command, CancellationToken stop)
        {
            Check(sessionId == session && actor == player, "friend session identity");
            if (command.Operation != FriendOperation.List)
            {
                Check(command.OtherId == "20" && command.ApplicationId == "original" && command.ApplyToken == "closed",
                    "friend command generation");
            }
            var result = new FriendResult();
            result.Entries.Add(new FriendEntry
            {
                OtherId = "20", ApplicationId = "original", OtherName = "松露", Status = FriendStatus.Pending, Incoming = true
            });
            return Task.FromResult(result);
        }

        public Task<GateLogin> OpenLoginAsync(Guid sessionId, CancellationToken stop)
        {
            session = sessionId;
            return Task.FromResult(new GateLogin(session, LoginHost));
        }

        public Task<string> RegisterAsync(GateLogin login, string name, string password, string requestId, CancellationToken stop)
        {
            Check(login == new GateLogin(session, LoginHost) && requestId == "register-1", "register route");
            return Task.FromResult("account");
        }

        public Task<GateAccount> LoginAsync(GateLogin login, string name, string password, CancellationToken stop)
            => Task.FromResult(new GateAccount("account", []));

        public Task<GateRole> CreateRoleAsync(GateLogin login, string accountId, string name, string requestId, CancellationToken stop)
        {
            Check(accountId == "account" && requestId == "create-1", "account scope");
            return Task.FromResult(new GateRole(player.RoleId, name));
        }

        public Task<GatePlayer> HandoffAfterUnloadStartedAsync(GateLogin login, string accountId, string roleId, CancellationToken stop)
        {
            Check(login.SessionId == session && accountId == "account" && roleId == player.RoleId, "handoff identity");
            if (++Handoffs == 1)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "丢失移交回执"));
            }

            return Task.FromResult(player);
        }

        public Task<ActivityPage> ActivitiesAsync(Guid sessionId, GatePlayer target, ActivityQuery query, CancellationToken stop)
        {
            Check(sessionId == session && target == player, "activity control");
            var page = new ActivityPage { Season = query.Season, Owner = target.BaseId };
            page.Seasons.Add(new ActivitySeason { Key = query.Season, Phase = ActivityPhase.Open });
            return Task.FromResult(page);
        }

        public Task<GateDestination> EnterWorldAsync(Guid sessionId, GatePlayer target, CancellationToken stop)
        {
            Check(sessionId == session && Handoffs == 2 && target == player, "base route before world admission");
            if (++Entries == 1)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "丢失入场回执"));
            }

            return Task.FromResult(new GateDestination("world", WorldVersion, SceneKind.World, "World", SceneHost)
            {
                TravelPoint = new(-1, 3), FarmPoint = new(2, 1), InteractionRadius = 2
            });
        }

        public Task<GateDestination> ChangeSceneAsync(GateSceneCall current, SceneKind target, string requestId, CancellationToken stop, string partyCode = "")
        {
            Check(current.SessionId == session && current.Player == player, "change scope");
            if (++Changes == 1)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "丢失切场回执"));
            }

            if (target == SceneKind.World)
            {
                Check(current.Destination.Version == DungeonVersion && requestId == "exit-1", "exit identity");
                return Task.FromResult(new GateDestination("world", ReturnVersion, target, "World", SceneHost));
            }

            Check(current.Destination.Version == WorldVersion && requestId == "enter-1", "enter identity");
            return Task.FromResult(new GateDestination("dungeon", DungeonVersion, target, "Dungeon", SceneHost)
            {
                TravelPoint = new(0, 0), InteractionRadius = 2
            });
        }

        public Task<GateSnapshot> SnapshotAsync(GateSceneCall current, CancellationToken stop)
        {
            var dest = current.Destination;
            Check(current.SessionId == session && dest.SceneHost == SceneHost && current.Player == player, "scene route");
            return Task.FromResult(new GateSnapshot(dest.SceneId, dest.Version, dest.Kind, dest.Name, player.SoulId,
                [new GateSceneEntity(player.SoulId, "player", "Tester", x, 0)]));
        }

        public Task<GateSnapshot> MoveAsync(GateSceneCall current, GateMove move, CancellationToken stop)
        {
            const double speed = 4;
            x += speed * move.Elapsed.TotalSeconds * move.Dx;
            return SnapshotAsync(current, stop);
        }

        public Task CloseSessionAsync(Guid sessionId, CancellationToken stop)
        {
            Check(sessionId == session, "cleanup identity");
            Closed.SetResult();
            return Task.CompletedTask;
        }
    }
}
