using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static partial class FarmChecks
{
    private static async Task CheckTradeAsync(string id, ServerConfiguration config, ServerConfiguration changed,
        FarmResult state, FarmCropView crop, Clock clock, FailedWrite writes, LogicThread logic, PlayerService players,
        EntityManager entities, Func<FarmCommand, Task<FarmResult>> send, CancellationToken stop)
    {
        var currency = config.MarketCurrency!;
        FarmCommand Command(FarmOperation operation, int quantity = 0, int plot = 0, string cropId = "") => new()
        {
            Operation = operation, Quantity = quantity, Plot = plot, Crop = cropId,
            ExpectedRevision = state.Revision, RequestId = Guid.NewGuid().ToString("N")
        };
        Task<FarmResult> Trade(FarmOperation op, int quantity) => send(Command(op, quantity, cropId: crop.Id));

        await Refused(() => Trade(FarmOperation.Buy, 1), StatusCode.FailedPrecondition);
        await Refused(() => Trade(FarmOperation.Ship, 0), StatusCode.InvalidArgument);
        await Refused(() => Trade(FarmOperation.Ship, int.MaxValue), StatusCode.FailedPrecondition);
        var ship = Command(FarmOperation.Ship, crop.Yield, cropId: crop.Id);
        writes.Reject = true;
        await Refused(() => send(ship), StatusCode.Unavailable);
        state = await send(ship);
        var income = (long)crop.Yield * crop.ShipPrice;
        if (state.PendingCoins != income || state.Coins != 0 || state.Crops.Single(c => c.Id == crop.Id).Produce != 0)
        {
            throw new Exception("出货未锁价或未准确扣除产物。");
        }
        await entities.DestroyAsync(id, stop);
        var player = await players.LoadAsync(id, stop);
        var originalDue = state.NextDayAt;
        clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(originalDue - 1);
        Task<FarmResult> ChangedRead() => logic.InvokeAsync(() => player.ApplyFarmAsync(new ApplyFarmCommand
        {
            BaseId = id, Command = new FarmCommand { Operation = FarmOperation.Read }
        }, changed, clock, stop), stop);
        var repriced = await ChangedRead();
        if (repriced.PendingCoins != income || repriced.Crops.Single(c => c.Id == crop.Id).ShipPrice == crop.ShipPrice)
        {
            throw new Exception("改价后旧订单未保留原货款。");
        }
        async Task<long> BagCoins()
        {
            var bag = await logic.InvokeAsync(() => player.ReadInventoryAsync(id, changed, stop, clock), stop);
            return bag.Items.SingleOrDefault(i => i.ItemId == currency)?.Quantity ?? 0;
        }
        if (await BagCoins() != 0)
        {
            throw new Exception("原定日界前提前付款。");
        }
        clock.Now = clock.Now.AddMilliseconds(1);
        if (await BagCoins() != income || await BagCoins() != income)
        {
            throw new Exception("背包未在原到期时刻准确结款一次。");
        }
        state = await send(ship);
        if (state.Coins != income || state.PendingCoins != 0)
        {
            throw new Exception("出货重投改变了已结货款。");
        }
        var seeds = state.Crops.Single(c => c.Id == crop.Id).Seeds;
        state = await Trade(FarmOperation.Buy, 1);
        if (state.Coins != income - crop.BuyPrice || state.Crops.Single(c => c.Id == crop.Id).Seeds != seeds + 1)
        {
            throw new Exception("次日货款未能按价买种。");
        }
        await Refused(() => send(ship), StatusCode.Aborted);

        async Task ShipNextHarvest()
        {
            state = await send(Command(FarmOperation.Plant, plot: 1, cropId: crop.Id));
            state = await send(Command(FarmOperation.Water, plot: 1));
            clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(state.NextDayAt);
            state = await send(Command(FarmOperation.Harvest, plot: 1));
            state = await Trade(FarmOperation.Ship, crop.Yield);
            clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(state.NextDayAt);
        }
        await ShipNextHarvest();
        var coinsBefore = state.Coins;
        var debit = new MarketAsset
        {
            Owner = id, Item = currency, Delta = -(coinsBefore + income), Receipt = Guid.NewGuid().ToString("N")
        };
        var ack = await logic.InvokeAsync(() => player.ApplyMarketAsync(debit, stop, currency, clock), stop);
        if (!ack.Applied || await BagCoins() != 0)
        {
            throw new Exception("市场扣币前未结清当天到期货款。");
        }
        await ShipNextHarvest();
        state = await Trade(FarmOperation.Buy, 1);
        if (state.Coins != income - crop.BuyPrice || state.PendingCoins != 0)
        {
            throw new Exception("买种前未结清出货款。");
        }

        await ShipNextHarvest();
        var fill = new MarketAsset
        {
            Owner = id, Item = currency, Delta = long.MaxValue - state.Coins,
            Receipt = Guid.NewGuid().ToString("N")
        };
        await logic.InvokeAsync(() => player.ApplyMarketAsync(fill, stop, currency, clock), stop);
        await Refused(() => BagCoins(), StatusCode.OutOfRange);
        debit.Delta = -income;
        debit.Receipt = Guid.NewGuid().ToString("N");
        await logic.InvokeAsync(() => player.ApplyMarketAsync(debit, stop, currency, clock), stop);
        if (await BagCoins() != long.MaxValue)
        {
            throw new Exception("余额满时，可容纳净额的扣币应同时结清原货款。");
        }
    }
}
