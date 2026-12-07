using System;
using System.IO;
using System.Linq;

namespace TGame;

public sealed record SprinklerOptions
{
    public string BarItem { get; init; } = "";
    public int Cost { get; init; }
    public int[] Plots { get; init; } = [];
}

public sealed partial record FarmOptions
{
    public SprinklerOptions? Sprinkler { get; init; }
}

public sealed partial class ServerConfiguration
{
    private sealed partial class FarmDocument
    {
        public SprinklerOptions? Sprinkler { get; init; }
    }

    private SprinklerOptions? ParseSprinkler(SprinklerOptions? recipe, int plotCount)
    {
        if (recipe is null)
        {
            return null;
        }
        if (!Items.ContainsKey(recipe.BarItem) ||
            recipe.Cost <= 0 ||
            recipe.Plots is not { Length: > 0 } plots ||
            plots.Any(p => p < 1 || p > plotCount) ||
            plots.Distinct().Count() != plots.Length)
        {
            throw new InvalidDataException("洒水器需要有效材料、正数价格和不重复的菜圃地块。");
        }
        return recipe;
    }
}
