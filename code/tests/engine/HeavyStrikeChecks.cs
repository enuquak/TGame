using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class HeavyStrikeChecks
{
    private sealed class Clock : TimeProvider
    {
        internal long Now = 1000;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Now);
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var clock = new Clock();
        var ids = services.Ids;
        await ids.InitializeAsync(stop);
        await using var logic = new LogicThread(config);
        logic.Start();
        await logic.InvokeAsync(async () =>
        {
            var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
            var entities = new EntityManager(logic, ids, new MemoryEntityRouters(new RouterMember(router, true)));
            var points = new SceneSinglePoints(logic, new SceneInstances(logic, ids, config.SceneSpace), entities);
            var schema = BusinessPropertySchema.Create();
            var scene = await points.OpenAsync(SceneKind.Dungeon, (id, instance) => new SceneSinglePoint(id, instance, logic, schema), stop);
            var point = (SceneSinglePoint)scene.Entry!;
            var original = point;
            var definition = config.DefaultDungeon!;
            var plan = config.Encounters[definition.Name];
            var player = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids), stop);
            var methods = new PeerRpcMethods();
            new SceneViewService(logic, entities, clock).Bind(methods);
            try
            {
                point.Properties.DefinitionName = definition.Name;
                point.Properties.ChallengeId = scene.Id;
                point.Properties.ChallengeOwner = player.BaseId;
                await point.PublishWaveAsync(plan, plan.Count - 1, entities, stop);
                player.EnterScene(scene);
                var boss = scene.SnapshotMembers().OfType<SceneMonster>().Single();
                var strike = boss.Spawn.Monster!.HeavyStrike!;
                void Tick() => boss.Tick(scene, clock);
                Task<SceneView> View() => CombatChecks.View(methods, player);
                Tick();
                var warning = (await View()).Combat.Warning;
                if (warning.X != player.X || warning.Y != player.Y || warning.EndsAt != clock.Now + strike.WindupMs)
                {
                    throw new Exception("预警坐标或截止时间错误。");
                }
                await player.Visit.ReportPositionAsync(player.Visit.Version, _ => Task.FromResult((warning.X + strike.Radius + 1, warning.Y)));
                clock.Now = warning.EndsAt;
                Tick();
                if ((await View()).Combat is not { Hp: 100, Warning: null })
                {
                    throw new Exception("躲开重击仍然扣血。");
                }
                while (!point.IsDown(player))
                {
                    clock.Now += strike.CooldownMs;
                    Tick();
                    clock.Now += strike.WindupMs - 1;
                    var hp = (await View()).Combat.Hp;
                    Tick();
                    if (point.ReadCombat(player)!.Hp != hp)
                    {
                        throw new Exception("预警提前结算。");
                    }
                    clock.Now++;
                    Tick();
                    Tick();
                    if (point.ReadCombat(player)!.Hp != Math.Max(0, hp - strike.Damage))
                    {
                        throw new Exception("命中次数错误。");
                    }
                }

                var priorVersion = player.Visit.Version;
                player.TryLeaveScene(scene.Id, priorVersion);
                player.EnterScene(scene);
                var successor = new SceneSinglePoint(point.Id, scene, logic, schema);
                successor.Properties.RestoreFull(point.Properties.CaptureFull());
                point = successor;
                scene.Entry = point;
                await point.InitializeEncounterAsync(definition, plan, entities, stop);
                var move = await CombatChecks.Call<SceneView>(methods, new MoveScenePlayer
                {
                    SoulId = player.Id, Version = player.Visit.Version, SceneId = scene.Id, Sequence = 1, Dx = 1
                });
                var attack = await CombatChecks.Call<AttackResult>(methods, new AttackTarget
                {
                    SoulId = player.Id, Version = player.Visit.Version, SceneId = scene.Id, Sequence = 1, TargetId = boss.Id
                });
                if (priorVersion == player.Visit.Version || !move.Combat.Down || player.X != 0 || attack.Reason != "down")
                {
                    throw new Exception("入场或快照恢复绕过倒地。");
                }
            }
            finally
            {
                scene.Entry = original;
                await points.CloseAsync(scene);
            }
        }, stop);
    }
}
