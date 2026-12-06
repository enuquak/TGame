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
            var plan = config.Encounters[definition.Name].ToArray();
            // 同一波含普通怪，用于覆盖重置时已经兑现的死亡。
            var minion = plan[0].Spawns[0] with { Key = "retry-minion" };
            plan[^1] = plan[^1] with { Spawns = [.. plan[^1].Spawns, minion] };
            var player = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids), stop);
            var methods = new PeerRpcMethods();
            new SceneViewService(logic, entities, clock).Bind(methods);
            try
            {
                point.Properties.DefinitionName = definition.Name;
                point.Properties.ChallengeId = scene.Id;
                point.Properties.ChallengeOwner = player.BaseId;
                await point.PublishWaveAsync(plan, plan.Length - 1, entities, stop);
                player.EnterScene(scene);
                var boss = scene.SnapshotMembers().OfType<SceneMonster>().Single(m => m.Spawn.Monster!.HeavyStrike != null);
                var firstMinion = scene.SnapshotMembers().OfType<SceneMonster>().Single(m => m.Spawn.Key == minion.Key);
                player.ApplyCombatStats(new PlayerCombatStats { Level = 1, BaseAttack = 100 });
                var firstKill = player.Visit.Attack(player, new AttackTarget { TargetId = firstMinion.Id, Sequence = 1 }, clock);
                if (!firstKill.Dead || firstKill.RepeatDeath)
                {
                    throw new Exception("普通怪首次死亡归属错误。");
                }
                var strike = boss.Spawn.Monster!.HeavyStrike!;
                void Tick() => boss.Tick(scene, clock);
                Task<SceneView> View() => CombatChecks.View(methods, player);
                Tick();
                var warning = (await View()).Combat.Warning;
                if (warning.X != player.X ||
                    warning.Y != player.Y ||
                    warning.EndsAt != clock.Now + strike.WindupMs ||
                    warning.RemainingMs != strike.WindupMs)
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
                    // 截止时间恰好到达，即使定时器尚未调度，快照也必须先结算。
                    var due = await View();
                    if (due.Combat.Warning != null)
                    {
                        throw new Exception("已到期预警仍在等待下个 tick。");
                    }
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
                var retry = new RetryChallengeWave
                {
                    SceneId = scene.Id, SoulId = player.Id, Version = priorVersion,
                    RequestId = "first", RetryToken = move.Combat.RetryToken
                };
                async Task RejectRetry(Grpc.Core.StatusCode code)
                {
                    try
                    {
                        await CombatChecks.Call<SceneView>(methods, retry);
                    }
                    catch (Grpc.Core.RpcException error) when (error.StatusCode == code)
                    {
                        return;
                    }
                    throw new Exception("无效重试通过了校验。");
                }
                await RejectRetry(Grpc.Core.StatusCode.FailedPrecondition);
                retry.Version = player.Visit.Version;
                var restored = await Task.WhenAll(CombatChecks.Call<SceneView>(methods, retry),
                    CombatChecks.Call<SceneView>(methods, retry));
                if (restored.Any(v => v.Combat.Down || v.Combat.Hp != v.Combat.MaxHp || v.Combat.Warning != null ||
                    v.Encounter.Wave != plan.Length || v.Encounter.Completed) || entities.Find(boss.Id) != null ||
                    scene.SnapshotMembers().OfType<SceneMonster>().Count() != 2)
                {
                    throw new Exception("重复重试改变了波号、实体数量或玩家恢复结果。");
                }
                var oldTarget = player.Visit.Attack(player, new AttackTarget { Sequence = 2, TargetId = boss.Id }, clock);
                var replacement = scene.SnapshotMembers().OfType<SceneMonster>().Single(m => m.Spawn.Key == minion.Key);
                var secondKill = player.Visit.Attack(player, new AttackTarget { Sequence = 3, TargetId = replacement.Id }, clock);
                if (oldTarget.Hit || !secondKill.Dead || !secondKill.RepeatDeath)
                {
                    throw new Exception("旧目标仍能受击，或重试后重复产生死亡事件。");
                }

                point.HitOwner(100);
                var secondDown = (await View()).Combat;
                await CombatChecks.Call<SceneView>(methods, retry);
                retry.RequestId = "late";
                await RejectRetry(Grpc.Core.StatusCode.FailedPrecondition);
                retry.RequestId = "first";
                retry.RetryToken = secondDown.RetryToken;
                await RejectRetry(Grpc.Core.StatusCode.AlreadyExists);
                if (!point.IsDown(player) || secondDown.RetryToken == move.Combat.RetryToken)
                {
                    throw new Exception("旧令牌重置了后续失败。");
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
