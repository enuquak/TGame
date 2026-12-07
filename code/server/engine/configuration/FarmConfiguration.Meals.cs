using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;

namespace TGame;

public sealed record MealRecipe
{
    public string ProductItem { get; init; } = "";
    public int Healing { get; init; }
    public string UnlockKey { get; init; } = "";
    public Dictionary<string, int> Ingredients { get; init; } = new();
}

public sealed partial record FarmOptions
{
    public IReadOnlyDictionary<string, MealRecipe> Meals { get; init; } = ReadOnlyDictionary<string, MealRecipe>.Empty;
}

public sealed partial class ServerConfiguration
{
    private sealed partial class FarmDocument
    {
        public Dictionary<string, MealRecipe>? Meals { get; init; }
    }

    private IReadOnlyDictionary<string, MealRecipe> ParseMeals(Dictionary<string, MealRecipe>? recipes, HashSet<string> items)
    {
        if (recipes is null)
        {
            return ReadOnlyDictionary<string, MealRecipe>.Empty;
        }
        foreach (var (id, recipe) in recipes)
        {
            if (string.IsNullOrWhiteSpace(id) ||
                recipe is null ||
                string.IsNullOrWhiteSpace(recipe.ProductItem) ||
                !Items.ContainsKey(recipe.ProductItem) ||
                !items.Add(recipe.ProductItem) ||
                recipe.Healing < 1 ||
                recipe.Ingredients is not { Count: > 0 } ||
                recipe.UnlockKey is null ||
                recipe.UnlockKey.Trim() != recipe.UnlockKey)
            {
                throw new InvalidDataException($"Invalid farm.meals recipe '{id}'.");
            }
            foreach (var (item, quantity) in recipe.Ingredients)
            {
                if (!Items.ContainsKey(item) || item == recipe.ProductItem || quantity < 1)
                {
                    throw new InvalidDataException($"Invalid ingredient '{item}' for meal '{id}'.");
                }
            }
        }
        return new ReadOnlyDictionary<string, MealRecipe>(recipes);
    }
}
