using Grpc.Core;
using TGame.Business;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private void ChangeVillageOrder(GuideCommand cmd, ServerConfiguration config, FarmOptions farm, long day)
    {
        var orders = farm.Guide?.Orders ?? throw FarmError(StatusCode.FailedPrecondition, "本服没有村民委托。");
        long start = orders.StartDay(day);
        var order = orders.ForPeriod(farm, start);
        if (cmd.Day < start || cmd.Day > day || cmd.Item != order.Item)
        {
            throw FarmError(StatusCode.Aborted, "委托已轮换，请刷新委托板。");
        }

        var saved = properties.VillageOrder;
        bool accepted = saved?.StartDay == start && (saved.Delivered || saved.Item == order.Item);
        if (cmd.Action == GuideAction.AcceptOrder)
        {
            if (!accepted)
            {
                properties.VillageOrder = new SavedVillageOrderState(logic, schema) { StartDay = start, Item = order.Item };
            }
            return;
        }
        if (!accepted)
        {
            throw FarmError(StatusCode.FailedPrecondition, "请先接下当期委托。");
        }
        if (saved!.Delivered)
        {
            return;
        }
        long stock = Balance(order.Item);
        if (stock < order.Quantity)
        {
            throw FarmError(StatusCode.FailedPrecondition, "背包里的交付物品不足。");
        }

        var currency = config.MarketCurrency!;
        long coins = AddFarmAmount(Balance(currency), order.Coins);
        properties.Inventory[order.Item] = stock - order.Quantity;
        properties.Inventory[currency] = coins;
        if (order.Recipe.Length > 0)
        {
            var recipe = farm.Meals[order.Recipe];
            if (!RecipeAvailable(recipe))
            {
                UnlockRecipe(recipe.UnlockKey);
            }
        }
        saved.Delivered = true;
    }

    private VillageOrderView? ReadVillageOrder(ServerConfiguration config, FarmOptions farm, long day)
    {
        if (farm.Guide?.Orders is not { } orders)
        {
            return null;
        }
        long start = orders.StartDay(day);
        var order = orders.ForPeriod(farm, start);
        var saved = properties.VillageOrder;
        bool accepted = saved?.StartDay == start && (saved.Delivered || saved.Item == order.Item);
        var result = new VillageOrderView
        {
            Title = order.Title, Item = order.Item, ItemName = config.Items[order.Item],
            Quantity = order.Quantity, Stock = Balance(order.Item), Coins = order.Coins,
            StartDay = start, DeadlineDay = start + orders.PeriodDays, Accepted = accepted,
            Delivered = accepted && saved!.Delivered
        };
        if (farm.Weather?.NextRainAfter(day) is { } next)
        {
            result.NextRainDay = next;
        }
        if (order.Recipe.Length > 0)
        {
            var recipe = farm.Meals[order.Recipe];
            result.RecipeName = config.Items[recipe.ProductItem];
            result.RecipeKnown = RecipeAvailable(recipe);
        }
        return result;
    }
}
