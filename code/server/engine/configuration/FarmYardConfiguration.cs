using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TGame;

public sealed record FarmYardLayout(int HalfWidth, int HalfHeight, IReadOnlyList<GridCell> Plots)
{
    public bool Contains(GridCell cell) =>
        Math.Abs((long)cell.X) <= HalfWidth && Math.Abs((long)cell.Y) <= HalfHeight;
}

public sealed partial class ServerConfiguration
{
    public SceneDefinition? FarmYard { get; }

    private sealed class YardDocument
    {
        public int HalfWidth { get; init; }
        public int HalfHeight { get; init; }
        public GridCell[]? Plots { get; init; }
    }

    private FarmYardLayout? ParseYard(string name, SceneKind kind, SceneDocument scene, IReadOnlySet<GridCell> blocked)
    {
        if (scene.Yard is not { } yard)
        {
            return null;
        }
        if (kind != SceneKind.Dungeon ||
            scene.Access != DungeonAccess.Private ||
            scene.TravelPoint is not { } door ||
            yard.HalfWidth < 1 || yard.HalfWidth > SceneSpace.HalfExtent ||
            yard.HalfHeight < 1 || yard.HalfHeight > SceneSpace.HalfExtent ||
            yard.Plots is not { Length: > 0 and <= 16 } plots)
        {
            throw new InvalidDataException($"小院 {name} 需要私有场景、院门、有效院界和地块。");
        }

        var layout = new FarmYardLayout(yard.HalfWidth, yard.HalfHeight, Array.AsReadOnly(plots));
        if (!layout.Contains(door) || plots.Distinct().Count() != plots.Length ||
            plots.Any(cell => !layout.Contains(cell) || cell == door || blocked.Contains(cell)))
        {
            throw new InvalidDataException($"小院 {name} 的院门与地块必须在院内，地块各自占用可达的一格。");
        }
        return layout;
    }

    private SceneDefinition? FindFarmYard()
    {
        var yards = Scenes.Values.Where(s => s.Yard != null).ToArray();
        if (yards.Length == 0)
        {
            return null;
        }
        if (yards.Length != 1 ||
            Farm == null ||
            MainScene?.Name != Farm.Scene ||
            yards[0].Host != MainScene.Host ||
            yards[0].Yard!.Plots.Count != Farm.PlotCount)
        {
            throw new InvalidDataException("个人小院需要对应同宿主主世界的菜圃，且地块数一致。");
        }
        return yards[0];
    }
}
