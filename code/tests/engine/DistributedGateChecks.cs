using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TGame;
using TGame.Business;
using TGame.Server;
using TGame.Server.Engine;
using TGame.Server.Gate;
using TGame.Server.Logic;

internal static class DistributedGateChecks
{
    // 记录 Login 真正向 Router 发出且已确认的登记，包括随即卸载的临时实体。
    private sealed class ObservedRouters(IEntityRouters inner, ConcurrentQueue<string> registrations) : IEntityRouters
    {
        public RouterSnapshot Snapshot => inner.Snapshot;
        public bool IfCurrent(RouterSnapshot snapshot, Action action) => inner.IfCurrent(snapshot, action);

        public async Task RegisterAsync(PeerIdentity router, string entityId, string registrationId, CancellationToken stop)
        {
            await inner.RegisterAsync(router, entityId, registrationId, stop);
            registrations.Enqueue(entityId);
        }

        public Task WithdrawAsync(PeerIdentity router, string entityId, string registrationId, CancellationToken stop) =>
            inner.WithdrawAsync(router, entityId, registrationId, stop);
    }

    internal static async Task RunAsync(TestServices test, CancellationToken stop,
        ServerConfiguration? configuration = null, Func<Uri, Task>? scenario = null, GuildStore? guilds = null)
    {
        var config = configuration ?? TestNodes.LoadConfiguration();
        var directory = new ConfiguredSceneChecks.MemoryDirectory();
        var nodes = new Dictionary<ProcessType, ServerNode>();
        var roots = new Dictionary<ProcessType, ServiceProvider>();
        var generations = new Dictionary<string, long>();
        var links = new Stack<MemoryPeerConnection>();
        var registrations = new ConcurrentQueue<string>();
        var time = new PhysicalTimeSource();
        using var archives = configuration == null
            ? new MongoEntityArchiveStore(time, config.EntityStorage!.CollectionName, new MemoryArchiveCommands().ExecuteAsync)
            : new MongoEntityArchiveStore(config, config.EntityStorage!, time);
        using var sceneStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var sceneHost = Task.CompletedTask;
        try
        {
            foreach (var type in new[] { ProcessType.RouterSvr, ProcessType.SceneSvr, ProcessType.DBMgrSvr,
                ProcessType.BaseSvr, ProcessType.LoginSvr, ProcessType.GateSvr })
            {
                var process = new ServerProcess(type, 1);
                generations.Add(process.Name, generations.Count + 1);
                var services = new ServiceCollection();
                ServerServices.AddProcessServices(services, config, test.Log);
                services.AddSingleton(process);
                services.AddSingleton(test.Ids);
                services.AddSingleton(test.ZooKeeper);
                services.AddSingleton<ISceneDirectory>(directory);
                services.AddSingleton<IWorldCheckpointStore>(directory.Checkpoints);
                services.AddSingleton(new RouterOwnership((name, _) => Task.FromResult<long?>(generations[name])));
                if (configuration == null)
                {
                    services.AddSingleton<IAccountStore>(new MemoryAccountStore());
                }
                // 本机进程组不连接 ZooKeeper。活动查询与采集存档必须使用同一时钟。
                services.AddSingleton<IServerTimeSource>(time);
                services.AddSingleton(archives);
                if (guilds != null && type == ProcessType.DBMgrSvr)
                {
                    services.AddSingleton<IGuildCommands>(guilds);
                }
                if (type == ProcessType.LoginSvr)
                {
                    services.AddSingleton<IEntityRouters>(p => new ObservedRouters(p.GetRequiredService<ServerNode>(), registrations));
                }

                var root = services.BuildServiceProvider();
                roots.Add(type, root);
                var node = root.GetRequiredService<ServerNode>();
                nodes.Add(type, node);
                ServerServices.BindProcess(root, node, config);
                root.GetRequiredService<LogicThread>().Start();
            }

            var router = nodes[ProcessType.RouterSvr];
            var member = new DiscoveredProcess(ServerProcess.Parse(router.Name), "", generations[router.Name]);
            foreach (var (type, node) in nodes)
            {
                node.UpdateRouterMembership([member]);
                foreach (var (targetType, target) in nodes)
                {
                    if (config.Dials(type, targetType))
                    {
                        links.Push(new MemoryPeerConnection(node, generations[node.Name], target, generations[target.Name],
                            test.Ids.GenId(), CancellationToken.None));
                    }
                }
            }

            sceneHost = roots[ProcessType.SceneSvr].GetRequiredService<ConfiguredScenes>().RunAsync(sceneStop.Token);
            foreach (var definition in config.Scenes.Values)
            {
                await directory.Published.Reader.ReadAsync(stop);
            }

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            await using var app = builder.Build();
            app.UseWebSockets();
            roots[ProcessType.GateSvr].GetRequiredService<GateWebSockets>().MapGateEndpoints(app);
            await app.StartAsync(stop);
            var address = new Uri(app.Urls.Single());
            if (scenario != null)
            {
                await scenario(address);
            }
            else if (guilds != null)
            {
                await GuildGateChecks.RunAsync(address, guilds, stop);
            }
            else
            {
                await CheckBrowserAsync(address, nodes[ProcessType.GateSvr], roots[ProcessType.RouterSvr].GetRequiredService<RouterOwnership>(),
                    roots[ProcessType.LoginSvr], registrations, stop);
            }
            await app.StopAsync(stop);
        }
        finally
        {
            sceneStop.Cancel();
            try
            {
                await sceneHost.WaitAsync(TimeSpan.FromSeconds(4));
            }
            catch (OperationCanceledException) when (sceneHost.IsCanceled && sceneStop.IsCancellationRequested)
            {
                // 场景循环响应夹具主动停服，继续释放连接并保留场景用例的结果。
            }
            while (links.TryPop(out var link))
            {
                await link.DisposeAsync();
            }

            foreach (var root in roots.Values)
            {
                await root.DisposeAsync();
            }
        }
    }

