using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace TGame;

public sealed record EncounterWave(string Key, IReadOnlyList<SceneSpawn> Spawns);

public sealed partial class ServerConfiguration
{
    public IReadOnlyDictionary<string, IReadOnlyList<EncounterWave>> Encounters { get; }

    private sealed class EncounterDocument
    {
        public WaveDocument[] Waves { get; init; } = [];
    }

    private sealed class WaveDocument
    {
        public string Key { get; init; } = "";
        public SpawnDocument[] Spawns { get; init; } = [];
    }

    private sealed class SpawnDocument
    {
        public string Key { get; init; } = "";
        public string Template { get; init; } = "";
        public int? X { get; init; }
        public int? Y { get; init; }
    }

    private IReadOnlyDictionary<string, IReadOnlyList<EncounterWave>> ParseEncounters(Dictionary<string, EncounterDocument> entries)
    {
        var result = new Dictionary<string, IReadOnlyList<EncounterWave>>(StringComparer.Ordinal);
        foreach (var (name, encounter) in entries ?? throw new InvalidDataException("encounters must be a mapping."))
        {
            if (!Scenes.TryGetValue(name, out var scene) ||
                scene.Kind != SceneKind.Dungeon ||
                scene.Yard != null ||
                encounter?.Waves is not { Length: > 0 })
            {
                throw new InvalidDataException($"战斗波次 {name} 需要已配置的战斗副本与至少一波怪物，小院不能开战。");
            }

            var waves = new List<EncounterWave>();
            var waveKeys = new HashSet<string>(StringComparer.Ordinal);
            var spawnKeys = scene.Spawns.Select(spawn => spawn.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var wave in encounter.Waves)
            {
                if (wave == null ||
                    string.IsNullOrWhiteSpace(wave.Key) ||
                    !waveKeys.Add(wave.Key) ||
                    wave.Spawns is not { Length: > 0 })
                {
                    throw new InvalidDataException($"Empty or duplicate wave in '{name}'.");
                }

                var spawns = new List<SceneSpawn>();
                foreach (var entry in wave.Spawns)
                {
                    if (entry == null ||
                        string.IsNullOrWhiteSpace(entry.Key) ||
                        !spawnKeys.Add(entry.Key) ||
                        string.IsNullOrWhiteSpace(entry.Template) ||
                        !MonsterTemplates.TryGetValue(entry.Template, out var template) ||
                        entry.X is not int x ||
                        entry.Y is not int y ||
                        Math.Abs((long)x) > SceneSpace.HalfExtent ||
                        Math.Abs((long)y) > SceneSpace.HalfExtent ||
                        scene.BlockedCells.Contains(new GridCell(x, y)))
                    {
                        throw new InvalidDataException($"Invalid spawn '{entry?.Key}' in '{name}/{wave.Key}'.");
                    }

                    spawns.Add(new SceneSpawn
                    {
                        Key = entry.Key, Template = entry.Template, Monster = template, Name = template.Name,
                        Kind = SpawnKind.Monster, X = x, Y = y
                    });
                }
                if (spawns.Count(spawn => spawn.Monster?.HeavyStrike != null) > 1)
                {
                    throw new InvalidDataException($"Only one heavy strike monster is supported in {name}/{wave.Key}.");
                }
                waves.Add(new EncounterWave(wave.Key, spawns.AsReadOnly()));
            }
            result.Add(name, waves.AsReadOnly());
        }
        return new ReadOnlyDictionary<string, IReadOnlyList<EncounterWave>>(result);
    }
}
