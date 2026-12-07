using System.IO;

namespace TGame;

public sealed record FurnaceOptions
{
    public string OreItem { get; init; } = "";
    public string BarItem { get; init; } = "";
    public int OreCost { get; init; }
    public int Days { get; init; }
}

public sealed partial record FarmOptions
{
    public FurnaceOptions? Furnace { get; init; }
}

public sealed partial class ServerConfiguration
{
    private sealed partial class FarmDocument
    {
        public FurnaceOptions? Furnace { get; init; }
    }

    private FurnaceOptions? ParseFurnace(FurnaceOptions? recipe)
    {
        if (recipe is null)
        {
            return null;
        }
        if (!Items.ContainsKey(recipe.OreItem) ||
            !Items.ContainsKey(recipe.BarItem) ||
            recipe.OreItem == recipe.BarItem ||
            recipe.OreCost <= 0 ||
            recipe.Days <= 0)
        {
            throw new InvalidDataException("熔炉需要不同的矿石和锭物品、正数投料和工期。");
        }
        return recipe;
    }
}
