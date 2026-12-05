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
            int level = mode == "--attack-damage" ? 2 : 1;
            player.ApplyCombatStats(new() { Level = level, BaseAttack = config.Levels[level].BaseAttack });
            if (level > 1)
            {
                player.ApplyCombatStats(new() { Level = 1, BaseAttack = config.Levels[1].BaseAttack });
                if (player.BaseAttack != config.Levels[level].BaseAttack)
                {
                    throw new Exception("迟到的低等级回执覆盖了角色攻击力。");
                }
            }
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
                monster.Tick(world);
                var actor = SceneViewService.Capture(monster, false);
                if (monster.Target != null || actor.Behavior != "Wait" || actor.BehaviorStatus != "Success")
                {
                    throw new Exception("A departing target must release the chase.");
                }
            }

            if (mode == "--monster-path")
            {
                for (int i = 0; i < 12; i++)
                {
                    var before = new GridCell(monster.X, monster.Y);
                    monster.Tick(world);
                    var at = new GridCell(monster.X, monster.Y);
                    if (point.BlockedCells.Contains(at) || Math.Abs(before.X - at.X) + Math.Abs(before.Y - at.Y) > 1)
                    {
                        throw new Exception("Monster crossed a wall or skipped a grid step.");
                    }
                }
                if (Math.Abs(monster.X) + Math.Abs(monster.Y) != 1 || monster.Status != NodeStatus.Success)
                {
                    throw new Exception("Expected the monster to reach an adjacent walkable cell.");
                }

                HashSet<GridCell> sealedRoom = [new(1, 0), new(0, 1), new(-1, 0), new(0, -1)];
                if (SceneMonster.NextStep(default, new(3, 3), 0, config.SceneSpace, sealedRoom) != null)
                {
                    throw new Exception("An enclosed cell should produce no path.");
                }
            }
            if (mode == "--attack-target")
            {
                await CombatChecks.AdmissionAsync(logic, entities, player, monster);
            }
            if (mode is "--attack-damage" or "--monster-death")
            {
                var witness = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids));
                witness.EnterScene(world);
                if (mode == "--monster-death")
                {
                    await CombatChecks.DeathAsync(logic, entities, player, witness, monster);
                }
                else
                {
                    await CombatChecks.DamageAsync(logic, entities, player, witness, monster);
                }
            }
            await points.CloseAsync(world);
        });
    }
}
