using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TGame;
using TGame.Server;
using TGame.Server.Engine;
using TGame.Server.Gate;
using TGame.Server.Logic;

internal static class BrowserHost
{
    internal static async Task RunAsync(string? webRoot, int seconds, bool checkClient = false,
        ServerConfiguration? database = null)
    {
        var publishedRoot = Path.GetFullPath(webRoot ?? GateWebSockets.ClientPublishRoot);
        bool desktop = webRoot == null && !checkClient;
        if (!desktop && (seconds is < 1 or > 600 || !File.Exists(Path.Combine(publishedRoot, "_framework", "blazor.webassembly.js"))))
        {
            throw new ArgumentException("Expected the published Blazor wwwroot and a duration of 1–600 seconds.");
        }

        using var deadline = new CancellationTokenSource(desktop ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(seconds));
        var config = database ?? TestNodes.LoadConfiguration();
        if (desktop && database == null && config.Mongo?.PasswordVariables.Dbmgr is { Length: > 0 } variable)
        {
            // 本机试玩只用内存账号和存档，禁止沿用父进程的数据库凭据。
            Environment.SetEnvironmentVariable(variable, null);
        }
        await using var shared = new TestServices();
        await shared.Ids.InitializeAsync(deadline.Token);
        var directory = new ConfiguredSceneChecks.MemoryDirectory();
        var roles = new[] { ProcessType.RouterSvr, ProcessType.DBMgrSvr, ProcessType.SceneSvr,
            ProcessType.BaseSvr, ProcessType.LoginSvr, ProcessType.GateSvr };
        var processes = roles.ToDictionary(type => type, type => new ServerProcess(type, 1));
        var generations = processes.Values.ToDictionary(p => p.Name, p => (long?)((int)p.Type + 1));
        var router = processes[ProcessType.RouterSvr];
        var membership = new DiscoveredProcess(router, "", generations[router.Name]!.Value);
        var roots = new Dictionary<ProcessType, ServiceProvider>();
        var links = new List<MemoryPeerConnection>();
        var workers = new List<Task>();
        using var serving = new CancellationTokenSource();
        using var transport = new CancellationTokenSource();
        try
        {
            foreach (var type in roles)
            {
                var process = processes[type];
                var services = new ServiceCollection();
                ServerServices.AddProcessServices(services, config, shared.Log);
                services.AddSingleton(process);
                services.AddSingleton(shared.Ids);
                services.AddSingleton(shared.ZooKeeper);
                services.AddSingleton<ISceneDirectory>(directory);
                services.AddSingleton<IWorldCheckpointStore>(directory.Checkpoints);
                services.AddSingleton(new RouterOwnership((name, _) => Task.FromResult(generations.GetValueOrDefault(name))));
                services.AddSingleton<IServerTimeSource, PhysicalTimeSource>();
                if (type == ProcessType.DBMgrSvr && database == null)
                {
                    services.AddSingleton<IAccountStore, MemoryAccountStore>();
                    services.AddSingleton(_ => new MongoEntityArchiveStore(new PhysicalTimeSource(), config.EntityStorage!.CollectionName,
                        new MemoryArchiveCommands().ExecuteAsync));
                }

                var root = services.BuildServiceProvider();
                roots.Add(type, root);
                var node = root.GetRequiredService<ServerNode>();
                root.GetRequiredService<LogicThread>().Start();
                ServerServices.BindProcess(root, node, config);
                if (config.Dials(type, ProcessType.RouterSvr))
                {
                    node.UpdateRouterMembership([membership]);
                }

                // 按配置拓扑连向已就绪的节点；实体归属仍经真实 Router RPC 登记。
                foreach (var target in config.GetDialTargets(type))
                {
                    var receiver = roots[target].GetRequiredService<ServerNode>();
                    links.Add(new MemoryPeerConnection(node, generations[node.Name]!.Value,
                        receiver, generations[receiver.Name]!.Value, shared.Ids.GenId(), transport.Token));
                }

                await node.FirstLinks.WaitAsync(deadline.Token);
            }

            var baseRoot = roots[ProcessType.BaseSvr];
            var loginRoot = roots[ProcessType.LoginSvr];
            var sceneRoot = roots[ProcessType.SceneSvr];
            var gateRoot = roots[ProcessType.GateSvr];
            var stop = serving.Token;
            if (database != null)
            {
                var storage = roots[ProcessType.DBMgrSvr];
                if (config.MarketCurrency != null)
                {
                    workers.Add(storage.GetRequiredService<MarketService>().RecoverAsync(stop));
                }
                workers.Add(ActivityMaintenance.RunAsync(storage.GetRequiredService<MongoAccountStore>(), shared.Log,
                    processes[ProcessType.DBMgrSvr].Role, storage.GetRequiredService<ServerClock>(), stop));
            }
            if (config.Farm?.Fair != null)
            {
                var db = roots[ProcessType.DBMgrSvr];
                workers.Add(db.GetRequiredService<MongoEntityArchiveStore>().RunFairMaintenanceAsync(
                    db.GetRequiredService<MongoAccountStore>(), shared.Log, processes[ProcessType.DBMgrSvr].Role,
                    db.GetRequiredService<ServerClock>(), stop));
            }
            workers.Add(baseRoot.GetRequiredService<ProcessSinglePoints>().RunAsync(stop));
            workers.Add(roots[ProcessType.DBMgrSvr].GetRequiredService<ProcessSinglePoints>().RunAsync(stop));
            workers.Add(baseRoot.GetRequiredService<EntityManager>().DrainPersistentOnStopAsync(config.EntityStorage!,
                processes[ProcessType.BaseSvr], shared.Log, stop));
            workers.Add(loginRoot.GetRequiredService<LoginAccounts>().ExpireAsync(stop));
            workers.Add(gateRoot.GetRequiredService<ServerGatePlayerBackend>().RetryClosuresAsync(stop));
            var scenes = sceneRoot.GetRequiredService<ConfiguredScenes>().RunAsync(stop);
            workers.Add(scenes);
            foreach (var definition in config.Scenes.Values)
            {
                var published = directory.Published.Reader.ReadAsync(deadline.Token).AsTask();
                if (await Task.WhenAny(published, scenes) == scenes)
                {
                    await scenes;
                    throw new InvalidOperationException("Scene host exited during startup.");
                }

                var (scene, location) = await published;
                Console.WriteLine($"C05_SCENE {scene.Kind} {location.SceneId} {location.EntryId}");
            }

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddGrpc();
            builder.Services.AddSingleton(gateRoot.GetRequiredService<ServerNode>());
            await using var app = builder.Build();
            var addresses = await ProcessHost.StartAsync(app, gateRoot.GetRequiredService<GateWebSockets>(), webRoot, deadline.Token);
            Console.WriteLine($"C05_URL {addresses.Browser}");
            if (checkClient)
            {
                await GateClientHostChecks.RunAsync(new Uri(addresses.Browser!), new Uri(addresses.Peer), publishedRoot, deadline.Token);
                await app.StopAsync(deadline.Token);
                return;
            }

            // 自动化通过子进程 stdin 请求正常停机；手动使用 Ctrl+C 或到期停机。
            if (Console.IsInputRedirected)
            {
                _ = Task.Run(() =>
                {
                    var command = Console.ReadLine();
                    if (command == "stop" || desktop && command == null)
                    {
                        app.Lifetime.StopApplication();
                    }
                });
            }

            using var expiry = deadline.Token.Register(app.Lifetime.StopApplication);
            var shutdown = app.WaitForShutdownAsync();
            var ended = await Task.WhenAny(workers.Append(shutdown));
            if (ended != shutdown)
            {
                await ended;
                throw new InvalidOperationException("A browser fixture worker stopped early.");
            }
            await shutdown;
        }
        finally
        {
            serving.Cancel();
            try
            {
                await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(8));
            }
            catch (OperationCanceledException) when (serving.IsCancellationRequested)
            {
            }
            finally
            {
                foreach (var link in links.AsEnumerable().Reverse())
                {
                    await link.DisposeAsync();
                }
                transport.Cancel();
                foreach (var root in roots.Values.Reverse())
                {
                    await root.DisposeAsync();
                }
            }
        }
    }
}
