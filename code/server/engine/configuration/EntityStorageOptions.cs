using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace TGame.Server.Engine;

public sealed partial class EntityStorageOptions
{
    public const string ChatCollectionSuffix = "_chat";
    public const string MailCollectionSuffix = "_mail";
    public const string FriendCollectionSuffix = "_friends";
    public const string ReceiptCollectionSuffix = "_receipts";
    private string[] members = [];

    public string[] Members
    {
        get => (string[])members.Clone();
        init => members = value?.Order(StringComparer.Ordinal).ToArray() ?? [];
    }

    public int QueueCapacity { get; init; }
    public string CollectionName { get; init; } = "entity_archives";
    public string AccountCollectionName { get; init; } = "login_accounts";
    public string CharacterCollectionName { get; init; } = "login_characters";
    public string GuildCollectionName { get; init; } = "guilds";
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

        var collections = new HashSet<string>(StringComparer.Ordinal) { CollectionName + ReceiptCollectionSuffix };
        if (!collections.Add(CharacterCollectionName + FriendCollectionSuffix))
        {
            throw new InvalidDataException("Friend collection conflicts with entity receipts.");
        }
        foreach (var name in new[] { CollectionName, AccountCollectionName, CharacterCollectionName, GuildCollectionName,
            CharacterCollectionName + MailCollectionSuffix, CharacterCollectionName + ChatCollectionSuffix })
        {
            if (string.IsNullOrWhiteSpace(name) ||
                name.StartsWith("system.", StringComparison.Ordinal) ||
                name.Contains('$') ||
                name.Contains('\0') ||
                !collections.Add(name))
            {
                throw new InvalidDataException("Invalid or repeated entity storage collection name.");
            }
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
