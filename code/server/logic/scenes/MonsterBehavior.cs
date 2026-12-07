using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal enum NodeStatus { Failure, Success, Running }
internal enum MonsterIntent { Wait, Chase, ReturnHome, Patrol }

internal delegate NodeStatus BehaviorNode(SceneMonster monster);

internal static class BehaviorTree
{
    internal static BehaviorNode Selector(params BehaviorNode[] nodes) => monster =>
    {
        foreach (var node in nodes)
        {
            var result = node(monster);
            if (result != NodeStatus.Failure)
            {
                return result;
            }
        }
        return NodeStatus.Failure;
    };

    internal static BehaviorNode Sequence(params BehaviorNode[] nodes) => monster =>
    {
        foreach (var node in nodes)
        {
            var result = node(monster);
            if (result != NodeStatus.Success)
            {
                return result;
            }
        }
        return NodeStatus.Success;
    };

    internal static BehaviorNode Condition(Func<SceneMonster, bool> predicate) =>
        monster => predicate(monster) ? NodeStatus.Success : NodeStatus.Failure;
}

public sealed partial class SceneMonster
{
    private static readonly BehaviorNode Decide = BehaviorTree.Selector(
        BehaviorTree.Sequence(BehaviorTree.Condition(monster => monster.Target != null),
            monster => monster.Act(MonsterIntent.Chase)),
        BehaviorTree.Sequence(BehaviorTree.Condition(monster => monster.Spawn.Patrol.HasValue),
            monster => monster.Act(MonsterIntent.Patrol)),
        BehaviorTree.Sequence(BehaviorTree.Condition(monster => monster.X != monster.Spawn.X || monster.Y != monster.Spawn.Y),
            monster => monster.Act(MonsterIntent.ReturnHome)),
        monster => monster.Act(MonsterIntent.Wait));

    internal MonsterIntent Intent { get; private set; }
    internal NodeStatus Status { get; private set; } = NodeStatus.Success;
    internal PlayerSoul? Target { get; private set; }

    internal void Tick(SceneInstance scene, TimeProvider? clock = null)
    {
        if (Scene != scene || scene.Entry is null || Hp <= 0)
        {
            return;
        }

        var point = (SceneSinglePoint)scene.Entry;
        if (point.Hosting?.RequireLocal(X, Y) == false)
        {
            return;
        }

        if (TickStrike(point, clock ?? point.GameClock))
        {
            return;
        }

        Target = null;
        long radius = Math.Min(scene.Space.MonsterSenseRadius, scene.Space.VisibleRadius);
        long best = radius * radius;
        foreach (var member in scene.VisibleTo(Id))
        {
            if (member is not PlayerSoul soul)
            {
                continue;
            }

            long dx = (long)X - soul.X;
            long dy = (long)Y - soul.Y;
            long distance = dx * dx + dy * dy;
            bool winsTie = Target == null || string.CompareOrdinal(soul.Id, Target.Id) < 0;
            if (distance < best || distance == best && winsTie)
            {
                Target = soul;
                best = distance;
            }
        }
        Status = Decide(this);
        if (Status == NodeStatus.Running)
        {
            Status = Walk(Intent);
        }
        if (Status == NodeStatus.Failure && Intent == MonsterIntent.Chase)
        {
            Target = null;
            if (X == Spawn.X && Y == Spawn.Y)
            {
                Intent = MonsterIntent.Wait;
                return;
            }

            Intent = MonsterIntent.ReturnHome;
            Walk(Intent);
        }
    }

    private NodeStatus Act(MonsterIntent intent)
    {
        Intent = intent;
        return intent == MonsterIntent.Wait ? NodeStatus.Success : NodeStatus.Running;
    }
}

public sealed partial class SceneSinglePoint
{
    internal async Task RunSimulationAsync(SceneDefinition definition, EntityManager entities, CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var refills = RunRefillsAsync(definition, lifetime.Token);
        var monsters = RunMonstersAsync(GameClock, lifetime.Token);
        var waves = RunWavesAsync(entities, lifetime.Token);
        var workers = new List<Task> { refills, monsters, waves };
        if (DockOptions != null && PayDock != null)
        {
            workers.Add(RunDockRecoveryAsync(lifetime.Token));
        }
        if (Scene.Partitions is { } partitions)
        {
            workers.Add(partitions.RunSamplingAsync(TimeProvider.System, lifetime.Token));
        }
        await Task.WhenAny(workers);
        lifetime.Cancel();
        await Task.WhenAll(workers);
    }

    private async Task RunMonstersAsync(TimeProvider clock, CancellationToken stop)
    {
        var monsters = residents.Values.Select(creation => creation.GetAwaiter().GetResult()).OfType<SceneMonster>().ToArray();
        if (monsters.Length == 0 && waveMonsters.Count == 0)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stop);
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Scene.Space.MonsterTickMilliseconds), clock);
        while (await timer.WaitForNextTickAsync(stop))
        {
            logic.VerifyAccess();
            foreach (var monster in monsters)
            {
                monster.Tick(Scene, clock);
            }
            foreach (var monster in waveMonsters)
            {
                monster.Tick(Scene, clock);
            }
        }
    }
}
