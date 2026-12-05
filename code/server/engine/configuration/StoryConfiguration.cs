using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace TGame;

public sealed record StoryStep
{
    public string Kind { get; init; } = "";
    public string? Text { get; init; }
    public string? Cue { get; init; }
}

public sealed record StoryDefinition(string Target, IReadOnlyList<StoryStep> Steps);

public sealed partial class ServerConfiguration
{
    public const string DeathTrigger = "monsterDeath";
    public const string TextStep = "text";
    public const string CueStep = "cue";
    public const string Spotlight = "spotlight";
    public IReadOnlyDictionary<string, StoryDefinition> Stories { get; }

    private sealed class StoryDocument
    {
        public string Trigger { get; init; } = "";
        public string Target { get; init; } = "";
        public List<StoryStep> Steps { get; init; } = [];
    }

    private static IReadOnlyDictionary<string, StoryDefinition> ParseStories(Dictionary<string, StoryDocument> documents,
        IEnumerable<SceneSpawn> spawns)
    {
        var monsters = spawns.Where(spawn => spawn.Kind == SpawnKind.Monster)
            .Select(spawn => spawn.Key).ToHashSet(StringComparer.Ordinal);
        var stories = new Dictionary<string, StoryDefinition>(StringComparer.Ordinal);
        foreach (var (id, story) in documents ?? throw new InvalidDataException("stories must be a mapping."))
        {
            if (string.IsNullOrWhiteSpace(id) ||
                story?.Trigger != DeathTrigger ||
                !monsters.Contains(story.Target) ||
                story.Steps is not { Count: > 0 })
            {
                throw new InvalidDataException($"Invalid story '{id}' or monster spawn key.");
            }

            foreach (var step in story.Steps)
            {
                bool valid = step switch
                {
                    { Kind: TextStep, Cue: null } => !string.IsNullOrWhiteSpace(step.Text),
                    { Kind: CueStep, Cue: Spotlight, Text: null } => true,
                    _ => false
                };
                if (!valid)
                {
                    throw new InvalidDataException($"Invalid step in story '{id}'.");
                }
            }

            stories.Add(id, new StoryDefinition(story.Target, story.Steps.AsReadOnly()));
        }

        return new ReadOnlyDictionary<string, StoryDefinition>(stories);
    }
}
