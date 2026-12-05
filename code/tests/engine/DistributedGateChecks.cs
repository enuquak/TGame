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
    internal static async Task RunAsync(TestServices test, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var directory = new ConfiguredSceneChecks.MemoryDirectory();
        var nodes = new Dictionary<ProcessType, ServerNode>();
        var roots = new Dictionary<ProcessType, ServiceProvider>();
        var generations = new Dictionary<string, long>();
        var links = new Stack<MemoryPeerConnection>();
        var memory = new MemoryArchiveCommands();
        using var archives = new MongoEntityArchiveStore(config.EntityStorage!.CollectionName, memory.ExecuteAsync);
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
                services.AddSingleton(new RouterOwnership((name, _) => Task.FromResult<long?>(generations[name])));
                services.AddSingleton<IAccountStore>(new MemoryAccountStore());
                services.AddSingleton(archives);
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
                            test.Ids.GenId(), stop));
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
            await CheckBrowserAsync(new Uri(app.Urls.Single()), nodes[ProcessType.GateSvr],
                roots[ProcessType.RouterSvr].GetRequiredService<RouterOwnership>(), stop);
            await app.StopAsync(stop);
        }
        finally
        {
            sceneStop.Cancel();
            await sceneHost;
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

    private static async Task CheckBrowserAsync(Uri address, ServerNode gate, RouterOwnership ownership, CancellationToken stop)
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

        using var main = await ConnectAsync("/play/main");
        var login = new { name = "loopback", password = Guid.NewGuid().ToString("N") };
        await CallAsync(main, "register", new { login.name, login.password, requestId = "registration" });
        await CallAsync(main, "login", login);
        var role = await CallAsync(main, "createRole", new { name = "山月", requestId = "role" });
        var select = new { id = role.GetProperty("id").GetString() };
        var loginPeer = gate.ConnectedPeers(ProcessType.LoginSvr).Single();
        var auth = new AuthenticateAccount
        {
            Credentials = new AccountCredentials { LoginName = login.name, Password = login.password },
            GateSessionId = Guid.NewGuid().ToString("N")
        };
        var first = await gate.CallMemberAsync<AuthenticatedAccount>(loginPeer, auth, stop);
        var repeated = await gate.CallMemberAsync<AuthenticatedAccount>(loginPeer, auth, stop);
        if (!first.Session.Equals(repeated.Session))
        {
            throw new InvalidOperationException("Replayed authentication opened a different Account session.");
        }

        var close = new AccountSession { GateSessionId = auth.GateSessionId };
        await gate.CallMemberAsync<Empty>(loginPeer, close, stop);
        await gate.CallMemberAsync<Empty>(loginPeer, close, stop);
        await MongoArchiveChecks.ExpectErrorAsync(() => gate.CallMemberAsync<CharacterLocation>(loginPeer,
            new SelectCharacter { Session = first.Session, PlayerId = select.id }, stop), StatusCode.Unauthenticated);

        var admission = await CallAsync(main, "selectRole", select);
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

        var moved = await CallAsync(scene, "move", new { dx = 1, dy = 0, sequence = 1, version });
        if (moved.GetProperty("entities")[0].GetProperty("x").GetDouble() <= self.GetProperty("x").GetDouble())
        {
            throw new InvalidOperationException("Scene did not move the controlled Soul.");
        }

        using var resumed = await ConnectAsync("/play/scene");
        var current = await CallAsync(resumed, "attach", ticket);
        if (current.GetProperty("lastSequence").GetInt64() != 1)
        {
            throw new InvalidOperationException("Reattach lost the acknowledged input sequence.");
        }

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
    }
}
