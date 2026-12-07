using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class SceneRoundtripChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var ids = services.Ids;
        var config = TestNodes.LoadConfiguration();
        var gate = services.CreateNode(new ServerProcess(ProcessType.GateSvr, 1), config);
        var host = services.CreateNode(new ServerProcess(ProcessType.BaseSvr, 1), config);
        var sceneProcess = new ServerProcess(ProcessType.SceneSvr, 1);
        var scene = services.CreateNode(sceneProcess, config);
        var routerProcess = new ServerProcess(ProcessType.RouterSvr, 1);
        var router = services.CreateNode(routerProcess, config);
        const long baseGeneration = 2;
        const long sceneGeneration = 3;
        var member = new DiscoveredProcess(routerProcess, string.Empty, 4);
        var generations = new Dictionary<string, long?> { [host.Name] = baseGeneration, [scene.Name] = sceneGeneration };
        var ownership = new RouterOwnership((name, _) => Task.FromResult(generations.GetValueOrDefault(name)));
        ownership.Bind(router.Methods);
        host.UpdateRouterMembership([member]);
        scene.UpdateRouterMembership([member]);

        await using var baseLogic = new LogicThread(config);
        await using var sceneLogic = new LogicThread(config);
        await using var routerLogic = new LogicThread(config);
        Bind(router, routerLogic);
        var baseHost = Bind(host, baseLogic);
        var sceneHost = Bind(scene, sceneLogic);
        var directory = new ConfiguredSceneChecks.MemoryDirectory();
        new PlayerSceneEntry(config, directory, baseHost.Calls).Bind(baseHost.Methods);
        var souls = new PlayerSouls(sceneLogic, sceneHost.Entities, sceneHost.Calls, ids);
        new SceneAdmissionService(sceneLogic, sceneHost.Entities, souls).Bind(sceneHost.Methods);

        await using var gateLink = new MemoryPeerConnection(gate, 1, host, baseGeneration, ids.GenId(), stop);
        await using var baseLink = new MemoryPeerConnection(host, baseGeneration, router, member.Generation, ids.GenId(), stop);
        await using var sceneLink = new MemoryPeerConnection(scene, sceneGeneration, router, member.Generation, ids.GenId(), stop);
        var schema = BusinessPropertySchema.Create();
        using var store = new MongoEntityArchiveStore(
            new PhysicalTimeSource(), new EntityStorageOptions().CollectionName, new MemoryArchiveCommands().ExecuteAsync);
        var players = new PlayerService(baseLogic, baseHost.Entities, schema, new EntityPersistence(baseLogic, ids, store), ids);
        players.BindGate(host, baseHost.Local, baseHost.Calls, config, directory, baseHost.Methods);
        var first = await players.CreateAsync(stop);
        var second = await players.CreateAsync(stop);
        var controls = new Dictionary<string, PlayerControl>();
        foreach (var player in new[] { first, second })
        {
            var control = new PlayerControl
            {
                PlayerId = player.Id,
                SoulId = await baseLogic.InvokeAsync(() => Task.FromResult(player.SoulId), stop),
                SessionId = Guid.NewGuid().ToString("N")
            };
            await gate.CallPeerAsync<Google.Protobuf.WellKnownTypes.Empty>(host.Name,
                new ClaimGatePlayer { Control = control, DisplayName = player.Id }, stop);
            controls.Add(player.Id, control);
        }
        var instances = new SceneInstances(sceneLogic, ids);
        var points = new SceneSinglePoints(sceneLogic, instances, sceneHost.Entities);
        var scenes = new ConfiguredScenes(sceneLogic, points, directory, config, sceneProcess, schema, scene, sceneHost.Entities,
            services.Log, checkpoints: directory.Checkpoints);
        using var running = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var lifetime = scenes.RunAsync(running.Token);
        try
        {
            var published = new Dictionary<string, SceneLocation>();
            foreach (var expected in config.Scenes.Values.Where(definition => definition.Host == sceneProcess.Name))
            {
                var (definition, location) = await directory.Published.Reader.ReadAsync(stop);
                published.Add(definition.Name, location);
            }

            var world = published[config.MainScene!.Name];
            var dungeon = published[config.DefaultDungeon!.Name];
            var a1 = await MainAsync(first.Id);
            var otherA = await MainAsync(second.Id);
            var pair = await baseHost.Calls.CallAsync<PlayerPair>(a1.SoulId, new GetPlayerPair(), stop);
            if (world.SceneId == dungeon.SceneId ||
                a1.SoulId == otherA.SoulId ||
                pair.BaseId != first.Id ||
                pair.SoulId != a1.SoulId)
            {
                throw new Exception("已登记的场景或两个玩家的身份不独立。");
            }

            CheckAdmission(a1, pair, world, config.MainScene!);
            var enter = EnterRequest(a1);
            var b = await FromGateAsync(enter);
            var otherB = await FromGateAsync(EnterRequest(otherA));
            if (config.DefaultDungeon!.Access == DungeonAccess.Private && b.SceneId == otherB.SceneId)
            {
                throw new Exception("同一目录必须返回两个独立挑战。");
            }
            CheckAdmission(b, pair, dungeon, config.DefaultDungeon);
            CheckAdmission(otherB, new PlayerPair { BaseId = second.Id, SoulId = otherA.SoulId }, dungeon, config.DefaultDungeon);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayed = new TaskCompletionSource<(int, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
            // 副本已接纳位置回报，但数据在退回主场景之后才到齐。
            var oldPosition = sceneLogic.InvokeAsync(() => Soul(b).Visit.ReportPositionAsync(b.Version, token =>
            {
                ready.SetResult();
                return delayed.Task.WaitAsync(token);
            }, stop), stop);
            await ready.Task.WaitAsync(stop);

            var exit = new PlayerSceneRequest
            {
                BaseId = first.Id, ExitDungeon = new ExitDungeon { Version = b.Version, RequestId = ids.GenId() }
            };
            var a2 = await FromGateAsync(exit);
            CheckAdmission(a2, pair, world, config.MainScene!);
            var exitReplay = await FromGateAsync(exit);
            var enterReplay = await FromGateAsync(enter);
            if (a2.Version == a1.Version ||
                a2.Version == b.Version ||
                b.Version == a1.Version ||
                !a2.Equals(exitReplay) ||
                !b.Equals(enterReplay))
            {
                throw new Exception("Gate 回执未区分三次入场，或未重放原请求的回执。");
            }

            await LocalSceneTransferChecks.RejectAsync(() => FromGateAsync(EnterRequest(a1)), StatusCode.FailedPrecondition);
            await sceneLogic.InvokeAsync(async () =>
            {
                var firstSoul = Soul(a2);
                var secondSoul = Soul(otherB);
                var main = instances.Find(world.SceneId)!;
                var instance = instances.Find(otherB.SceneId)!;
                if (main.FindMember(pair.SoulId) != firstSoul ||
                    instance.FindMember(pair.SoulId) is not null ||
                    instance.FindMember(otherB.SoulId) != secondSoul ||
                    main.FindMember(otherB.SoulId) is not null ||
                    !await firstSoul.Visit.ReportPositionAsync(a2.Version, _ => Task.FromResult((31, 47)), stop) ||
                    !await secondSoul.Visit.ReportPositionAsync(otherB.Version, _ => Task.FromResult((11, 13)), stop))
                {
                    throw new Exception("往返后两个玩家的成员归属或位置写入错误。");
                }
            }, stop);
            delayed.SetResult((71, 83));
            if (await oldPosition.WaitAsync(stop))
            {
                throw new Exception("退本后仍应用了旧副本的位置回报。");
            }

            await CheckLocationAsync(a2, 31, 47);
            await CheckLocationAsync(otherB, 11, 13);
            foreach (var control in controls.Values)
            {
                await gate.CallPeerAsync<Google.Protobuf.WellKnownTypes.Empty>(host.Name,
                    new ReleaseGatePlayer { Control = control, MayHaveEntered = true }, stop);
            }
            Console.WriteLine($"Base={pair.BaseId} Soul={pair.SoulId} " +
                $"World({a1.SceneId}, {a1.Version}) -> Dungeon({b.SceneId}, {b.Version}) -> World({a2.SceneId}, {a2.Version})");
        }
        finally
        {
            running.Cancel();
            await lifetime.WaitAsync(stop);
        }

        (EntityManager Entities, EntityMethods Methods, EntityDispatcher Local, EntityRouting Calls) Bind(
            ServerNode node, LogicThread logic)
        {
            logic.Start();
            var entities = new EntityManager(logic, ids, node);
            var methods = new EntityMethods();
            PlayerPairProtocol.Bind(methods);
            var local = new EntityDispatcher(logic, entities, methods, services.Log);
            var calls = new EntityRouting(node, local, ownership);
            calls.Bind();
            return (entities, methods, local, calls);
        }

        PlayerSoul Soul(SceneAdmission visit) => sceneHost.Entities.Find(visit.SoulId) as PlayerSoul ??
            throw new Exception("SceneSvr 上缺少已登记的 Soul。");

        Task<SceneAdmission> FromGateAsync(PlayerSceneRequest request)
        {
            request.SessionId = controls[request.BaseId].SessionId;
            return gate.CallPeerAsync<SceneAdmission>(host.Name, request, stop);
        }

        Task<SceneAdmission> MainAsync(string baseId) =>
            FromGateAsync(new PlayerSceneRequest { BaseId = baseId, EnterMainWorld = new EnterMainWorld() });

        PlayerSceneRequest EnterRequest(SceneAdmission source) => new()
        {
            BaseId = source.BaseId, EnterDungeon = new EnterDungeon { Version = source.Version, RequestId = ids.GenId() }
        };

        async Task CheckLocationAsync(SceneAdmission visit, int x, int y)
        {
            var location = await baseHost.Calls.CallAsync<SoulLocation>(visit.SoulId, new GetSoulLocation(), stop);
            if ((location.SceneId, location.EntryId, location.Version, location.X, location.Y) !=
                (visit.SceneId, visit.EntryId, visit.Version, x, y))
            {
                throw new Exception("Router 投递到 Soul 后读回的位置与所属场景不符。");
            }
        }
    }

    private static void CheckAdmission(SceneAdmission visit, PlayerPair pair, SceneLocation expected, SceneDefinition definition)
    {
        if (visit.BaseId != pair.BaseId ||
            visit.SoulId != pair.SoulId ||
            !SceneAdmissionLocation.Matches(visit, expected, definition) ||
            !IdText.IsValid(visit.Version))
        {
            throw new Exception($"入场回执未保留玩家身份或未到达预期场景 {expected.SceneId}。");
        }
    }
}
