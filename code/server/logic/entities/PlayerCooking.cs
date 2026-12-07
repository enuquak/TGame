using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    // 在授予奖励的同一角色存档事务中调用。
    internal void UnlockRecipe(string key) => properties.RecipeUnlocks[key] = true;

    private bool RecipeAvailable(MealRecipe recipe) =>
        recipe.UnlockKey.Length == 0 || properties.RecipeUnlocks.GetValueOrDefault(recipe.UnlockKey);

    private void ChangeMeal(FarmCommand cmd, FarmOptions farm)
    {
        if (!farm.Meals.TryGetValue(cmd.Crop, out var recipe))
        {
            throw FarmError(StatusCode.FailedPrecondition, "未知食谱。");
        }
        if (cmd.Operation == FarmOperation.Eat)
        {
            var stock = Balance(recipe.ProductItem);
            if (stock < 1)
            {
                throw FarmError(StatusCode.FailedPrecondition, "背包中没有这道料理。");
            }
            properties.Inventory[recipe.ProductItem] = stock - 1;
            return;
        }
        if (!RecipeAvailable(recipe) || recipe.Ingredients.Any(i => Balance(i.Key) < i.Value))
        {
            throw FarmError(StatusCode.FailedPrecondition, "食谱未解锁或材料不足。");
        }
        var output = AddFarmAmount(Balance(recipe.ProductItem), 1);
        foreach (var (item, quantity) in recipe.Ingredients)
        {
            properties.Inventory[item] = Balance(item) - quantity;
        }
        properties.Inventory[recipe.ProductItem] = output;
    }

    private void AddMeals(FarmResult result, ServerConfiguration config, FarmOptions farm)
    {
        foreach (var (id, recipe) in farm.Meals)
        {
            var meal = new MealView
            {
                Recipe = id, Name = config.Items[recipe.ProductItem], Healing = recipe.Healing,
                Stock = Balance(recipe.ProductItem), Unlocked = RecipeAvailable(recipe)
            };
            foreach (var (item, quantity) in recipe.Ingredients)
            {
                meal.Ingredients.Add(new MealIngredient { Name = config.Items[item], Quantity = quantity, Stock = Balance(item) });
            }
            meal.CanCook = meal.Unlocked && meal.Ingredients.All(i => i.Stock >= i.Quantity);
            result.Meals.Add(meal);
        }
    }
}
