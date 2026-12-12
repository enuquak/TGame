using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class EncounterChecks
{
    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    private static async Task CheckCancelledRegistrationAsync(SceneSinglePoints points, EntityManager entities,
        MemoryEntityRouters routers, LogicThread logic, IReadOnlyList<EncounterWave> plan, CancellationToken stop)
    {
        var scene = await points.OpenAsync(SceneKind.Dungeon, (id, instance) =>
            new SceneSinglePoint(id, instance, logic, BusinessPropertySchema.Create()), stop);
        var point = (SceneSinglePoint)scene.Entry!;
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        routers.BeforeRegister = (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                second.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return Task.CompletedTask;
        };
        using var closing = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            var creation = point.PublishWaveAsync(plan, 0, entities, closing.Token);
            await second.Task.WaitAsync(stop);
            if (point.Encounter != null || scene.SnapshotMembers().Length != 0)
            {
                throw new Exception("Partial wave was published before all registrations.");
            }
            closing.Cancel();
            try
            {
                await creation;
                throw new Exception("Cancelled wave was committed.");
            }
            catch (OperationCanceledException) when (closing.IsCancellationRequested)
            {
            }
            if (point.Encounter != null || scene.SnapshotMembers().Length != 0)
            {
                throw new Exception("Cancelled wave published members or progress.");
            }
        }
        finally
        {
            routers.BeforeRegister = null;
            await points.CloseAsync(scene);
        }
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var dungeon = config.DefaultDungeon!;
        var plan = config.Encounters[dungeon.Name];
        var clock = new Clock();
        var ids = services.Ids;
        await ids.InitializeAsync(stop);
        await using var logic = new LogicThread(config);
        logic.Start();
        await logic.InvokeAsync(async () =>
        {
            var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
            var routers = new MemoryEntityRouters(new RouterMember(router, true));
            var entities = new EntityManager(logic, ids, routers);
            var points = new SceneSinglePoints(logic, new SceneInstances(logic, ids, config.SceneSpace), entities);
            var scene = await points.OpenAsync(dungeon.Kind, (id, instance) =>
                new SceneSinglePoint(id, instance, logic, BusinessPropertySchema.Create()), stop);
            var point = (SceneSinglePoint)scene.Entry!;
            await point.InitializeResidentsAsync(dungeon, entities, stop);
            await point.InitializeEncounterAsync(dungeon, plan, entities, stop);
            point.Properties.ChallengeId = scene.Id;
            var residentIds = scene.SnapshotMembers().Select(member => member.Id).ToArray();
            var successor = new SceneSinglePoint(point.Id, scene, logic, BusinessPropertySchema.Create());
            successor.Properties.RestoreFull(point.Properties.CaptureFull());
            scene.Entry = successor;
            point = successor;
            await point.InitializeResidentsAsync(dungeon, entities, stop);
            await point.InitializeEncounterAsync(dungeon, plan, entities, stop);
            if (!scene.SnapshotMembers().Select(member => member.Id).SequenceEqual(residentIds))
            {
                throw new Exception("Replacing the SinglePoint respawned scene residents.");
            }
            await CheckCancelledRegistrationAsync(points, entities, routers, logic, plan, stop);
            var player = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids), stop);
            player.ApplyCombatStats(new PlayerCombatStats { Level = 1, BaseAttack = config.Levels[1].BaseAttack });
            player.EnterScene(scene);
            var methods = new PeerRpcMethods();
            new SceneViewService(logic, entities, clock).Bind(methods);
            var sequence = 0L;
            async Task Kill(SceneMonster monster)
            {
                await player.Visit.ReportPositionAsync(player.Visit.Version, _ => Task.FromResult((monster.X, monster.Y)));
                while (monster.Hp > 0)
                {
                    stop.ThrowIfCancellationRequested();
                    var previousHp = monster.Hp;
                    clock.Now += scene.Space.AttackIntervalMilliseconds;
                    var request = new AttackTarget
                    {
                        Sequence = ++sequence, TargetId = monster.Id, SoulId = player.Id,
                        Version = player.Visit.Version, SceneId = scene.Id
                    };
                    var result = player.Visit.Attack(player, request, clock);
                    if (!result.Hit || monster.Hp >= previousHp)
                    {
                        throw new InvalidOperationException("编排怪物在权威命中后应扣血。");
                    }
                    if (!result.Hit || result.MaxHp != monster.MaxHp || !result.Equals(player.Visit.Attack(player, request, clock)))
                    {
                        throw new Exception("Damage or duplicate attack receipt mismatch.");
                    }
                }
            }

            var facts = new List<ConfirmedDungeonCleared>();
            point.PublishClear = facts.Add;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var runner = point.RunWavesAsync(entities, lifetime.Token);
            try
            {
                var first = scene.VisibleTo(player.Id).OfType<SceneMonster>().ToArray();
                await Kill(first.Single(monster => monster.Spawn.Template == null));
                var pair = first.Where(monster => monster.Spawn.Template != null).ToArray();
                await Kill(pair[0]);
                if (point.Encounter!.Wave != 1 || point.Encounter.Completed || pair[1].Hp != pair[1].Spawn.Monster!.MaxHp)
                {
                    throw new Exception("Static or partial kills advanced a wave.");
                }

                var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                routers.BeforeRegister = (_, token) =>
                {
                    waiting.TrySetResult();
                    return release.Task.WaitAsync(token);
                };
                await Kill(pair[1]);
                await waiting.Task.WaitAsync(stop);
                var during = await CombatChecks.View(methods, player);
                if (during.Encounter.Wave != 1 || during.Entities.Any(actor => actor.Kind == "monster"))
                {
                    throw new Exception("Unregistered wave was visible.");
                }
                release.SetResult();
                while (point.Encounter.Wave == 1)
                {
                    await Task.Delay(1, stop);
                }

                var final = scene.VisibleTo(player.Id).OfType<SceneMonster>().Single();
                var snapshot = await CombatChecks.View(methods, player);
                if (snapshot.Encounter.Wave != 2 || snapshot.Encounter.Completed ||
                    snapshot.Entities.Single(actor => actor.Id == final.Id).Hp != plan[1].Spawns[0].Monster!.MaxHp)
                {
                    throw new Exception("Registered wave or template HP missing from snapshot.");
                }
                if (facts.Count != 0)
                {
                    throw new Exception("静态怪、未清空波次或非末波产生通关消息。");
                }
                point.Properties.ChallengeOwner = player.BaseId;
                point.Properties.PartyCode = "test";
                var ally = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids), stop);
                ally.EnterScene(scene);
                await Kill(final);
                ally.TryLeaveScene(scene.Id, ally.Visit.Version);
                var fact = facts.Single(entry => entry.BaseId == player.BaseId);
                point.ReplayClear();
                if (facts.Count != 4 ||
                    fact.EventId != scene.Id ||
                    fact.DungeonKey != dungeon.Name ||
                    !facts[2].Equals(fact) ||
                    facts[1].BaseId != ally.BaseId ||
                    !facts[1].Equals(facts[3]))
                {
                    throw new Exception("末波归属或补发的挑战身份不一致。");
                }
                player.TryLeaveScene(scene.Id, player.Visit.Version);
                player.EnterScene(scene);
                var reentry = await CombatChecks.View(methods, player);
                if (!reentry.Encounter.Completed || reentry.Encounter.TotalWaves != 2 ||
                    reentry.Entities.Any(actor => actor.Kind == "monster"))
                {
                    throw new Exception("Completed scene changed after reentry.");
                }
            }
            finally
            {
                lifetime.Cancel();
                try
                {
                    await runner;
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                }
                scene.Entry = (SceneSinglePoint)entities.Find(point.Id)!;
                await points.CloseAsync(scene);
            }
        }, stop);
    }
}
