using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using TGame;
using TGame.Business;
using TGame.Transport;
using TGame.Server;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class WorldHandoffChecks
{
    internal static async Task RunAsync(TestServices test, CancellationToken stop, bool coordinator, bool restart,
        bool fishing = false, bool dockBoard = false, bool dockWalk = false, bool deepFishing = false,
        Func<CancellationToken, Task<IWorldCheckpointStore>>? openDockStore = null)
    {
        bool rodFishing = fishing || deepFishing;
        var directory = new ConfiguredSceneChecks.MemoryDirectory();
        IWorldCheckpointStore checkpoints = openDockStore == null ? directory.Checkpoints : await openDockStore(stop);
        var config = Configuration(rodFishing, deepFishing);
        var clock = new ServerClock();
        clock.ApplyOffset(TimeSpan.FromDays(1));
        var router = new ServerProcess(ProcessType.RouterSvr, 1);
        var anchor = new ServerProcess(ProcessType.SceneSvr, 1);
        var worker = new ServerProcess(ProcessType.SceneSvr, 2);
        var gate = new ServerProcess(ProcessType.GateSvr, 1);
        var gm = new ServerProcess(ProcessType.GMSvr, 1);
        var coordinatorDirectory = new WorldCoordinatorChecks.DelayedDirectory(directory);
        var baseHost = new ServerProcess(ProcessType.BaseSvr, 1);
        bool withPlayerBase = restart || rodFishing || dockBoard;
        var roots = new Dictionary<ServerProcess, ServiceProvider>();
        var links = new List<MemoryPeerConnection>();
        ServiceProvider? retired = null;
        var generations = new Dictionary<string, long>();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Task running = Task.CompletedTask;
        ServerNode Node(ServerProcess p) => roots[p].GetRequiredService<ServerNode>();
        WorldBlockTransport Transport(ServerProcess p) => roots[p].GetRequiredService<WorldBlockTransport>();
        try
        {
            void Start(ServerProcess process)
            {
                var services = new ServiceCollection();
                ServerServices.AddProcessServices(services, config, test.Log);
                services.AddSingleton<TimeProvider>(clock);
                if (process == baseHost)
                {
                    services.AddSingleton<IEntityArchiveStore>(_ => new MongoEntityArchiveStore(new PhysicalTimeSource(),
                        new EntityStorageOptions().CollectionName, new MemoryArchiveCommands().ExecuteAsync));
                }
                services.AddSingleton(process);
                services.AddSingleton(test.Ids);
                services.AddSingleton(test.ZooKeeper);
                services.AddSingleton<ISceneDirectory>(directory);
                services.AddSingleton(checkpoints);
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
            foreach (var process in new[] { router, anchor, worker, gate })
            {
                generations.Add(process.Name, generations.Count + 1);
                Start(process);
            }
            MemoryPeerConnection Connect(ServerProcess source, ServerProcess target, Func<Frame, Frame>? filter = null)
            {
                var link = new MemoryPeerConnection(Node(source), generations[source.Name], Node(target),
                    generations[target.Name], test.Ids.GenId(), CancellationToken.None, filter);
                links.Add(link);
                return link;
            }

            Frame? delayed = null;
            Frame LoseGrant(Frame frame)
            {
                var payload = frame.Reply?.Payload;
                if (payload == null || !payload.Is(WorldBlockReply.Descriptor) || payload.Unpack<WorldBlockReply>().Grant == null)
                {
                    return frame;
                }
                Interlocked.CompareExchange(ref delayed, frame.Clone(), null);
                return new Frame { Reply = new RpcReply { RequestId = frame.Reply!.RequestId,
                    Error = new RpcError { StatusCode = (int)StatusCode.DeadlineExceeded, Detail = "Lost grant acknowledgement" } } };
            }
            var anchorLink = Connect(anchor, router, restart ? LoseGrant : null);
            var workerLink = Connect(worker, router);
            Connect(gate, anchor);
            if (coordinator)
            {
                generations.Add(gm.Name, generations.Count + 1);
                Start(gm);
                Connect(gm, router);
            }
            if (withPlayerBase)
            {
                generations.Add(baseHost.Name, generations.Count + 1);
                Start(baseHost);
                Connect(baseHost, router);
            }

            running = roots[anchor].GetRequiredService<ConfiguredScenes>().RunAsync(lifetime.Token);
            var (definition, location) = await directory.Published.Reader.ReadAsync(stop);
            var rootScene = roots[anchor];
            var entities = rootScene.GetRequiredService<EntityManager>();
            var logic = rootScene.GetRequiredService<LogicThread>();
            var scene = await logic.InvokeAsync(() => Task.FromResult(rootScene.GetRequiredService<SceneInstances>().Find(location.SceneId)!), stop);
            var gatePeer = new PeerIdentity(gate.Name, generations[gate.Name]);

            Task<(PlayerControl Control, string Version)> Player(int x, int y) => logic.InvokeAsync(async () =>
            {
                var baseId = withPlayerBase ? (await roots[baseHost].GetRequiredService<PlayerService>().CreateAsync(stop)).Id : test.Ids.GenId();
                var soul = await entities.CreateAsync(id => new PlayerSoul(id, baseId, logic, test.Ids), stop);
                var control = new PlayerControl { PlayerId = soul.BaseId, SoulId = soul.Id, SessionId = Guid.NewGuid().ToString("N") };
                soul.EnterScene(scene, PlayerControlIdentity.ControllerId(gatePeer, control), soul.Id);
                await soul.Visit.ReportPositionAsync(soul.Visit.Version, _ => Task.FromResult((x, y)), stop);
                return (control, soul.Visit.Version);
            }, stop);
            var angler = deepFishing ? config.Dock!.Deck[^1] : default;
            var left = await Player(angler.X - 1, angler.Y);
            var right = await Player(angler.X, angler.Y);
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
                if (dockBoard)
                {
                    await DockBoardChecks.HandoffAsync(point, logic, roots[baseHost], Node(gate), definition.Host, left.Control, checks, stop);
                    lifetime.Cancel();
                    try
                    {
                        await running;
                    }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                    {
                        // 等原入口撤销目录并关闭，再按正常宿主路径重新开场。
                    }
                    if (openDockStore != null)
                    {
                        checkpoints = await openDockStore(stop);
                    }
                    await DockBoardChecks.ReopenAsync(rootScene, directory, location, baseHost.Name, left.Control.PlayerId, checkpoints, stop);
                    return;
                }
                await checks.MoveOutAsync(stop);
            }
            var key = new WorldBlockKey { World = definition.Name, SceneId = scene.Id,
                EntryId = location.EntryId, Block = remote.BlockId, Epoch = remote.BlockEpoch };
            if (dockWalk)
            {
                await logic.InvokeAsync(() => DockWalkChecks.WalkStagesAsync(point,
                    (PlayerSoul)scene.FindMember(right.Control.SoulId)!, (PlayerSoul)scene.FindMember(left.Control.SoulId)!,
                    request => Node(gate).CallPeerAsync<SceneView>(anchor.Name, request, stop), () => View(left), stop), stop);
                var block = await Transport(anchor).SendAsync(worker.Name, generations[worker.Name],
                    new WorldBlockCall { Key = key, Read = true }, stop);
                var last = block.Image.Movements[$"{right.Control.SoulId}/{right.Version}"];
                if (!last.Request.DockOpen || last.X != config.Dock!.Deck[^1].X || last.Y != config.Dock.Deck[^1].Y)
                {
                    throw new Exception("工作块未确认开放后走到栈桥末格的移动。");
                }
                return;
            }
            if (rodFishing)
            {
                var spot = remote.Entities.Single(actor => actor.Kind == "fishing");
                var rod = definition.Spawns.Single(spawn => spawn.Key == spot.SpawnKey).Fishing!;
                if (deepFishing)
                {
                    var calls = rootScene.GetRequiredService<IEntityCalls>();
                    await logic.InvokeAsync(() => DeepFishingChecks.OpenDockAsync(point, (PlayerSoul)scene.FindMember(left.Control.SoulId)!, calls, stop), stop);
                    DeepFishingChecks.AdvanceToRain(clock, config.Farm!);
                }
                await FishingChecks.CheckHostedAsync(new InteractWithTarget { Control = right.Control, SceneId = scene.Id,
                    Version = right.Version, TargetId = spot.Id, RequestId = "hosted-cast" },
                    request => Node(gate).CallPeerAsync<InteractionResult>(anchor.Name, request, stop),
                    () => View(left), () => View(right),
                    () => clock.ApplyOffset(clock.Offset + TimeSpan.FromMilliseconds(rod.WaitMilliseconds)),
                    () => Transport(anchor).SendAsync(worker.Name, generations[worker.Name], new WorldBlockCall { Key = key, Read = true }, stop),
                    deepFishing ? "cloud_eel" : "river_perch");
                return;
            }
            var fish = remote.Entities.Single(actor => actor.Kind == "fish");
            var leftView = await View(left);
            if (leftView.BlockHost != anchor.Name || !leftView.Entities.Any(actor => actor.Id == right.Control.SoulId))
            {
                throw new Exception("Boundary observer lost its remote neighbor.");
            }

            var movement = new MoveScenePlayer { SoulId = left.Control.SoulId, Version = left.Version, SceneId = scene.Id, Sequence = 1, Dx = 1 };
            var moveStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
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
            if (restart)
            {
                var worldTransport = Transport(anchor);
                long oldGeneration = generations[worker.Name];
                await Reject(StatusCode.DeadlineExceeded, () => Gather(left, "last-unit"));
                var old = await worldTransport.SendAsync(worker.Name, oldGeneration, new WorldBlockCall { Key = key, Read = true }, stop);
                var issued = old.Image.Grants.Values.Single();
                if (issued.Quantity != 1 || old.Image.Stocks[fish.Id].Remaining != 0)
                {
                    throw new Exception("Old worker did not consume the last unit.");
                }
                await logic.InvokeAsync(async () =>
                {
                    await point.Hosting!.ReconcileAsync(stop);
                    if (!point.Hosting.Routed(fish.X, fish.Y) || point.FindHarvest(left.Control.PlayerId, "last-unit") != null)
                    {
                        throw new Exception("Timeout on the same generation published a result.");
                    }
                }, stop);
                Task<InventorySnapshot> ReadBag() => rootScene.GetRequiredService<IEntityCalls>().CallAsync<InventorySnapshot>(
                    left.Control.PlayerId, new GetInventory { OwnerBaseId = left.Control.PlayerId }, stop);
                if ((await ReadBag()).Items.Count != 0)
                {
                    throw new Exception("Worker attempt settled inventory before anchor confirmation.");
                }
                await workerLink.DisposeAsync();
                links.Remove(workerLink);
                await logic.InvokeAsync(async () =>
                {
                    await point.Hosting!.ReconcileAsync(stop);
                    if (!point.Hosting.Routed(fish.X, fish.Y))
                    {
                        throw new Exception("Disconnect released the write fence.");
                    }
                }, stop);
                retired = roots[worker];
                roots.Remove(worker);
                generations[worker.Name] = oldGeneration + 10;
                Start(worker);
                Connect(worker, router);
                SceneView recovered;
                while (true)
                {
                    await Task.Delay(20, stop);
                    try
                    {
                        recovered = await View(left);
                        if (recovered.BlockHost == anchor.Name && recovered.BlockEpoch > key.Epoch)
                        {
                            break;
                        }
                    }
                    catch (RpcException error) when (error.StatusCode == StatusCode.Unavailable) { }
                }
                if (!anchorLink.DeliverLate(Volatile.Read(ref delayed)!) || recovered.BlockId != key.Block ||
                    recovered.SceneId != scene.Id || recovered.LastSequence != movement.Sequence ||
                    recovered.Version != left.Version || recovered.Entities.Single(x => x.Id == left.Control.SoulId).X != 0)
                {
                    throw new Exception("Recovery lost the visit, block or confirmed movement.");
                }
                await Reject(StatusCode.Unavailable, () => worldTransport.SendAsync(worker.Name, oldGeneration,
                    new WorldBlockCall { Key = key, Gather = new WorldGather() }, stop));
                var replayed = await Gather(left, "last-unit");
                var duplicate = await Gather(left, "last-unit");
                if (await Gather(right, "competing") != null || replayed?.Harvest.SettlementId != issued.Settlement ||
                    duplicate?.Harvest.SettlementId != issued.Settlement || replayed.Harvest.Quantity != 1)
                {
                    throw new Exception("Recovered grant conflicts with original deduction.");
                }
                var bag = await ReadBag();
                if (replayed.Pending || duplicate!.Pending || bag.Items.Single().Quantity != 1 || bag.Items.Single().ItemId != issued.Item)
                {
                    throw new Exception("Base inventory did not conserve the last unit.");
                }
                Console.WriteLine($"PASS worker restart {oldGeneration}->{generations[worker.Name]}, block epoch {key.Epoch}->{recovered.BlockEpoch}; delayed grant fenced, one settlement.");
                return;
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
            var depleted = stock.Image.Stocks[fish.Id];
            if (depleted.Remaining != 0 || depleted.RefillAt <= clock.GetUtcNow().ToUnixTimeMilliseconds() ||
                stock.Image.Grants.Values.Count(g => g.Settlement.Length > 0) != 1)
            {
                throw new Exception("分块采尽时应只授予一份资源，并按游戏钟记录补货截止。");
            }
            var lastStep = stock.Image.Movements.Values.Single().LastStepMs;
            if (lastStep < moveStartedAt || lastStep > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            {
                throw new Exception("跨进程移动的节流时间受到了 GM 偏移影响。");
            }

            clock.ApplyOffset(TimeSpan.FromDays(2));
            var visible = (await View(left)).Entities.Single(actor => actor.Id == fish.Id);
            var nextGrant = await Gather(left, "next-round");
            if (visible.Name != fish.Name || nextGrant?.Harvest.Quantity != 1 ||
                nextGrant.Harvest.SettlementId == winner.Harvest.SettlementId)
            {
                throw new Exception("调时跨过截止后，分块显示或下一轮采集与权威库存不符。");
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
            Console.WriteLine($"PASS two Scene peers world={scene.Id} remote={worker.Name} epoch={key.Epoch} returned={merged.BlockId}, one grant per round.");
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
            foreach (var link in links.AsEnumerable().Reverse()) { await link.DisposeAsync(); }
            if (retired != null) { await retired.DisposeAsync(); }
            foreach (var root in roots.Values) { await root.DisposeAsync(); }
        }
    }

    private static async Task Reject(StatusCode code, Func<Task> action)
    {
        try { await action(); }
        catch (RpcException error) when (error.StatusCode == code) { return; }
        throw new Exception($"Expected {code}.");
    }

    private static ServerConfiguration Configuration(bool fishing, bool deepFishing)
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
            var resource = fishing ? "key: river-bend, x: 0, y: 0, itemId: river_perch, fishing: { waitMilliseconds: 5000, biteMilliseconds: 5000 }"
                : "key: shoal, x: 0, y: 0, itemId: fish";
            if (deepFishing)
            {
                resource = "key: deep-water, x: 9, y: 6, itemId: river_perch, fishing: { waitMilliseconds: 5000, biteMilliseconds: 5000, deepWaterRainItem: cloud_eel }";
            }
            File.WriteAllText(Path.Combine(temp.FullName, "scene.yaml"), $$"""
                mainScene: MainWorld
                scenes:
                  MainWorld:
                    kind: World
                    host: SceneSvr1
                    spawns: [{ {{resource}}, capacity: 1, refillSeconds: 30, kind: Fish, name: fish }]
                  FirstDungeon: { kind: Dungeon, host: SceneSvr2 }
                sceneSpace:
                  worldHostCapacity: 1
                  worldPartitions: {cellSize: 1, sampleMilliseconds: 60, splitResidents: 3, mergeResidents: 2, hotSamples: 1, coldSamples: 2, cooldownSamples: 1, maxBlocks: 2}
                """);
            // 这张联调地图只保留一个资源点，使用与该场景相配套的内容目录。
            FarmChecks.EditFarmYaml(temp.FullName, farm => farm.Children.Remove("guide"));
            File.WriteAllText(Path.Combine(temp.FullName, "stories.yaml"), "stories: {}\n");
            File.WriteAllText(Path.Combine(temp.FullName, "encounters.yaml"), "encounters: {}\n");
            File.WriteAllText(Path.Combine(temp.FullName, "quests.yaml"), "quests: {}\n");
            return ServerConfiguration.Load(Path.Combine(temp.FullName, ServerConfiguration.FileName));
        }
        finally { temp.Delete(true); }
    }
}
