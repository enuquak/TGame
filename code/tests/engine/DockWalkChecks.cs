using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class DockWalkChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        await using var logic = new LogicThread(config);
        logic.Start();
        await logic.InvokeAsync(async () =>
        {
            var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
            var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
            var points = new SceneSinglePoints(logic, new SceneInstances(logic, services.Ids, config.SceneSpace), entities);
            var schema = BusinessPropertySchema.Create();
            var scene = await points.OpenAsync(SceneKind.World, (id, instance) =>
                new SceneSinglePoint(id, instance, logic, schema, dock: config.Dock), stop);
            var point = (SceneSinglePoint)scene.Entry!;
            await point.InitializeResidentsAsync(config.MainScene!, entities, stop);
            await point.OpenDockAsync(new MemoryWorldCheckpoints(), config.MainScene!, stop);
            var methods = new PeerRpcMethods();
            new SceneViewService(logic, entities, TimeProvider.System).Bind(methods);
            async Task<PlayerSoul> Enter()
            {
                var player = await entities.CreateAsync(id => new PlayerSoul(id, services.Ids.GenId(), logic, services.Ids), stop);
                player.EnterScene(scene);
                return player;
            }
            var walker = await Enter();
            var witness = await Enter();
            await WalkStagesAsync(point, walker, witness, move => CombatChecks.Call<SceneView>(methods, move),
                () => CombatChecks.View(methods, witness), stop);
        }, stop);
        await WorldHandoffChecks.RunAsync(services, stop, coordinator: false, restart: false, dockWalk: true);
    }

    internal static async Task WalkStagesAsync(SceneSinglePoint point, PlayerSoul walker, PlayerSoul witness,
        Func<MoveScenePlayer, Task<SceneView>> move, Func<Task<SceneView>> observe, CancellationToken stop)
    {
        var dock = point.DockOptions ?? throw new Exception("主场景缺少码头。");
        var shore = dock.Board;
        var deck = dock.Deck;
        if (shore != new GridCell(4, 6) || !deck.SequenceEqual(Enumerable.Range(5, 4).Select(x => new GridCell(x, 6))))
        {
            throw new Exception("示例栈桥应从 (4,6) 岸边连接至 (8,6)。");
        }
        await walker.Visit.ReportPositionAsync(walker.Visit.Version, _ => Task.FromResult((shore.X, shore.Y)), stop);
        await witness.Visit.ReportPositionAsync(witness.Visit.Version, _ => Task.FromResult((shore.X, shore.Y - 1)), stop);
        async Task Step(long sequence, DockStage stage, GridCell expected)
        {
            var beyond = new GridCell(deck[^1].X + 1, shore.Y);
            if (point.CanWalkStraight(shore, beyond) != (stage == DockStage.Open))
            {
                throw new Exception("大步长必须检查途中经过的每一格栈桥。");
            }
            await Task.Delay(point.Scene.Space.MoveIntervalMilliseconds + 1, stop);
            var receipt = await move(new MoveScenePlayer
            {
                SoulId = walker.Id, SceneId = point.Scene.Id, Version = walker.Visit.Version, Dx = 1, Sequence = sequence
            });
            var neighbor = await observe();
            if (receipt.LastSequence != sequence || receipt.DockBoard?.Stage != stage || !receipt.DockBoard.Equals(neighbor.DockBoard))
            {
                throw new Exception("移动回执与旁观者应看到同一修缮阶段和栈桥。");
            }
            if (!deck.SequenceEqual(receipt.DockBoard.Deck.Select(cell => new GridCell(cell.X, cell.Y))))
            {
                throw new Exception("场景快照中的栈桥与碰撞几何不同。");
            }
            ExpectPosition(receipt, walker.Id, expected.X, expected.Y);
            ExpectPosition(neighbor, walker.Id, expected.X, expected.Y);
        }

        // 用已付款回执驱动真实交物记录；测试的本机和远端移动均读取入口的 DockStage。
        witness.BaseHost = new ServerProcess(ProcessType.BaseSvr, 1).Name;
        point.PayDock = (debit, _) => Task.FromResult(new DockDebitReceipt
        {
            Debit = debit, Outcome = DockDebitReceipt.Types.Outcome.Paid
        });
        Task Deliver(string item) => point.ContributeDockAsync(witness, new DockCommand
        {
            RequestId = Guid.NewGuid().ToString("N"), ItemId = item, Quantity = dock.Materials[item]
        }, stop);
        await Step(1, DockStage.Ruined, shore);
        await Deliver(dock.FrameItem);
        await Step(2, DockStage.Frame, shore);
        foreach (var item in dock.Materials.Keys.Where(item => item != dock.FrameItem))
        {
            await Deliver(item);
        }
        // 重投被骨架挡住的输入不能开桥后补走一步。
        await Step(2, DockStage.Open, shore);
        long sequence = 2;
        foreach (var cell in deck)
        {
            await Step(++sequence, DockStage.Open, cell);
        }
        await Step(sequence, DockStage.Open, deck[^1]);
    }

    private static void ExpectPosition(SceneView view, string soul, int x, int y)
    {
        var actor = view.Entities.Single(a => a.Id == soul);
        if (actor.X != x || actor.Y != y)
        {
            throw new Exception($"栈桥移动应在 ({x},{y})，实际为 ({actor.X},{actor.Y})。");
        }
    }
}
