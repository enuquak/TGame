using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class DeepFishingChecks
{
    private sealed class TideClock : TimeProvider
    {
        internal long Ms;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Ms);
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var main = config.MainScene!;
        var spot = main.Spawns.SingleOrDefault(spawn => spawn.Key == "deep-water");
        if (spot?.Fishing == null || (spot.X, spot.Y) != (9, 6) || !config.Items.ContainsKey("cloud_eel"))
        {
            throw new Exception("主世界 (9,6) 缺少可出云斑鳗的深水钓点。");
        }
        if (config.Dock?.Deck.LastOrDefault() != new GridCell(8, 6) || spot.Fishing.DeepWaterRainItem != "cloud_eel")
        {
            throw new Exception("深水钓点应在栈桥末格东侧，并配置雨天鱼种。");
        }
        await CheckBlockAsync(config, spot);
        await CheckFishingAsync(services, config, spot, stop);
        await WorldHandoffChecks.RunAsync(services, stop, coordinator: false, restart: false, deepFishing: true);
    }

    private static async Task CheckFishingAsync(TestServices services, ServerConfiguration config, SceneSpawn spot, CancellationToken stop)
    {
        var rules = spot.Fishing!;
        var farm = config.Farm!;
        var clock = new TideClock { Ms = 3 * farm.DayMilliseconds - 1 };
        var gate = new PeerIdentity(new ServerProcess(ProcessType.GateSvr, 1).Name, 1);
        var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
        await using var logic = new LogicThread(config);
        logic.Start();
        var schema = BusinessPropertySchema.Create();
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        using var archive = new MongoEntityArchiveStore(new PhysicalTimeSource(), new EntityStorageOptions().CollectionName,
            new MemoryArchiveCommands().ExecuteAsync);
        var players = new PlayerService(logic, entities, schema, new EntityPersistence(logic, services.Ids, archive), services.Ids);
        var inventory = new EntityMethods();
        InventoryProtocol.Bind(inventory, config);
        var calls = new EntityDispatcher(logic, entities, inventory, services.Log);
        var methods = new PeerRpcMethods();
        new SceneInteractions(logic, entities, calls, config).Bind(methods);
        new SceneViewService(logic, entities, clock).Bind(methods);
        await logic.InvokeAsync(async () =>
        {
            var scenes = new SceneSinglePoints(logic, new SceneInstances(logic, services.Ids, config.SceneSpace), entities);
            var world = await scenes.OpenAsync(SceneKind.World, (id, scene) =>
                new SceneSinglePoint(id, scene, logic, schema, clock, farm, config.Dock), stop);
            var point = (SceneSinglePoint)world.Entry!;
            await point.InitializeResidentsAsync(config.MainScene!, entities, stop);
            await point.OpenDockAsync(new MemoryWorldCheckpoints(), config.MainScene!, stop);
            point.PayDock = (debit, token) => ((Player)entities.Find(debit.BaseId)!).PayDockAsync(debit, token);
            var target = world.SnapshotMembers().OfType<SceneResource>().Single(x => x.Spawn.Key == spot.Key);
            var tip = point.DockOptions!.Deck[^1];
            var controls = new Dictionary<string, PlayerControl>();

            async Task<PlayerSoul> Join()
            {
                var player = await players.CreateAsync(stop);
                var soul = await entities.CreateAsync(id => new PlayerSoul(id, player.Id, logic, services.Ids), stop);
                var control = new PlayerControl { PlayerId = player.Id, SoulId = soul.Id, SessionId = Guid.NewGuid().ToString("N") };
                controls.Add(soul.Id, control);
                soul.EnterScene(world, PlayerControlIdentity.ControllerId(gate, control));
                await Move(soul, tip);
                return soul;
            }
            Task Move(PlayerSoul soul, GridCell cell) => soul.Visit.ReportPositionAsync(soul.Visit.Version, _ => Task.FromResult((cell.X, cell.Y)), stop);
            Task<InteractionResult> Fish(PlayerSoul soul, FishingAction action, string requestId) =>
                CombatChecks.Call<InteractionResult>(methods, new InteractWithTarget { Control = controls[soul.Id], SceneId = world.Id,
                    Version = soul.Visit.Version, TargetId = target.Id, RequestId = requestId, Fishing = action });

            var first = await Join();
            var second = await Join();
            await MongoArchiveChecks.ExpectErrorAsync(() => Fish(first, FishingAction.Cast, "closed"), StatusCode.FailedPrecondition);
            await MongoArchiveChecks.ExpectErrorAsync(() => Fish(first, FishingAction.Reel, "closed"), StatusCode.FailedPrecondition);
            await OpenDockAsync(point, second, calls, stop);
            await Move(second, tip);

            await Move(first, new GridCell(9, 5));
            await MongoArchiveChecks.ExpectErrorAsync(() => Fish(first, FishingAction.Cast, "near"), StatusCode.OutOfRange);
            await Move(first, tip);
            await MongoArchiveChecks.ExpectErrorAsync(() => Fish(first, FishingAction.None, "ordinary"), StatusCode.FailedPrecondition);
            await Fish(first, FishingAction.Cast, "abandoned");
            await Move(first, new GridCell(7, 6));
            await MongoArchiveChecks.ExpectErrorAsync(() => Fish(first, FishingAction.Reel, "abandoned"), StatusCode.OutOfRange);
            await Move(first, tip);
            await MongoArchiveChecks.ExpectErrorAsync(() => Fish(first, FishingAction.Reel, "abandoned"), StatusCode.FailedPrecondition);

            await Fish(first, FishingAction.Cast, "same-number");
            clock.Ms++;
            await Fish(second, FishingAction.Cast, "same-number");
            var firstView = await CombatChecks.View(methods, first);
            var secondView = await CombatChecks.View(methods, second);
            if (!firstView.HasRaining ||
                firstView.Raining ||
                firstView.Fishing?.DeepWaterItem != "cloud_eel" ||
                secondView.Fishing?.DeepWaterItem != "river_perch" ||
                secondView.Entities.Single(x => x.Id == target.Id).DeepFishing is not { RainItem: "cloud_eel", SunnyItem: "river_perch" })
            {
                throw new Exception("换日后的两名玩家没有分别保留雨竿、晴竿。");
            }
            clock.Ms += rules.WaitMilliseconds;
            var receipts = await Task.WhenAll(Fish(first, FishingAction.Reel, "same-number"), Fish(second, FishingAction.Reel, "same-number"));
            await Move(first, new GridCell(9, 5));
            await MongoArchiveChecks.ExpectErrorAsync(() => Fish(first, FishingAction.Reel, "same-number"), StatusCode.OutOfRange);
            await Move(first, tip);
            var retry = await Fish(first, FishingAction.Reel, "same-number");
            if (!receipts[0].Equals(retry) ||
                receipts.Any(reply => reply.FishingPhase != FishingPhase.Caught || reply.Pending) ||
                receipts[0].Harvest.ItemId != "cloud_eel" ||
                receipts[1].Harvest.ItemId != "river_perch" ||
                receipts[0].Harvest.SettlementId == receipts[1].Harvest.SettlementId ||
                target.Stock.Remaining != spot.Capacity - 2)
            {
                throw new Exception("两名玩家同号收竿没有分别结算各自的鱼获。");
            }
            foreach (var reply in receipts)
            {
                var id = reply.Harvest.BaseId;
                await entities.DestroyAsync(id, stop);
                var loaded = await players.LoadAsync(id, stop);
                var bag = await loaded.ReadInventoryAsync(id, config, stop);
                if (bag.Items.Where(stack => stack.Quantity > 0).Single() is not { Quantity: 1 } item || item.ItemId != reply.Harvest.ItemId)
                {
                    throw new Exception("重新加载背包后鱼获与原收据不符。");
                }
            }
            await scenes.CloseAsync(world);
        }, stop);
    }

    internal static void AdvanceToRain(ServerClock clock, FarmOptions farm)
    {
        long now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        long today = farm.GameDayAt(now);
        long rain = Enumerable.Range(1, 3).Select(offset => today + offset).First(farm.RainsOn);
        clock.ApplyOffset(clock.Offset + TimeSpan.FromMilliseconds(rain * farm.DayMilliseconds - now));
    }

    internal static async Task OpenDockAsync(SceneSinglePoint point, PlayerSoul contributor, IEntityCalls calls, CancellationToken stop)
    {
        var dock = point.DockOptions!;
        contributor.BaseHost = new ServerProcess(ProcessType.BaseSvr, 1).Name;
        await contributor.Visit.ReportPositionAsync(contributor.Visit.Version, _ => Task.FromResult((dock.Board.X, dock.Board.Y)), stop);
        // 预置交物所需的库存，走真实 Base 存档、码头扣款与场景确认。
        foreach (var (item, quantity) in dock.Materials)
        {
            await calls.CallAsync<SettlementReceipt>(contributor.BaseId, new ApplyResourceSettlement
            {
                BaseId = contributor.BaseId, SettlementId = $"stock-{item}", ItemId = item, Quantity = quantity
            }, stop);
        }
        foreach (var (item, quantity) in dock.Materials)
        {
            await point.ContributeDockAsync(contributor, new DockCommand { RequestId = $"dock-{item}", ItemId = item, Quantity = quantity }, stop);
        }
        if (point.DockStage != DockStage.Open)
        {
            throw new Exception("足额交物后码头仍未开放。");
        }
    }

    private static async Task CheckBlockAsync(ServerConfiguration config, SceneSpawn spot)
    {
        var image = new WorldBlockImage();
        var stock = new WorldStock { Spawn = spot.Key, Remaining = 2, Round = 1 };
        image.Stocks.Add("300", stock);
        var request = new WorldGather { Role = "100", RequestId = "rain", Target = "300", Settlement = "first-catch",
            ActorX = 8, ActorY = 6, DecisionUnixMs = 100_000 };
        WorldGrant Gather() => WorldBlockWorkers.Gather(image, config.MainScene!, config.SceneSpace.InteractionRadius, request, config.Dock);
        await MongoArchiveChecks.ExpectErrorAsync(() => Task.FromResult(Gather()), StatusCode.FailedPrecondition);
        request.DeepWaterItem = "fish";
        await MongoArchiveChecks.ExpectErrorAsync(() => Task.FromResult(Gather()), StatusCode.FailedPrecondition);
        request.DeepWaterItem = "cloud_eel";
        request.ActorX--;
        await MongoArchiveChecks.ExpectErrorAsync(() => Task.FromResult(Gather()), StatusCode.OutOfRange);
        request.ActorX++;
        var rainy = Gather();
        var repeat = Gather();
        if (!rainy.Equals(repeat) || rainy.Item != "cloud_eel" || stock.Remaining != 1)
        {
            throw new Exception("工作块没有以原雨竿的鱼种和结算号只扣一份库存。");
        }
    }
}
