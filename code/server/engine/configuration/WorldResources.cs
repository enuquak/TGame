using System;
using System.IO;
using System.Linq;

namespace TGame;

public sealed partial class ServerConfiguration
{
    private sealed class ResourceArea
    {
        public string Name { get; init; } = "";
        public GridCell? Min { get; init; }
        public GridCell? Max { get; init; }
        public bool Excluded { get; init; }

        public bool Contains(int x, int y) => Min is { } min && Max is { } max &&
            x >= min.X && x <= max.X && y >= min.Y && y <= max.Y;
    }

    private sealed class ResourceTemplate
    {
        public SpawnKind Kind { get; init; }
        public string Name { get; init; } = "";
        public string ItemId { get; init; } = "";
        public int YieldQuantity { get; init; } = 1;
        public int Capacity { get; init; }
        public int RefillSeconds { get; init; }
    }

    private void ValidateLayout(string name, SceneDocument scene, Func<GridCell, bool> outside)
    {
        if (scene.ResourceAreas is null || scene.ResourceTemplates is null)
        {
            throw new InvalidDataException($"Invalid resource layout in {name}.");
        }
        foreach (var (id, area) in scene.ResourceAreas)
        {
            if (string.IsNullOrWhiteSpace(id) ||
                area?.Min is not { } min ||
                area.Max is not { } max ||
                string.IsNullOrWhiteSpace(area.Name) ||
                outside(min) || outside(max) ||
                min.X >= max.X || min.Y >= max.Y)
            {
                throw new InvalidDataException($"Invalid resource rectangle {name}/{id}.");
            }
        }

        foreach (var (id, template) in scene.ResourceTemplates)
        {
            if (string.IsNullOrWhiteSpace(id) ||
                template is null ||
                template.Kind is not (SpawnKind.Tree or SpawnKind.Grass or SpawnKind.Fish or SpawnKind.Ore) ||
                string.IsNullOrWhiteSpace(template.Name) ||
                string.IsNullOrWhiteSpace(template.ItemId) ||
                !Items.ContainsKey(template.ItemId) ||
                template.YieldQuantity <= 0 ||
                template.Capacity <= 0 ||
                template.RefillSeconds <= 0)
            {
                throw new InvalidDataException($"Invalid resource template {name}/{id}.");
            }
        }
    }

    private SceneSpawn CompilePlacement(string name, SceneDocument scene, SceneSpawn spawn)
    {
        if (!string.IsNullOrEmpty(spawn.ResourceTemplate))
        {
            if (!scene.ResourceTemplates.TryGetValue(spawn.ResourceTemplate, out var template) ||
                spawn.Kind != SpawnKind.Unspecified)
            {
                throw new InvalidDataException($"Invalid resource template reference {name}/{spawn.Key}.");
            }
            spawn = spawn with
            {
                Name = template.Name,
                Kind = template.Kind,
                ItemId = template.ItemId,
                YieldQuantity = template.YieldQuantity,
                Capacity = template.Capacity,
                RefillSeconds = template.RefillSeconds
            };
        }

        if (!string.IsNullOrEmpty(spawn.AreaId) &&
            (!spawn.IsResource || !scene.ResourceAreas.TryGetValue(spawn.AreaId, out var area) ||
             area.Excluded || !area.Contains(spawn.X, spawn.Y)))
        {
            throw new InvalidDataException($"Invalid area for {name}/{spawn.Key} ({spawn.X},{spawn.Y}).");
        }
        if (spawn.IsResource && (string.IsNullOrWhiteSpace(spawn.ItemId) || !Items.ContainsKey(spawn.ItemId) ||
            scene.ResourceAreas.Values.Any(region => region.Excluded && region.Contains(spawn.X, spawn.Y))))
        {
            throw new InvalidDataException($"Invalid item or forbidden position for {name}/{spawn.Key} ({spawn.X},{spawn.Y}).");
        }
        if (spawn.Fishing?.DeepWaterRainItem is { } rainy &&
            (scene.Kind != nameof(SceneKind.World) || rainy == spawn.ItemId || !Items.ContainsKey(rainy)))
        {
            throw new InvalidDataException($"Invalid deep-water rain item for {name}/{spawn.Key}.");
        }
        return spawn;
    }
}