    private static async Task CheckBrowserAsync(Uri address, ServerNode gate, RouterOwnership ownership,
        ServiceProvider loginRoot, ConcurrentQueue<string> registrations, CancellationToken stop)
    {
        async Task<ClientWebSocket> ConnectAsync(string path)
        {
            var socket = new ClientWebSocket();
            await socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = path }.Uri, stop);
            return socket;
        }

        async Task<JsonElement> CallAsync(ClientWebSocket socket, string op, object data)
        {
            var reply = await GateWebSocketChecks.CallAsync(socket, op, data, stop);
            if (!reply.GetProperty("ok").GetBoolean())
            {
                throw new InvalidOperationException($"{op} failed: {reply.GetProperty("error").GetString()}");
            }

            return reply.GetProperty("data");
        }

        var logic = loginRoot.GetRequiredService<LogicThread>();
        var entities = loginRoot.GetRequiredService<EntityManager>();
        async Task<Account> AwaitAccountAsync(int count)
        {
            while (registrations.Count < count)
            {
                await Task.Delay(5, stop);
            }

            var id = registrations.ToArray()[count - 1];
            while (true)
            {
                var entity = await logic.InvokeAsync(() => Task.FromResult(entities.Find(id)), stop);
                if (entity is Account account && (await ownership.ResolveAsync(id, stop))?.Name == loginRoot.GetRequiredService<ServerNode>().Name)
                {
                    return account;
                }

                await Task.Delay(5, stop);
            }
        }

        async Task AwaitUnloadAsync(string id)
        {
            while (await ownership.ResolveAsync(id, stop) != null ||
                await logic.InvokeAsync(() => Task.FromResult(entities.Find(id) != null), stop))
            {
                await Task.Delay(5, stop);
            }
        }

        using (var idle = await ConnectAsync("/play/main"))
        {
            var pending = await AwaitAccountAsync(1);
            if (pending.IsAuthenticated || registrations.Count != 1)
            {
                throw new Exception("提交凭据前应已登记唯一的未认证 Account。");
            }
            await idle.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
            await AwaitUnloadAsync(pending.Id);
        }

        using var main = await ConnectAsync("/play/main");
        var original = await AwaitAccountAsync(2);
        var login = new { name = "loopback", password = Guid.NewGuid().ToString("N") };
        var registered = await CallAsync(main, "register", new { login.name, login.password, requestId = "registration" });
        if (original.IsAuthenticated || registrations.Count != 2)
        {
            throw new Exception("注册应复用主连接 Account，并保持待认证状态。");
        }

        await CallAsync(main, "login", login);
        if (original.AccountId != registered.GetProperty("accountId").GetString() || registrations.Count != 2)
        {
            throw new Exception("登录应认证已打开的同一个 Account。");
        }
        var role = await CallAsync(main, "createRole", new { name = "山月", requestId = "role" });
        var select = new { id = role.GetProperty("id").GetString() };
        var loginPeer = gate.ConnectedPeers(ProcessType.LoginSvr).Single();
        var auth = new AuthenticateAccount
        {
            Credentials = new AccountCredentials { LoginName = login.name, Password = login.password },
            GateSessionId = Guid.NewGuid().ToString("N")
        };
        var open = new OpenLoginConnection { GateSessionId = auth.GateSessionId };
        var opened = await Task.WhenAll(gate.CallMemberAsync<LoginConnectionOpened>(loginPeer, open, stop),
            gate.CallMemberAsync<LoginConnectionOpened>(loginPeer, open, stop));
        var retried = await AwaitAccountAsync(3);
        if (opened.Any(reply => reply.AccountEntityId != retried.Id) || registrations.Count != 3)
        {
            throw new Exception("同一 Gate 会话重复开户只能登记一个实体。");
        }

        var first = await gate.CallMemberAsync<AuthenticatedAccount>(loginPeer, auth, stop);
        var repeated = await gate.CallMemberAsync<AuthenticatedAccount>(loginPeer, auth, stop);
        if (!first.Session.Equals(repeated.Session) || !retried.IsAuthenticated || registrations.Count != 3)
        {
            throw new InvalidOperationException("Replayed authentication opened a different Account session.");
        }

        var close = new AccountSession { GateSessionId = auth.GateSessionId };
        await gate.CallMemberAsync<Empty>(loginPeer, close, stop);
        await gate.CallMemberAsync<Empty>(loginPeer, close, stop);
        await MongoArchiveChecks.ExpectErrorAsync(() => gate.CallMemberAsync<CharacterLocation>(loginPeer,
            new SelectCharacter { Session = first.Session, PlayerId = select.id }, stop), StatusCode.Unauthenticated);

        await AwaitUnloadAsync(retried.Id);
        var admission = await CallAsync(main, "selectRole", select);
        if (await ownership.ResolveAsync(original.Id, stop) != null ||
            await logic.InvokeAsync(() => Task.FromResult(entities.Find(original.Id) != null), stop))
        {
            throw new Exception("移交完成时，原主连接的 Account 应已卸载。");
        }
        var soulId = admission.GetProperty("soulId").GetString()!;
        var version = admission.GetProperty("version").GetString()!;
        var ticket = new { ticket = admission.GetProperty("ticket").GetString() };
        var stale = new ReleaseGatePlayer
        {
            Control = new PlayerControl { PlayerId = select.id, SoulId = soulId, SessionId = Guid.NewGuid().ToString("N") },
            MayHaveEntered = true
        };
        await gate.CallMemberAsync<Empty>(gate.ConnectedPeers(ProcessType.SceneSvr).Single(), stale, stop);
        await gate.CallMemberAsync<Empty>(gate.ConnectedPeers(ProcessType.BaseSvr).Single(), stale, stop);

        var inventory = await CallAsync(main, "inventory", new { });
        if (inventory.GetProperty("inventory").GetProperty("baseId").GetString() != select.id ||
            inventory.GetProperty("catalog").GetProperty("names").GetProperty("wood").GetString() != "原木")
        {
            throw new InvalidOperationException("主通道未返回所属角色和配置目录。");
        }

        var forged = await GateWebSocketChecks.CallAsync(main, "inventory", new { ownerBaseId = select.id }, stop);
        if (forged.GetProperty("error").GetString() != nameof(StatusCode.InvalidArgument))
        {
            throw new InvalidOperationException("主通道不应接受客户端指定的角色。");
        }

        using var second = await ConnectAsync("/play/main");
        await CallAsync(second, "login", login);
        var conflict = await GateWebSocketChecks.CallAsync(second, "selectRole", select, stop);
        if (conflict.GetProperty("error").GetString() != "AlreadyExists")
        {
            throw new InvalidOperationException("Another main connection acquired this Player.");
        }

        await second.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
        using var scene = await ConnectAsync("/play/scene");
        var view = await CallAsync(scene, "attach", ticket);
        var self = view.GetProperty("entities")[0];
        if (self.GetProperty("name").GetString() != "山月" ||
            self.GetProperty("id").GetString() != soulId ||
            self.GetProperty("kind").GetString() != "player")
        {
            throw new InvalidOperationException("Scene identity mismatch.");
        }

        var afterFrame = view.GetProperty("frame").GetInt64();
        var moved = await CallAsync(scene, "move", new { dx = 1, dy = 0, sequence = 1, version, afterFrame });
        if (afterFrame == 0 || moved.GetProperty("baseFrame").GetInt64() != afterFrame ||
            moved.GetProperty("entities")[0].GetProperty("x").GetDouble() <= self.GetProperty("x").GetDouble())
        {
            throw new InvalidOperationException("Scene did not move the controlled Soul.");
        }

        using var resumed = await ConnectAsync("/play/scene");
        var current = await CallAsync(resumed, "attach", ticket);
        if (current.GetProperty("lastSequence").GetInt64() != 1 ||
            current.GetProperty("baseFrame").GetInt64() != 0 ||
            current.GetProperty("entities")[0].GetProperty("id").GetString() != soulId)
        {
            throw new InvalidOperationException("Reattach lost the acknowledged input sequence.");
        }

        await DistributedInteractionChecks.HarvestAsync(main, resumed, current, version, CallAsync, stop);
        await DistributedInteractionChecks.TalkAsync(resumed, current, version, CallAsync, stop);
        await DistributedInteractionChecks.CompleteQuestAsync(main, resumed, current, version, CallAsync, stop);
        await DistributedInteractionChecks.AttackAsync(resumed, version, CallAsync, stop);

        await MongoArchiveChecks.ExpectErrorAsync(() => gate.CallMemberAsync<InteractionResult>(
            gate.ConnectedPeers(ProcessType.SceneSvr).Single(), new InteractWithTarget
            {
                Control = stale.Control, SceneId = admission.GetProperty("sceneId").GetString(), Version = version,
                TargetId = soulId, RequestId = "foreign-session"
            }, stop), StatusCode.PermissionDenied);

        var transition = new { version, requestId = "visit" };
        var entered = await CallAsync(main, "enterDungeon", transition);
        var replay = await CallAsync(main, "enterDungeon", transition);
        if (entered.GetRawText() != replay.GetRawText() || entered.GetProperty("version").GetString() == version)
        {
            throw new InvalidOperationException("Transition replay mismatch.");
        }

        await main.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
        while (await ownership.ResolveAsync(soulId, stop) != null || await ownership.ResolveAsync(select.id!, stop) != null)
        {
            await Task.Delay(10, stop);
        }

        // 模拟 Gate 退出、未能送达 close；推进同一扫描入口，不等待实际十分钟。
        var abandoned = new OpenLoginConnection { GateSessionId = Guid.NewGuid().ToString("N") };
        var idleAccount = await gate.CallMemberAsync<LoginConnectionOpened>(loginPeer, abandoned, stop);
        await loginRoot.GetRequiredService<LoginAccounts>().ExpireBeforeAsync(DateTimeOffset.UtcNow + Account.SessionLifetime);
        await AwaitUnloadAsync(idleAccount.AccountEntityId);
        await gate.CallMemberAsync<Empty>(loginPeer, new AccountSession { GateSessionId = abandoned.GateSessionId }, stop);


        using var restored = await ConnectAsync("/play/main");
        await CallAsync(restored, "login", login);
        var reselected = await CallAsync(restored, "selectRole", select);
        var saved = await CallAsync(restored, "inventory", new { });
        var stack = saved.GetProperty("inventory").GetProperty("items").EnumerateArray().Single(item => item.GetProperty("itemId").GetString() == "grass");
        if (stack.GetProperty("itemId").GetString() != "grass" || stack.GetProperty("quantity").GetInt64() != 1)
        {
            throw new Exception("卸载角色后没有恢复唯一的采集产出。");
        }

        var restoredQuests = await CallAsync(restored, "quests", new { });
        DistributedInteractionChecks.AssertGuide(restoredQuests, true);
        if (TestNodes.LoadConfiguration().DefaultDungeon!.Access == DungeonAccess.Private)
        {
            async Task<JsonElement> Travel(string op, JsonElement from) => await CallAsync(restored, op, new
            {
                version = from.GetProperty("version").GetString(), requestId = Guid.NewGuid().ToString("N")
            });

            var recovered = await Travel("enterDungeon", reselected);
            if (recovered.GetProperty("sceneId").GetString() != entered.GetProperty("sceneId").GetString())
            {
                throw new Exception("断线后重选同一角色未恢复原挑战。");
            }
            var world = await Travel("exitDungeon", recovered);
            var fresh = await Travel("enterDungeon", world);
            using var game = await ConnectAsync("/play/scene");
            var freshFrame = await CallAsync(game, "attach", new { ticket = fresh.GetProperty("ticket").GetString() });
            var challenge = freshFrame.GetProperty("encounter");
            if (fresh.GetProperty("sceneId").GetString() == recovered.GetProperty("sceneId").GetString() ||
                challenge.GetProperty("challengeId").GetString() != fresh.GetProperty("sceneId").GetString() ||
                challenge.GetProperty("wave").GetInt32() != 1 ||
                challenge.GetProperty("completed").GetBoolean())
            {
                throw new Exception("重新挑战未获新实例、有效票据与首波。");
            }

            using var partner = await ConnectAsync("/play/main");
            var password = Guid.NewGuid().ToString("N");
            await CallAsync(partner, "register", new { name = "partner", password, requestId = "new" });
            await CallAsync(partner, "login", new { name = "partner", password });
            var friend = await CallAsync(partner, "createRole", new { name = "秋叶", requestId = "friend" });
            var arrival = await CallAsync(partner, "selectRole", new { id = friend.GetProperty("id") });
            var joined = await CallAsync(partner, "enterDungeon", new
            {
                version = arrival.GetProperty("version"), requestId = "join",
                partyCode = freshFrame.GetProperty("combat").GetProperty("partyCode")
            });
            using var shared = await ConnectAsync("/play/scene");
            var frame = await CallAsync(shared, "attach", new { ticket = joined.GetProperty("ticket") });
            var party = frame.GetProperty("combat");
            if (joined.GetProperty("sceneId").GetString() != fresh.GetProperty("sceneId").GetString() ||
                party.GetProperty("partySize").GetInt32() != 2 ||
                party.TryGetProperty("partyCode", out _))
            {
                throw new Exception("两条独立会话未进入同一副本，或向队友泄露了邀请。");
            }
            await partner.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
        }
        await restored.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
    }
}
