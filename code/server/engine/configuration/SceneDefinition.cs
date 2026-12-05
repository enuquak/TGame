using System;
using System.Collections.Generic;
using System.IO;

namespace TGame;

public sealed record SceneDefinition(string Name, SceneKind Kind, string Host)
{
    public IReadOnlyList<SceneSpawn> Spawns { get; init; } = Array.Empty<SceneSpawn>();
}

public enum SpawnKind { Unspecified, Npc, Monster, Tree, Grass, Fish }

public sealed class SceneSpawn
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public SpawnKind Kind { get; init; }
    public int X { get; init; }
    public int Y { get; init; }

    public int Capacity { get; init; }
    public int RefillSeconds { get; init; }
    public bool IsResource => Kind is SpawnKind.Tree or SpawnKind.Grass or SpawnKind.Fish;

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

        if (IsResource && (Capacity < 1 || RefillSeconds < 1))
        {
            throw new InvalidDataException($"Resource '{Key}' requires positive capacity and refillSeconds.");
        }
    }
}
