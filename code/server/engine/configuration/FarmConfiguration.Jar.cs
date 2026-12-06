using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;

namespace TGame;

public sealed record FarmJarRecipe
{
    public string ProductItem { get; init; } = "";
    public int Days { get; init; }
    public int ShipPrice { get; init; }
}

public sealed partial record FarmOptions
{
    public IReadOnlyDictionary<string, FarmJarRecipe> JarRecipes { get; init; } =
        ReadOnlyDictionary<string, FarmJarRecipe>.Empty;
}

public sealed partial class ServerConfiguration
{
    private sealed partial class FarmDocument
    {
        public Dictionary<string, FarmJarRecipe>? JarRecipes { get; init; }
    }

    private IReadOnlyDictionary<string, FarmJarRecipe> ParseJarRecipes(FarmDocument document,
        IReadOnlyDictionary<string, FarmCropOptions> crops, HashSet<string> farmItems)
    {
        if (document.JarRecipes is not { } recipes)
        {
            return ReadOnlyDictionary<string, FarmJarRecipe>.Empty;
        }

        foreach (var (crop, recipe) in recipes)
        {
            if (!crops.ContainsKey(crop) ||
                recipe is null ||
                string.IsNullOrWhiteSpace(recipe.ProductItem) ||
                !Items.ContainsKey(recipe.ProductItem) ||
                !farmItems.Add(recipe.ProductItem) ||
                recipe.Days < 1 ||
                recipe.ShipPrice < 1)
            {
                throw new InvalidDataException($"Invalid farm.jarRecipes entry for '{crop}'.");
            }
        }

        return new ReadOnlyDictionary<string, FarmJarRecipe>(recipes);
    }
}
