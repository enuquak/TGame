using System.IO;

namespace TGame;

public sealed record PickaxeRecipe
{
    public string BarItem { get; init; } = "";
    public int Cost { get; init; }
}

public sealed partial record FarmOptions
{
    public PickaxeRecipe? Pickaxe { get; init; }
}

public sealed partial class ServerConfiguration
{
    private sealed partial class FarmDocument
    {
        public PickaxeRecipe? Pickaxe { get; init; }
    }

    private PickaxeRecipe? ParsePickaxe(PickaxeRecipe? recipe)
    {
        if (recipe != null && (!Items.ContainsKey(recipe.BarItem) || recipe.Cost < 1))
        {
            throw new InvalidDataException("铜镐配方需要有效的锭物品及正数用量。");
        }
        return recipe;
    }
}
