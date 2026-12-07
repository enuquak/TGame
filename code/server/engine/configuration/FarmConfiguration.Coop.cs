using System.Collections.Generic;
using System.IO;

namespace TGame;

public sealed record ChickenCoopOptions
{
    public string WoodItem { get; init; } = "";
    public string FeedItem { get; init; } = "";
    public string EggItem { get; init; } = "";
    public int WoodCost { get; init; }
    public int CoinCost { get; init; }
}

public sealed partial record FarmOptions
{
    public ChickenCoopOptions? Coop { get; init; }
}

public sealed partial class ServerConfiguration
{
    private sealed partial class FarmDocument
    {
        public ChickenCoopOptions? Coop { get; init; }
    }

    private ChickenCoopOptions? ParseCoop(ChickenCoopOptions? coop, HashSet<string> itemIds)
    {
        if (coop is null)
        {
            return null;
        }
        foreach (var item in new[] { coop.WoodItem, coop.FeedItem, coop.EggItem })
        {
            if (string.IsNullOrWhiteSpace(item) || !Items.ContainsKey(item) || !itemIds.Add(item))
            {
                throw new InvalidDataException("farm.coop requires distinct catalog items.");
            }
        }
        if (coop.WoodCost < 1 || coop.CoinCost < 1)
        {
            throw new InvalidDataException("farm.coop requires positive construction costs.");
        }
        return coop;
    }
}
