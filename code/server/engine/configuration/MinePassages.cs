using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TGame;

public sealed record MinePassages(GridCell Rockfall, GridCell Ladder, IReadOnlySet<GridCell> ClosedCells)
{
    internal static MinePassages? Parse(SceneKind kind, DungeonAccess access, SceneSpawn[] spawns, IReadOnlySet<GridCell> blocked)
    {
        if (spawns.All(s => s.Floor == SceneFloor.Upper && s.Kind is not (SpawnKind.Rockfall or SpawnKind.MineLadder)))
        {
            return null;
        }

        var rocks = spawns.Where(s => s.Kind == SpawnKind.Rockfall).ToArray();
        var ladders = spawns.Where(s => s.Kind == SpawnKind.MineLadder).ToArray();
        var lower = spawns.Where(s => s.Floor == SceneFloor.Lower);
        if (kind != SceneKind.Dungeon ||
            access != DungeonAccess.Private ||
            rocks is not [{ Floor: SceneFloor.Upper }] ||
            ladders is not [{ Floor: SceneFloor.Lower }] ||
            !lower.Any(s => s.Kind == SpawnKind.Ore) ||
            lower.Any(s => s.Kind is not (SpawnKind.Ore or SpawnKind.MineLadder)) ||
            spawns.Any(s => !Enum.IsDefined(s.Floor)))
        {
            throw new InvalidDataException("分层矿洞需要私人副本、一层岩障、二层回梯和二层矿脉。");
        }
        var rock = new GridCell(rocks[0].X, rocks[0].Y);
        if (rock == default)
        {
            throw new InvalidDataException("岩障不能堵住角色进场格。");
        }
        return new MinePassages(rock, new GridCell(ladders[0].X, ladders[0].Y), blocked.Append(rock).ToFrozenSet());
    }
}
