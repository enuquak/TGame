using Grpc.Core;
using TGame.Business;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private void ForgePickaxe(FarmOptions farm)
    {
        var recipe = farm.Pickaxe ?? throw FarmError(StatusCode.FailedPrecondition, "未配置铜镐配方。");
        if (properties.CopperPickaxe || Balance(recipe.BarItem) < recipe.Cost)
        {
            throw FarmError(StatusCode.FailedPrecondition, "已有铜镐或锻造所需铜锭不足。");
        }
        properties.Inventory[recipe.BarItem] = Balance(recipe.BarItem) - recipe.Cost;
        properties.CopperPickaxe = true;
    }

    private void ChangeFurnace(FarmOperation operation, FarmOptions farm, long now, long nextDay)
    {
        if (operation == FarmOperation.CollectBar)
        {
            var batch = properties.Furnace;
            if (batch is null || now < batch.ReadyAt)
            {
                throw FarmError(StatusCode.FailedPrecondition, "熔炉中还没有可以收取的锭。");
            }
            properties.Inventory[batch.BarItem] = AddFarmAmount(Balance(batch.BarItem), 1);
            properties.ClearFurnace();
            return;
        }

        var recipe = farm.Furnace ?? throw FarmError(StatusCode.FailedPrecondition, "菜圃未配置熔炉。");
        if (properties.HasFurnace || Balance(recipe.OreItem) < recipe.OreCost)
        {
            throw FarmError(StatusCode.FailedPrecondition, "需要空炉和足量矿石。");
        }
        Int128 finish = nextDay + (Int128)(recipe.Days - 1) * farm.DayMilliseconds;
        if (finish > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            throw FarmError(StatusCode.OutOfRange, "熔炼工期超过游戏日历。");
        }

        properties.Furnace = new SavedFurnaceBatchState(logic, schema) { BarItem = recipe.BarItem, ReadyAt = (long)finish };
        properties.Inventory[recipe.OreItem] = Balance(recipe.OreItem) - recipe.OreCost;
    }

    private void AddFurnaceView(FarmResult result, ServerConfiguration config, FarmOptions farm, long now)
    {
        var batch = properties.Furnace;
        var recipe = farm.Furnace;
        if (recipe is null && batch is null)
        {
            return;
        }

        string bar = batch?.BarItem ?? recipe!.BarItem;
        var view = new FurnaceView { BarName = config.Items.GetValueOrDefault(bar, bar), Bars = Balance(bar) };
        if (recipe is not null)
        {
            view.OreName = config.Items[recipe.OreItem];
            view.Ore = Balance(recipe.OreItem);
            view.OreCost = recipe.OreCost;
            view.Days = recipe.Days;
        }
        if (batch is not null)
        {
            view.ReadyAt = batch.ReadyAt;
            view.Ready = now >= batch.ReadyAt;
        }
        result.Furnace = view;
    }
}
