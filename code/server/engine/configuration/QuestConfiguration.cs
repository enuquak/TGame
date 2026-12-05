using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using YamlDotNet.Serialization;

namespace TGame;

public enum QuestEventSource
{
    Unspecified,
    Gather,
    Talk
}

public sealed record QuestStep
{
    public QuestEventSource Source { get; init; }
    public string Target { get; init; } = "";
    public int Required { get; init; }

    [YamlIgnore]
    public string TargetName { get; internal init; } = "";
}

public sealed record QuestDefinition(string DisplayName, IReadOnlyList<QuestStep> Steps);

public sealed partial class ServerConfiguration
{
    public IReadOnlyDictionary<string, QuestDefinition> Quests { get; }

    private sealed class QuestDocument
    {
        public string DisplayName { get; init; } = "";
        public List<QuestStep> Steps { get; init; } = [];
    }

    private static IReadOnlyDictionary<string, QuestDefinition> ParseQuests(Dictionary<string, QuestDocument> quests,
        IReadOnlyDictionary<string, string> items, IEnumerable<SceneDefinition> scenes)
    {
        var definitions = new Dictionary<string, QuestDefinition>(StringComparer.Ordinal);
        var npcs = scenes.SelectMany(scene => scene.Spawns)
            .Where(spawn => spawn.Kind == SpawnKind.Npc)
            .ToLookup(spawn => spawn.Key, spawn => spawn.Name, StringComparer.Ordinal);
        foreach (var (id, document) in quests ?? throw new InvalidDataException("quests must be a mapping."))
        {
            if (string.IsNullOrWhiteSpace(id) ||
                document is null ||
                string.IsNullOrWhiteSpace(document.DisplayName) ||
                document.Steps is not { Count: > 0 })
            {
                throw new InvalidDataException($"Invalid quest '{id}'.");
            }

            var steps = new List<QuestStep>(document.Steps.Count);
            foreach (var step in document.Steps)
            {
                if (step is null ||
                    step.Source is not (QuestEventSource.Gather or QuestEventSource.Talk) ||
                    string.IsNullOrWhiteSpace(step.Target) ||
                    step.Required <= 0 ||
                    (step.Source == QuestEventSource.Gather && !items.ContainsKey(step.Target)))
                {
                    throw new InvalidDataException($"Invalid trigger step for quest '{id}'.");
                }

                var targetName = step.Source == QuestEventSource.Gather
                    ? items[step.Target]
                    : string.Join("或", npcs[step.Target].Distinct(StringComparer.Ordinal));
                if (targetName.Length == 0)
                {
                    targetName = step.Target;
                }
                steps.Add(step with { TargetName = targetName });
            }

            definitions.Add(id, new QuestDefinition(document.DisplayName, steps.AsReadOnly()));
        }

        return new ReadOnlyDictionary<string, QuestDefinition>(definitions);
    }
}
