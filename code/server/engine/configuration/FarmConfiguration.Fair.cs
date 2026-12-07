using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TGame;

public sealed record HarvestFairOptions
{
    public int CycleDays { get; init; }
    public int OpenDays { get; init; }
    public int FirstPrize { get; init; }
    public int EntryPrize { get; init; }
    public int Capacity { get; init; }
    public Dictionary<string, int> Exhibits { get; init; } = new();
}

public sealed partial record FarmOptions
{
    public HarvestFairOptions? Fair { get; init; }
}

public sealed partial class ServerConfiguration
{
    private sealed partial class FarmDocument
    {
        public HarvestFairOptions? Fair { get; init; }
    }

    private HarvestFairOptions? ParseFair(HarvestFairOptions? fair)
    {
        if (fair is null)
        {
            return null;
        }
        if (fair.OpenDays < 1 ||
            fair.CycleDays <= fair.OpenDays ||
            fair.Capacity is < 1 or > 64 ||
            fair.EntryPrize < 1 ||
            fair.FirstPrize < fair.EntryPrize ||
            fair.Exhibits is not { Count: > 0 } ||
            fair.Exhibits.Any(e => !Items.ContainsKey(e.Key) || e.Key == MarketCurrency || e.Value < 1))
        {
            throw new InvalidDataException("Invalid farm.fair schedule, prizes or exhibit catalog.");
        }
        return fair;
    }
}
