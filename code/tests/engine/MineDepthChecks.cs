using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;
using YamlDotNet.RepresentationModel;

internal static class MineDepthChecks
{
    private sealed class StepClock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var mine = config.Scenes["FirstDungeon"];
        CheckOptionalMineConfiguration();
        if (!mine.Spawns.Any(spawn => spawn.ItemId == "spring_crystal"))
        {
            throw new Exception("正式暗泉缺少二层专属的泉晶矿脉。");
        }

        var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
        await using var logic = new LogicThread(config);
        logic.Start();
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        using var archive = new MongoEntityArchiveStore(new PhysicalTimeSource(), new EntityStorageOptions().CollectionName,
            new MemoryArchiveCommands().ExecuteAsync);
        var schema = BusinessPropertySchema.Create();
        var players = new PlayerService(logic, entities, schema, new EntityPersistence(logic, services.Ids, archive), services.Ids);
        var player = await players.CreateAsync(stop);
        var id = player.Id;
        Task<FarmResult> Farm(FarmCommand cmd) => logic.InvokeAsync(() => player.ApplyFarmAsync(
            new ApplyFarmCommand { BaseId = id, Command = cmd }, config, TimeProvider.System, stop), stop);
        var read = new FarmCommand { Operation = FarmOperation.Read };
        var state = await Farm(read);
        var forge = new FarmCommand { Operation = FarmOperation.ForgePickaxe, ExpectedRevision = state.Revision, RequestId = "forge" };
        await Reject(StatusCode.FailedPrecondition, () => Farm(forge));
        var recipe = config.Farm!.Pickaxe!;
        var baseMethods = new EntityMethods();
        InventoryProtocol.Bind(baseMethods, config);
        var routes = new EntityDispatcher(logic, entities, baseMethods, services.Log);
        var clock = new StepClock();
        var methods = new PeerRpcMethods();
        new SceneInteractions(logic, entities, routes, config).Bind(methods);
        new SceneViewService(logic, entities, clock).Bind(methods);
        var points = new SceneSinglePoints(logic, new SceneInstances(logic, services.Ids, config.SceneSpace), entities);
        var scene = await points.OpenAsync(SceneKind.Dungeon, (entry, s) => new SceneSinglePoint(entry, s, logic, schema, clock), stop);
        try
        {
            await logic.InvokeAsync(async () =>
            {
                var point = (SceneSinglePoint)scene.Entry!;
                point.Properties.ChallengeId = scene.Id;
                point.Properties.ChallengeOwner = id;
                await point.InitializeResidentsAsync(mine, entities, stop);
                await point.InitializeEncounterAsync(mine, config.Encounters[mine.Name], entities, stop);
                var soul = await entities.CreateWithIdAsync(player.SoulId, key => new PlayerSoul(key, id, logic, services.Ids), stop);
                var control = new PlayerControl { PlayerId = id, SoulId = soul.Id, SessionId = Guid.NewGuid().ToString("N") };
                var gate = new PeerIdentity(new ServerProcess(ProcessType.GateSvr, 1).Name, 1);
                soul.EnterScene(scene, PlayerControlIdentity.ControllerId(gate, control));
                var witness = await entities.CreateAsync(key => new PlayerSoul(key, services.Ids.GenId(), logic, services.Ids), stop);
                witness.EnterScene(scene);
                var residents = scene.SnapshotMembers().OfType<SpawnedResident>().ToDictionary(s => s.Spawn.Key);
                var rock = residents["mine-rockfall"];
                var ladder = residents["mine-ladder"];
                var crystal = (SceneResource)residents["spring-crystal"];
                var copper = residents["copper-vein"];
                Task<InteractionResult> Use(SpawnedResident target, string request) => CombatChecks.Call<InteractionResult>(methods,
                    new InteractWithTarget { SceneId = scene.Id, Version = soul.Visit.Version, Control = control, TargetId = target.Id, RequestId = request });
                Task Position(int x, int y) => soul.Visit.ReportPositionAsync(soul.Visit.Version, _ => Task.FromResult((x, y)), stop);
                async Task Step(int dx, int dy)
                {
                    clock.Now += scene.Space.MoveIntervalMilliseconds;
                    await CombatChecks.Call<SceneView>(methods, new MoveScenePlayer
                    {
                        SoulId = soul.Id, SceneId = scene.Id, Version = soul.Visit.Version, Sequence = soul.Visit.LastSequence + 1, Dx = dx, Dy = dy
                    });
                }

                var upper = await CombatChecks.View(methods, soul);
                Check(upper.MineFloor == 1 && upper.Encounter.Wave == 1 && upper.Entities.All(e => e.Id != crystal.Id && e.Id != ladder.Id),
                    "一层视野应有原挑战，不应出现下层矿和木梯。");
                await Reject(StatusCode.OutOfRange, () => Use(rock, "far"));
                await Position(crystal.X, crystal.Y);
                await Reject(StatusCode.NotFound, () => Use(crystal, "other-floor"));
                await Reject(StatusCode.FailedPrecondition, () => Task.FromResult(point.ReserveHarvest(soul, crystal, "reserve-across")));
                await Position(rock.X + 1, rock.Y);
                await Step(-1, 0);
                Check(soul.X == rock.X + 1 && soul.Floor == SceneFloor.Upper, "移动穿过了尚未打开的岩障。");
                Check(point.BlockedCells.Contains(mine.Mine!.Rockfall), "一层寻路未把未开通的岩障视为阻挡格。");
                await Reject(StatusCode.FailedPrecondition, () => Use(rock, "open"));
                Check(!point.Properties.MineOpen, "没有铜镐也敲开了岩障。");

                await player.ApplyMarketAsync(new MarketAsset { Owner = id, Receipt = "bars", Item = recipe.BarItem, Delta = recipe.Cost + 1 }, stop);
                state = await Farm(forge);
                var forgedAgain = await Farm(forge);
                Check(state.Pickaxe is { Owned: true, Bars: 1 } && forgedAgain.Revision == state.Revision && state.Pickaxe.Equals(forgedAgain.Pickaxe),
                    "打镐必须只扣一份材料，原号重投应重放。");
                await Reject(StatusCode.FailedPrecondition, () => Farm(new FarmCommand
                    { Operation = forge.Operation, RequestId = "second-pick", ExpectedRevision = state.Revision }));
                await entities.DestroyAsync(id, stop);
                player = await players.LoadAsync(id, stop);
                var bag = await player.ReadInventoryAsync(id, config, stop);
                Check(bag.CopperPickaxe && bag.Items.Single(s => s.ItemId == recipe.BarItem).Quantity == 1, "重载角色后铜镐或铜锭余额错误。");
                // 查背包要让出逻辑线程，此时相邻的铜矿可以先占用同一请求号。
                var opening = Use(rock, "shared");
                var ore = await Use(copper, "shared");
                await Reject(StatusCode.AlreadyExists, () => opening);
                Check(ore.Harvest.ItemId == "copper_ore" && !point.Properties.MineOpen && soul.Floor == SceneFloor.Upper,
                    "同一请求号不能既采矿又开路。");

                var opened = await Use(rock, "open");
                var lower = await CombatChecks.View(methods, soul, upper.Revision);
                Check(opened.MineFloor == 2 && lower.MineFloor == 2 && !point.BlockedCells.Contains(mine.Mine.Rockfall) &&
                    soul.X == ladder.X && soul.Y == ladder.Y &&
                    lower.Entities.Any(e => e.Id == crystal.Id) && lower.Entities.All(e => e.Id != witness.Id && e.Id != copper.Id) &&
                    !(await CombatChecks.View(methods, witness)).Entities.Any(e => e.Id == soul.Id),
                    "下井必须同时变更权威落点和双向视野。");
                await Reject(StatusCode.NotFound, () => Use(copper, "upper-copper"));
                var monster = residents["east-reed"];
                var attack = await CombatChecks.Call<AttackResult>(methods, new AttackTarget
                {
                    SoulId = soul.Id, SceneId = scene.Id, Version = soul.Visit.Version, TargetId = monster.Id, Sequence = 1
                });
                Check(!attack.Accepted && attack.Reason == "target_unavailable", "二层角色能命中同坐标的一层怪物。");
                await Reject(StatusCode.OutOfRange, () => Use(crystal, "remote"));
                await Reject(StatusCode.OutOfRange, () => Task.FromResult(point.ReserveHarvest(soul, crystal, "reserve-remote")));
                Check(opened.Equals(await Use(rock, "open")), "跨层丢回包后未能按原号确认。");
                for (int step = 0; step < 3; step++)
                {
                    await Step(1, 0);
                }
                var mined = await Use(crystal, "mine");
                Check(mined.Harvest is { ItemId: "spring_crystal", BalanceAfter: 1 } && mined.Equals(await Use(crystal, "mine")),
                    "二层实际行走后采矿必须只消耗一次矿量、入包一次。");
                await Reject(StatusCode.OutOfRange, () => Use(ladder, "up"));
                await Step(-1, 0);
                var returned = await Use(ladder, "up");
                var back = await CombatChecks.View(methods, soul);
                Check(returned.MineFloor == 1 && back.Encounter.Wave == upper.Encounter.Wave &&
                    back.Entities.Any(e => e.Id == rock.Id && e.Kind == "mine-descent") && back.Entities.Any(e => e.Id == copper.Id),
                    "回程后应继续原波次和一层采集。");
                await Use(rock, "open");
                Check(soul.Floor == SceneFloor.Upper, "回程后重投旧开路请求再次移动了角色。");
                await Reject(StatusCode.NotFound, () => Use(crystal, "across"));
                await Position(copper.X, copper.Y);
                Check((await Use(copper, "upper-mine")).Harvest.ItemId == "copper_ore", "回程后原铜矿没有正常入包。");
                await Position(rock.X, rock.Y);
                // 存档重建入口时，沿用本次私人挑战的开路记录。
                var reopened = new SceneSinglePoint(point.Id, scene, logic, schema, clock);
                reopened.Properties.RestoreFull(point.Properties.CaptureFull());
                scene.Entry = reopened;
                await reopened.InitializeResidentsAsync(mine, entities, stop);
                Check(reopened.Properties.MineOpen && (await Use(rock, "again")).MineFloor == 2, "实例恢复后要求重复开路。");
                Check(soul.TryLeaveScene(scene.Id, soul.Visit.Version), "未能结束二层访问。");
                soul.EnterScene(scene, PlayerControlIdentity.ControllerId(gate, control));
                Check(soul.Floor == SceneFloor.Upper && reopened.Properties.MineOpen, "重新入场应从一层接续已打通的私人实例。");
            }, stop);
        }
        finally
        {
            await points.CloseAsync(scene);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private static void CheckOptionalMineConfiguration()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "config");
        var copy = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"mine-config-{Guid.NewGuid():N}"));
        try
        {
            foreach (var file in Directory.GetFiles(source, "*.yaml"))
            {
                File.Copy(file, Path.Combine(copy.FullName, Path.GetFileName(file)));
            }
            var path = Path.Combine(copy.FullName, "scene.yaml");
            var yaml = new YamlStream();
            using (var reader = File.OpenText(path))
            {
                yaml.Load(reader);
            }
            var root = (YamlMappingNode)yaml.Documents[0].RootNode;
            root.Children.Remove("defaultDungeon");
            var scenes = (YamlMappingNode)root["scenes"];
            var yard = (YamlMappingNode)scenes["RiverYard"];
            var spawns = (YamlSequenceNode)scenes["FirstDungeon"]["spawns"];
            var passages = spawns.Children.Cast<YamlMappingNode>()
                .Where(s => s["kind"].ToString() == "Rockfall" || s.Children.ContainsKey("floor")).ToArray();
            foreach (var passage in passages)
            {
                spawns.Children.Remove(passage);
            }
            FarmChecks.EditFarmYaml(copy.FullName, farm => farm.Children.Remove("pickaxe"));
            ServerConfiguration Load()
            {
                using (var writer = File.CreateText(path))
                {
                    yaml.Save(writer, assignAnchors: false);
                }
                return ServerConfiguration.Load(Path.Combine(copy.FullName, ServerConfiguration.FileName));
            }
            var legacy = Load();
            Check(legacy.DefaultDungeon is { Name: "FirstDungeon", Mine: null } && legacy.Farm is { Pickaxe: null } &&
                legacy.FarmYard?.Yard != null, "旧配置应仍能进副本和小院。");

            void RejectConfiguration(string message)
            {
                try
                {
                    Load();
                }
                catch (InvalidDataException)
                {
                    return;
                }
                throw new Exception(message);
            }
            yard.Add("spawns", new YamlSequenceNode(passages));
            RejectConfiguration("小院误配暗泉岩障、下层和矿脉时应拒绝启动。");
            yard.Children.Remove("spawns");

            File.AppendAllText(Path.Combine(copy.FullName, "encounters.yaml"),
                "\n  RiverYard: {waves: [{key: test, spawns: [{key: yard-mob, template: reedling, x: 1, y: 0}]}]}\n");
            RejectConfiguration("小院误配战斗波次时应拒绝启动。");
        }
        finally
        {
            copy.Delete(true);
        }
    }

    private static async Task Reject(StatusCode code, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (RpcException error) when (error.StatusCode == code)
        {
            return;
        }
        throw new Exception($"暗泉操作应被拒绝为 {code}。");
    }
}
