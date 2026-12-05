using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;

namespace TGame;

public sealed class LevelDefinition
{
    public int BaseAttack { get; init; }
    public int RequiredExperience { get; init; } = -1;
}

public sealed partial class ServerConfiguration
{
    public IReadOnlyDictionary<int, LevelDefinition> Levels { get; }

    private static IReadOnlyDictionary<int, LevelDefinition> ParseLevels(Dictionary<int, LevelDefinition>? rows,
        bool specified, int legacyAttack)
    {
        if (!specified)
        {
            rows = new() { [1] = new() { BaseAttack = legacyAttack, RequiredExperience = 0 } };
        }

        if (rows is null || rows.Count == 0)
        {
            throw new InvalidDataException("levels must contain at least level 1.");
        }

        for (int level = 1; level <= rows.Count; level++)
        {
            if (!rows.TryGetValue(level, out var row) ||
                row is null ||
                row.BaseAttack <= 0 ||
                row.RequiredExperience < 0 ||
                (row.RequiredExperience == 0) != (level == rows.Count))
            {
                throw new InvalidDataException($"Invalid or missing levels row {level}.");
            }
        }

        return rows.ToFrozenDictionary();
    }
}
