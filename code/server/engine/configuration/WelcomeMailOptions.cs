using System;
using System.Collections.Generic;
using System.IO;

namespace TGame;

public sealed partial class ServerConfiguration
{
    public WelcomeMailOptions? WelcomeMail { get; }
}

public sealed class WelcomeMailOptions
{
    public string Subject { get; init; } = "";
    public string Body { get; init; } = "";
    public string ItemId { get; init; } = "";
    public int Quantity { get; init; }

    internal void Validate(IReadOnlyDictionary<string, string> items)
    {
        if (string.IsNullOrWhiteSpace(Subject) ||
            string.IsNullOrWhiteSpace(Body) ||
            !items.ContainsKey(ItemId) ||
            Quantity <= 0)
        {
            throw new InvalidDataException("welcomeMail requires a subject, body, known item and positive quantity.");
        }
    }
}
