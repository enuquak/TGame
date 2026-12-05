using System.Collections.ObjectModel;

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
        IReadOnlyDictionary<string, string> items)
    {
        var definitions = new Dictionary<string, QuestDefinition>(StringComparer.Ordinal);
        foreach (var (id, document) in quests ?? throw new InvalidDataException("quests must be a mapping."))
        {
            if (string.IsNullOrWhiteSpace(id) ||
                document is null ||
                string.IsNullOrWhiteSpace(document.DisplayName) ||
                document.Steps is not { Count: > 0 })
            {
                throw new InvalidDataException($"Invalid quest '{id}'.");
            }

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
            }

            definitions.Add(id, new QuestDefinition(document.DisplayName, document.Steps.AsReadOnly()));
        }

        return new ReadOnlyDictionary<string, QuestDefinition>(definitions);
    }
}
