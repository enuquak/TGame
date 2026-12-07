using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private ChickenCoopView? CoopView(FarmOptions farm, long now)
    {
        if (farm.Coop is not { } coop)
        {
            return null;
        }
        return new ChickenCoopView
        {
            Built = properties.HasCoopReadyAt, ReadyAt = properties.CoopReadyAt,
            Ready = properties.CoopReadyAt > 0 && now >= properties.CoopReadyAt,
            WoodCost = coop.WoodCost, CoinCost = coop.CoinCost, Wood = Balance(coop.WoodItem),
            Feed = Balance(coop.FeedItem), Eggs = Balance(coop.EggItem)
        };
    }

    private void ChangeCoop(FarmOperation operation, FarmOptions farm, string currency, long now, long nextDay)
    {
        var coop = farm.Coop ?? throw FarmError(StatusCode.FailedPrecondition, "本服未开放鸡舍。");
        if (operation == FarmOperation.BuildCoop)
        {
            if (properties.HasCoopReadyAt || Balance(coop.WoodItem) < coop.WoodCost || Balance(currency) < coop.CoinCost)
            {
                throw FarmError(StatusCode.FailedPrecondition, "已建鸡舍或建材与游戏币不足。");
            }
            properties.Inventory[coop.WoodItem] = Balance(coop.WoodItem) - coop.WoodCost;
            properties.Inventory[currency] = Balance(currency) - coop.CoinCost;
            properties.CoopReadyAt = 0;
            return;
        }
        if (!properties.HasCoopReadyAt)
        {
            throw FarmError(StatusCode.FailedPrecondition, "请先建鸡舍。");
        }
        if (operation == FarmOperation.FeedChicken)
        {
            if (properties.CoopReadyAt != 0 || Balance(coop.FeedItem) < 1)
            {
                throw FarmError(StatusCode.FailedPrecondition, "需要草料且上次喂养已结束。");
            }
            properties.Inventory[coop.FeedItem] = Balance(coop.FeedItem) - 1;
            properties.CoopReadyAt = nextDay;
            return;
        }
        if (properties.CoopReadyAt == 0 || now < properties.CoopReadyAt)
        {
            throw FarmError(StatusCode.FailedPrecondition, "还没有鸡蛋可收。");
        }
        properties.Inventory[coop.EggItem] = AddFarmAmount(Balance(coop.EggItem), 1);
        properties.CoopReadyAt = 0;
    }
}
