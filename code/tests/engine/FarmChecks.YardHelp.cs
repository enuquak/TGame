using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static partial class FarmChecks
{
    private static async Task CheckYardHelpAsync(ServerConfiguration config, Clock clock, LogicThread logic,
        PlayerService players, EntityManager entities, Player owner, Func<FarmCommand, Task<FarmResult>> send, CancellationToken stop)
    {
        var visitor = await players.CreateAsync(stop);
        var read = new FarmCommand { Operation = FarmOperation.Read };
        var state = await send(read);
        FarmCommand Write(FarmOperation op, int plot = 0, string crop = "") => new()
        {
            Operation = op, Plot = plot, Crop = crop, RequestId = op.ToString(), ExpectedRevision = state.Revision
        };
        Task<FarmResult> Guest(FarmCommand command) => logic.InvokeAsync(() => owner.ApplyYardHelpAsync(
            new FriendYardCommand { Owner = owner.Id, Visitor = visitor.Id, Command = command }, config, clock, stop), stop);

        state = await send(Write(FarmOperation.Claim));
        var crop = state.Crops.First(c => c.StarterSeeds > 0 && c.GrowthDays == 1);
        state = await send(Write(FarmOperation.Plant, 1, crop.Id));
        var visible = await Guest(read);
        if (!visible.Plots.SequenceEqual(state.Plots) || visible.BaseId != owner.Id || visible.Revision != state.Revision ||
            visible.StarterClaimed || visible.Coins != 0 || visible.PendingCoins != 0 || visible.Meals.Count != 0 ||
            visible.JarRecipes.Count != 0 || visible.Furnace != null || visible.Pickaxe != null ||
            visible.Crops.Any(c => c.Seeds != 0 || c.Produce != 0))
        {
            throw new Exception("客人的农田画面泄漏了库存或与主人的田地不符。");
        }

        await Refused(() => Guest(Write(FarmOperation.Harvest, 1)), StatusCode.PermissionDenied);
        await Refused(() => Guest(Write(FarmOperation.Plant, 2, crop.Id)), StatusCode.PermissionDenied);
        await Refused(() => Guest(Write(FarmOperation.ForgePickaxe)), StatusCode.PermissionDenied);
        var water = Write(FarmOperation.Water, 1);
        var watered = await Guest(water);
        if (!watered.Plots[0].Watered || watered.Revision != state.Revision + 1)
        {
            throw new Exception("好友浇水必须只增加一次主人的菜圃版本。");
        }
        var id = owner.Id;
        await entities.DestroyAsync(id, stop);
        owner = await players.LoadAsync(id, stop);
        if (!(await Guest(water)).Equals(watered))
        {
            throw new Exception("重新读档后重试帮工不应重复浇水。");
        }

        clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(watered.NextDayAt);
        state = await send(read);
        if (!state.Plots[0].Ready)
        {
            throw new Exception("次日主人应看到帮工浇水养成的作物。");
        }
        await Refused(() => Guest(Write(FarmOperation.Harvest, 1)), StatusCode.PermissionDenied);
        state = await send(Write(FarmOperation.Harvest, 1));
        var guestFarm = await logic.InvokeAsync(() => visitor.ApplyFarmAsync(
            new ApplyFarmCommand { BaseId = visitor.Id, Command = read }, config, clock, stop), stop);
        if (state.Crops.Single(c => c.Id == crop.Id).Produce != crop.Yield || guestFarm.Crops.Any(c => c.Produce > 0))
        {
            throw new Exception("好友帮工的收成仅归主人。");
        }
    }
}
