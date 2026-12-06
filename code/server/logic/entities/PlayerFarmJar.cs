using Grpc.Core;
using TGame.Business;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private void ChangeFarmJar(FarmCommand cmd, FarmOptions farm, long now, long nextDay)
    {
        if (cmd.Operation == FarmOperation.JarCollect)
        {
            var batch = properties.FarmJar ?? throw FarmError(StatusCode.FailedPrecondition, "腌菜缸是空的。");
            if (now < batch.ReadyAt)
            {
                throw FarmError(StatusCode.FailedPrecondition, "还在腌制，完工后才能收取。");
            }

            properties.Inventory[batch.ProductItem] = AddFarmAmount(Balance(batch.ProductItem), 1);
            properties.ClearFarmJar();
            return;
        }

        if (!farm.JarRecipes.TryGetValue(cmd.Crop, out var recipe))
        {
            throw FarmError(StatusCode.FailedPrecondition, "本服没有这种作物的腌制配方。");
        }
        if (cmd.Operation == FarmOperation.JarShip)
        {
            ShipFarmItem(recipe.ProductItem, cmd.Quantity, recipe.ShipPrice, nextDay);
            return;
        }
        if (properties.HasFarmJar)
        {
            throw FarmError(StatusCode.FailedPrecondition, "缸里已有一批腌菜，请先收取。");
        }

        var input = farm.Crops[cmd.Crop].ProduceItem;
        var stock = Balance(input);
        if (stock < 1)
        {
            throw FarmError(StatusCode.FailedPrecondition, "投缸需要一份已收获的作物。");
        }
        // 锁定本次投入、产物和绝对日界，重登或调整配方后仍按这一批收取。
        Int128 readyAt = nextDay + (Int128)(recipe.Days - 1) * farm.DaySeconds * 1000;
        if (readyAt > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            throw FarmError(StatusCode.OutOfRange, "腌制完工时间超出游戏日历。");
        }

        properties.FarmJar = new SavedFarmJarState(logic, schema)
        {
            InputItem = input, ProductItem = recipe.ProductItem, ReadyAt = (long)readyAt
        };
        properties.Inventory[input] = stock - 1;
    }

    private void AddFarmJarView(FarmResult result, ServerConfiguration config, FarmOptions farm, long now)
    {
        foreach (var (crop, recipe) in farm.JarRecipes)
        {
            result.JarRecipes.Add(new FarmJarRecipeView
            {
                Crop = crop, ProductItem = recipe.ProductItem, ProductName = config.Items[recipe.ProductItem],
                Days = recipe.Days, ShipPrice = recipe.ShipPrice, Stock = Balance(recipe.ProductItem)
            });
        }
        if (properties.FarmJar is { } batch)
        {
            result.Jar = new FarmJarBatchView
            {
                InputName = config.Items.GetValueOrDefault(batch.InputItem, batch.InputItem),
                ProductName = config.Items.GetValueOrDefault(batch.ProductItem, batch.ProductItem),
                ReadyAt = batch.ReadyAt, Ready = now >= batch.ReadyAt
            };
        }
    }
}
