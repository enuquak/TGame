using System;
using System.IO;
using System.Linq;

namespace TGame.Server.Engine;

public sealed partial class EntityStorageOptions
{
    private string[] members = [];

    public string[] Members
    {
        get => (string[])members.Clone();
        init => members = value?.Order(StringComparer.Ordinal).ToArray() ?? [];
    }

    public int QueueCapacity { get; init; }
    public string CollectionName { get; init; } = "entity_archives";
    public int FinalRetryMilliseconds { get; init; } = 1000;

    public void Validate()
    {
        if (members.Length == 0 || QueueCapacity <= 0)
        {
            throw new InvalidDataException("Entity storage requires members and a positive queueCapacity.");
        }

        if (FinalRetryMilliseconds <= 0)
        {
            throw new InvalidDataException("The final save retry interval must be positive.");
        }

        if (string.IsNullOrWhiteSpace(CollectionName) ||
            CollectionName.StartsWith("system.", StringComparison.Ordinal) ||
            CollectionName.Contains('$') ||
            CollectionName.Contains('\0'))
        {
            throw new InvalidDataException("Invalid entity archive collection name.");
        }

        string? previous = null;
        foreach (var name in members)
        {
            if (!ServerProcess.TryParse(name, out var process) || process.Type != ProcessType.DBMgrSvr || name == previous)
            {
                throw new InvalidDataException($"Invalid or repeated entity storage member '{name}'.");
            }

            previous = name;
        }
    }
}
