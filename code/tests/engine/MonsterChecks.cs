using TGame;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class MonsterChecks
{
    internal static async Task RunAsync(TestServices services, string mode)
    {
        var ids = services.Ids;
        await ids.InitializeAsync();
        var config = TestNodes.LoadConfiguration();
        await using var logic = new LogicThread(config);
        logic.Start();
        await logic.InvokeAsync(async () =>
        {
            var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
            var entities = new EntityManager(logic, ids, new MemoryEntityRouters(new RouterMember(router, true)));
            var scenes = new SceneInstances(logic, ids, config.SceneSpace);
            var points = new SceneSinglePoints(logic, scenes, entities);
            var schema = BusinessPropertySchema.Create();
            var world = await points.OpenAsync(SceneKind.World, (id, scene) => new SceneSinglePoint(id, scene, logic, schema));
            var point = (SceneSinglePoint)world.Entry!;
            await point.InitializeResidentsAsync(config.MainScene!, entities, default);
            var player = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids));
            player.EnterScene(world);
            var monster = world.VisibleTo(player.Id).OfType<SceneMonster>().Single();
            monster.Tick(world);
            if (monster.Target != player || monster.Intent != MonsterIntent.Chase || monster.Status != NodeStatus.Running)
            {
                throw new Exception("Expected a chase intent for the admitted player.");
            }

            if (mode == "--monster-decision")
            {
                player.TryLeaveScene(world.Id, player.Visit.Version);
                monster.Tick(world);
                var actor = SceneViewService.Capture(monster, false);
                if (monster.Target != null || actor.Behavior != "Wait" || actor.BehaviorStatus != "Success")
                {
                    throw new Exception("A departing target must release the chase.");
                }
            }

            await points.CloseAsync(world);
        });
    }
}
