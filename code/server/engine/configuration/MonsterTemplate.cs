using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;

namespace TGame;

public sealed record HeavyStrikeOptions
{
    public int WindupMs { get; init; }
    public int CooldownMs { get; init; }
    public int Damage { get; init; }
    public int Radius { get; init; }
}

public sealed record MonsterTemplate
{
    public string Name { get; init; } = "";
    public HeavyStrikeOptions? HeavyStrike { get; init; }
    public int MaxHp { get; init; }
}

public sealed partial class ServerConfiguration
{
    public IReadOnlyDictionary<string, MonsterTemplate> MonsterTemplates { get; }

    private static IReadOnlyDictionary<string, MonsterTemplate> ParseTemplates(Dictionary<string, MonsterTemplate> templates)
    {
        foreach (var (key, template) in templates ?? throw new InvalidDataException("monsterTemplates must be a mapping."))
        {
            if (string.IsNullOrWhiteSpace(key) ||
                key.Trim() != key ||
                template is null ||
                string.IsNullOrWhiteSpace(template.Name) ||
                template.MaxHp < 1 ||
                template.HeavyStrike is { WindupMs: < 1 } or { CooldownMs: < 1 } or { Damage: < 1 } or { Radius: < 1 })
            {
                throw new InvalidDataException($"Invalid monster template '{key}'.");
            }
        }

        return new ReadOnlyDictionary<string, MonsterTemplate>(templates);
    }
}
