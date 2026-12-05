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

public sealed record StoryDefinition(string Scene, string Target, IReadOnlyList<StoryStep> Steps);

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
        public string? Scene { get; init; }
        public string Target { get; init; } = "";
        public List<StoryStep> Steps { get; init; } = [];
    }

    private IReadOnlyDictionary<string, StoryDefinition> ParseStories(Dictionary<string, StoryDocument> documents)
    {
        var staticTargets = from scene in Scenes.Values
                            from spawn in scene.Spawns
                            where spawn.Kind == SpawnKind.Monster
                            select (scene.Name, spawn.Key);
        var waveTargets = from encounter in Encounters
                          from wave in encounter.Value
                          from spawn in wave.Spawns
                          select (Name: encounter.Key, spawn.Key);
        var monsters = staticTargets.Concat(waveTargets).ToLookup(target => target.Key, target => target.Name);
        var stories = new Dictionary<string, StoryDefinition>(StringComparer.Ordinal);
        foreach (var (id, story) in documents ?? throw new InvalidDataException("stories must be a mapping."))
        {
            if (string.IsNullOrWhiteSpace(id) ||
                story?.Trigger != DeathTrigger ||
                string.IsNullOrWhiteSpace(story.Target) ||
                story.Steps is not { Count: > 0 })
            {
                throw new InvalidDataException($"Invalid story '{id}' or monster spawn key.");
            }

            var candidates = monsters[story.Target].ToArray();
            if (story.Scene == null && candidates.Length > 1)
            {
                throw new InvalidDataException($"Story '{id}': ambiguous monster '{story.Target}' in {string.Join(", ", candidates)}; specify scene.");
            }
            var scene = story.Scene ?? candidates.FirstOrDefault();
            if (scene == null || !candidates.Contains(scene))
            {
                throw new InvalidDataException($"Story '{id}': unknown monster '{story.Target}' in scene '{scene}'.");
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

            stories.Add(id, new StoryDefinition(scene, story.Target, story.Steps.AsReadOnly()));
        }

        return new ReadOnlyDictionary<string, StoryDefinition>(stories);
    }
}
