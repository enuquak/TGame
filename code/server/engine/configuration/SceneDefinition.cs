using System;
using System.Collections.Generic;
using System.Collections.Frozen;
using System.IO;

namespace TGame;

public enum DungeonAccess { Shared, Private }

public sealed record SceneDefinition(string Name, SceneKind Kind, string Host)
{
    public FarmYardLayout? Yard { get; init; }
    public GridCell? TravelPoint { get; init; }
    public DungeonAccess Access { get; init; }
    public MinePassages? Mine { get; init; }
    public IReadOnlySet<GridCell> BlockedCells { get; init; } = FrozenSet<GridCell>.Empty;
    public IReadOnlyList<SceneSpawn> Spawns { get; init; } = Array.Empty<SceneSpawn>();
}

public readonly record struct GridCell(int X, int Y);

public enum SpawnKind { Unspecified, Npc, Monster, Tree, Grass, Fish, Ore, Rockfall, MineLadder }

public enum SceneFloor { Upper = 1, Lower = 2 }

public sealed record FishingOptions
{
    public int WaitMilliseconds { get; init; }
    public int BiteMilliseconds { get; init; }
    public string? DeepWaterRainItem { get; init; }
}

public sealed record SceneSpawn
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public SpawnKind Kind { get; init; }
    public SceneFloor Floor { get; init; } = SceneFloor.Upper;
    public int X { get; init; }
    public int Y { get; init; }

    public string? Template { get; init; }
    [YamlDotNet.Serialization.YamlIgnore]
    public MonsterTemplate? Monster { get; internal init; }

    public string ResourceTemplate { get; init; } = "";
    public string AreaId { get; init; } = "";
    public string Dialogue { get; init; } = "";
    public string ItemId { get; init; } = "";
    public int YieldQuantity { get; init; } = 1;
    public GridCell? Patrol { get; init; }

    public int Capacity { get; init; }
    public int RefillSeconds { get; init; }
    public FishingOptions? Fishing { get; init; }
    public bool IsResource => Kind is SpawnKind.Tree or SpawnKind.Grass or SpawnKind.Fish or SpawnKind.Ore;

    internal void Validate(string scene, HashSet<string> keys)
    {
        if (string.IsNullOrWhiteSpace(Key) ||
            string.IsNullOrWhiteSpace(Name) ||
            !Enum.IsDefined(Kind) ||
            Kind == SpawnKind.Unspecified ||
            !keys.Add(Key))
        {
            throw new InvalidDataException($"Invalid or duplicate spawn '{Key}' in scene '{scene}'.");
        }

        var invalidYield = string.IsNullOrWhiteSpace(ItemId) || YieldQuantity < 1;
        if (Fishing is { } rod && (Kind != SpawnKind.Fish || rod.WaitMilliseconds <= 0 || rod.BiteMilliseconds <= 0))
        {
            throw new InvalidDataException($"Fishing spot '{Key}' requires a fish resource and positive wait and bite durations.");
        }
        if (IsResource && (invalidYield || Capacity < 1 || RefillSeconds < 1))
        {
            throw new InvalidDataException($"Resource '{Key}' requires an itemId, positive yieldQuantity, capacity and refillSeconds.");
        }
    }
}
