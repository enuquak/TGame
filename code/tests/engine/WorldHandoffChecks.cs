using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using TGame;
using TGame.Business;
using TGame.Server;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class WorldHandoffChecks
{
    internal static async Task RunAsync(TestServices test, CancellationToken stop, bool coordinator = false)
    {
        var directory = new ConfiguredSceneChecks.MemoryDirectory();
        var config = Configuration();
        var router = new ServerProcess(ProcessType.RouterSvr, 1);
        var anchor = new ServerProcess(ProcessType.SceneSvr, 1);
        var worker = new ServerProcess(ProcessType.SceneSvr, 2);
        var gate = new ServerProcess(ProcessType.GateSvr, 1);
        var gm = new ServerProcess(ProcessType.GMSvr, 1);
        var coordinatorDirectory = new WorldCoordinatorChecks.DelayedDirectory(directory);
        var roots = new Dictionary<ServerProcess, ServiceProvider>();
        var links = new Stack<MemoryPeerConnection>();
        var generations = new Dictionary<string, long>();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Task running = Task.CompletedTask;
        ServerNode Node(ServerProcess p) => roots[p].GetRequiredService<ServerNode>();
        WorldBlockTransport Transport(ServerProcess p) => roots[p].GetRequiredService<WorldBlockTransport>();
        try
        {
            await test.Ids.InitializeAsync(stop);
            var processes = new List<ServerProcess> { router, anchor, worker, gate };
            if (coordinator)
            {
                processes.Add(gm);
            }
            foreach (var process in processes)
            {
                generations.Add(process.Name, generations.Count + 1);
                var services = new ServiceCollection();
                ServerServices.AddProcessServices(services, config, test.Log);
                services.AddSingleton(process);
                services.AddSingleton(test.Ids);
                services.AddSingleton(test.ZooKeeper);
                services.AddSingleton<ISceneDirectory>(directory);
                if (coordinator && process == worker)
                {
                    services.AddSingleton(p => ActivatorUtilities.CreateInstance<WorldCoordinatorRpc>(p, coordinatorDirectory));
                }
                services.AddSingleton(new RouterOwnership((name, _) => Task.FromResult<long?>(generations[name])));
                var root = services.BuildServiceProvider();
                roots.Add(process, root);
                root.GetRequiredService<LogicThread>().Start();
                ServerServices.BindProcess(root, Node(process), config);
                Node(process).UpdateRouterMembership([new DiscoveredProcess(router, "", generations[router.Name])]);
            }
            void Connect(ServerProcess source, ServerProcess target) => links.Push(new MemoryPeerConnection(Node(source),
                generations[source.Name], Node(target), generations[target.Name], test.Ids.GenId(), CancellationToken.None));
            Connect(anchor, router);
            Connect(worker, router);
            Connect(gate, anchor);
            if (coordinator)
            {
                Connect(gm, router);
            }

            running = roots[anchor].GetRequiredService<ConfiguredScenes>().RunAsync(lifetime.Token);
            var (definition, location) = await directory.Published.Reader.ReadAsync(stop);
            var rootScene = roots[anchor];
            var entities = rootScene.GetRequiredService<EntityManager>();
            var logic = rootScene.GetRequiredService<LogicThread>();
            var scene = await logic.InvokeAsync(() => Task.FromResult(rootScene.GetRequiredService<SceneInstances>().Find(location.SceneId)!), stop);
            var gatePeer = new PeerIdentity(gate.Name, generations[gate.Name]);

            Task<(PlayerControl Control, string Version)> Player(int x) => logic.InvokeAsync(async () =>
            {
                var soul = await entities.CreateAsync(id => new PlayerSoul(id, test.Ids.GenId(), logic, test.Ids), stop);
                var control = new PlayerControl { PlayerId = soul.BaseId, SoulId = soul.Id, SessionId = Guid.NewGuid().ToString("N") };
                soul.EnterScene(scene, PlayerControlIdentity.ControllerId(gatePeer, control), soul.Id);
                await soul.Visit.ReportPositionAsync(soul.Visit.Version, _ => Task.FromResult((x, 0)), stop);
                return (control, soul.Visit.Version);
            }, stop);
            var left = await Player(-1);
            var right = await Player(0);
            Task<SceneView> View((PlayerControl Control, string Version) player) => Node(gate).CallPeerAsync<SceneView>(
                anchor.Name, new GetSceneView { SoulId = player.Control.SoulId, SceneId = scene.Id, Version = player.Version }, stop);

            SceneView remote;
            do
            {
                await Task.Delay(25, stop);
                remote = await View(right);
            } while (remote.BlockHost != worker.Name || remote.BlockEpoch < 2);

            var point = (SceneSinglePoint)scene.Entry!;
            WorldCoordinatorChecks? checks = null;
            if (coordinator)
            {
                checks = new WorldCoordinatorChecks(roots[gm], roots[anchor], roots[worker], definition, location,
                    worker, coordinatorDirectory, generations[worker.Name]);
                await checks.MoveOutAsync(stop);
            }
            var key = new WorldBlockKey { World = definition.Name, SceneId = scene.Id,
                EntryId = location.EntryId, Block = remote.BlockId, Epoch = remote.BlockEpoch };
            var fish = remote.Entities.Single(actor => actor.Kind == "fish");
            var leftView = await View(left);
            if (leftView.BlockHost != anchor.Name || !leftView.Entities.Any(actor => actor.Id == right.Control.SoulId))
            {
                throw new Exception("Boundary observer lost its remote neighbor.");
            }

            var movement = new MoveScenePlayer { SoulId = left.Control.SoulId, Version = left.Version, SceneId = scene.Id, Sequence = 1, Dx = 1 };
            var moved = await Node(gate).CallPeerAsync<SceneView>(anchor.Name, movement, stop);
            if (moved.BlockHost != worker.Name || moved.Entities.Single(actor => actor.Id == left.Control.SoulId).X != 0)
            {
                throw new Exception("Cross-block move changed the logical scene or missed its new authority.");
            }

            await logic.InvokeAsync(() =>
            {
                var resource = (SceneResource)scene.FindMember(fish.Id)!;
                var actor = (PlayerSoul)scene.FindMember(right.Control.SoulId)!;
                try
                {
                    point.ReserveHarvest(actor, resource, "old-writer");
                    throw new Exception("Old host accepted a local write.");
                }
                catch (RpcException error) when (error.StatusCode == StatusCode.FailedPrecondition) { }
                return Task.CompletedTask;
            }, stop);

            async Task<InteractionResult?> Gather((PlayerControl Control, string Version) player, string request)
            {
                try
                {
                    return await Node(gate).CallPeerAsync<InteractionResult>(anchor.Name, new InteractWithTarget
                    {
                        Control = player.Control, Version = player.Version, SceneId = scene.Id, TargetId = fish.Id, RequestId = request
                    }, stop);
                }
                catch (RpcException error) when (error.StatusCode == StatusCode.ResourceExhausted)
                {
                    return null;
                }
            }
            var both = await Task.WhenAll(Gather(left, "left"), Gather(right, "right"));
            var winner = both.Single(result => result != null)!;
            var replay = both[0] == null ? await Gather(right, "right") : await Gather(left, "left");
            if (winner.Harvest.SettlementId.Length == 0 || replay?.Harvest.SettlementId != winner.Harvest.SettlementId)
            {
                throw new Exception("Duplicate harvest did not retain its settlement.");
            }

            var world = Transport(anchor);
            var generation = generations[worker.Name];
            var stock = await world.SendAsync(worker.Name, generation, new WorldBlockCall { Key = key, Read = true }, stop);
            if (stock.Image.Stocks[fish.Id].Remaining != 0 || stock.Image.Grants.Values.Count(g => g.Settlement.Length > 0) != 1)
            {
                throw new Exception("Expected one authoritative deduction and one grant.");
            }
            var spare = key.Clone();
            if (checks != null)
            {
                await checks.ReturnAsync(stop);
            }
            spare.Block += 100;
            await Reject(StatusCode.ResourceExhausted, () => world.SendAsync(worker.Name, generation,
                new WorldBlockCall { Key = spare, Install = new WorldBlockImage() }, stop));
            var dungeon = key.Clone();
            dungeon.World = "FirstDungeon";
            await Reject(StatusCode.FailedPrecondition, () => world.SendAsync(worker.Name, generation,
                new WorldBlockCall { Key = dungeon, Read = true }, stop));
            await Reject(StatusCode.PermissionDenied, () => Transport(worker).SendAsync(worker.Name, generation,
                new WorldBlockCall { Key = key, Freeze = true }, stop));

            await logic.InvokeAsync(() => entities.DestroyAsync(right.Control.SoulId, stop), stop);
            SceneView merged;
            do
            {
                await Task.Delay(25, stop);
                merged = await View(left);
            } while (merged.BlockHost != anchor.Name || merged.BlockId <= key.Block);
            await Reject(StatusCode.FailedPrecondition, () => world.SendAsync(worker.Name, generation,
                new WorldBlockCall { Key = key, Gather = new WorldGather() }, stop));
            Console.WriteLine($"PASS two Scene peers world={scene.Id} remote={worker.Name} epoch={key.Epoch} returned={merged.BlockId}; one grant.");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            throw;
        }
        finally
        {
            lifetime.Cancel();
            try
            {
                await running.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            while (links.TryPop(out var link)) { await link.DisposeAsync(); }
            foreach (var root in roots.Values) { await root.DisposeAsync(); }
        }
    }

    private static async Task Reject(StatusCode code, Func<Task> action)
    {
        try { await action(); }
        catch (RpcException error) when (error.StatusCode == code) { return; }
        throw new Exception($"Expected {code}.");
    }

    private static ServerConfiguration Configuration()
    {
        var temp = Directory.CreateTempSubdirectory("tgame-world-peer-");
        try
        {
            var source = Path.Combine(AppContext.BaseDirectory, "config");
            foreach (var file in Directory.GetFiles(source, "*.yaml"))
            {
                File.Copy(file, Path.Combine(temp.FullName, Path.GetFileName(file)));
            }
            var processes = Path.Combine(temp.FullName, "process.yaml");
            File.WriteAllText(processes, File.ReadAllText(processes).Replace("SceneSvr: 1", "SceneSvr: 2"));
            File.WriteAllText(Path.Combine(temp.FullName, "scene.yaml"), """
                mainScene: MainWorld
                scenes:
                  MainWorld:
                    kind: World
                    host: SceneSvr1
                    spawns: [{ key: shoal, itemId: fish, capacity: 1, refillSeconds: 30, kind: Fish, name: fish, x: 0, y: 0 }]
                  FirstDungeon: { kind: Dungeon, host: SceneSvr2 }
                sceneSpace:
                  worldHostCapacity: 1
                  worldPartitions: {cellSize: 1, sampleMilliseconds: 60, splitResidents: 3, mergeResidents: 2, hotSamples: 1, coldSamples: 2, cooldownSamples: 1, maxBlocks: 2}
                """);
            // 这张联调地图只保留一个资源点，使用与该场景相配套的内容目录。
            File.WriteAllText(Path.Combine(temp.FullName, "stories.yaml"), "stories: {}\n");
            File.WriteAllText(Path.Combine(temp.FullName, "encounters.yaml"), "encounters: {}\n");
            File.WriteAllText(Path.Combine(temp.FullName, "quests.yaml"), "quests: {}\n");
            return ServerConfiguration.Load(Path.Combine(temp.FullName, ServerConfiguration.FileName));
        }
        finally { temp.Delete(true); }
    }
}
