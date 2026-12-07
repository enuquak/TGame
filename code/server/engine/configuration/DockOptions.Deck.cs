using System;
using System.Collections.Generic;
using System.IO;

namespace TGame;

public sealed partial record DockOptions
{
    public IReadOnlyList<GridCell> Deck { get; init; } = Array.Empty<GridCell>();

    internal void ValidateDeck(SceneDefinition scene, int halfExtent)
    {
        var previous = Board;
        var visited = new HashSet<GridCell> { previous };
        foreach (var cell in Deck)
        {
            long distance = Math.Abs((long)cell.X - previous.X) + Math.Abs((long)cell.Y - previous.Y);
            if (distance != 1 ||
                !visited.Add(cell) ||
                Math.Abs((long)cell.X) > halfExtent ||
                Math.Abs((long)cell.Y) > halfExtent ||
                scene.BlockedCells.Contains(cell))
            {
                throw new InvalidDataException("dock.deck 必须从岸边连续铺设，每格在地图内且无静态障碍，不能折回已占的格。");
            }
            previous = cell;
        }
    }
}

public sealed partial class ServerConfiguration
{
    private sealed partial class DockDocument
    {
        public GridCell[]? Deck { get; init; }
    }
}
