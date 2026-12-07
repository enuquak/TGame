using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static partial class FishingChecks
{
    private sealed class Clock : TimeProvider
    {
        internal long Ms;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Ms;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(Ms);
    }

    private static async Task RejectAsync(StatusCode code, Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (RpcException error) when (error.StatusCode == code)
        {
            return;
        }
        throw new Exception($"钓鱼请求应被拒绝为 {code}。");
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var main = config.MainScene!;
        var perch = main.Spawns.SingleOrDefault(spawn => spawn.Key == "river-bend" && spawn.ItemId == "river_perch");
        if (perch == null || (perch.X, perch.Y) != (8, 3))
        {
            throw new Exception("主世界 (8,3) 缺少河湾河鲈专用钓点。");
        }

        if (!main.Spawns.Any(spawn => spawn.Key == "shoal" && spawn.ItemId == "fish"))
        {
            throw new Exception("原有采集鱼群缺失。");
        }

        if (config.Items[perch.ItemId] != "河鲈" || perch.Fishing is not { } rules ||
            config.Scenes.Values.SelectMany(scene => scene.Spawns)
                .Count(spawn => spawn.ItemId == perch.ItemId && spawn.Fishing?.DeepWaterRainItem == null) != 1)
        {
            throw new Exception("普通河鲈钓点应保留原物品和独立入口。");
        }

        await using var logic = new LogicThread(config);
        logic.Start();
        var clock = new Clock();
        var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
        var gate = new PeerIdentity(new ServerProcess(ProcessType.GateSvr, 1).Name, 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var schema = BusinessPropertySchema.Create();
        var commands = new MemoryArchiveCommands();
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collection = new EntityStorageOptions().CollectionName;
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), collection, async (command, token) =>
        {
            var result = await commands.ExecuteAsync(command, token);
            if (command.GetValue("findAndModify", "").AsString == collection &&
                command["update"].AsBsonDocument.Contains("$currentDate") && written.TrySetResult())
            {
                await release.Task.WaitAsync(token);
                throw new RpcException(new Status(StatusCode.Unavailable, "模拟鱼获已落档，确认丢失。"));
            }
            return result;
        });
        var players = new PlayerService(logic, entities, schema, new EntityPersistence(logic, services.Ids, store), services.Ids);
        var inventory = new EntityMethods();
        InventoryProtocol.Bind(inventory, config);
        QuestProtocol.Bind(inventory, config);
        var calls = new EntityDispatcher(logic, entities, inventory, services.Log);
        var rpc = new PeerRpcMethods();
        new SceneInteractions(logic, entities, calls, config).Bind(rpc);
        new SceneViewService(logic, entities, clock).Bind(rpc);
        await logic.InvokeAsync(async () =>
        {
            var scenes = new SceneSinglePoints(logic, new SceneInstances(logic, services.Ids, config.SceneSpace), entities);
            var world = await scenes.OpenAsync(main.Kind, (id, scene) => new SceneSinglePoint(id, scene, logic, schema, clock), stop);
            var point = (SceneSinglePoint)world.Entry!;
            await point.InitializeResidentsAsync(main, entities, stop);
            var player = await players.CreateAsync(stop);
            var soul = await entities.CreateAsync(id => new PlayerSoul(id, player.Id, logic, services.Ids), stop);
            var control = new PlayerControl { PlayerId = player.Id, SoulId = soul.Id, SessionId = Guid.NewGuid().ToString("N") };
            var controller = PlayerControlIdentity.ControllerId(gate, control);
            soul.EnterScene(world, controller);
            var view = await CombatChecks.View(rpc, soul);
            var rod = view.Entities.Single(actor => actor.Kind == "fishing" && actor.SpawnKey == perch.Key);
            var stock = ((SceneResource)world.FindMember(rod.Id)!).Stock;
            var command = new InteractWithTarget { Control = control, SceneId = world.Id, Version = view.Version, TargetId = rod.Id };
            Task<InteractionResult> Act(FishingAction action, string request)
            {
                command.Fishing = action;
                command.RequestId = request;
                return CombatChecks.Call<InteractionResult>(rpc, command);
            }
            async Task Phase(FishingPhase expected, FishingAction action, string request)
            {
                var reply = await Act(action, request);
                if (reply.FishingPhase != expected ||
                    reply.RequestId != request ||
                    reply.TargetId != rod.Id ||
                    reply.Version != view.Version)
                {
                    throw new Exception($"预期 {request}/{expected}，实际 {reply.FishingPhase}。");
                }
            }
            async Task Step(int dx, int dy)
            {
                clock.Ms += config.SceneSpace.MoveIntervalMilliseconds;
                var moved = await CombatChecks.Call<SceneView>(rpc, new MoveScenePlayer { SoulId = soul.Id, SceneId = world.Id,
                    Version = view.Version, Sequence = soul.Visit.LastSequence + 1, Dx = dx, Dy = dy });
                var self = moved.Entities.Single(actor => actor.Id == soul.Id);
                if (self.X != soul.X || self.Y != soul.Y)
                {
                    throw new Exception("移动与权威坐标不符。");
                }
            }

            await RejectAsync(StatusCode.OutOfRange, () => Act(FishingAction.Cast, "far"));
            var shoal = view.Entities.Single(actor => actor.Kind == "fish");
            command.TargetId = view.Entities.Single(actor => actor.SpawnKey == "guide").Id;
            if ((await Act(FishingAction.None, "meet")).Dialogue.Confirmation.MatchedSteps["meet_guide"] != 1)
            {
                throw new Exception("未能从守桥人接到原采鱼任务。");
            }
            command.TargetId = rod.Id;
            // W 三格、D 八格，走真实移动 RPC，覆盖出生点到钓点的通行格。
            for (int y = 0; y < perch.Y; y++)
            {
                await Step(0, 1);
            }
            for (int x = 0; x < perch.X; x++)
            {
                await Step(1, 0);
            }
            if ((soul.X, soul.Y) != (8, 3))
            {
                throw new Exception("W、D 路线未到达岸边。");
            }
            await RejectAsync(StatusCode.FailedPrecondition, () => Act(FishingAction.None, "bypass"));
            await RejectAsync(StatusCode.AlreadyExists, () => Act(FishingAction.Cast, "meet"));
            await RejectAsync(StatusCode.FailedPrecondition, () => Act(FishingAction.Reel, "uncast"));
            await Phase(FishingPhase.Waiting, FishingAction.Cast, "early");
            clock.Ms += rules.WaitMilliseconds - 1;
            await Phase(FishingPhase.Waiting, FishingAction.Cast, "early");
            await Phase(FishingPhase.Early, FishingAction.Reel, "early");
            await Phase(FishingPhase.Waiting, FishingAction.Cast, "late");
            clock.Ms += rules.WaitMilliseconds + rules.BiteMilliseconds;
            await Phase(FishingPhase.Escaped, FishingAction.Reel, "late");
            await Phase(FishingPhase.Waiting, FishingAction.Cast, "left-bank");
            for (int step = 0; step <= config.SceneSpace.InteractionRadius; step++)
            {
                await Step(1, 0);
            }
            await RejectAsync(StatusCode.OutOfRange, () => Act(FishingAction.Reel, "left-bank"));
            await Step(-1, 0);
            await RejectAsync(StatusCode.FailedPrecondition, () => Act(FishingAction.Reel, "left-bank"));
            await Phase(FishingPhase.Waiting, FishingAction.Cast, "left-world");
            soul.TryLeaveScene(world.Id, view.Version);
            soul.EnterScene(world, controller);
            await RejectAsync(StatusCode.FailedPrecondition, () => Act(FishingAction.Reel, "left-world"));
            view = await CombatChecks.View(rpc, soul);
            command.Version = view.Version;
            await soul.Visit.ReportPositionAsync(view.Version, _ => Task.FromResult((rod.X, rod.Y)), stop);
            await RejectAsync(StatusCode.FailedPrecondition, () => Act(FishingAction.Reel, "left-world"));
            var session = control.SessionId;
            control.SessionId = Guid.NewGuid().ToString("N");
            await RejectAsync(StatusCode.PermissionDenied, () => Act(FishingAction.Cast, "foreign"));
            control.SessionId = session;
            if (stock.Remaining != perch.Capacity || point.Properties.HarvestRecords.Count != 0)
            {
                throw new Exception("失败的收竿消耗了资源或生成了入包收据。");
            }

            await Phase(FishingPhase.Waiting, FishingAction.Cast, "catch");
            await RejectAsync(StatusCode.FailedPrecondition, () => Act(FishingAction.Cast, "overlap"));
            clock.Ms += rules.WaitMilliseconds;
            if ((await CombatChecks.View(rpc, soul)).Fishing?.Phase != FishingPhase.Bite)
            {
                throw new Exception("咬钩首毫秒没有向本人显示浮漂。");
            }
            var first = Act(FishingAction.Reel, "catch");
            await written.Task.WaitAsync(stop);
            var concurrent = Act(FishingAction.Reel, "catch");
            try
            {
                await RejectAsync(StatusCode.FailedPrecondition, () => Act(FishingAction.Cast, "during-save"));
                if (concurrent.IsCompleted || (await CombatChecks.View(rpc, soul)).Fishing?.Phase != FishingPhase.Settling)
                {
                    throw new Exception("存档回执尚未返回时，重入收竿提前结束。");
                }
            }
            finally
            {
                release.TrySetResult();
            }
            var pending = await Task.WhenAll(first, concurrent);
            if (!pending[0].Pending || !pending[0].Equals(pending[1]) || pending[0].FishingPhase != FishingPhase.Settling)
            {
                throw new Exception("丢失入包确认时应保留同一次待确认收竿。");
            }
            clock.Ms += rules.BiteMilliseconds;
            var reserved = point.FindHarvest(player.Id, "catch");
            if (reserved is not { Accepted: true, Delivered: false } || stock.Remaining != perch.Capacity - 1)
            {
                throw new Exception("回执丢失后应留下已扣量、尚未确认的原结算。");
            }
            await entities.DestroyAsync(player.Id, stop);
            soul.TryLeaveScene(world.Id, view.Version);
            soul.EnterScene(world, controller);
            await RejectAsync(StatusCode.FailedPrecondition, () => Act(FishingAction.Reel, "catch"));
            view = await CombatChecks.View(rpc, soul);
            command.Version = view.Version;
            await RejectAsync(StatusCode.OutOfRange, () => Act(FishingAction.Reel, "catch"));
            await soul.Visit.ReportPositionAsync(view.Version, _ => Task.FromResult((rod.X, rod.Y)), stop);
            await RejectAsync(StatusCode.FailedPrecondition, () => Act(FishingAction.Reel, "never-accepted"));

            var stranger = await entities.CreateAsync(id => new PlayerSoul(id, services.Ids.GenId(), logic, services.Ids), stop);
            var foreign = command.Clone();
            foreign.RequestId = "catch";
            foreign.Control = new PlayerControl { PlayerId = stranger.BaseId, SoulId = stranger.Id, SessionId = Guid.NewGuid().ToString("N") };
            stranger.EnterScene(world, PlayerControlIdentity.ControllerId(gate, foreign.Control));
            foreign.Version = stranger.Visit.Version;
            await stranger.Visit.ReportPositionAsync(foreign.Version, _ => Task.FromResult((rod.X, rod.Y)), stop);
            await RejectAsync(StatusCode.FailedPrecondition, () => CombatChecks.Call<InteractionResult>(rpc, foreign));

            var recovering = await Act(FishingAction.Reel, "catch");
            if (!recovering.Pending ||
                recovering.FishingPhase != FishingPhase.Settling ||
                recovering.Harvest.SettlementId != reserved.SettlementId ||
                point.FindHarvest(player.Id, "catch") != reserved ||
                stock.Remaining != perch.Capacity - 1)
            {
                throw new Exception("重进后 Base 尚未上线时，应保留原待确认结算和扣量。");
            }
            await players.LoadAsync(player.Id, stop);
            var replies = await Task.WhenAll(Act(FishingAction.Reel, "catch"), Act(FishingAction.Reel, "catch"));
            var receipt = replies[0].Harvest;
            if (!replies[0].Equals(replies[1]) ||
                replies[0].Pending ||
                replies[0].FishingPhase != FishingPhase.Caught ||
                receipt is not { SettlementId.Length: > 0, ItemId: "river_perch", Quantity: 1, BalanceAfter: 1 } ||
                receipt.SettlementId != pending[0].Harvest.SettlementId ||
                point.FindHarvest(player.Id, "catch") != (reserved with { BalanceAfter = 1 }) ||
                stock.Remaining != perch.Capacity - 1 ||
                point.Properties.HarvestRecords.Count != 1)
            {
                throw new Exception("同一收竿重投应只扣一份库存并取得同一入包收据。");
            }
            await entities.DestroyAsync(player.Id, stop);
            var loaded = await players.LoadAsync(player.Id, stop);
            var bag = await loaded.ReadInventoryAsync(player.Id, config, stop);
            if (bag.Items.Single() is not { ItemId: "river_perch", DisplayName: "河鲈", Quantity: 1 })
            {
                throw new Exception("重新加载角色后背包应只有本次钓到的一条河鲈。");
            }
            await Phase(FishingPhase.Waiting, FishingAction.Cast, "depleted");
            if (!(await Act(FishingAction.Reel, "catch")).Equals(replies[0]))
            {
                throw new Exception("重新抛竿后重投旧收据改变了结算。");
            }
            clock.Ms += rules.WaitMilliseconds;
            await Phase(FishingPhase.Empty, FishingAction.Reel, "depleted");
            var query = new GetQuests { OwnerBaseId = player.Id, SceneKey = main.Name };
            var before = await calls.CallAsync<QuestSnapshot>(loaded.Id, query, stop);
            if (before.Chapter.Target != "fish" || before.Quests.Single(q => q.QuestId == "meet_guide").Completed)
            {
                throw new Exception("河鲈误算入了银鳞鱼任务。");
            }
            command.TargetId = shoal.Id;
            await soul.Visit.ReportPositionAsync(view.Version, _ => Task.FromResult((shoal.X, shoal.Y)), stop);
            await RejectAsync(StatusCode.InvalidArgument, () => Act(FishingAction.Cast, "wrong-spot"));
            var ordinary = await Act(FishingAction.None, "ordinary");
            var after = await calls.CallAsync<QuestSnapshot>(loaded.Id, query, stop);
            if (ordinary.Harvest.ItemId != "fish" ||
                after.Chapter.Target != "guide" ||
                !after.Quests.Single(q => q.QuestId == "meet_guide").Completed)
            {
                throw new Exception("原鱼群未能按普通采集完成守桥人任务。");
            }
            await scenes.CloseAsync(world);
        }, stop);
        await WorldHandoffChecks.RunAsync(services, stop, coordinator: false, restart: false, fishing: true);
        await DistributedGateChecks.RunAsync(services, stop, scenario: address => CheckGateAsync(address, config, stop));
    }

    internal static async Task CheckHostedAsync(InteractWithTarget request, Func<InteractWithTarget, Task<InteractionResult>> send,
        Func<Task<SceneView>> witnessView, Func<Task<SceneView>> ownerView, Action advance, Func<Task<WorldBlockReply>> readWorker, string expectedItem)
    {
        await RejectAsync(StatusCode.FailedPrecondition, () => send(request));
        request.Fishing = FishingAction.Cast;
        if ((await send(request)).FishingPhase != FishingPhase.Waiting)
        {
            throw new Exception("分块钓点没有抛竿。");
        }
        advance();
        if ((await witnessView()).Fishing != null || (await ownerView()).Fishing?.Phase != FishingPhase.Bite)
        {
            throw new Exception("分块观察时浮漂应只对抛竿者可见。");
        }
        request.Fishing = FishingAction.Reel;
        var caught = await send(request);
        var replay = await send(request);
        var block = (await readWorker()).Image;
        var grant = block.Grants.Values.Single();
        if (!replay.Equals(caught) ||
            caught.FishingPhase != FishingPhase.Caught ||
            caught.Pending ||
            caught.Harvest is not { Quantity: 1, BalanceAfter: 1 } ||
            caught.Harvest.ItemId != expectedItem ||
            grant.Item != expectedItem ||
            grant.Settlement != caught.Harvest.SettlementId ||
            block.Stocks[request.TargetId].Remaining != 0)
        {
            throw new Exception("跨块收竿没有对应唯一的宿主扣量和 Base 入包收据。");
        }
    }
}
