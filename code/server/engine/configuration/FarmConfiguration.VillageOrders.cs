using System.Collections.Generic;
using System.IO;

namespace TGame;

public sealed record VillageOrder
{
    public string Title { get; init; } = "";
    public string Item { get; init; } = "";
    public int Quantity { get; init; }
    public int Coins { get; init; }
    public string Recipe { get; init; } = "";
}

public sealed record VillageOrderOptions
{
    public int PeriodDays { get; init; }
    public VillageOrder AfterRain { get; init; } = new();
    public VillageOrder Regular { get; init; } = new();

    public long StartDay(long day) => day - day % PeriodDays;
    public VillageOrder ForPeriod(FarmOptions farm, long start) => farm.RainsOn(start - 1) ? AfterRain : Regular;
}

public sealed partial class ServerConfiguration
{
    private void ValidateVillageOrders(VillageOrderOptions? orders, IReadOnlyDictionary<string, MealRecipe> meals)
    {
        if (orders is null)
        {
            return;
        }
        if (orders.PeriodDays < 1 ||
            orders.Regular is null ||
            orders.AfterRain is null ||
            orders.Regular.Item == orders.AfterRain.Item)
        {
            throw new InvalidDataException("guide.orders requires a positive period and two distinct orders.");
        }
        foreach (var order in new[] { orders.Regular, orders.AfterRain })
        {
            if (string.IsNullOrWhiteSpace(order.Title) ||
                string.IsNullOrWhiteSpace(order.Item) ||
                !Items.ContainsKey(order.Item) ||
                order.Item == MarketCurrency ||
                order.Quantity < 1 ||
                order.Coins < 1 ||
                order.Recipe is null ||
                (order.Recipe.Length > 0 && (!meals.TryGetValue(order.Recipe, out var meal) || meal.UnlockKey.Length == 0)))
            {
                throw new InvalidDataException("Invalid guide order item, reward or locked recipe.");
            }
        }
    }
}
