using System.Collections.Frozen;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class SceneSinglePoint
{
    internal IReadOnlySet<GridCell> BlockedCells => Mine is { } mine && !Properties.MineOpen
        ? mine.ClosedCells : Layout?.BlockedCells ?? FrozenSet<GridCell>.Empty;

    private SceneMonster CreateMonster(string id, SceneSpawn spawn)
    {
        if (!Properties.Monsters.TryGetValue(spawn.Key, out var state))
        {
            state = new MonsterStateState(logic, schema) { X = spawn.X, Y = spawn.Y };
            Properties.Monsters.Add(spawn.Key, state);
        }
        if (!state.HasHp)
        {
            state.Hp = spawn.Monster?.MaxHp ?? Scene.Space.MonsterMaxHp;
        }
        return new SceneMonster(id, spawn, this);
    }

    internal bool CanWalkStraight(GridCell from, GridCell to)
        => (Yard == null || Yard.Contains(to)) && CanWalkStraight(BlockedCells, from, to, DockOpen ? null : DockOptions);

    internal bool DockOpen => DockOptions != null && DockStage == TGame.Business.DockStage.Open;

    internal static bool CanWalkStraight(IReadOnlySet<GridCell> blocked, GridCell from, GridCell to, DockOptions? closedDock)
        => ClearPath(blocked, from, to) && (closedDock == null || ClearPath(closedDock.Deck, from, to));

    private static bool ClearPath(IEnumerable<GridCell> blocked, GridCell from, GridCell to)
    {
        foreach (var cell in blocked)
        {
            if (cell.X >= Math.Min(from.X, to.X) && cell.X <= Math.Max(from.X, to.X) &&
                cell.Y >= Math.Min(from.Y, to.Y) && cell.Y <= Math.Max(from.Y, to.Y))
            {
                return false;
            }
        }
        return true;
    }
}

public sealed partial class SceneMonster
{
    private NodeStatus Walk(MonsterIntent intent)
    {
        var scene = Scene!;
        var point = (SceneSinglePoint)scene.Entry!;
        var from = new GridCell(X, Y);
        var home = new GridCell(Spawn.X, Spawn.Y);
        var goal = home;
        if (intent == MonsterIntent.Chase)
        {
            goal = new GridCell(Target!.X, Target.Y);
        }
        else if (intent == MonsterIntent.Patrol && Spawn.Patrol is { } patrol)
        {
            if (from == patrol)
            {
                State.Returning = true;
            }
            else if (from == home)
            {
                State.Returning = false;
            }
            goal = State.Returning ? home : patrol;
        }

        int reach = intent == MonsterIntent.Chase ? 1 : 0;
        if (Distance(from, goal) <= reach)
        {
            return NodeStatus.Success;
        }

        var next = NextStep(from, goal, reach, scene.Space, point.BlockedCells);
        if (next is not { } step)
        {
            return NodeStatus.Failure;
        }

        if (point.Hosting?.RequireLocal(step.X, step.Y) == false)
        {
            return NodeStatus.Running;
        }

        State.X = step.X;
        State.Y = step.Y;
        RefreshVisibility();
        return NodeStatus.Running;
    }

    private static long Distance(GridCell a, GridCell b) => Math.Abs((long)a.X - b.X) + Math.Abs((long)a.Y - b.Y);

    private static readonly (int X, int Y)[] Directions = [(1, 0), (0, 1), (-1, 0), (0, -1)];

    // 每次决策从当前位置重规划；队列保留各候选格对应的第一步。
    internal static GridCell? NextStep(GridCell start, GridCell goal, int reach, SceneSpaceOptions space,
        IReadOnlySet<GridCell> blocked)
    {
        var visited = new HashSet<GridCell> { start };
        var queue = new Queue<(GridCell Cell, GridCell First)>();
        queue.Enqueue((start, start));
        while (queue.TryDequeue(out var item))
        {
            foreach (var direction in Directions)
            {
                long x = (long)item.Cell.X + direction.X;
                long y = (long)item.Cell.Y + direction.Y;
                if (Math.Abs(x) > space.HalfExtent || Math.Abs(y) > space.HalfExtent)
                {
                    continue;
                }

                var next = new GridCell((int)x, (int)y);
                if (blocked.Contains(next) || visited.Contains(next))
                {
                    continue;
                }
                if (visited.Count >= space.PathSearchCells)
                {
                    return null;
                }

                visited.Add(next);
                var first = item.Cell == start ? next : item.First;
                if (Distance(next, goal) <= reach)
                {
                    return first;
                }
                queue.Enqueue((next, first));
            }
        }
        return null;
    }
}
