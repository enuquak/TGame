using System.Globalization;
using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private const int MaxFarmRequestId = 128;
    private long FarmRevision => properties.HasFarmRevision ? properties.FarmRevision : 1;
    private long Balance(string item) => properties.Inventory.TryGetValue(item, out var value) ? value : 0;
    private static RpcException FarmError(StatusCode code, string text) => AccountDirectory.Error(code, text);

    internal async Task<FarmResult> ApplyFarmAsync(ApplyFarmCommand request, ServerConfiguration config,
        TimeProvider clock, CancellationToken stop)
    {
        RequireOwner(request.BaseId);
        stop.ThrowIfCancellationRequested();
        var farm = config.Farm ?? throw FarmError(StatusCode.FailedPrecondition, "本服未开放菜圃。");
        var cmd = request.Command ?? throw FarmError(StatusCode.InvalidArgument, "缺少菜圃指令。");
        ValidateFarmCommand(cmd, farm);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        long day = farm.GameDayAt(now);
        long nextDay = (day + 1) * farm.DayMilliseconds;
        var fingerprint = FarmMutation(cmd);
        var raining = farm.RainsOn(day);
        foreach (var (key, plot) in properties.FarmPlots)
        {
            var number = int.Parse(key, CultureInfo.InvariantCulture);
            SettleFarmWater(plot, farm, day, SprinklerStart(number));
        }

        if (fingerprint == null || cmd.Operation != FarmOperation.Buy)
        {
            SettleFarmShipments(config.MarketCurrency, now);
        }
        if (fingerprint != null)
        {
            if (cmd.Operation is FarmOperation.Buy or FarmOperation.Ship)
            {
                TradeFarm(cmd, farm.Crops[cmd.Crop], config.MarketCurrency!, now, nextDay);
            }
            else if (cmd.Operation == FarmOperation.ForgePickaxe)
            {
                ForgePickaxe(farm);
            }
            else if (cmd.Operation == FarmOperation.InstallSprinkler)
            {
                InstallSprinkler(farm, nextDay);
            }
            else if (cmd.Operation is FarmOperation.LightFurnace or FarmOperation.CollectBar)
            {
                ChangeFurnace(cmd.Operation, farm, now, nextDay);
            }
            else if (cmd.Operation is FarmOperation.Cook or FarmOperation.Eat)
            {
                ChangeMeal(cmd, farm);
            }
            else if (cmd.Operation is FarmOperation.BuildCoop or FarmOperation.FeedChicken or FarmOperation.CollectEgg)
            {
                ChangeCoop(cmd.Operation, farm, config.MarketCurrency!, now, nextDay);
            }
            else if (cmd.Operation is FarmOperation.JarStart or FarmOperation.JarCollect or FarmOperation.JarShip)
            {
                ChangeFarmJar(cmd, farm, now, nextDay);
            }
            else
            {
                ChangeFarm(cmd, farm, now, nextDay, raining || SprinklerStart(cmd.Plot) <= day * farm.DayMilliseconds);
            }
            properties.FarmRevision = FarmRevision + 1;
            properties.FarmRequestId = cmd.RequestId;
            properties.FarmFingerprint = fingerprint;
        }

        var snapshot = FarmSnapshot(config, farm, day, now, nextDay, raining);
        await Archive.SaveAsync(stop);
        return snapshot;
    }

    private ByteString? FarmMutation(FarmCommand cmd)
    {
        if (cmd.Operation is FarmOperation.Read or FarmOperation.ReadMeals)
        {
            return null;
        }
        var fingerprint = ByteString.CopyFrom(SHA256.HashData(cmd.ToByteArray()));
        if (properties.HasFarmRequestId && properties.FarmRequestId == cmd.RequestId)
        {
            if (!fingerprint.Equals(properties.FarmFingerprint))
            {
                throw FarmError(StatusCode.AlreadyExists, "请求号已绑定其他指令。");
            }
            return null;
        }
        if (cmd.ExpectedRevision != FarmRevision)
        {
            throw FarmError(StatusCode.Aborted, "菜圃版本已变化，请重新查看。");
        }
        if (FarmRevision == long.MaxValue)
        {
            throw FarmError(StatusCode.OutOfRange, "菜圃版本已达上限。");
        }
        return fingerprint;
    }

    private static void ValidateFarmCommand(FarmCommand cmd, FarmOptions farm)
    {
        var validPlot = cmd.Plot > 0 && cmd.Plot <= farm.PlotCount;
        var validCrop = farm.Crops.ContainsKey(cmd.Crop);
        var valid = cmd.Operation switch
        {
            FarmOperation.Read or FarmOperation.ReadMeals => cmd.RequestId.Length == 0 && cmd.ExpectedRevision == 0 &&
                cmd.Plot == 0 && cmd.Crop.Length == 0 && cmd.Quantity == 0,
            FarmOperation.Claim or FarmOperation.BuildCoop or FarmOperation.FeedChicken or FarmOperation.CollectEgg => cmd.Plot == 0 && cmd.Crop.Length == 0 && cmd.Quantity == 0,
            FarmOperation.Buy or FarmOperation.Ship => cmd.Plot == 0 && validCrop && cmd.Quantity > 0,
            FarmOperation.Plant => validPlot && validCrop && cmd.Quantity == 0,
            FarmOperation.Cook or FarmOperation.Eat or FarmOperation.JarStart => cmd.Plot == 0 && !string.IsNullOrWhiteSpace(cmd.Crop) && cmd.Quantity == 0,
            FarmOperation.JarCollect => cmd.Plot == 0 && cmd.Crop.Length == 0 && cmd.Quantity == 0,
            FarmOperation.LightFurnace or FarmOperation.CollectBar or FarmOperation.InstallSprinkler or FarmOperation.ForgePickaxe =>
                cmd.Plot == 0 && cmd.Crop.Length == 0 && cmd.Quantity == 0,
            FarmOperation.JarShip => cmd.Plot == 0 && !string.IsNullOrWhiteSpace(cmd.Crop) && cmd.Quantity > 0,
            FarmOperation.Water or FarmOperation.Harvest => validPlot && cmd.Crop.Length == 0 && cmd.Quantity == 0,
            _ => false
        };
        if (!valid)
        {
            throw FarmError(StatusCode.InvalidArgument, "菜圃操作或参数无效。");
        }
        if (cmd.Operation is not (FarmOperation.Read or FarmOperation.ReadMeals) &&
            (string.IsNullOrWhiteSpace(cmd.RequestId) || cmd.RequestId.Length > MaxFarmRequestId || cmd.ExpectedRevision < 1))
        {
            throw FarmError(StatusCode.InvalidArgument, "变更需要请求号和有效的菜圃版本。");
        }
    }

    private void ChangeFarm(FarmCommand cmd, FarmOptions farm, long now, long nextDay, bool irrigated)
    {
        if (cmd.Operation == FarmOperation.Claim)
        {
            ClaimSeeds(farm);
            return;
        }

        var key = cmd.Plot.ToString(CultureInfo.InvariantCulture);
        properties.FarmPlots.TryGetValue(key, out var plot);
        if (cmd.Operation == FarmOperation.Plant)
        {
            var seed = farm.Crops[cmd.Crop].SeedItem;
            if (plot != null || Balance(seed) < 1)
            {
                throw FarmError(StatusCode.FailedPrecondition, "播种需要空地和一颗种子。");
            }
            properties.Inventory[seed] = Balance(seed) - 1;
            properties.FarmPlots.Add(key, new SavedFarmPlotState(logic, schema)
            {
                Crop = cmd.Crop, RainFromAt = nextDay - farm.DayMilliseconds
            });
            return;
        }

        if (plot == null)
        {
            throw FarmError(StatusCode.FailedPrecondition, "这块地尚未播种。");
        }
        var crop = farm.Crops[plot.Crop];
        var ready = Growth(plot, now) >= crop.GrowthDays;
        if (cmd.Operation == FarmOperation.Water)
        {
            if (ready || irrigated || (plot.HasGrowthDueAt && now < plot.GrowthDueAt))
            {
                throw FarmError(StatusCode.FailedPrecondition, "作物已成熟或今天已浇水。");
            }
            plot.WaterCount++;
            plot.GrowthDueAt = nextDay;
            return;
        }
        if (!ready)
        {
            throw FarmError(StatusCode.FailedPrecondition, "作物尚未成熟。");
        }
        var balance = AddFarmAmount(Balance(crop.ProduceItem), crop.Yield);
        properties.Inventory[crop.ProduceItem] = balance;
        properties.FarmPlots.Remove(key);
    }

    private static int Growth(SavedFarmPlotState plot, long now) =>
        plot.HasGrowthDueAt && now < plot.GrowthDueAt ? plot.WaterCount - 1 : plot.WaterCount;

    private static long AddFarmAmount(long balance, long amount)
    {
        if (balance > long.MaxValue - amount)
        {
            throw FarmError(StatusCode.OutOfRange, "库存或货款超过容量。");
        }
        return balance + amount;
    }

    private void ClaimSeeds(FarmOptions farm)
    {
        if (properties.StarterClaimed)
        {
            throw FarmError(StatusCode.FailedPrecondition, "入门种子已经领取。");
        }
        var balances = new Dictionary<string, long>();
        foreach (var crop in farm.Crops.Values.Where(c => c.StarterSeeds > 0))
        {
            var amount = balances.GetValueOrDefault(crop.SeedItem, Balance(crop.SeedItem));
            balances[crop.SeedItem] = AddFarmAmount(amount, crop.StarterSeeds);
        }
        foreach (var (seed, balance) in balances)
        {
            properties.Inventory[seed] = balance;
        }
        properties.StarterClaimed = true;
    }

    private FarmResult FarmSnapshot(ServerConfiguration config, FarmOptions farm, long day, long now, long nextDay, bool raining)
    {
        var currency = config.MarketCurrency!;
        var result = new FarmResult
        {
            BaseId = Id, Revision = FarmRevision, StarterClaimed = properties.StarterClaimed, Day = day,
            NextDayAt = nextDay, ServerNow = now, Coins = Balance(currency), CurrencyName = config.Items[currency],
            Calendar = farm.DateLabel(day), RainingToday = raining, RainingTomorrow = farm.RainsOn(day + 1),
            PendingCoins = properties.FarmShipments.Values.Sum()
        };
        for (int i = 1; i <= farm.PlotCount; i++)
        {
            bool sprinkled = SprinklerStart(i) <= day * farm.DayMilliseconds;
            var view = new FarmPlotView { Number = i, Sprinkled = sprinkled, Watered = raining || sprinkled };
            if (properties.FarmPlots.TryGetValue(i.ToString(CultureInfo.InvariantCulture), out var plot))
            {
                int growthDays = farm.Crops[plot.Crop].GrowthDays;
                view.Crop = plot.Crop;
                view.Growth = Math.Min(growthDays, Growth(plot, now));
                view.Watered |= plot.HasGrowthDueAt && now < plot.GrowthDueAt;
                view.Ready = view.Growth == growthDays;
            }
            result.Plots.Add(view);
        }
        foreach (var (id, crop) in farm.Crops)
        {
            result.Crops.Add(new FarmCropView
            {
                Id = id, SeedName = config.Items[crop.SeedItem], ProduceName = config.Items[crop.ProduceItem],
                GrowthDays = crop.GrowthDays, Yield = crop.Yield, BuyPrice = crop.BuyPrice, ShipPrice = crop.ShipPrice,
                StarterSeeds = crop.StarterSeeds, Seeds = Balance(crop.SeedItem), Produce = Balance(crop.ProduceItem)
            });
        }
        AddMeals(result, config, farm);
        result.Coop = CoopView(farm, now);
        AddFarmJarView(result, config, farm, now);
        AddFurnaceView(result, config, farm, now);
        if (farm.Pickaxe is { } pickaxe)
        {
            result.Pickaxe = new PickaxeView
            {
                BarName = config.Items[pickaxe.BarItem], Cost = pickaxe.Cost, Bars = Balance(pickaxe.BarItem),
                Owned = properties.CopperPickaxe
            };
        }
        AddSprinklerView(result, config, farm, day);
        return result;
    }
}
